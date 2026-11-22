using System;
using System.Collections.Generic;
using System.Text;
using MouadDVB.Plugins;

namespace MouadDVB.PluginTests
{
    public sealed class SimService
    {
        public int Sid, PmtPid, VideoPid, AudioPid, ServiceType = 1;
        public string Name = "";
    }

    public sealed class SimCarrier
    {
        public int FrequencyKHz, SymbolRate = 27500;
        public Polarization Pol;
        public int Tsid, Onid = 1;
        public readonly List<SimService> Services = new List<SimService>();
    }

    /// <summary>Builds MPEG-TS packets with valid PSI/SI (PAT, PMT, SDT, NIT with satellite delivery descriptors).</summary>
    public static class TsGen
    {
        public static byte[] Section(int tableId, int ext, int version, byte[] body)
        {
            int len = 5 + body.Length + 4;               // after the length field: ext(2) ver(1) sec(1) last(1) body crc(4)
            var s = new byte[3 + len];
            s[0] = (byte)tableId;
            s[1] = (byte)(0xB0 | ((len >> 8) & 0x0F));
            s[2] = (byte)(len & 0xFF);
            s[3] = (byte)(ext >> 8); s[4] = (byte)ext;
            s[5] = (byte)(0xC1 | ((version & 0x1F) << 1));
            s[6] = 0; s[7] = 0;
            Buffer.BlockCopy(body, 0, s, 8, body.Length);
            uint crc = Crc32Mpeg.Compute(s, 0, s.Length - 4);
            s[s.Length - 4] = (byte)(crc >> 24); s[s.Length - 3] = (byte)(crc >> 16); s[s.Length - 2] = (byte)(crc >> 8); s[s.Length - 1] = (byte)crc;
            return s;
        }

        /// <summary>Splits a section into 188-byte packets (pointer field in the first one, 0xFF stuffing).</summary>
        public static void Packetize(int pid, byte[] section, ref int cc, List<byte[]> output)
        {
            int pos = 0;
            bool first = true;
            while (pos < section.Length)
            {
                var p = new byte[188];
                for (int i = 0; i < 188; i++) p[i] = 0xFF;
                p[0] = 0x47;
                p[1] = (byte)((first ? 0x40 : 0) | ((pid >> 8) & 0x1F));
                p[2] = (byte)pid;
                p[3] = (byte)(0x10 | (cc & 0x0F));
                cc++;
                int o = 4;
                if (first) { p[o++] = 0; first = false; }
                int n = Math.Min(188 - o, section.Length - pos);
                Buffer.BlockCopy(section, pos, p, o, n);
                pos += n;
                output.Add(p);
            }
        }

        public static byte[] Pat(SimCarrier c)
        {
            var b = new List<byte> { 0x00, 0x00, 0xE0, 0x10 };   // program 0 -> NIT PID 0x10
            foreach (var s in c.Services) { b.Add((byte)(s.Sid >> 8)); b.Add((byte)s.Sid); b.Add((byte)(0xE0 | (s.PmtPid >> 8))); b.Add((byte)s.PmtPid); }
            return Section(0x00, c.Tsid, 0, b.ToArray());
        }

        public static byte[] Pmt(SimService s)
        {
            int pcr = s.VideoPid > 0 ? s.VideoPid : s.AudioPid;
            var b = new List<byte> { (byte)(0xE0 | (pcr >> 8)), (byte)pcr, 0xF0, 0x00 };
            if (s.VideoPid > 0) b.AddRange(new byte[] { 0x02, (byte)(0xE0 | (s.VideoPid >> 8)), (byte)s.VideoPid, 0xF0, 0x00 });
            if (s.AudioPid > 0) b.AddRange(new byte[] { 0x03, (byte)(0xE0 | (s.AudioPid >> 8)), (byte)s.AudioPid, 0xF0, 0x00 });
            return Section(0x02, s.Sid, 0, b.ToArray());
        }

