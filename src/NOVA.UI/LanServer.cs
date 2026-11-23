using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using NOVA.Core.Psi;
using NOVA.Logging;

namespace NOVA.UI;

/// <summary>One HTTP request: method, path, query and a small body.</summary>
internal sealed record LanRequest(string Method, string Path, Dictionary<string, string> Query, string Body, string Remote);

/// <summary>
/// A small HTTP server for the local network, used by plugins (network stream, phone remote).
/// It listens on every interface; Windows asks once whether to allow it through the firewall.
/// </summary>
internal sealed class LanServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Func<LanRequest, Stream, CancellationToken, Task> _handler;
    private readonly string? _logName;

    public int Port { get; }

    /// <param name="loopbackOnly">true = reachable only from this PC (127.0.0.1), e.g. for an external player; no firewall prompt.</param>
    /// <param name="logName">set = every request (and every request that cannot be read) goes to app-log under this name.</param>
    public LanServer(int port, Func<LanRequest, Stream, CancellationToken, Task> handler, bool loopbackOnly = false, string? logName = null)
    {
        Port = port;
        _handler = handler;
        _logName = logName;
        _listener = new TcpListener(loopbackOnly ? IPAddress.Loopback : IPAddress.Any, port);
        _listener.Start();
        _ = AcceptLoop();
    }

    /// <summary>Addresses other devices on the network can use to reach this computer.</summary>
    public static List<string> LocalAddresses()
    {
        var list = new List<string>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (var a in nic.GetIPProperties().UnicastAddresses)
                if (a.Address.AddressFamily == AddressFamily.InterNetwork) list.Add(a.Address.ToString());
        }
        return list;
    }

    private async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { return; }
            _ = Serve(client);
        }
    }

    private async Task Serve(TcpClient client)
    {
        using (client)
        {
            client.NoDelay = true;
            var stream = client.GetStream();
            string remote = client.Client.RemoteEndPoint?.ToString() ?? "";
            var raw = new RawHead();
            bool read = false;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                var req = await ReadRequest(stream, remote, timeout.Token, raw);
                read = true;
                if (req is null)
                {
                    if (_logName != null) Log.Warn($"{_logName}: request from {remote} not understood: \"{raw.Text()}\"");
                    return;
                }
                if (_logName != null) Log.Info($"{_logName}: {remote} {req.Method} {req.Path} - header \"{raw.Text()}\"");
                await _handler(req, stream, _cts.Token);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
            {
                if (_logName != null && !read)
                    Log.Warn($"{_logName}: request from {remote} not complete ({ex.GetType().Name}), received {raw.Length} bytes: \"{raw.Text()}\"");
            }
        }
    }

    /// <summary>What a client sent before its request was read (for the log): escaped, at most 600 characters.</summary>
    private sealed class RawHead
    {
        public byte[] Buf = [];
        public int Length;
        public string Text()
        {
            var sb = new StringBuilder();
            for (int i = 0; i < Math.Min(Length, 600); i++)
            {
                byte b = Buf[i];
                sb.Append(b switch { (byte)'\r' => "\\r", (byte)'\n' => "\\n", (byte)'"' => "\\\"", >= 32 and < 127 => ((char)b).ToString(), _ => $"\\x{b:X2}" });
            }
            return sb.ToString();
        }
    }

    private static async Task<LanRequest?> ReadRequest(Stream s, string remote, CancellationToken ct, RawHead? raw = null)
    {
        var buf = new byte[16384];
        if (raw != null) raw.Buf = buf;
        int have = 0, headEnd = -1;
        while (headEnd < 0)
        {
            if (have == buf.Length) return null;
            int n = await s.ReadAsync(buf.AsMemory(have), ct);
            if (n == 0) return null;
            have += n;
            if (raw != null) raw.Length = have;
            // the header ends with an empty line: "\r\n\r\n" from browsers and players, "\n\n" from OSCam Stream Relay
            // (its request lines end with a bare "\n"; without this the request was never read and OSCam got no data)
            for (int i = 1; i < have; i++)
            {
                if (buf[i] != '\n') continue;
                if (buf[i - 1] == '\n' || (i >= 2 && buf[i - 1] == '\r' && buf[i - 2] == '\n')) { headEnd = i + 1; break; }
            }
        }
        var head = Encoding.ASCII.GetString(buf, 0, headEnd).Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        var first = head[0].Split(' ');
        if (first.Length < 2) return null;
        int length = 0;
        foreach (var line in head.Skip(1))
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) int.TryParse(line[15..].Trim(), out length);
        length = Math.Clamp(length, 0, 65536);
        var body = new byte[length];
        int got = Math.Min(length, have - headEnd);
        Buffer.BlockCopy(buf, headEnd, body, 0, got);
        while (got < length)
        {
            int n = await s.ReadAsync(body.AsMemory(got), ct);
            if (n == 0) break;
            got += n;
        }
        var target = first[1];
        int q = target.IndexOf('?');
        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (q >= 0)
            foreach (var pair in target[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int e = pair.IndexOf('=');
                if (e > 0) query[Uri.UnescapeDataString(pair[..e])] = Uri.UnescapeDataString(pair[(e + 1)..].Replace('+', ' '));
            }
        return new LanRequest(first[0].ToUpperInvariant(), Uri.UnescapeDataString(q >= 0 ? target[..q] : target), query, Encoding.UTF8.GetString(body, 0, got), remote);
    }

    public static async Task Reply(Stream s, int status, string type, byte[] body, CancellationToken ct)
    {
        string reason = status switch { 200 => "OK", 204 => "No Content", 403 => "Forbidden", 404 => "Not Found", _ => "Error" };
        var head = $"HTTP/1.1 {status} {reason}\r\nContent-Type: {type}\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
        await s.WriteAsync(Encoding.ASCII.GetBytes(head), ct);
        if (body.Length > 0) await s.WriteAsync(body, ct);
    }

    public static Task Reply(Stream s, int status, string type, string body, CancellationToken ct) => Reply(s, status, type, Encoding.UTF8.GetBytes(body), ct);

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
    }
}

