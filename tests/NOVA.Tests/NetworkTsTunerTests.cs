using System.Net;
using System.Net.Sockets;
using System.Text;
using NOVA.DVB;
using Xunit;

namespace NOVA.Tests;

/// <summary>
/// NetworkTsTuner (phase 2): UDP unicast/multicast, RTP/UDP and HTTP MPEG-TS reception, TS validation and
/// realignment, invalid data, disconnection/reconnection, cancellation and disposal. These use loopback
/// sockets on 127.0.0.1; no hardware is involved.
/// </summary>
public class NetworkTsTunerTests
{
    private const int Ts = 188;

    private static byte[] TsPackets(int n, byte pid = 0x21)
    {
        var b = new byte[n * Ts];
        for (int i = 0; i < n; i++)
        {
            b[i * Ts] = 0x47;
            b[i * Ts + 1] = (byte)((pid >> 8) & 0x1F);
            b[i * Ts + 2] = pid;
            b[i * Ts + 3] = (byte)(0x10 | (i & 0x0F));
            for (int j = 4; j < Ts; j++) b[i * Ts + j] = (byte)(i * 7 + j);
        }
        return b;
    }

    private static byte[] Rtp(byte[] ts, ushort seq = 1)
    {
        var b = new byte[12 + ts.Length];
        b[0] = 0x80;                // version 2, no padding/extension/CC
        b[1] = 33;                  // payload type MP2T
        b[2] = (byte)(seq >> 8); b[3] = (byte)seq;
        Buffer.BlockCopy(ts, 0, b, 12, ts.Length);
        return b;
    }