        /// <summary>PMT with a CA descriptor (tag 0x09) at program level.</summary>
        public static byte[] PmtWithCa(SimService s, int caid, int ecmPid)
        {
            int pcr = s.VideoPid > 0 ? s.VideoPid : s.AudioPid;
            var ca = new byte[] { 0x09, 4, (byte)(caid >> 8), (byte)caid, (byte)(0xE0 | (ecmPid >> 8)), (byte)ecmPid };
            var b = new List<byte> { (byte)(0xE0 | (pcr >> 8)), (byte)pcr, (byte)(0xF0 | (ca.Length >> 8)), (byte)ca.Length };
            b.AddRange(ca);
            if (s.VideoPid > 0) b.AddRange(new byte[] { 0x02, (byte)(0xE0 | (s.VideoPid >> 8)), (byte)s.VideoPid, 0xF0, 0x00 });
            if (s.AudioPid > 0) b.AddRange(new byte[] { 0x03, (byte)(0xE0 | (s.AudioPid >> 8)), (byte)s.AudioPid, 0xF0, 0x00 });
            return Section(0x02, s.Sid, 0, b.ToArray());
        }

        public static byte[] Sdt(SimCarrier c)
        {
            var b = new List<byte> { (byte)(c.Onid >> 8), (byte)c.Onid, 0xFF };
            foreach (var s in c.Services)
            {
                byte[] prov = Encoding.ASCII.GetBytes("Sim");
                byte[] name = Encoding.ASCII.GetBytes(s.Name);
                var d = new List<byte> { 0x48, (byte)(3 + prov.Length + name.Length), (byte)s.ServiceType, (byte)prov.Length };
                d.AddRange(prov); d.Add((byte)name.Length); d.AddRange(name);
                b.Add((byte)(s.Sid >> 8)); b.Add((byte)s.Sid); b.Add(0xFC);
                b.Add((byte)(0x80 | ((d.Count >> 8) & 0x0F))); b.Add((byte)d.Count);   // running, free
                b.AddRange(d);
            }
            return Section(0x42, c.Tsid, 0, b.ToArray());
        }

        private static byte Bcd(int v) { return (byte)(((v / 10) % 10) << 4 | (v % 10)); }

        /// <summary>NIT actual with one satellite delivery descriptor for the carrier (orbital position in tenths, east +).</summary>
        public static byte[] Nit(SimCarrier c, int orbital)
        {
            int f = c.FrequencyKHz / 10;                         // units of 10 kHz, 8 BCD digits
            int sr = c.SymbolRate * 10;                          // units of 100 sym/s, 7 BCD digits
            int pos = Math.Abs(orbital);
            bool h = c.Pol == Polarization.H;
            var d = new byte[]
            {
                0x43, 11,
                Bcd(f / 1000000), Bcd(f / 10000), Bcd(f / 100), Bcd(f),
                Bcd(pos / 100), Bcd(pos),
                (byte)((orbital >= 0 ? 0x80 : 0) | ((h ? 0 : 1) << 5) | 0x01),   // east/west, polarisation, DVB-S, QPSK
                Bcd(sr / 100000), Bcd(sr / 1000), Bcd(sr / 10), (byte)(((sr % 10) << 4) | 0x03)  // FEC 3/4
            };
            var b = new List<byte> { 0xF0, 0x00 };               // no network descriptors
            int loop = 6 + d.Length;
            b.Add((byte)(0xF0 | (loop >> 8))); b.Add((byte)loop);
            b.Add((byte)(c.Tsid >> 8)); b.Add((byte)c.Tsid); b.Add((byte)(c.Onid >> 8)); b.Add((byte)c.Onid);
            b.Add((byte)(0xF0 | (d.Length >> 8))); b.Add((byte)d.Length);
            b.AddRange(d);
            return Section(0x40, 1, 0, b.ToArray());
        }

        /// <summary>A payload packet (video/audio stand-in).</summary>
        public static byte[] Payload(int pid, ref int cc)
        {
            var p = new byte[188];
            p[0] = 0x47; p[1] = (byte)((pid >> 8) & 0x1F); p[2] = (byte)pid; p[3] = (byte)(0x10 | (cc & 0x0F));
            cc++;
            return p;
        }
    }
}
