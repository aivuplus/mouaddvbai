using System.Net;
using System.Net.Sockets;
using NOVA.Core.Psi;

namespace NOVA.UI;

/// <summary>
/// Sends the channel on screen (or the whole transponder) as MPEG-TS over UDP, 7 packets per datagram, the way
/// DVB programs feed VLC, MPC-HC, a restreamer or a recorder: udp://@127.0.0.1:1234 by default.
/// Called on the engine reader thread; nothing here blocks for long (UDP has no connection to wait for).
/// </summary>
internal sealed class UdpOut : IDisposable
{
    private const int Batch = 7 * TsAligner.PacketSize;
    private readonly object _gate = new();
    private readonly UdpClient _udp;
    private readonly IPEndPoint _to;
    private readonly bool _whole;
    private readonly TsAligner _aligner;
    private readonly byte[] _buf = new byte[Batch];
    private int _len;
    private ServiceFilter? _filter;
    private long _sent, _errors;

    public string Target => $"{_to.Address}:{_to.Port}";
    public bool Whole => _whole;
    public long Datagrams => Interlocked.Read(ref _sent);

    public UdpOut(string host, int port, bool wholeTransponder, int ttl = 4)
    {
        if (!IPAddress.TryParse(host, out var ip)) throw new ArgumentException($"Not an IP address: {host}");
        if (port is < 1 or > 65535) throw new ArgumentException($"Bad port: {port}");
        _to = new IPEndPoint(ip, port);
        _whole = wholeTransponder;
        _udp = new UdpClient(ip.AddressFamily);
        try
        {
            _udp.Client.SendBufferSize = 4 * 1024 * 1024;
            if (IsMulticast(ip)) _udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, Math.Clamp(ttl, 1, 32));
        }
        catch (SocketException) { /* defaults are fine */ }
        _aligner = new TsAligner(OnPacket);
    }

    private static bool IsMulticast(IPAddress ip) => ip.AddressFamily == AddressFamily.InterNetwork && (ip.GetAddressBytes()[0] & 0xF0) == 0xE0;

    /// <summary>The service sent when not sending the whole transponder.</summary>
    public void SetService(int sid)
    {
        lock (_gate)
        {
            _filter = sid > 0 ? new ServiceFilter(sid, Add) : null;
            _len = 0;
        }
    }

    public void Push(byte[] data, int length)
    {
        lock (_gate) _aligner.Feed(data, length);
    }

    private void OnPacket(byte[] p, int off)
    {
        if (_whole) Add(p, off);
        else _filter?.FeedPacket(p, off);
    }

    private void Add(byte[] p, int off)
    {
        Buffer.BlockCopy(p, off, _buf, _len, TsAligner.PacketSize);
        _len += TsAligner.PacketSize;
        if (_len < Batch) return;
        _len = 0;
        try { _udp.Send(_buf, Batch, _to); Interlocked.Increment(ref _sent); }
        catch (SocketException) { if (Interlocked.Increment(ref _errors) == 1) NOVA.Logging.Log.Warn($"UDP output to {Target}: send failed"); }
        catch (ObjectDisposedException) { /* stopped */ }
    }

    public void Dispose()
    {
        lock (_gate) _filter = null;
        _udp.Dispose();
    }
}