/// <summary>
/// Sends the live stream to players on the network (VLC, Kodi, a TV app): /live.ts carries the
/// channel on screen, /transponder.ts the whole transponder. Feed it what the engine sends.
/// </summary>
internal sealed class TsStreamer : IDisposable
{
    private const int Batch = 7 * TsAligner.PacketSize;
    private readonly object _gate = new();
    private readonly List<(Channel<byte[]> Queue, bool Whole)> _clients = [];
    private readonly TsAligner _aligner;
    private readonly byte[] _one = new byte[Batch], _all = new byte[Batch];
    private int _oneLen, _allLen;
    private ServiceFilter? _filter;
    private readonly LanServer _server;
    private readonly string? _logName;

    /// <param name="logName">set = requests and bytes sent go to app-log (Stream Relay source).</param>
    public TsStreamer(int port, bool loopbackOnly = false, string? logName = null)
    {
        _logName = logName;
        _aligner = new TsAligner(OnPacket);
        _server = new LanServer(port, Handle, loopbackOnly, logName);
    }

    public int Port => _server.Port;
    public int Clients { get { lock (_gate) return _clients.Count; } }

    /// <summary>The service that /live.ts carries.</summary>
    public void SetService(int sid)
    {
        lock (_gate)
        {
            _filter = new ServiceFilter(sid, AddOne, withCa: _logName != null);   // Stream Relay source: ECMs too, as Enigma2
            _oneLen = 0;
        }
    }

    /// <summary>Called on the engine reader thread; the buffer is reused after the call returns.</summary>
    public void Push(byte[] data, int length)
    {
        lock (_gate)
        {
            if (_clients.Count == 0) return;
            _aligner.Feed(data, length);
        }
    }

    private void OnPacket(byte[] p, int off)
    {
        Buffer.BlockCopy(p, off, _all, _allLen, TsAligner.PacketSize);
        _allLen += TsAligner.PacketSize;
        if (_allLen == Batch) { Send(_all, true); _allLen = 0; }
        _filter?.FeedPacket(p, off);
    }

    private void AddOne(byte[] p, int off)
    {
        Buffer.BlockCopy(p, off, _one, _oneLen, TsAligner.PacketSize);
        _oneLen += TsAligner.PacketSize;
        if (_oneLen == Batch) { Send(_one, false); _oneLen = 0; }
    }

    private void Send(byte[] batch, bool whole)
    {
        byte[]? copy = null;
        foreach (var c in _clients)
        {
            if (c.Whole != whole) continue;
            copy ??= (byte[])batch.Clone();
            c.Queue.Writer.TryWrite(copy);
        }
    }

    private async Task Handle(LanRequest req, Stream s, CancellationToken ct)
    {
        bool whole = req.Path.Equals("/transponder.ts", StringComparison.OrdinalIgnoreCase);
        // an Enigma2 style address (/1:0:19:SID:TSID:ONID:NS:0:0:0:), as OSCam Stream Relay asks for it: the channel on screen
        // OSCam builds may send it as "/1:0:...", "//1:0:..." or a full "http://host:port/1:0:..." address, so any
        // address holding a service reference counts; the Stream Relay source (it has a log name) serves any address.
        bool e2Ref = req.Path.Contains("1:0:", StringComparison.Ordinal) || (_logName != null && !whole);
        if (!whole && !e2Ref && !req.Path.Equals("/live.ts", StringComparison.OrdinalIgnoreCase))
        {
            if (_logName != null) Log.Warn($"{_logName}: {req.Remote} asked for {req.Path} - 404");
            await LanServer.Reply(s, 404, "text/plain", "Use /live.ts or /transponder.ts", ct);
            return;
        }
        var queue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(2000) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        var entry = (queue, whole);
        // the Stream Relay source answers exactly as the Enigma2 stream server on 8001 does, which OSCam is made for
        string answer = _logName != null
            ? "HTTP/1.0 200 OK\r\nConnection: Close\r\nContent-Type: video/mpeg\r\nServer: streamserver\r\n\r\n"
            : "HTTP/1.1 200 OK\r\nContent-Type: video/mp2t\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
        await s.WriteAsync(Encoding.ASCII.GetBytes(answer), ct);
        await s.FlushAsync(ct);
        lock (_gate) _clients.Add(entry);
        long sent = 0;
        long started = Environment.TickCount64;
        string why = "stream ended";
        try
        {
            await foreach (var chunk in queue.Reader.ReadAllAsync(ct)) { await s.WriteAsync(chunk, ct); sent += chunk.Length; }
        }
        catch (Exception ex)
        {
            // who closed: "aborted/reset/forcibly closed" = the client (OSCam) closed the connection
            why = $"{ex.GetType().Name}: {(ex.InnerException ?? ex).Message}";
            throw;
        }
        finally
        {
            lock (_gate) _clients.Remove(entry);
            if (_logName != null) Log.Info($"{_logName}: {req.Remote} {req.Path} closed after {sent} bytes in {Environment.TickCount64 - started} ms - {why}{(sent == 0 ? " (no packets of this service: check the channel plays and its PAT/PMT)" : "")}");
        }
    }

    public void Dispose()
    {
        _server.Dispose();
        lock (_gate)
        {
            foreach (var c in _clients) c.Queue.Writer.TryComplete();
            _clients.Clear();
        }
    }
}
