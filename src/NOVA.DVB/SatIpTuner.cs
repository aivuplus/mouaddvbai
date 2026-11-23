using System.Net;
using System.Net.Sockets;
using NOVA.Core;
using NOVA.Logging;

namespace NOVA.DVB;

/// <summary>
/// A SAT&gt;IP server as a reception source behind <see cref="ITunerDevice"/>. The RTSP control session is driven by
/// <see cref="SatIpClient"/>; this class owns the UDP transport: it binds an RTP/RTCP port pair, SETUP+PLAYs the first
/// tuning, PLAYs again to retune (so a transponder scan works like any RF tuner), strips RTP headers, realigns the
/// bytes to whole 188-byte packets with <see cref="TsFramer"/> and raises them through <see cref="ITunerDevice.Data"/>
/// into the one shared engine pipeline (demux, PSI, PES, BISS, MD-API, recording, timeshift — all unchanged). Signal
/// lock/level/quality come from the server's RTCP status; a keep-alive refreshes the session; everything is async with
/// cancellation and a short reconnect backoff, and <see cref="Dispose"/> sends TEARDOWN and frees the frontend.
/// </summary>
public sealed class SatIpTuner : ITunerDevice
{
    private const int Ts = 188;

    private readonly string _host;
    private readonly int _port;
    private readonly int _src;                               // DiSEqC satellite source (1–4)
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _tuneLock = new(1, 1);

    private SatIpClient? _client;
    private Socket? _rtp, _rtcp;
    private int _rtpPort;
    private Task? _rtpLoop, _rtcpLoop;
    private Timer? _keepAlive;
    private volatile string _state = "idle";                 // idle | setup | playing | error
    private bool _disposed;

    private readonly TsFramer _framer;
    private long _bytes, _lastBytes, _lastTicks = Environment.TickCount64, _lastDataTicks, _packets;
    private int _errors;
    private readonly object _statusGate = new();
    private SatIpTunerStatus _status;                        // guarded by _statusGate (a struct cannot be volatile)

    public event Action<byte[], int>? Data;
    public string Name { get; }
    public TunerCapabilities Capabilities { get; }

    // Live monitoring counters (the engine runs 32-bit; longs go through Interlocked).
    public long BytesReceived => Interlocked.Read(ref _bytes);
    public long PacketsReceived => Interlocked.Read(ref _packets);
    public int Errors => Volatile.Read(ref _errors);
    public long IdleMs => Environment.TickCount64 - Interlocked.Read(ref _lastDataTicks);
    public string RtspState => _state;
    /// <summary>The last failure in words (connection refused, "SETUP: 404 Not Found"...), "" while it works.</summary>
    public string LastError => _lastError;
    private volatile string _lastError = "";
    /// <summary>Milliseconds since PLAY succeeded (0 when not playing): with no data after a few seconds the RTP packets
    /// do not reach this PC (Windows Firewall on the engine, another network).</summary>
    public long PlayingMs { get { long at = Interlocked.Read(ref _playAt); return at == 0 ? 0 : Environment.TickCount64 - at; } }
    private long _playAt;
    public int RtpPort => _rtpPort;
    public string? SessionId => _client?.SessionId;
    public SatIpTunerStatus Status { get { lock (_statusGate) return _status; } }

    /// <param name="url">rtsp://host[:port][?src=N] (http:// and a bare host are accepted too).</param>
    public SatIpTuner(string url)
    {
        (_host, _port, _src) = ParseUrl(url);
        Name = $"SAT>IP server ({_host})";
        Capabilities = new TunerCapabilities
        {
            SourceKind = "satip", Extension = "satip",
            CanRfTune = true, CanScan = true, HasSignal = true, UsesServiceSelection = false,
        };
        _framer = new TsFramer(OnPackets);
    }

    /// <summary>Parses rtsp://host:port?src=N, http://host or a bare "host[:port]" into (host, rtsp port, src).</summary>
    public static (string host, int port, int src) ParseUrl(string url)
    {
        url = (url ?? "").Trim();
        if (url.Length == 0) throw new ArgumentException("Empty SAT>IP server URL");
        int src = 1;
        string host; int port = 554;
        if (Uri.TryCreate(url, UriKind.Absolute, out var u) && !string.IsNullOrEmpty(u.Host))
        {
            host = u.Host;
            if (!u.IsDefaultPort && u.Scheme.Equals("rtsp", StringComparison.OrdinalIgnoreCase)) port = u.Port;
            foreach (var kv in (u.Query.TrimStart('?')).Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = kv.IndexOf('=');
                if (eq > 0 && kv[..eq].Equals("src", StringComparison.OrdinalIgnoreCase) && int.TryParse(kv[(eq + 1)..], out int s) && s > 0) src = s;
            }
        }
        else
        {
            host = url;
            int colon = host.LastIndexOf(':');
            if (colon > 0 && int.TryParse(host[(colon + 1)..], out int p) && p is > 0 and <= 65535) { port = p; host = host[..colon]; }
        }
        if (host.Length == 0) throw new ArgumentException($"No host in SAT>IP URL: {url}");
        return (host, port, src);
    }