    private static int FreePort()
    {
        using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        s.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)s.LocalEndPoint!).Port;
    }

    private sealed class Sink
    {
        private readonly List<byte> _bytes = [];
        private readonly ManualResetEventSlim _any = new(false);
        public void On(byte[] b, int n) { lock (_bytes) _bytes.AddRange(b.AsSpan(0, n).ToArray()); _any.Set(); }
        public bool Wait(int ms) => _any.Wait(ms);
        public byte[] Bytes { get { lock (_bytes) return _bytes.ToArray(); } }
        public int Count { get { lock (_bytes) return _bytes.Count; } }
        public void Reset() => _any.Reset();
    }

    // ---------- UDP unicast ----------

    [Fact]
    public void Udp_unicast_delivers_aligned_ts()
    {
        int port = FreePort();
        var sink = new Sink();
        using var tuner = new NetworkTsTuner($"udp://127.0.0.1:{port}");
        tuner.Data += sink.On;
        var pkt = TsPackets(3);
        using var client = new UdpClient();
        for (int i = 0; i < 20 && !sink.Wait(0); i++) { client.Send(pkt, pkt.Length, "127.0.0.1", port); sink.Wait(100); }
        Assert.True(sink.Wait(3000), "no UDP data received");
        var got = sink.Bytes;
        Assert.True(got.Length >= Ts);
        Assert.Equal(0x47, got[0]);
        Assert.Equal(0, got.Length % Ts);
    }

    // ---------- RTP/UDP ----------

    [Fact]
    public void Rtp_header_is_stripped_and_ts_delivered()
    {
        int port = FreePort();
        var sink = new Sink();
        using var tuner = new NetworkTsTuner($"rtp://127.0.0.1:{port}");
        tuner.Data += sink.On;
        var ts = TsPackets(3);
        var dgram = Rtp(ts);
        using var client = new UdpClient();
        for (int i = 0; i < 20 && !sink.Wait(0); i++) { client.Send(dgram, dgram.Length, "127.0.0.1", port); sink.Wait(100); }
        Assert.True(sink.Wait(3000), "no RTP data received");
        var got = sink.Bytes;
        Assert.Equal(0x47, got[0]);                                 // header stripped
        Assert.Equal(0, got.Length % Ts);
        Assert.Equal(ts[..Ts], got[..Ts]);                          // first inner packet matches
    }

    // ---------- UDP multicast (self-gated to the environment) ----------

    [Fact]
    public void Multicast_delivers_aligned_ts_when_supported()
    {
        var group = IPAddress.Parse("239.255.42.99");
        if (!MulticastWorks(group)) return;                         // environment has no multicast loopback: skip, not a failure

        int port = FreePort();
        var sink = new Sink();
        using var tuner = new NetworkTsTuner($"udp://{group}:{port}");
        tuner.Data += sink.On;
        var pkt = TsPackets(3);
        using var client = new UdpClient();
        for (int i = 0; i < 30 && !sink.Wait(0); i++) { client.Send(pkt, pkt.Length, new IPEndPoint(group, port)); sink.Wait(100); }
        Assert.True(sink.Wait(4000), "no multicast data received although the environment supports it");
        Assert.Equal(0x47, sink.Bytes[0]);
        Assert.Equal(0, sink.Count % Ts);
    }

    private static bool MulticastWorks(IPAddress group)
    {
        try
        {
            int port = FreePort();
            using var rx = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            rx.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            rx.Bind(new IPEndPoint(IPAddress.Any, port));
            rx.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(group, IPAddress.Loopback));
            rx.ReceiveTimeout = 800;
            using var tx = new UdpClient();
            var data = new byte[] { 1, 2, 3, 4 };
            for (int i = 0; i < 3; i++) tx.Send(data, data.Length, new IPEndPoint(group, port));
            try { return rx.Receive(new byte[16]) > 0; } catch (SocketException) { return false; }
        }
        catch { return false; }
    }

    // ---------- HTTP MPEG-TS ----------

    [Fact]
    public void Http_ts_is_received()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        int port = ((IPEndPoint)server.LocalEndpoint).Port;
        using var stop = new CancellationTokenSource();
        var accepts = ServeHttpTs(server, stop.Token, maxConnections: 1, packetsPerConnection: 20);

        var sink = new Sink();
        using var tuner = new NetworkTsTuner($"http://127.0.0.1:{port}/stream.ts");
        tuner.Data += sink.On;
        Assert.True(sink.Wait(5000), "no HTTP data received");
        Assert.Equal(0x47, sink.Bytes[0]);
        Assert.Equal(0, sink.Count % Ts);
        stop.Cancel();
    }

    [Fact]
    public void Http_reconnects_after_the_server_drops_the_connection()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        int port = ((IPEndPoint)server.LocalEndpoint).Port;
        using var stop = new CancellationTokenSource();
        var accepts = ServeHttpTs(server, stop.Token, maxConnections: 2, packetsPerConnection: 10);

        var sink = new Sink();
        using var tuner = new NetworkTsTuner($"http://127.0.0.1:{port}/stream.ts");
        tuner.Data += sink.On;
        // first connection, then the server closes it; the tuner must reconnect (backoff ~1s) and be served again.
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 8000 && System.Threading.Volatile.Read(ref accepts.Value) < 2) Thread.Sleep(100);
        Assert.True(System.Threading.Volatile.Read(ref accepts.Value) >= 2, "the tuner did not reconnect after the drop");
        Assert.True(sink.Count > 0);
        stop.Cancel();
    }

    private sealed class Counter { public int Value; }

    private static Counter ServeHttpTs(TcpListener server, CancellationToken ct, int maxConnections, int packetsPerConnection)
    {
        var accepts = new Counter();
        _ = Task.Run(async () =>
        {
            for (int conn = 0; conn < maxConnections && !ct.IsCancellationRequested; conn++)
            {
                TcpClient client;
                try { client = await server.AcceptTcpClientAsync(ct); }
                catch { break; }
                System.Threading.Interlocked.Increment(ref accepts.Value);
                using (client)
                {
                    var ns = client.GetStream();
                    var buf = new byte[512];
                    try { await ns.ReadAsync(buf, ct); } catch { }                 // read (and ignore) the request line
                    var head = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: video/mp2t\r\nConnection: close\r\n\r\n");
                    try
                    {
                        await ns.WriteAsync(head, ct);
                        await ns.WriteAsync(TsPackets(packetsPerConnection), ct);
                        await ns.FlushAsync(ct);
                    }
                    catch { }
                }   // close the connection -> the client must reconnect for the next one
            }
        }, ct);
        return accepts;
    }

    // ---------- invalid data ----------

    [Fact]
    public void Non_ts_bytes_are_dropped_and_the_stream_realigns()
    {
        int port = FreePort();
        var sink = new Sink();
        using var tuner = new NetworkTsTuner($"udp://127.0.0.1:{port}");
        tuner.Data += sink.On;
        var ts = TsPackets(2);
        var junkThenTs = new byte[40 + ts.Length];                  // 40 zero bytes (no 0x47) then two valid packets
        Buffer.BlockCopy(ts, 0, junkThenTs, 40, ts.Length);
        using var client = new UdpClient();
        for (int i = 0; i < 20 && !sink.Wait(0); i++) { client.Send(junkThenTs, junkThenTs.Length, "127.0.0.1", port); sink.Wait(100); }
        Assert.True(sink.Wait(3000), "no data after the junk prefix");
        var got = sink.Bytes;
        Assert.Equal(0x47, got[0]);                                 // junk skipped
        Assert.Equal(0, got.Length % Ts);
        Assert.Equal(ts[..Ts], got[..Ts]);
    }

    // ---------- cancellation / disposal ----------

    [Fact]
    public void Dispose_stops_reception_and_is_idempotent()
    {
        int port = FreePort();
        var sink = new Sink();
        var tuner = new NetworkTsTuner($"udp://127.0.0.1:{port}");
        tuner.Data += sink.On;
        using (var client = new UdpClient()) client.Send(TsPackets(2), 2 * Ts, "127.0.0.1", port);
        sink.Wait(1500);

        tuner.Dispose();
        tuner.Dispose();                                            // second dispose must not throw

        sink.Reset();
        int before = sink.Count;
        using (var client = new UdpClient()) for (int i = 0; i < 5; i++) client.Send(TsPackets(2), 2 * Ts, "127.0.0.1", port);
        Assert.False(sink.Wait(700), "data arrived after dispose");
        Assert.Equal(before, sink.Count);
    }

    // ---------- URL parsing ----------

    [Theory]
    [InlineData("udp://239.1.2.3:1234", NetworkTsTuner.Kind.Udp, true, 1234)]
    [InlineData("udp://@239.1.2.3:1234", NetworkTsTuner.Kind.Udp, true, 1234)]
    [InlineData("udp://127.0.0.1:5000", NetworkTsTuner.Kind.Udp, false, 5000)]
    [InlineData("rtp://239.0.0.1:5004", NetworkTsTuner.Kind.Rtp, true, 5004)]
    [InlineData("rtp://10.0.0.5:5004", NetworkTsTuner.Kind.Rtp, false, 5004)]
    public void Parse_reads_udp_and_rtp(string url, NetworkTsTuner.Kind kind, bool multicast, int port)
    {
        var (k, _, p, mc, http) = NetworkTsTuner.Parse(url);
        Assert.Equal(kind, k);
        Assert.Equal(multicast, mc);
        Assert.Equal(port, p);
        Assert.Null(http);
    }

    [Theory]
    [InlineData("http://box:8001/1:0:1:0")]
    [InlineData("https://host:8080/live.ts")]
    public void Parse_reads_http(string url)
    {
        var (k, _, _, _, http) = NetworkTsTuner.Parse(url);
        Assert.Equal(NetworkTsTuner.Kind.Http, k);
        Assert.NotNull(http);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ftp://x:1")]
    [InlineData("udp://host-no-port")]
    public void Parse_rejects_bad_urls(string url) => Assert.ThrowsAny<Exception>(() => NetworkTsTuner.Parse(url));

    // ---------- RTP header parsing ----------

    [Fact]
    public void RtpPayloadStart_basic_header_is_12_bytes()
    {
        var b = new byte[12 + Ts];
        b[0] = 0x80; b[1] = 33;
        Assert.Equal(12, NetworkTsTuner.RtpPayloadStart(b, b.Length));
    }

    [Fact]
    public void RtpPayloadStart_counts_csrc_and_extension()
    {
        var cc = new byte[12 + 8 + Ts];
        cc[0] = 0x82;                                               // version 2, CC = 2
        Assert.Equal(20, NetworkTsTuner.RtpPayloadStart(cc, cc.Length));

        var ext = new byte[12 + 4 + 4 + Ts];
        ext[0] = 0x90;                                              // version 2, extension bit
        ext[14] = 0x00; ext[15] = 0x01;                            // extension length = 1 word
        Assert.Equal(20, NetworkTsTuner.RtpPayloadStart(ext, ext.Length));
    }

    [Theory]
    [InlineData(new byte[] { 0x47, 0, 0, 0 })]                      // not RTP (version bits 0)
    [InlineData(new byte[] { 0x80, 33 })]                          // too short
    public void RtpPayloadStart_rejects_non_rtp(byte[] b) => Assert.Equal(-1, NetworkTsTuner.RtpPayloadStart(b, b.Length));

    // ---------- signal / diseqc ----------

    [Fact]
    public void Network_source_reports_no_rf_signal_and_no_diseqc()
    {
        int port = FreePort();
        using var tuner = new NetworkTsTuner($"udp://127.0.0.1:{port}");
        var sig = tuner.ReadSignal();
        Assert.False(sig.Available);
        Assert.False(tuner.SendDiseqc([0xE0, 0x10, 0x38, 0xF0]));
    }

    // ---------- live monitor counters (phase 2.1) ----------

    [Fact]
    public void Counters_track_bytes_packets_and_freshness_on_udp()
    {
        int port = FreePort();
        var sink = new Sink();
        using var tuner = new NetworkTsTuner($"udp://127.0.0.1:{port}");
        tuner.Data += sink.On;
        var pkt = TsPackets(3);
        using var client = new UdpClient();
        for (int i = 0; i < 20 && !sink.Wait(0); i++) { client.Send(pkt, pkt.Length, "127.0.0.1", port); sink.Wait(100); }
        Assert.True(sink.Wait(3000), "no UDP data received");
        // allow a moment for the delivering task to update the counters after the sink fired
        for (int i = 0; i < 20 && tuner.PacketsReceived < 3; i++) Thread.Sleep(50);

        Assert.True(tuner.BytesReceived >= pkt.Length, $"bytes not counted: {tuner.BytesReceived}");
        Assert.True(tuner.PacketsReceived >= 3, $"packets not counted: {tuner.PacketsReceived}");
        Assert.Equal(0, tuner.Errors);
        Assert.True(tuner.IdleMs < 2000, $"freshly received stream looks idle: {tuner.IdleMs}ms");
    }

    [Fact]
    public void IdleMs_is_large_before_any_data_arrives()
    {
        int port = FreePort();
        using var tuner = new NetworkTsTuner($"udp://127.0.0.1:{port}");
        Assert.Equal(0, tuner.PacketsReceived);
        Assert.Equal(0, tuner.BytesReceived);
        Assert.True(tuner.IdleMs > 2000, $"idle time should be large with no data, was {tuner.IdleMs}ms");
    }

    [Fact]
    public void Reconnect_counter_increases_after_the_server_drops_the_connection()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        int port = ((IPEndPoint)server.LocalEndpoint).Port;
        using var stop = new CancellationTokenSource();
        var accepts = ServeHttpTs(server, stop.Token, maxConnections: 2, packetsPerConnection: 10);

        using var tuner = new NetworkTsTuner($"http://127.0.0.1:{port}/stream.ts");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 8000 && System.Threading.Volatile.Read(ref accepts.Value) < 2) Thread.Sleep(100);
        for (int i = 0; i < 20 && tuner.Reconnects < 1; i++) Thread.Sleep(100);
        Assert.True(tuner.Reconnects >= 1, $"reconnect was not counted: {tuner.Reconnects}");
        stop.Cancel();
    }
}
