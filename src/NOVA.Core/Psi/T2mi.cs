namespace NOVA.Core.Psi;

/// <summary>
/// T2-MI decapsulation (ETSI TS 102 773): a satellite transponder that carries a DVB-T2 modulator feed
/// (for example the Abertis terrestrial feeds on Hispasat 30°W) has the real transport streams inside T2-MI
/// packets on one PID (usually 4096). This class reads those packets, keeps the baseband frames of one PLP, and
/// rebuilds the 188-byte TS packets they contain (normal and high efficiency mode, null packet deletion, ISSY).
/// The inner stream then goes everywhere the transponder stream would go: scan, guide, plugins, player.
/// </summary>
public sealed class T2miDemux
{
    public const int DefaultPid = 4096;
    private readonly int _pid;
    private int _plp;
    private readonly Action<byte[], int> _output;
    private readonly TsAligner _aligner;

    // T2-MI packets are cut across TS packets (data piping, pointer field on PUSI)
    private readonly byte[] _pkt = new byte[1 << 17];
    private int _pktLen;
    private bool _pktSync;
    private int _cc = -1;

    // user packets cut across baseband frames
    private readonly byte[] _up = new byte[TsAligner.PacketSize];
    private int _upLen, _phase, _extraNeed;
    private bool _upSync;
    private readonly byte[] _out = new byte[TsAligner.PacketSize * 128];
    private int _outLen;

    // Direct TS-in-TS decapsulation. Some scrambled encapsulations (Abertis on Hispasat 30°W) do not carry T2-MI at
    // all: once the PID is descrambled its payload IS a complete inner transport stream (188-byte packets back to back),
    // not T2-MI packets. When no CRC-valid T2-MI packet turns up after DecideBytes of payload, the demux stops looking
    // for T2-MI and simply realigns the payload on the inner 0x47 sync, which recovers that inner stream.
    private readonly TsAligner _inner;
    private readonly byte[] _feed = new byte[TsAligner.PacketSize];
    private bool _direct, _decided;
    private long _outerBytes;
    private const int DecideBytes = 16384;

    // Double encapsulation "TS - T2" (the new Abertis feeds on Hispasat 30°W): the descrambled PID is a TS-in-TS, and
    // that inner transport stream carries T2-MI on one of its own PIDs. The inner TS is passed on as it is while it is
    // checked for a T2-MI PID; when one is found a second T2-MI demux rebuilds the final stream from then on (the scan
    // reads the tables again at that moment). Only the outer demux does this (no deeper nesting).
    private readonly bool _nestAllowed;
    private StreamAnalyzer? _nestProbe;
    private T2miDemux? _nested;
    private int _nestState;                              // 0 deciding, 1 T2-MI inside, 2 plain inner TS
    private long _nestSeen;
    private readonly byte[] _nestPkt = new byte[TsAligner.PacketSize];
    private const int NestDecidePackets = 5000, NestCheckEvery = 400;

    public T2miDemux(int pid, int plp, Action<byte[], int> output) : this(pid, plp, output, true) { }

    public T2miDemux(int pid, int plp, Action<byte[], int> output, bool nest)
    {
        _nestAllowed = nest;
        _pid = pid is > 0 and < 0x1FFF ? pid : DefaultPid;
        _plp = plp is >= 0 and <= 255 ? plp : -1;
        _output = output;
        _aligner = new TsAligner(OnTsPacket);
        _inner = new TsAligner(OnInnerPacket);
    }

    /// <summary>True once the demux decided the PID carries a plain inner TS (TS-in-TS), not T2-MI.</summary>
    public bool DirectDecap => _direct;
    /// <summary>TS-in-TS whose inner stream carries T2-MI: the second demux (null until found).</summary>
    public T2miDemux? Nested => _nested;
    /// <summary>"", "deciding", "t2mi" (TS - T2 double encapsulation) or "plain" (TS-in-TS only).</summary>
    public string NestState => !_direct ? "" : _nestState switch { 1 => "t2mi", 2 => "plain", _ => _nestAllowed ? "deciding" : "plain" };

    /// <summary>PID that carries the T2-MI packets.</summary>
    public int Pid => _pid;
    /// <summary>PLP whose packets are rebuilt; the first PLP seen when none was chosen (-1 until then).</summary>
    public int Plp => _plp;
    /// <summary>Every PLP seen in the feed (a copy, safe to read from another thread).</summary>
    public int[] Plps => _plpList;
    private readonly SortedSet<int> _plps = [];
    private volatile int[] _plpList = [];
    public long T2miPackets { get; private set; }
    public long BasebandFrames { get; private set; }
    public long TsPackets { get; private set; }
    public long CrcErrors { get; private set; }

