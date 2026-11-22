using System.Net;
using System.Net.Sockets;
using System.Text;
using NOVA.Core;
using NOVA.DVB;
using Xunit;

namespace NOVA.Tests;

/// <summary>
/// SAT&gt;IP (phase 3): device-description parsing, SAT&gt;IP query building from a TuneRequest, RTCP tuner-status
/// parsing, URL parsing, TS framing, and an end-to-end run against a mock RTSP server that streams RTP/TS on
/// loopback. No real SAT&gt;IP hardware is involved; the mock server implements just enough of RTSP for the client.
/// </summary>
public class SatIpTests
{
    private const int Ts = 188;

    // ---------- discovery / description parsing ----------

    private const string DescXml = """
    <?xml version="1.0"?>
    <root xmlns="urn:schemas-upnp-org:device-1-0" xmlns:satip="urn:ses-com:satip">
      <device>
        <deviceType>urn:ses-com:device:SatIPServer:1</deviceType>
        <friendlyName>Living Room SAT&gt;IP</friendlyName>
        <manufacturer>Acme</manufacturer>
        <modelName>SatServer 2000</modelName>
        <UDN>uuid:abcd-1234</UDN>
        <satip:X_SATIPCAP>DVBS2-4</satip:X_SATIPCAP>
      </device>
    </root>
    """;

    [Fact]
    public void Description_xml_is_parsed()
    {
        var s = SatIpDiscovery.ParseDescription(DescXml);
        Assert.NotNull(s);
        Assert.Equal("Living Room SAT>IP", s!.Name);
        Assert.Equal("Acme", s.Manufacturer);
        Assert.Equal("SatServer 2000", s.Model);
        Assert.Equal("uuid:abcd-1234", s.Udn);
        Assert.Equal("DVBS2-4", s.Caps);
        Assert.Equal(4, s.FrontendCount);
    }

    [Fact]
    public void Non_satip_description_is_rejected()
    {
        const string other = "<root><device><deviceType>urn:schemas-upnp-org:device:MediaServer:1</deviceType><friendlyName>NAS</friendlyName></device></root>";
        Assert.Null(SatIpDiscovery.ParseDescription(other));
        Assert.Null(SatIpDiscovery.ParseDescription("not xml at all"));
    }

    [Theory]
    [InlineData("DVBS2-4", 4)]
    [InlineData("DVBS2-2,DVBT2-2", 4)]
    [InlineData("DVBS2-8,DVBC-4", 12)]
    [InlineData("", 0)]
    [InlineData("garbage", 0)]
    public void Frontend_count_sums_capabilities(string caps, int expected)
        => Assert.Equal(expected, SatIpDiscovery.FrontendCount(caps));

    [Theory]
    [InlineData("192.168.1.50", "192.168.1.50", 554)]
    [InlineData("192.168.1.50:8554", "192.168.1.50", 8554)]
    [InlineData("rtsp://box.local:554", "box.local", 554)]
    public void Manual_entry_is_parsed(string input, string host, int port)
    {
        var s = SatIpDiscovery.FromManual(input);
        Assert.Equal(host, s.Host);
        Assert.Equal(port, s.RtspPort);
    }

    // ---------- SAT>IP query building ----------

    [Fact]
    public void Query_maps_a_dvbs2_transponder()
    {
        var req = new TuneRequest { FreqMHz = 11509, Pol = "V", SymbolRate = 22000, Std = "DVB-S2", Mod = "8PSK", Fec = "2/3", RollOff = "0.35" };
        string q = SatIpClient.BuildTuneQuery(req, src: 1);
        Assert.Contains("src=1", q);
        Assert.Contains("freq=11509", q);
        Assert.Contains("pol=v", q);
        Assert.Contains("msys=dvbs2", q);
        Assert.Contains("sr=22000", q);
        Assert.Contains("mtype=8psk", q);
        Assert.Contains("fec=23", q);
        Assert.Contains("ro=0.35", q);
        Assert.Contains("pids=all", q);
    }

    [Fact]
    public void Query_omits_auto_and_unset_fields()
    {
        var req = new TuneRequest { FreqMHz = 10992, Pol = "H", SymbolRate = 27500, Std = "DVB-S", Mod = "QPSK", Fec = "Auto" };
        string q = SatIpClient.BuildTuneQuery(req, src: 2);
        Assert.Contains("msys=dvbs", q);
        Assert.Contains("mtype=qpsk", q);
        Assert.DoesNotContain("fec=", q);        // Auto FEC is not sent
        Assert.DoesNotContain("isi=", q);        // no multistream requested
        Assert.DoesNotContain("pls=", q);
    }

    [Fact]
    public void Query_includes_multistream_when_set()
    {
        var req = new TuneRequest { FreqMHz = 11566, Pol = "H", SymbolRate = 30000, Std = "DVB-S2", Mod = "QPSK", Isi = 3, PlsCode = 131070 };
        string q = SatIpClient.BuildTuneQuery(req, src: 1);
        Assert.Contains("isi=3", q);
        Assert.Contains("pls=131070", q);
    }

