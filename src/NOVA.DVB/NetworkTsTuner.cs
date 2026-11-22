using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using NOVA.Core;
using NOVA.Logging;

namespace NOVA.DVB;

/// <summary>
/// A plain network transport stream as a reception source (an alternative to a local BDA card):
/// UDP unicast, UDP multicast, RTP/UDP, or HTTP MPEG-TS. There is no RF tuning, scanning or signal:
/// the stream is fixed, so <see cref="Tune"/> does nothing and the data simply flows once opened.
///
/// The received bytes are validated and realigned to whole 188-byte TS packets (RTP headers are stripped
/// when present) and handed to the rest of the engine through <see cref="ITunerDevice.Data"/>, exactly like
/// the BDA sink, so scanning, EPG, BISS, MD-API/FFDecsa descrambling, recording and playback are reused as is.
/// Reception runs on a background task with cancellation; network errors reconnect with a short backoff.
/// </summary>
public sealed class NetworkTsTuner : ITunerDevice
{
    public enum Kind { Udp, Rtp, Http }

    private const int Ts = 188;

    private readonly Kind _kind;
    private readonly IPAddress? _group;
    private readonly int _port;
    private readonly bool _multicast;
    private readonly Uri? _httpUri;

    private readonly CancellationTokenSource _cts = new();
    private Socket? _socket;
    private HttpClient? _http;
    private readonly Task _loop;
    private bool _disposed;

    // Framing state (touched only on the single receive task).
    private readonly byte[] _carry = new byte[Ts];
    private int _carryLen;
    private readonly byte[] _out = new byte[Ts * 87];        // ~16 KB batch of whole packets
    private int _outLen;
    private bool _rtpDetected;                               // a udp:// stream that turned out to be RTP

    private long _bytes, _lastBytes, _lastTicks = Environment.TickCount64, _lastDataTicks, _packets;
    private int _reconnects, _errors;

    public event Action<byte[], int>? Data;
    public string Name { get; }
    public TunerCapabilities Capabilities { get; }

    // Live monitoring counters (read from the command thread; the engine runs 32-bit, so longs use Interlocked).
    public long BytesReceived => Interlocked.Read(ref _bytes);
    public long PacketsReceived => Interlocked.Read(ref _packets);
    public int Reconnects => Volatile.Read(ref _reconnects);
    public int Errors => Volatile.Read(ref _errors);
    /// <summary>The last reception error in words (e.g. "401 (Unauthorized)", "connection refused"), "" while it works.</summary>
    public string LastError => Volatile.Read(ref _lastError) ?? "";
    private string? _lastError;
    /// <summary>Milliseconds since the last valid packet was delivered (large when no data is flowing).</summary>
    public long IdleMs => Environment.TickCount64 - Interlocked.Read(ref _lastDataTicks);

    /// <param name="sourceKind">Capability label: "networkts" by default, or "enigma2" when the HTTP stream is an
    /// Enigma2 receiver's service (same reception, different source tag for the UI).</param>
    public NetworkTsTuner(string url, string sourceKind = "networkts")
    {
        (_kind, _group, _port, _multicast, _httpUri) = Parse(url);
        Name = (sourceKind == "enigma2" ? "Enigma2" : "Network stream") + $" ({url.Trim()})";
        Capabilities = new TunerCapabilities
        {
            SourceKind = sourceKind, Extension = "network",
            CanRfTune = false, CanScan = false, HasSignal = false, UsesServiceSelection = false,
        };
        if (_kind is Kind.Udp or Kind.Rtp) BindUdp();          // reserve the port synchronously, then receive async
        _loop = Task.Run(() => ReceiveLoop(_cts.Token));
    }

    // ---------- URL parsing ----------

