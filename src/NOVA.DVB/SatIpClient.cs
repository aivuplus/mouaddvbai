using System.Globalization;
using System.Net.Sockets;
using System.Text;
using NOVA.Core;
using NOVA.Logging;

namespace NOVA.DVB;

/// <summary>
/// A minimal SAT&gt;IP RTSP control client (OPTIONS, SETUP, PLAY, TEARDOWN) over TCP. It owns the RTSP session only:
/// opening the UDP transport and receiving the RTP transport stream is <see cref="SatIpTuner"/>'s job. The client
/// keeps the session id and the server-reported timeout so the tuner can send keep-alives; retuning is a PLAY with a
/// new query on the existing stream. Everything is async with a CancellationToken; the client makes no assumption about
/// optional server features and only sends tuning parameters the channel actually needs.
/// </summary>
public sealed class SatIpClient : IDisposable
{
    private readonly string _host;
    private readonly int _port;
    private TcpClient? _tcp;
    private NetworkStream? _ns;
    private int _cseq;
    private bool _disposed;

    public string? SessionId { get; private set; }
    public string? StreamId { get; private set; }
    public int TimeoutSec { get; private set; } = 60;
    /// <summary>The server's RTP port reported by SETUP (0 when the server did not say).</summary>
    public int ServerRtpPort { get; private set; }

    public SatIpClient(string host, int port = 554) { _host = host; _port = port <= 0 ? 554 : port; }

    public readonly record struct RtspResponse(int Status, Dictionary<string, string> Headers, string Body)
    {
        public bool Ok => Status is >= 200 and < 300;
        public string Header(string name) => Headers.TryGetValue(name.ToLowerInvariant(), out var v) ? v : "";
    }

    // ---------- SAT>IP query ----------

    /// <summary>
    /// Builds the SAT&gt;IP query string (without a leading '?') from a <see cref="TuneRequest"/>.
    /// Only parameters the stream needs are included; "Auto" values and unset multistream fields are left out so the
    /// server is never asked for something it may not support. <paramref name="src"/> is the DiSEqC source (1–4).
    /// Public and pure, so it is unit-tested directly.
    /// </summary>
    public static string BuildTuneQuery(TuneRequest req, int src, string pids = "all")
    {
        var sb = new StringBuilder();
        void Add(string k, string v) { if (sb.Length > 0) sb.Append('&'); sb.Append(k).Append('=').Append(v); }

        Add("src", Math.Clamp(src <= 0 ? 1 : src, 1, 255).ToString(CultureInfo.InvariantCulture));
        Add("freq", req.FreqMHz.ToString(CultureInfo.InvariantCulture));
        Add("pol", (req.Pol ?? "H").Trim().ToLowerInvariant() switch { "v" => "v", "l" => "l", "r" => "r", _ => "h" });
        Add("msys", req.Std.Replace("-", "").ToUpperInvariant() switch { "DVBS" => "dvbs", "DVBS2X" => "dvbs2", _ => "dvbs2" });
        Add("sr", req.SymbolRate.ToString(CultureInfo.InvariantCulture));

        string mtype = (req.Mod ?? "").ToUpperInvariant() switch
        {
            "QPSK" => "qpsk", "8PSK" => "8psk", "16APSK" => "16apsk", "32APSK" => "32apsk", _ => ""
        };
        if (mtype.Length > 0) Add("mtype", mtype);

        string fec = (req.Fec ?? "").Replace("/", "").Trim();
        if (fec.Length > 0 && !fec.Equals("Auto", StringComparison.OrdinalIgnoreCase)) Add("fec", fec);

        if (double.TryParse(req.RollOff, NumberStyles.Float, CultureInfo.InvariantCulture, out double ro))
            Add("ro", ro.ToString("0.##", CultureInfo.InvariantCulture));

        string plts = (req.Pilot ?? "").ToLowerInvariant() switch { "on" => "on", "off" => "off", _ => "" };
        if (plts.Length > 0) Add("plts", plts);

        // Multistream (DVB-S2): only when the channel actually carries an ISI / PLS.
        if (req.Isi >= 0) Add("isi", req.Isi.ToString(CultureInfo.InvariantCulture));
        if (req.PlsCode > 0) Add("pls", req.PlsCode.ToString(CultureInfo.InvariantCulture));

        Add("pids", pids);                       // full TS: YOURINADVB runs its own demux / descrambling downstream
        return sb.ToString();
    }

    // ---------- RTSP control ----------

    public async Task ConnectAsync(CancellationToken ct)
    {
        _tcp = new TcpClient { NoDelay = true };
        await _tcp.ConnectAsync(_host, _port, ct).ConfigureAwait(false);
        _ns = _tcp.GetStream();
    }

    /// <summary>SETUP a new stream with a unicast RTP transport on <paramref name="clientRtpPort"/> / +1.</summary>
    public async Task<RtspResponse> SetupAsync(string query, int clientRtpPort, CancellationToken ct)
    {
        string uri = $"rtsp://{_host}:{_port}/?{query}";
        var resp = await SendAsync("SETUP", uri,
            new[] { ("Transport", $"RTP/AVP;unicast;client_port={clientRtpPort}-{clientRtpPort + 1}") }, ct).ConfigureAwait(false);
        if (!resp.Ok) return resp;

        ParseSession(resp.Header("session"));
        StreamId = FirstNonEmpty(resp.Header("com.ses.streamid"), TransportToken(resp.Header("transport"), "com.ses.streamID"));
        if (int.TryParse(TransportToken(resp.Header("transport"), "server_port")?.Split('-')[0], out int sp)) ServerRtpPort = sp;
        return resp;
    }