    // ---------- RTCP tuner status ----------

    [Fact]
    public void Tuner_status_string_is_parsed()
    {
        var st = SatIpTuner.ParseTunerString("ver=1.0;src=1;tuner=2,200,1,10,11509,v,dvbs2,8psk,0.35,2,23;pids=all");
        Assert.NotNull(st);
        Assert.True(st!.Value.Locked);
        Assert.Equal(200, st.Value.Level);
        Assert.Equal(10, st.Value.Quality);
        Assert.Equal(2, st.Value.Frontend);
        Assert.Equal(78, st.Value.StrengthPercent);     // 200/255
        Assert.Equal(67, st.Value.QualityPercent);      // 10/15
    }

    [Fact]
    public void Rtcp_app_packet_yields_status()
    {
        byte[] pkt = BuildRtcpApp("ver=1.0;tuner=1,255,1,15");
        var st = SatIpTuner.ParseRtcpTunerStatus(pkt, pkt.Length);
        Assert.NotNull(st);
        Assert.True(st!.Value.Locked);
        Assert.Equal(255, st.Value.Level);
        Assert.Equal(15, st.Value.Quality);
    }

    [Fact]
    public void Rtcp_without_status_returns_null()
    {
        var sr = new byte[] { 0x80, 200, 0, 1, 0, 0, 0, 1 };   // a sender report, not an APP status
        Assert.Null(SatIpTuner.ParseRtcpTunerStatus(sr, sr.Length));
    }

    // ---------- URL parsing ----------

    [Theory]
    [InlineData("rtsp://192.168.1.50:554?src=2", "192.168.1.50", 554, 2)]
    [InlineData("rtsp://box.local", "box.local", 554, 1)]
    [InlineData("10.0.0.9:8554", "10.0.0.9", 8554, 1)]
    public void Tuner_url_is_parsed(string url, string host, int port, int src)
    {
        var (h, p, s) = SatIpTuner.ParseUrl(url);
        Assert.Equal(host, h);
        Assert.Equal(port, p);
        Assert.Equal(src, s);
    }

    // ---------- TS framing ----------

    [Fact]
    public void Framer_realigns_junk_and_split_packets()
    {
        var got = new List<byte>();
        var framer = new TsFramer((b, n) => got.AddRange(b.AsSpan(0, n).ToArray()));
        var ts = TsPackets(2);
        var junkThenTs = new byte[13 + ts.Length];           // junk prefix (no 0x47), then two packets
        Buffer.BlockCopy(ts, 0, junkThenTs, 13, ts.Length);
        framer.Feed(junkThenTs, 0, 50);                      // split mid-stream
        framer.Feed(junkThenTs, 50, junkThenTs.Length - 50);
        Assert.Equal(0, got.Count % Ts);
        Assert.True(got.Count >= Ts);
        Assert.Equal(0x47, got[0]);
    }

    // ---------- end-to-end against a mock RTSP server ----------

    [Fact]
    public void Tuner_sets_up_plays_and_receives_ts_from_a_mock_server()
    {
        using var mock = new MockSatIpServer();
        mock.Start();

        var sink = new Sink();
        using var tuner = new SatIpTuner($"rtsp://127.0.0.1:{mock.Port}?src=1");
        tuner.Data += sink.On;
        tuner.Tune(new TuneRequest { FreqMHz = 11509, Pol = "H", SymbolRate = 22000, Std = "DVB-S2", Mod = "8PSK", Fec = "2/3" });

        Assert.True(sink.Wait(6000), "no TS received from the mock SAT>IP server");
        var bytes = sink.Bytes;
        Assert.Equal(0x47, bytes[0]);
        Assert.Equal(0, bytes.Length % Ts);
        Assert.True(mock.SawSetup, "server never received SETUP");
        Assert.True(mock.SawPlay, "server never received PLAY");

        for (int i = 0; i < 20 && tuner.PacketsReceived < 1; i++) Thread.Sleep(50);
        Assert.True(tuner.PacketsReceived >= 1, "packet counter did not move");
        Assert.True(tuner.BytesReceived > 0);
    }

    // ---------- helpers ----------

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

    private static byte[] BuildRtcpApp(string status)
    {
        var data = Encoding.ASCII.GetBytes(status);
        int dataLen = (data.Length + 3) & ~3;                // pad to a 4-byte boundary
        int total = 12 + dataLen;
        var p = new byte[total];
        p[0] = 0x80; p[1] = 204;                             // V=2, PT=APP
        int words = total / 4 - 1;
        p[2] = (byte)(words >> 8); p[3] = (byte)words;
        Encoding.ASCII.GetBytes("SES1").CopyTo(p, 8);
        data.CopyTo(p, 12);
        return p;
    }