    // ---------- ITunerDevice ----------

    /// <summary>Tunes (or retunes) through SAT&gt;IP. Returns immediately; the RTSP exchange runs on a background task.</summary>
    public void Tune(TuneRequest request)
    {
        if (_cts.IsCancellationRequested) return;
        _ = ApplyTuneAsync(request, _cts.Token);
    }

    private async Task ApplyTuneAsync(TuneRequest req, CancellationToken ct)
    {
        try { await _tuneLock.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        try
        {
            string query = SatIpClient.BuildTuneQuery(req, _src);
            if (_client == null)
            {
                _state = "setup";
                if (_rtp == null) BindRtpPair();             // reserve the UDP ports before SETUP announces them (once)
                var client = new SatIpClient(_host, _port);
                try
                {
                    await client.ConnectAsync(ct).ConfigureAwait(false);
                    var setup = await client.SetupAsync(query, _rtpPort, ct).ConfigureAwait(false);
                    if (!setup.Ok) { Fail($"SETUP: {setup.Status}"); client.Dispose(); return; }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    client.Dispose();                        // not kept: the next tune tries a fresh connection
                    Fail($"{_host}:{_port}: {ex.Message}");
                    return;
                }
                _client = client;
                _rtpLoop ??= Task.Run(() => RtpReceiveLoop(ct), ct);
                _rtcpLoop ??= Task.Run(() => RtcpReceiveLoop(ct), ct);
                var play = await _client.PlayAsync(null, ct).ConfigureAwait(false);
                if (play.Ok) Played(); else Fail($"PLAY: {play.Status}");
                StartKeepAlive();
            }
            else
            {
                var play = await _client.PlayAsync(query, ct).ConfigureAwait(false);   // retune on the existing stream
                if (play.Ok) Played(); else Fail($"PLAY: {play.Status}");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Fail(ex.Message); }
        finally { try { _tuneLock.Release(); } catch (ObjectDisposedException) { } }
    }

    public SignalStatus ReadSignal()
    {
        long now = Environment.TickCount64, total = Interlocked.Read(ref _bytes);
        int kbps = now > _lastTicks ? (int)((total - _lastBytes) * 8 / (now - _lastTicks)) : 0;
        _lastTicks = now; _lastBytes = total;
        SatIpTunerStatus st; lock (_statusGate) st = _status;
        bool flowing = now - Interlocked.Read(ref _lastDataTicks) < 2000;
        bool locked = st.Locked || flowing;                  // trust RTCP lock; fall back to "data is flowing"
        return new SignalStatus
        {
            Available = true,
            Locked = locked,
            Present = flowing,
            Strength = st.Level > 0 ? st.StrengthPercent : (int?)null,
            Quality = st.Quality > 0 ? st.QualityPercent : (int?)null,
            BitrateKbps = kbps,
        };
    }

    /// <summary>SAT&gt;IP carries DiSEqC inside the tuning query (src=), so there is no raw DiSEqC channel.</summary>
    public bool SendDiseqc(byte[] message) => false;

    private void Fail(string why)
    {
        _state = "error";
        Interlocked.Exchange(ref _playAt, 0);
        _lastError = why;
        Interlocked.Increment(ref _errors);
        Log.Warn($"SAT>IP: {why}");
    }

    private void Played()
    {
        _state = "playing";
        _lastError = "";
        Interlocked.Exchange(ref _playAt, Environment.TickCount64);
        Log.Info($"SAT>IP playing from {_host}:{_port}, RTP to UDP port {_rtpPort}");
    }

    // ---------- UDP transport ----------

    private void BindRtpPair()
    {
        // SAT>IP unicast wants an RTP port on an even number and RTCP on the next odd one.
        for (int attempt = 0; attempt < 20; attempt++)
        {
            Socket? rtp = null, rtcp = null;
            try
            {
                rtp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ReceiveBufferSize = 1 << 20 };
                rtp.Bind(new IPEndPoint(IPAddress.Any, 0));
                int port = ((IPEndPoint)rtp.LocalEndPoint!).Port;
                if ((port & 1) != 0) { rtp.Dispose(); continue; }      // need an even RTP port
                rtcp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                rtcp.Bind(new IPEndPoint(IPAddress.Any, port + 1));
                _rtp = rtp; _rtcp = rtcp; _rtpPort = port;
                return;
            }
            catch (SocketException) { rtp?.Dispose(); rtcp?.Dispose(); }
        }
        throw new IOException("Could not reserve an RTP/RTCP UDP port pair for SAT>IP.");
    }

    private async Task RtpReceiveLoop(CancellationToken ct)
    {
        var buf = new byte[1 << 16];
        while (!ct.IsCancellationRequested)
        {
            int n;
            try { n = await _rtp!.ReceiveAsync(buf, SocketFlags.None, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException ex) { Interlocked.Increment(ref _errors); Log.Warn($"SAT>IP RTP: {ex.SocketErrorCode}"); await Delay(300, ct).ConfigureAwait(false); continue; }
            if (n <= 0) continue;
            Interlocked.Add(ref _bytes, n);
            int start = NetworkTsTuner.RtpPayloadStart(buf, 0, n);      // strip the RTP header (reused, no duplication)
            if (start < 0) continue;
            _framer.Feed(buf, start, n - start);
        }
    }

    private async Task RtcpReceiveLoop(CancellationToken ct)
    {
        var buf = new byte[4096];
        while (!ct.IsCancellationRequested)
        {
            int n;
            try { n = await _rtcp!.ReceiveAsync(buf, SocketFlags.None, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { await Delay(500, ct).ConfigureAwait(false); continue; }
            var status = ParseRtcpTunerStatus(buf, n);
            if (status.HasValue) { lock (_statusGate) _status = status.Value; }
        }
    }

    private void OnPackets(byte[] b, int len)
    {
        Interlocked.Add(ref _packets, len / Ts);
        Interlocked.Exchange(ref _lastDataTicks, Environment.TickCount64);
        Data?.Invoke(b, len);
    }

    // ---------- RTCP tuner status ----------

    /// <summary>
    /// Finds the SAT&gt;IP tuner status string inside an RTCP compound packet (an APP packet, name "SES1", carrying
    /// "ver=1.0;...;tuner=&lt;fe&gt;,&lt;level&gt;,&lt;lock&gt;,&lt;quality&gt;,..."). Returns null when the packet has no status.
    /// Public and pure for unit testing.
    /// </summary>
    public static SatIpTunerStatus? ParseRtcpTunerStatus(byte[] buf, int len)
    {
        int i = 0;
        while (i + 4 <= len)
        {
            int rc = buf[i] & 0x1F;
            int pt = buf[i + 1];
            int words = (buf[i + 2] << 8) | buf[i + 3];
            int pktLen = (words + 1) * 4;
            if (pktLen <= 0 || i + pktLen > len) break;
            if (pt == 204 && i + 12 <= len)                            // APP: V/P/subtype, "APP"? no — PT=204, name at +8
            {
                // APP layout: header(4) + SSRC(4) + name(4) + data. The SAT>IP name is "SES1".
                string name = System.Text.Encoding.ASCII.GetString(buf, i + 8, 4);
                if (name == "SES1")
                {
                    string data = System.Text.Encoding.ASCII.GetString(buf, i + 12, pktLen - 12);
                    var parsed = ParseTunerString(data);
                    if (parsed.HasValue) return parsed;
                }
            }
            _ = rc;
            i += pktLen;
        }
        return null;
    }

    /// <summary>Parses "ver=...;tuner=fe,level,lock,quality,...". Public for testing.</summary>
    public static SatIpTunerStatus? ParseTunerString(string s)
    {
        int t = s.IndexOf("tuner=", StringComparison.OrdinalIgnoreCase);
        if (t < 0) return null;
        string rest = s[(t + 6)..];
        int semi = rest.IndexOf(';');
        if (semi >= 0) rest = rest[..semi];
        var f = rest.Split(',');
        if (f.Length < 4) return null;
        int.TryParse(f[0], out int fe);
        int.TryParse(f[1], out int level);
        int.TryParse(f[2], out int lockv);
        int.TryParse(f[3], out int quality);
        return new SatIpTunerStatus(lockv != 0, level, quality, fe);
    }

    // ---------- keep-alive ----------

    private void StartKeepAlive()
    {
        int period = Math.Max(5, (int)(_client!.TimeoutSec * 0.8));
        _keepAlive = new Timer(async _ =>
        {
            if (_cts.IsCancellationRequested || _client == null) return;
            try { await _client.OptionsAsync(_cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Interlocked.Increment(ref _errors); Log.Warn($"SAT>IP keep-alive: {ex.Message}"); }
        }, null, TimeSpan.FromSeconds(period), TimeSpan.FromSeconds(period));
    }

    private static async Task Delay(int ms, CancellationToken ct)
    {
        try { await Task.Delay(ms, ct).ConfigureAwait(false); } catch (OperationCanceledException) { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        try { _keepAlive?.Dispose(); } catch (Exception ex) { Log.Warn($"SAT>IP timer: {ex.Message}"); }
        // Best-effort TEARDOWN so the server frees the frontend, with a short deadline of its own.
        if (_client != null)
        {
            try { using var td = new CancellationTokenSource(1500); _client.TeardownAsync(td.Token).GetAwaiter().GetResult(); }
            catch (Exception ex) { Log.Warn($"SAT>IP teardown: {ex.Message}"); }
        }
        try { _rtp?.Close(); } catch (Exception ex) { Log.Warn($"SAT>IP RTP close: {ex.Message}"); }
        try { _rtcp?.Close(); } catch (Exception ex) { Log.Warn($"SAT>IP RTCP close: {ex.Message}"); }
        try { _rtpLoop?.Wait(1500); } catch (Exception ex) { Log.Warn($"SAT>IP RTP stop: {ex.Message}"); }
        try { _rtcpLoop?.Wait(1500); } catch (Exception ex) { Log.Warn($"SAT>IP RTCP stop: {ex.Message}"); }
        _client?.Dispose();
        _rtp?.Dispose();
        _rtcp?.Dispose();
        _cts.Dispose();
        _tuneLock.Dispose();
    }
}
