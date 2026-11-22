namespace NOVA.DVB;

/// <summary>
/// Realigns a byte stream to whole 188-byte MPEG-TS packets and hands them on in batches. Network sources deliver
/// TS in arbitrary chunks (a datagram may split a packet, or carry junk before the first sync byte), so the bytes
/// are resynchronised on 0x47, a packet split across two chunks is carried over, and complete packets are emitted
/// through the callback. This is packet framing only — it is NOT a demultiplexer; PAT/PMT/PES/descrambling all stay
/// in the single shared engine pipeline downstream. Use one instance per receive task (it is not thread-safe).
/// </summary>
public sealed class TsFramer(Action<byte[], int> emit)
{
    private const int Ts = 188;
    private readonly byte[] _carry = new byte[Ts];
    private int _carryLen;
    private readonly byte[] _out = new byte[Ts * 87];        // ~16 KB batch of whole packets
    private int _outLen;

    /// <summary>Feeds a chunk; whole packets found (with any carried remainder) are emitted before returning.</summary>
    public void Feed(byte[] src, int off, int len)
    {
        int end = off + len, p = off;
        if (_carryLen > 0)                                   // finish a packet split across chunks
        {
            int take = Math.Min(Ts - _carryLen, end - p);
            Buffer.BlockCopy(src, p, _carry, _carryLen, take);
            _carryLen += take; p += take;
            if (_carryLen < Ts) return;
            if (_carry[0] == 0x47) Emit(_carry, 0);          // else the partial was misaligned: drop and resync
            _carryLen = 0;
        }
        while (p < end)
        {
            if (src[p] != 0x47) { p++; continue; }           // resync on the sync byte
            if (end - p < Ts) { _carryLen = end - p; Buffer.BlockCopy(src, p, _carry, 0, _carryLen); break; }
            Emit(src, p);
            p += Ts;
        }
        Flush();                                             // emit this chunk's packets now (source buffer is valid during the call)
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
        emit(_out, _outLen);
        _outLen = 0;
    }
}