    /// <summary>Parses udp://[@]host:port, rtp://[@]host:port or http(s)://... into a reception target.</summary>
    public static (Kind kind, IPAddress? group, int port, bool multicast, Uri? http) Parse(string url)
    {
        url = (url ?? "").Trim();
        if (url.Length == 0) throw new ArgumentException("Empty stream URL");
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return (Kind.Http, null, 0, false, new Uri(url));

        Kind kind;
        string rest;
        if (url.StartsWith("udp://", StringComparison.OrdinalIgnoreCase)) { kind = Kind.Udp; rest = url[6..]; }
        else if (url.StartsWith("rtp://", StringComparison.OrdinalIgnoreCase)) { kind = Kind.Rtp; rest = url[6..]; }
        else throw new ArgumentException($"Unsupported stream URL: {url}");

        rest = rest.TrimStart('@');                            // VLC style udp://@group:port
        int slash = rest.IndexOf('/');
        if (slash >= 0) rest = rest[..slash];
        int colon = rest.LastIndexOf(':');
        if (colon < 0 || !int.TryParse(rest[(colon + 1)..], out int port) || port is < 1 or > 65535)
            throw new ArgumentException($"Missing or invalid port in {url}");
        string host = rest[..colon];

        IPAddress? group = null;
        bool multicast = false;
        if (host.Length > 0 && IPAddress.TryParse(host, out var ip)) { group = ip; multicast = IsMulticast(ip); }
        return (kind, group, port, multicast, null);
    }

    /// <summary>True for an IPv4 multicast address (224.0.0.0 to 239.255.255.255).</summary>
    public static bool IsMulticast(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        byte first = ip.GetAddressBytes()[0];
        return first is >= 224 and <= 239;
    }

    // ---------- UDP / RTP ----------

