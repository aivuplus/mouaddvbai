using System.Net;
using System.Net.Sockets;
using NOVA.Logging;

namespace NOVA.Media;

/// <summary>
/// Feeds the transport stream to LibVLC as a local UDP stream (127.0.0.1 only, never leaves the PC), 7 TS packets
/// per datagram like a real DVB-IP stream. VLC treats udp:// as a live source: it slaves its clock to the stream's
/// PCR and keeps latency at the network-caching value, instead of reading a memory stream as fast as it can (which
/// made the picture lag by seconds and then stutter when the buffer ran dry).
/// </summary>
public sealed class UdpPump : IDisposable
{
    public const int Datagram = 7 * 188;
    private readonly Socket _socket;
    private readonly IPEndPoint _target;
    private readonly byte[] _buf = new byte[Datagram];
    private readonly object _gate = new();
    private int _fill;
    private long _sent, _dropped;
    private bool _closed;

    public int Port { get; }
    public string Url => $"udp://@127.0.0.1:{Port}";
    public long DatagramsSent => Interlocked.Read(ref _sent);

    public UdpPump()
    {
        Port = FreePort();
        _target = new IPEndPoint(IPAddress.Loopback, Port);
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { SendBufferSize = 1 << 20 };
    }

    private static int FreePort()
    {
        using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        s.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)s.LocalEndPoint!).Port;
    }

    /// <summary>Called from the engine capture thread with raw TS data.</summary>
    public void Push(byte[] data, int length)
    {
        lock (_gate)
        {
            if (_closed) return;
            int offset = 0;
            while (offset < length)
            {
                int take = Math.Min(Datagram - _fill, length - offset);
                Buffer.BlockCopy(data, offset, _buf, _fill, take);
                _fill += take;
                offset += take;
                if (_fill < Datagram) break;
                try
                {
                    _socket.SendTo(_buf, 0, Datagram, SocketFlags.None, _target);
                    if (Interlocked.Increment(ref _sent) == 1) Log.Info($"UDP pump: first datagram sent to {_target}");
                }
                catch (SocketException ex)
                {
                    // 10054 on loopback before VLC has bound the port is harmless
                    if (Interlocked.Increment(ref _dropped) <= 3 && ex.SocketErrorCode != SocketError.ConnectionReset)
                        Log.Warn($"UDP send: {ex.Message}");
                }
                _fill = 0;
            }
        }
    }

    public void Dispose()
    {
        lock (_gate) { _closed = true; }
        try { _socket.Close(); } catch { }
    }
}
