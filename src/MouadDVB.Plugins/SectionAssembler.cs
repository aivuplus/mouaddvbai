using System;

namespace MouadDVB.Plugins
{
    /// <summary>Re-assembles PSI/SI sections from 188-byte TS packets of one PID.</summary>
    public sealed class SectionAssembler
    {
        public delegate void SectionHandler(int pid, byte[] section, int length);

        private readonly int _pid;
        private readonly SectionHandler _handler;
        private readonly bool _checkCrc;
        private byte[] _buf = new byte[4096 + 188];
        private int _len;
        private int _need = -1;
        private int _lastCc = -1;

        public SectionAssembler(int pid, bool checkCrc, SectionHandler handler)
        {
            _pid = pid;
            _checkCrc = checkCrc;
            _handler = handler;
        }

        public void Reset() { _len = 0; _need = -1; _lastCc = -1; }

        public unsafe void Push(byte* pkt)
        {
            if ((pkt[1] & 0x80) != 0) return; // transport error
            int afc = (pkt[3] >> 4) & 3;
            if ((afc & 1) == 0) return; // no payload
            int cc = pkt[3] & 0x0F;
            bool pusi = (pkt[1] & 0x40) != 0;
            int p = 4;
            if (afc == 3) p += 1 + pkt[4];
            if (p >= 188) return;

            if (_lastCc >= 0 && !pusi && cc != ((_lastCc + 1) & 0x0F))
            {
                // discontinuity: drop partial section
                _len = 0; _need = -1;
            }
            _lastCc = cc;

            if (pusi)
            {
                int pointer = pkt[p];
                p++;
                if (pointer > 0 && _len > 0 && p + pointer <= 188)
                {
                    Append(pkt + p, pointer);
                }
                p += pointer;
                _len = 0; _need = -1;
                while (p < 188 && pkt[p] != 0xFF)
                {
                    int used = Append(pkt + p, 188 - p);
                    if (used <= 0) break;
                    p += used;
                    if (_need >= 0 && _len < _need) break; // section continues in next packet
                }
            }
            else if (_len > 0)
            {
                Append(pkt + p, 188 - p);
            }
        }

        /// <summary>Appends bytes; returns how many were consumed. Emits completed sections.</summary>
        private unsafe int Append(byte* src, int count)
        {
            int consumed = 0;
            while (count > 0)
            {
                if (_need < 0)
                {
                    // need at least 3 header bytes
                    int take = Math.Min(3 - _len, count);
                    if (take > 0)
                    {
                        for (int i = 0; i < take; i++) _buf[_len++] = src[i];
                        src += take; count -= take; consumed += take;
                    }
                    if (_len < 3) return consumed;
                    if (_buf[0] == 0xFF) { _len = 0; return consumed; }
                    _need = 3 + (((_buf[1] & 0x0F) << 8) | _buf[2]);
                    if (_need > 4096 + 3) { _len = 0; _need = -1; return consumed; }
                }
                int n = Math.Min(_need - _len, count);
                for (int i = 0; i < n; i++) _buf[_len++] = src[i];
                src += n; count -= n; consumed += n;
                if (_len >= _need)
                {
                    int l = _need;
                    _len = 0; _need = -1;
                    bool ok = true;
                    bool syntax = (_buf[1] & 0x80) != 0;
                    if (_checkCrc && syntax) ok = Crc32Mpeg.Check(_buf, l);
                    if (ok)
                    {
                        var copy = new byte[l];
                        Buffer.BlockCopy(_buf, 0, copy, 0, l);
                        try { _handler(_pid, copy, l); } catch (Exception ex) { Log.Error("PSI", "Section handler", ex); }
                    }
                    return consumed; // caller decides whether another section follows
                }
            }
            return consumed;
        }
    }
}