    private void BindUdp()
    {
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ReceiveBufferSize = 1 << 20 };
        _socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _socket.Bind(new IPEndPoint(IPAddress.Any, _port));
        if (_multicast && _group != null)
            _socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(_group, IPAddress.Any));
    }

    private async Task ReceiveLoop(CancellationToken ct)
    {
        try
        {
            if (_kind == Kind.Http) await HttpLoop(ct).ConfigureAwait(false);
            else await UdpLoop(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.Warn($"Network tuner stopped: {ex.Message}"); }
    }

    private async Task UdpLoop(CancellationToken ct)
    {
        var buf = new byte[1 << 16];
        while (!ct.IsCancellationRequested)
        {
            int n;
            try { n = await _socket!.ReceiveAsync(buf, SocketFlags.None, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (SocketException ex) { Interlocked.Increment(ref _errors); Log.Warn($"UDP receive error: {ex.SocketErrorCode}"); await Delay(500, ct).ConfigureAwait(false); continue; }
            catch (ObjectDisposedException) { break; }
            if (n > 0) OnChunk(buf, 0, n);
        }
    }

    private async Task HttpLoop(CancellationToken ct)
    {
        _http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var buf = new byte[1 << 16];
        bool firstTry = true;
        while (!ct.IsCancellationRequested)
        {
            if (!firstTry) Interlocked.Increment(ref _reconnects);          // every attempt after the first is a reconnect
            firstTry = false;
            try
            {
                using var resp = await _http.SendAsync(StreamRequest(_httpUri!), HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                Log.Info($"HTTP stream connected: {_httpUri!.Host}:{_httpUri.Port} ({(int)resp.StatusCode}, {resp.Content.Headers.ContentType?.MediaType ?? "no type"})");
                Volatile.Write(ref _lastError, null);
                await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                int n;
                while (!ct.IsCancellationRequested && (n = await stream.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                    OnChunk(buf, 0, n);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { Interlocked.Increment(ref _errors); Volatile.Write(ref _lastError, ex.Message); Log.Warn($"HTTP stream error ({_httpUri!.Host}:{_httpUri.Port}): {ex.Message}"); }
            if (!await Delay(1000, ct).ConfigureAwait(false)) break;        // reconnect backoff; false => cancelled
        }
    }

    /// <summary>
    /// GET for the stream. A user name and password in the address (http://user:pass@host:8001/...) are sent as Basic
    /// authentication, as an Enigma2 receiver with stream authentication expects; the address itself goes without them.
    /// </summary>
    public static HttpRequestMessage StreamRequest(Uri uri)
    {
        if (string.IsNullOrEmpty(uri.UserInfo)) return new HttpRequestMessage(HttpMethod.Get, uri);
        var clean = new UriBuilder(uri) { UserName = "", Password = "" }.Uri;
        var req = new HttpRequestMessage(HttpMethod.Get, clean);
        string info = Uri.UnescapeDataString(uri.UserInfo);
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(info)));
        return req;
    }

    private static async Task<bool> Delay(int ms, CancellationToken ct)
    {
        try { await Task.Delay(ms, ct).ConfigureAwait(false); return true; }
        catch (OperationCanceledException) { return false; }
    }

    // ---------- framing ----------

    private void OnChunk(byte[] buf, int off, int len)
    {
        Interlocked.Add(ref _bytes, len);
        int payloadOff = off, payloadLen = len;
        if (_kind == Kind.Rtp || _rtpDetected || (_kind == Kind.Udp && LooksRtp(buf, off, len)))
        {
            int start = RtpPayloadStart(buf, off, len);
            if (start < 0) return;                                        // not a valid RTP datagram: drop
            if (_kind == Kind.Udp) _rtpDetected = true;
            payloadOff = start;
            payloadLen = off + len - start;
        }
        Frame(buf, payloadOff, payloadLen);
        Flush();                                                          // emit this chunk's packets now (buffer valid during the call)
    }

    private static bool LooksRtp(byte[] b, int off, int len)
    {
        if (len >= Ts && b[off] == 0x47 && len % Ts == 0) return false;   // clean raw TS
        return len >= 12 && (b[off] >> 6) == 2;                           // RTP version 2
    }

    /// <summary>Offset of the TS payload inside an RTP datagram, or -1 when it is not valid RTP.</summary>
    public static int RtpPayloadStart(byte[] b, int off, int len)
    {
        if (len < 12 || (b[off] >> 6) != 2) return -1;                    // need version 2 and a 12-byte header
        int cc = b[off] & 0x0F;
        bool ext = (b[off] & 0x10) != 0;
        int hdr = 12 + 4 * cc;
        if (len < hdr + (ext ? 4 : 0)) return -1;
        if (ext) hdr += 4 + 4 * ((b[off + hdr + 2] << 8) | b[off + hdr + 3]);
        return len > hdr ? off + hdr : -1;
    }

    public static int RtpPayloadStart(byte[] b, int len) => RtpPayloadStart(b, 0, len);

    private void Frame(byte[] src, int off, int len)
    {
        int end = off + len, p = off;
        if (_carryLen > 0)                                                // finish a packet split across chunks
        {
            int take = Math.Min(Ts - _carryLen, end - p);
            Buffer.BlockCopy(src, p, _carry, _carryLen, take);
            _carryLen += take; p += take;
            if (_carryLen < Ts) return;
            if (_carry[0] == 0x47) Emit(_carry, 0);                       // else the partial was misaligned: drop and resync
            _carryLen = 0;
        }
        while (p < end)
        {
            if (src[p] != 0x47) { p++; continue; }                        // resync on the sync byte
            if (end - p < Ts) { _carryLen = end - p; Buffer.BlockCopy(src, p, _carry, 0, _carryLen); return; }
            Emit(src, p);
            p += Ts;
        }
    }

    private void Emit(byte[] b, int o)
    {
        Buffer.BlockCopy(b, o, _out, _outLen, Ts);
        _outLen += Ts;
        if (_outLen == _out.Length) Flush();
    }

    private void Flush()
    {
        if (_outLen == 0) return;
        Interlocked.Add(ref _packets, _outLen / Ts);
        Interlocked.Exchange(ref _lastDataTicks, Environment.TickCount64);
        Data?.Invoke(_out, _outLen);
        _outLen = 0;
    }

    // ---------- ITunerDevice ----------

    /// <summary>Nothing to tune: the stream is fixed. Data already flows once the source is opened.</summary>
    public void Tune(TuneRequest request) { }

    public SignalStatus ReadSignal()
    {
        long now = Environment.TickCount64, total = Interlocked.Read(ref _bytes);
        int kbps = now > _lastTicks ? (int)((total - _lastBytes) * 8 / (now - _lastTicks)) : 0;
        _lastTicks = now; _lastBytes = total;
        bool flowing = now - Interlocked.Read(ref _lastDataTicks) < 2000;
        return new SignalStatus { Available = false, Locked = flowing, Present = flowing, BitrateKbps = kbps };
    }

    public bool SendDiseqc(byte[] message) => false;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        try { _socket?.Close(); } catch (Exception ex) { Log.Warn($"Closing network socket: {ex.Message}"); }   // unblocks a pending receive
        try { _http?.CancelPendingRequests(); } catch (ObjectDisposedException) { }
        try { _loop.Wait(2000); } catch (Exception ex) { Log.Warn($"Network tuner shutdown: {ex.Message}"); }
        _socket?.Dispose();
        _http?.Dispose();
        _cts.Dispose();
    }
}