    /// <summary>Raw transponder bytes in; rebuilt inner TS packets out (through the callback, in whole packets).</summary>
    public void Feed(byte[] data, int length)
    {
        _aligner.Feed(data, length);
        Flush();
    }

    private void Flush()
    {
        if (_outLen == 0) return;
        _output(_out, _outLen);
        _outLen = 0;
    }

    // ---------- TS packets on the T2-MI PID ----------

    /// <summary>T2-MI packet types (ETSI TS 102 773). Used to recognise a packet start when locking without PUSI.</summary>
    private static readonly HashSet<byte> T2Types = [0x00, 0x01, 0x02, 0x10, 0x11, 0x12, 0x20, 0x21, 0x30, 0x31, 0x32, 0x33];

    private void OnTsPacket(byte[] p, int o)
    {
        int pid = ((p[o + 1] & 0x1F) << 8) | p[o + 2];
        if (pid != _pid) return;
        if ((p[o + 1] & 0x80) != 0) { Lose(); return; }                      // transport error: a hole in the byte stream
        int afc = (p[o + 3] >> 4) & 3;
        if ((afc & 1) == 0) return;                                            // no payload
        int cc = p[o + 3] & 0x0F;
        if (_cc >= 0 && cc != ((_cc + 1) & 0x0F))
        {
            if (cc == _cc) return;                                             // duplicate packet
            Lose();                                                            // lost packets: the byte stream has a gap
        }
        _cc = cc;
        int pos = o + 4, end = o + TsAligner.PacketSize;
        if (afc == 3) pos += 1 + p[o + 4];
        if (pos >= end) return;
        if (_direct)                                                            // TS-in-TS: payload is the inner TS itself
        {
            FeedInner(p, pos, end - pos);
            return;
        }
        // The T2-MI is a continuous byte stream in the PID payload. When PUSI is set the first payload byte is a
        // pointer_field (TS-carriage overhead, not part of the stream) and is skipped; the rest of every payload is
        // appended continuously. Packet starts are found by locking on a CRC-valid packet (Parse/Resync), which works
        // whether the feed sets PUSI per packet or not (some professional modulator feeds, Abertis on 30W, never do).
        if ((p[o + 1] & 0x40) != 0) pos++;                                     // skip the pointer_field byte
        Append(p, pos, end - pos);
        _outerBytes += end - pos;
        Parse();
        // No T2-MI packet ever locked after a good amount of payload: this PID is not T2-MI but a plain inner TS.
        if (!_decided && T2miPackets == 0 && _outerBytes >= DecideBytes) SwitchToDirect();
    }

    /// <summary>Realign the current payload bytes on the inner 0x47 sync and emit whole inner TS packets.</summary>
    private void FeedInner(byte[] src, int pos, int count)
    {
        if (count <= 0) return;
        Buffer.BlockCopy(src, pos, _feed, 0, count);
        _inner.Feed(_feed, count);
    }

    /// <summary>Stop looking for T2-MI; treat the PID payload as a plain inner TS (TS-in-TS). Replays what was buffered.</summary>
    private void SwitchToDirect()
    {
        _decided = true;
        _direct = true;
        if (_pktLen > 0) { _inner.Feed(_pkt, _pktLen); _pktLen = 0; }
        _pktSync = false;
    }

    private void OnInnerPacket(byte[] p, int o)
    {
        TsPackets++;
        if (!_nestAllowed || _nestState == 2) { EmitInner(p, o); return; }
        Buffer.BlockCopy(p, o, _nestPkt, 0, TsAligner.PacketSize);
        if (_nestState == 1) { _nested!.Feed(_nestPkt, TsAligner.PacketSize); return; }
        // deciding: the inner stream goes on as it is (a plain TS-in-TS must work at once) while it is checked for a
        // T2-MI PID inside; when one is found the output switches to what that T2-MI carries
        EmitInner(p, o);
        _nestProbe ??= new StreamAnalyzer(nestProbes: false);
        _nestProbe.Feed(_nestPkt, TsAligner.PacketSize);
        if (++_nestSeen % NestCheckEvery != 0) return;
        var f = _nestProbe.T2mi().Where(x => !x.Direct).OrderByDescending(x => x.InnerPackets).FirstOrDefault();
        if (f != null)
        {
            _nested = new T2miDemux(f.Pid, _plp, (b, len) => { for (int i = 0; i + TsAligner.PacketSize <= len; i += TsAligner.PacketSize) EmitInner(b, i); }, false);
            _nestState = 1;
            _nestProbe = null;
            return;
        }
        if (_nestSeen >= NestDecidePackets) { _nestState = 2; _nestProbe = null; }   // no T2-MI inside: plain TS-in-TS
    }