    private sealed class Sink
    {
        private readonly List<byte> _bytes = [];
        private readonly ManualResetEventSlim _any = new(false);
        public void On(byte[] b, int n) { lock (_bytes) _bytes.AddRange(b.AsSpan(0, n).ToArray()); _any.Set(); }
        public bool Wait(int ms) => _any.Wait(ms);
        public byte[] Bytes { get { lock (_bytes) return _bytes.ToArray(); } }
    }

    /// <summary>A minimal SAT&gt;IP RTSP server: answers SETUP/PLAY/OPTIONS/TEARDOWN and streams RTP/TS to the client's RTP port.</summary>
    private sealed class MockSatIpServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private int _clientRtpPort;
        private UdpClient? _rtp;
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public volatile bool SawSetup, SawPlay;

        public void Start()
        {
            _listener.Start();
            _ = Task.Run(() => AcceptAsync(_cts.Token));
        }

        private async Task AcceptAsync(CancellationToken ct)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(ct); } catch { return; }
            using (client)
            {
                var ns = client.GetStream();
                var buf = new byte[4096];
                var sb = new StringBuilder();
                try
                {
                    while (!ct.IsCancellationRequested)
                    {
                        int n = await ns.ReadAsync(buf, ct);
                        if (n == 0) break;
                        sb.Append(Encoding.ASCII.GetString(buf, 0, n));
                        int idx;
                        while ((idx = sb.ToString().IndexOf("\r\n\r\n", StringComparison.Ordinal)) >= 0)
                        {
                            string reqText = sb.ToString(0, idx + 4);
                            sb.Remove(0, idx + 4);
                            await HandleRequest(ns, reqText, ct);
                        }
                    }
                }
                catch { }
                finally { _rtp?.Dispose(); }
            }
        }

        private async Task HandleRequest(NetworkStream ns, string req, CancellationToken ct)
        {
            string method = req.Split(' ', 2)[0];
            int cseq = 0;
            foreach (var line in req.Split("\r\n"))
            {
                if (line.StartsWith("CSeq:", StringComparison.OrdinalIgnoreCase)) int.TryParse(line[5..].Trim(), out cseq);
                if (line.StartsWith("Transport:", StringComparison.OrdinalIgnoreCase))
                {
                    int cp = line.IndexOf("client_port=", StringComparison.OrdinalIgnoreCase);
                    if (cp >= 0) int.TryParse(new string(line[(cp + 12)..].TakeWhile(char.IsDigit).ToArray()), out _clientRtpPort);
                }
            }

            string resp;
            if (method == "SETUP")
            {
                SawSetup = true;
                resp = $"RTSP/1.0 200 OK\r\nCSeq: {cseq}\r\nSession: AB12CD34;timeout=60\r\n" +
                       $"Transport: RTP/AVP;unicast;client_port={_clientRtpPort}-{_clientRtpPort + 1};server_port=9000-9001;com.ses.streamID=1\r\n\r\n";
            }
            else if (method == "PLAY")
            {
                SawPlay = true;
                resp = $"RTSP/1.0 200 OK\r\nCSeq: {cseq}\r\nSession: AB12CD34\r\nRTP-Info: url=rtsp://127.0.0.1/stream=1\r\n\r\n";
                if (_rtp == null && _clientRtpPort > 0) { _rtp = new UdpClient(); StartRtp(_rtp, _clientRtpPort, ct); }
            }
            else   // OPTIONS, TEARDOWN, anything else
            {
                resp = $"RTSP/1.0 200 OK\r\nCSeq: {cseq}\r\nSession: AB12CD34\r\n\r\n";
            }
            var bytes = Encoding.ASCII.GetBytes(resp);
            await ns.WriteAsync(bytes, ct);
            await ns.FlushAsync(ct);
        }

        private static void StartRtp(UdpClient rtp, int clientPort, CancellationToken ct)
        {
            _ = Task.Run(async () =>
            {
                var ep = new IPEndPoint(IPAddress.Loopback, clientPort);
                ushort seq = 0;
                while (!ct.IsCancellationRequested)
                {
                    var ts = TsPackets(7);
                    var dg = new byte[12 + ts.Length];
                    dg[0] = 0x80; dg[1] = 33;                 // RTP v2, payload type MP2T
                    dg[2] = (byte)(seq >> 8); dg[3] = (byte)seq; seq++;
                    Buffer.BlockCopy(ts, 0, dg, 12, ts.Length);
                    try { await rtp.SendAsync(dg, dg.Length, ep); } catch { break; }
                    await Task.Delay(50, ct);
                }
            }, ct);
        }

        public void Dispose()
        {
            try { _cts.Cancel(); } catch { }
            try { _listener.Stop(); } catch { }
            _cts.Dispose();
        }
    }
}