    /// <summary>PLAY the current stream, optionally retuning with a new query.</summary>
    public Task<RtspResponse> PlayAsync(string? query, CancellationToken ct)
    {
        string uri = $"rtsp://{_host}:{_port}/stream={StreamId}" + (string.IsNullOrEmpty(query) ? "" : $"?{query}");
        return SendAsync("PLAY", uri, null, ct);
    }

    /// <summary>Keep-alive: an OPTIONS carrying the session id resets the server's timeout.</summary>
    public Task<RtspResponse> OptionsAsync(CancellationToken ct)
        => SendAsync("OPTIONS", $"rtsp://{_host}:{_port}/", null, ct);

    public Task<RtspResponse> TeardownAsync(CancellationToken ct)
    {
        string uri = StreamId != null ? $"rtsp://{_host}:{_port}/stream={StreamId}" : $"rtsp://{_host}:{_port}/";
        return SendAsync("TEARDOWN", uri, null, ct);
    }

    private async Task<RtspResponse> SendAsync(string method, string uri, (string, string)[]? headers, CancellationToken ct)
    {
        if (_ns == null) throw new InvalidOperationException("RTSP transport is not connected.");
        var sb = new StringBuilder();
        sb.Append(method).Append(' ').Append(uri).Append(" RTSP/1.0\r\n");
        sb.Append("CSeq: ").Append(++_cseq).Append("\r\n");
        if (SessionId != null) sb.Append("Session: ").Append(SessionId).Append("\r\n");
        if (headers != null) foreach (var (k, v) in headers) sb.Append(k).Append(": ").Append(v).Append("\r\n");
        sb.Append("\r\n");

        byte[] bytes = Encoding.ASCII.GetBytes(sb.ToString());
        await _ns.WriteAsync(bytes, ct).ConfigureAwait(false);
        await _ns.FlushAsync(ct).ConfigureAwait(false);
        return await ReadResponseAsync(ct).ConfigureAwait(false);
    }

    private async Task<RtspResponse> ReadResponseAsync(CancellationToken ct)
    {
        var head = new List<byte>(512);
        var one = new byte[1];
        // read until the blank line that ends the headers
        while (!EndsWithDoubleCrlf(head))
        {
            int n = await _ns!.ReadAsync(one.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (n == 0) break;
            head.Add(one[0]);
            if (head.Count > 64 * 1024) break;                         // guard against a runaway peer
        }
        string text = Encoding.ASCII.GetString(head.ToArray());
        var (status, map) = ParseHead(text);

        string body = "";
        if (map.TryGetValue("content-length", out var cl) && int.TryParse(cl, out int len) && len > 0)
        {
            var buf = new byte[len];
            int got = 0;
            while (got < len) { int n = await _ns!.ReadAsync(buf.AsMemory(got, len - got), ct).ConfigureAwait(false); if (n == 0) break; got += n; }
            body = Encoding.UTF8.GetString(buf, 0, got);
        }
        return new RtspResponse(status, map, body);
    }

    private static (int status, Dictionary<string, string> headers) ParseHead(string text)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var lines = text.Replace("\r\n", "\n").Split('\n');
        int status = 0;
        if (lines.Length > 0)
        {
            var parts = lines[0].Split(' ', 3);                        // "RTSP/1.0 200 OK"
            if (parts.Length >= 2) int.TryParse(parts[1], out status);
        }
        for (int i = 1; i < lines.Length; i++)
        {
            int c = lines[i].IndexOf(':');
            if (c <= 0) continue;
            map[lines[i][..c].Trim().ToLowerInvariant()] = lines[i][(c + 1)..].Trim();
        }
        return (status, map);
    }

    private void ParseSession(string header)
    {
        if (string.IsNullOrEmpty(header)) return;
        var parts = header.Split(';', StringSplitOptions.TrimEntries);
        SessionId = parts[0];
        foreach (var p in parts)
            if (p.StartsWith("timeout=", StringComparison.OrdinalIgnoreCase) && int.TryParse(p[8..], out int t) && t > 0) TimeoutSec = t;
    }

    /// <summary>Reads a token like "server_port=4590-4591" or "com.ses.streamID=3" from a Transport header.</summary>
    private static string? TransportToken(string transport, string key)
    {
        foreach (var p in transport.Split(';', StringSplitOptions.TrimEntries))
            if (p.StartsWith(key + "=", StringComparison.OrdinalIgnoreCase)) return p[(key.Length + 1)..];
        return null;
    }

    private static string FirstNonEmpty(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrEmpty(v)) ?? "";

    private static bool EndsWithDoubleCrlf(List<byte> b)
    {
        int n = b.Count;
        return n >= 4 && b[n - 4] == 13 && b[n - 3] == 10 && b[n - 2] == 13 && b[n - 1] == 10;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _ns?.Dispose(); } catch (Exception ex) { Log.Warn($"RTSP stream close: {ex.Message}"); }
        try { _tcp?.Close(); } catch (Exception ex) { Log.Warn($"RTSP socket close: {ex.Message}"); }
    }
}