    private void EmitInner(byte[] p, int o)
    {
        Buffer.BlockCopy(p, o, _out, _outLen, TsAligner.PacketSize);
        _outLen += TsAligner.PacketSize;
        if (_outLen == _out.Length) Flush();
    }

    private void Lose()
    {
        _pktSync = false;
        _pktLen = 0;
    }

    private void Append(byte[] src, int pos, int count)
    {
        if (count <= 0) return;
        if (_pktLen + count > _pkt.Length)                                    // overflow: keep the tail, drop the oldest
        {
            int keep = Math.Min(_pkt.Length / 2, _pktLen);
            if (keep > 0) Buffer.BlockCopy(_pkt, _pktLen - keep, _pkt, 0, keep);
            _pktLen = keep;
            if (_pktLen + count > _pkt.Length) { _pktLen = 0; return; }
        }
        Buffer.BlockCopy(src, pos, _pkt, _pktLen, count);
        _pktLen += count;
    }

    /// <summary>
    /// Takes every complete T2-MI packet out of the buffer. Locks on the first CRC-valid packet (needs no PUSI), then
    /// reads packets back to back; a wrong length or a CRC mismatch drops sync and the buffer is rescanned byte by byte.
    /// </summary>
    private void Parse()
    {
        int at = 0;
        while (_pktLen - at >= 9)
        {
            if (!_pktSync)
            {
                int s = Resync(at);
                if (s < 0) { at = -1; break; }                                // no start yet; buffer was trimmed to its tail
                at = s;
            }
            // ETSI TS 102 773 T2-MI packet header: packet_type(1) packet_count(1) superframe_idx+rfu(1)
            // payload_length(2, in bits) = 5 bytes, then the payload, then CRC_32(4).
            int bits = (_pkt[at + 3] << 8) | _pkt[at + 4];
            int total = 5 + (bits + 7) / 8 + 4;
            if (total < 9 || total > _pkt.Length) { _pktSync = false; at++; continue; }   // not a start after all
            if (_pktLen - at < total) break;                                  // wait for the rest of the packet
            if (CrcOk(at, total)) { OnT2miPacket(at, total, bits); at += total; }
            else { CrcErrors++; _pktSync = false; at++; }                     // lost alignment: rescan from the next byte
        }
        if (at < 0) return;                                                   // Resync already trimmed the buffer
        if (at == 0) return;
        if (at >= _pktLen) { _pktLen = 0; return; }
        Buffer.BlockCopy(_pkt, at, _pkt, 0, _pktLen - at);
        _pktLen -= at;
    }

    /// <summary>Scans for the first CRC-valid T2-MI packet and locks on it. Returns its offset, or -1 when none was
    /// found yet (the buffer is then trimmed to a tail large enough to still hold one packet as more data arrives).</summary>
    private int Resync(int from)
    {
        for (int s = from; s + 9 <= _pktLen; s++)
        {
            if (!T2Types.Contains(_pkt[s])) continue;                         // a packet starts with a known type byte
            int bits = (_pkt[s + 3] << 8) | _pkt[s + 4];
            int total = 5 + (bits + 7) / 8 + 4;
            if (total < 9 || s + total > _pktLen) continue;
            if (!CrcOk(s, total)) continue;
            _pktSync = true;
            return s;
        }
        int keep = Math.Min(1 << 14, _pktLen);                               // a bit more than one maximum packet (16 KB)
        if (keep < _pktLen) { Buffer.BlockCopy(_pkt, _pktLen - keep, _pkt, 0, keep); _pktLen = keep; }
        return -1;
    }

    private bool CrcOk(int at, int total) =>
        Crc32(_pkt, at, total - 4) == (uint)((_pkt[at + total - 4] << 24) | (_pkt[at + total - 3] << 16) | (_pkt[at + total - 2] << 8) | _pkt[at + total - 1]);

    private void OnT2miPacket(int at, int total, int bits)
    {
        // The CRC was already checked by Parse before locking/advancing, so this packet is valid here.
        T2miPackets++;
        if (_pkt[at] != 0x00) return;                                          // only baseband frames carry data
        int payload = bits / 8;
        if (payload < 3 + 10) return;
        // Payload starts at at+5 (5-byte header). The baseband-frame packet payload is frame_idx(1) plp_id(1)
        // intl_frame_start+rfu(1), then the baseband frame (DVB-S2 BBHEADER + DATAFIELD).
        int plp = _pkt[at + 6];
        if (_plps.Add(plp)) _plpList = [.. _plps];
        if (_plp < 0) _plp = plp;
        if (plp != _plp) return;
        BasebandFrames++;
        OnBasebandFrame(at + 8, payload - 3);
    }

    // ---------- Baseband frames ----------

