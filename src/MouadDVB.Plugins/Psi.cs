using System;
using System.Collections.Generic;

namespace MouadDVB.Plugins
{
    public class PatInfo
    {
        public int Tsid;
        public int Version;
        public int SectionNumber;
        public int LastSection;
        public int NitPid = 0x10;
        /// <summary>program_number -> PMT PID</summary>
        public Dictionary<int, int> Programs = new Dictionary<int, int>();
    }

    public class PmtStream
    {
        public int StreamType;
        public int Pid;
        public string Language = "";
        public bool Ac3, Eac3, Aac, Dts, Teletext, Subtitle;
        public List<CaEntry> Ca = new List<CaEntry>();
    }

    public class PmtInfo
    {
        public int ProgramNumber;
        public int Version;
        public int PcrPid;
        public List<CaEntry> Ca = new List<CaEntry>();
        public List<PmtStream> Streams = new List<PmtStream>();
    }


    /// <summary>PAT / PMT / CAT parsers (complete sections, CRC included). Ported from MouadSmartDVB.</summary>
    public static class Psi
    {
        private static int U16(byte[] b, int i) { return (b[i] << 8) | b[i + 1]; }

        private static int Pid13(byte[] b, int i) { return ((b[i] & 0x1F) << 8) | b[i + 1]; }

        public static PatInfo ParsePat(byte[] s, int len)
        {
            if (len < 12 || s[0] != 0x00) return null;
            var p = new PatInfo { Tsid = U16(s, 3), Version = (s[5] >> 1) & 0x1F, SectionNumber = s[6], LastSection = s[7] };
            for (int i = 8; i + 4 <= len - 4; i += 4)
            {
                int prog = U16(s, i);
                int pid = Pid13(s, i + 2);
                if (prog == 0) p.NitPid = pid; else p.Programs[prog] = pid;
            }
            return p;
        }

        public static List<CaEntry> ParseCaDescriptors(byte[] s, int pos, int end)
        {
            var list = new List<CaEntry>();
            while (pos + 2 <= end)
            {
                int tag = s[pos], l = s[pos + 1];
                if (pos + 2 + l > end) break;
                if (tag == 0x09 && l >= 4)
                {
                    var ca = new CaEntry { CaSystemId = U16(s, pos + 2), EcmPid = Pid13(s, pos + 4) };
                    list.Add(ca);
                }
                pos += 2 + l;
            }
            return list;
        }

        public static PmtInfo ParsePmt(byte[] s, int len)
        {
            if (len < 16 || s[0] != 0x02) return null;
            var p = new PmtInfo { ProgramNumber = U16(s, 3), Version = (s[5] >> 1) & 0x1F, PcrPid = Pid13(s, 8) };
            int infoLen = U16(s, 10) & 0x0FFF;
            int pos = 12;
            int end = len - 4;
            if (pos + infoLen > end) return p;
            p.Ca.AddRange(ParseCaDescriptors(s, pos, pos + infoLen));
            pos += infoLen;
            while (pos + 5 <= end)
            {
                var st = new PmtStream { StreamType = s[pos], Pid = Pid13(s, pos + 1) };
                int esLen = U16(s, pos + 3) & 0x0FFF;
                int d = pos + 5, dEnd = Math.Min(end, d + esLen);
                while (d + 2 <= dEnd)
                {
                    int tag = s[d], l = s[d + 1];
                    if (d + 2 + l > dEnd) break;
                    switch (tag)
                    {
                        case 0x0A: if (l >= 3) st.Language = System.Text.Encoding.ASCII.GetString(s, d + 2, 3); break;
                        case 0x6A: st.Ac3 = true; break;
                        case 0x7A: st.Eac3 = true; break;
                        case 0x7B: st.Dts = true; break;
                        case 0x7C: st.Aac = true; break;
                        case 0x56: case 0x46: st.Teletext = true; break;
                        case 0x59:
                            st.Subtitle = true;
                            if (l >= 3 && string.IsNullOrEmpty(st.Language)) st.Language = System.Text.Encoding.ASCII.GetString(s, d + 2, 3);
                            break;
                        case 0x09:
                            st.Ca.AddRange(ParseCaDescriptors(s, d, d + 2 + l));
                            break;
                    }
                    d += 2 + l;
                }
                p.Streams.Add(st);
                pos += 5 + esLen;
            }
            return p;
        }

        public static bool IsVideo(int streamType)
        {
            return streamType == 0x01 || streamType == 0x02 || streamType == 0x10 || streamType == 0x1B ||
                   streamType == 0x24 || streamType == 0x33 || streamType == 0x42;
        }

        public static bool IsAudio(PmtStream st)
        {
            switch (st.StreamType)
            {
                case 0x03: case 0x04: case 0x0F: case 0x11: case 0x81: case 0x87: return true;
                case 0x06: return st.Ac3 || st.Eac3 || st.Aac || st.Dts;
                default: return false;
            }
        }

        public static string AudioCodec(PmtStream st)
        {
            if (st.StreamType == 0x81 || st.Ac3) return "AC3";
            if (st.StreamType == 0x87 || st.Eac3) return "E-AC3";
            if (st.StreamType == 0x0F) return "AAC";
            if (st.StreamType == 0x11) return "HE-AAC";
            if (st.Aac) return "AAC";
            if (st.Dts) return "DTS";
            return "MPEG";
        }

        public static List<CaEntry> ParseCat(byte[] s, int len)
        {
            if (len < 12 || s[0] != 0x01) return new List<CaEntry>();
            var list = ParseCaDescriptors(s, 8, len - 4);
            foreach (var c in list) { c.EmmPid = c.EcmPid; c.EcmPid = 0; }
            return list;
        }
    }
}