    private void OnBasebandFrame(int bb, int length)
    {
        byte matype = _pkt[bb];
        if ((matype >> 6) != 3) return;                                        // not a transport stream (GFPS / GCS / GSE)
        bool issy = (matype & 0x08) != 0, npd = (matype & 0x04) != 0;
        int dfl = ((_pkt[bb + 4] << 8) | _pkt[bb + 5]) / 8;
        int syncd = (_pkt[bb + 7] << 8) | _pkt[bb + 8];
        int mode = _pkt[bb + 9] ^ Crc8(_pkt, bb, 9);                           // 0 normal mode, 1 high efficiency mode
        if (mode > 1) { CrcErrors++; _upSync = false; return; }
        bool hem = mode == 1;
        int data = bb + 10;
        dfl = Math.Min(dfl, length - 10);
        if (dfl <= 0) return;
        if (syncd == 0xFFFF)
        {
            if (_upSync) Units(data, dfl, hem, issy && !hem, npd);           // no packet starts here
            return;
        }
        int first = syncd / 8;
        if (first > dfl) { _upSync = false; return; }
        if (_upSync) Units(data, first, hem, issy && !hem, npd);              // the end of the packet begun in the last frame
        // a new packet starts here: whatever is left of an unfinished one is dropped
        _upLen = 0;
        _phase = 0;
        _upSync = true;
        Units(data + first, dfl - first, hem, issy && !hem, npd);
    }

    /// <summary>
    /// Bytes of the data field: user packets (188 bytes with the CRC-8 in place of the sync byte in normal mode,
    /// 187 bytes without the sync byte in high efficiency mode), each followed by ISSY (normal mode, 2 or 3
    /// bytes) and a deleted-null-packet count (1 byte) when the stream uses them.
    /// </summary>
    private void Units(int pos, int count, bool hem, bool issy, bool npd)
    {
        int end = pos + count;
        int upSize = hem ? 187 : 188;
        while (pos < end)
        {
            switch (_phase)
            {
                case 0:
                {
                    int take = Math.Min(upSize - _upLen, end - pos);
                    Buffer.BlockCopy(_pkt, pos, _up, (hem ? 1 : 0) + _upLen, take);
                    _upLen += take;
                    pos += take;
                    if (_upLen < upSize) break;
                    Emit();
                    _upLen = 0;
                    _phase = issy ? 1 : npd ? 3 : 0;
                    break;
                }
                case 1:                                                        // ISSY: 2 bytes (short ISCR) or 3
                    _extraNeed = (_pkt[pos] & 0x80) == 0 ? 1 : 2;
                    pos++;
                    _phase = 2;
                    break;
                case 2:
                {
                    int take = Math.Min(_extraNeed, end - pos);
                    _extraNeed -= take;
                    pos += take;
                    if (_extraNeed == 0) _phase = npd ? 3 : 0;
                    break;
                }
                default:                                                       // DNP byte
                    pos++;
                    _phase = 0;
                    break;
            }
        }
    }

    private void Emit()
    {
        _up[0] = 0x47;
        Buffer.BlockCopy(_up, 0, _out, _outLen, TsAligner.PacketSize);
        _outLen += TsAligner.PacketSize;
        TsPackets++;
        if (_outLen == _out.Length) Flush();
    }

    // ---------- CRCs ----------

    private static readonly uint[] Crc32Table = MakeCrc32();
    private static readonly byte[] Crc8Table = MakeCrc8();

    private static uint[] MakeCrc32()
    {
        var t = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i << 24;
            for (int k = 0; k < 8; k++) c = (c & 0x80000000) != 0 ? (c << 1) ^ 0x04C11DB7 : c << 1;
            t[i] = c;
        }
        return t;
    }

    private static byte[] MakeCrc8()
    {
        var t = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            int c = i;
            for (int k = 0; k < 8; k++) c = (c & 0x80) != 0 ? ((c << 1) ^ 0xD5) & 0xFF : (c << 1) & 0xFF;
            t[i] = (byte)c;
        }
        return t;
    }

    /// <summary>CRC-32/MPEG-2, as used by T2-MI packets and PSI sections.</summary>
    public static uint Crc32(byte[] b, int pos, int count)
    {
        uint c = 0xFFFFFFFF;
        for (int i = 0; i < count; i++) c = (c << 8) ^ Crc32Table[((c >> 24) ^ b[pos + i]) & 0xFF];
        return c;
    }

    /// <summary>CRC-8 of the DVB-S2 / DVB-T2 baseband header (polynomial 0xD5).</summary>
    public static byte Crc8(byte[] b, int pos, int count)
    {
        byte c = 0;
        for (int i = 0; i < count; i++) c = Crc8Table[c ^ b[pos + i]];
        return c;
    }
}
