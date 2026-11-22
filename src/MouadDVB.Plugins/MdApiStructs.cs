using System;
using System.Runtime.InteropServices;
using System.Text;

namespace MouadDVB.Plugins
{
    /// <summary>
    /// MD-API constants. Values and semantics verified against the AltDVB 2.4 reference implementation.
    /// Plugins send: SendMessage(MDWnd, WM_USER, MDAPI_xxx, (LPARAM)pointer_or_value).
    /// </summary>
    public static class MdApiConst
    {
        public const int WM_USER = 0x0400;

        public const int MDAPI_GET_TRANSPONDER = 0x01020000;
        public const int MDAPI_SET_TRANSPONDER = 0x01020001;
        public const int MDAPI_GET_PROGRAMM = 0x01020010;
        public const int MDAPI_SET_PROGRAMM = 0x01020011;
        public const int MDAPI_RESCAN_PROGRAMM = 0x01020012;
        public const int MDAPI_SAVE_PROGRAMM = 0x01020013;
        public const int MDAPI_GET_PROGRAMM_NUMMER = 0x01020014;
        public const int MDAPI_SET_PROGRAMM_NUMMER = 0x01020015;
        public const int MDAPI_START_FILTER = 0x01020020;
        public const int MDAPI_STOP_FILTER = 0x01020021;
        public const int MDAPI_SCAN_CURRENT_TP = 0x01020030;
        public const int MDAPI_SCAN_CURRENT_CAT = 0x01020031;
        public const int MDAPI_START_OSD = 0x01020040;
        public const int MDAPI_OSD_DRAWBLOCK = 0x01020041;
        public const int MDAPI_OSD_SETFONT = 0x01020042;
        public const int MDAPI_OSD_TEXT = 0x01020043;
        public const int MDAPI_SEND_OSD_KEY = 0x01020044;
        public const int MDAPI_STOP_OSD = 0x01020049;
        public const int MDAPI_DVB_COMMAND = 0x01020060;
        public const int MDAPI_GET_SIGNAL_INFO = 0x01020061;
        public const int MDAPI_GET_VERSION = 0x01020100;

        public const string VersionString = "MD-API Version 01.03 - 1.06";

        public const int MAX_PID_IDS = 32;
        public const int MAX_CA_SYSTEMS = 32;

        // TStartFilterParam offsets (natural alignment, 48 bytes)
        public const int SF_DLL_ID = 0x00;
        public const int SF_FILTER_ID = 0x02;
        public const int SF_PID = 0x04;
        public const int SF_NAME = 0x06;
        public const int SF_IRQ = 0x28;
        public const int SF_RUNNING_ID = 0x2C;

        public static string Name(int cmd)
        {
            switch (cmd)
            {
                case MDAPI_GET_TRANSPONDER: return "GET_TRANSPONDER";
                case MDAPI_SET_TRANSPONDER: return "SET_TRANSPONDER";
                case MDAPI_GET_PROGRAMM: return "GET_PROGRAMM";
                case MDAPI_SET_PROGRAMM: return "SET_PROGRAMM";
                case MDAPI_RESCAN_PROGRAMM: return "RESCAN_PROGRAMM";
                case MDAPI_SAVE_PROGRAMM: return "SAVE_PROGRAMM";
                case MDAPI_GET_PROGRAMM_NUMMER: return "GET_PROGRAMM_NUMMER";
                case MDAPI_SET_PROGRAMM_NUMMER: return "SET_PROGRAMM_NUMMER";
                case MDAPI_START_FILTER: return "START_FILTER";
                case MDAPI_STOP_FILTER: return "STOP_FILTER";
                case MDAPI_SCAN_CURRENT_TP: return "SCAN_CURRENT_TP";
                case MDAPI_SCAN_CURRENT_CAT: return "SCAN_CURRENT_CAT";
                case MDAPI_DVB_COMMAND: return "DVB_COMMAND";
                case MDAPI_GET_SIGNAL_INFO: return "GET_SIGNAL_INFO";
                case MDAPI_GET_VERSION: return "GET_VERSION";
                default:
                    if (cmd >= MDAPI_START_OSD && cmd <= MDAPI_STOP_OSD) return "OSD";
                    return "0x" + cmd.ToString("X8");
            }
        }
    }

    /// <summary>
    /// TProgramm82 exactly as AltDVB passes it to On_Channel_Change: natural alignment, 804 (0x324) bytes.
    /// Offsets: Name 0x00, Anbieter 0x1E, Land 0x3C, freq 0x5C, Typ 0x60, volt 0x61, srate 0x64, tp_id 0x6C,
    /// Video 0x6E, Audio 0x70, TTX 0x72, PMT 0x74, PCR 0x76, ECM 0x78, SID 0x7A, AC3 0x7C, ServiceTyp 0x7F,
    /// CA_ID 0x80, CA_Anzahl 0x186, CA_System82[32] 0x188 (12 bytes each).
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Size = 804)]
    public unsafe struct TProgramm82
    {
        public fixed byte Name[30];
        public fixed byte Anbieter[30];
        public fixed byte Land[30];
        public uint freq;
        public byte Typ;
        public byte volt;
        public byte afc;
        public byte diseqc;
        public uint srate;
        public byte qam;
        public byte fec;
        public byte norm;
        public ushort tp_id;
        public ushort Video_pid;
        public ushort Audio_pid;
        public ushort TeleText_pid;
        public ushort PMT_pid;
        public ushort PCR_pid;
        public ushort ECM_PID;
        public ushort SID_pid;
        public ushort AC3_pid;
        public byte TVType;
        public byte ServiceTyp;
        public byte CA_ID;
        public ushort Temp_Audio;
        public ushort Filteranzahl;
        public fixed byte Filters[256];      // 32 x TPIDFilters { char FilterName[5]; byte FilterId; word PID; }
        public ushort CA_Anzahl;
        public fixed byte CA_System82[384];  // 32 x { word CA_Typ; word ECM; word EMM; (pad 2) dword Provider_Id; }
        public fixed byte CA_Land[5];
        public byte Merker;
        public ushort Link_TP;
        public ushort Link_SID;
        public byte Dynamisch;
        public fixed byte Extern_Buffer[16];

        public const int ExpectedSize = 0x324;

        public static int FieldOffsetCaSystem { get { return (int)Marshal.OffsetOf(typeof(TProgramm82), "CA_System82"); } }

        public static TProgramm82 FromChannel(Channel ch, int freqUnit, int diseqcPort)
        {
            var p = new TProgramm82();
            byte* b = (byte*)&p;
            for (int i = 0; i < ExpectedSize; i++) b[i] = 0;
            if (ch == null) return p;
            WriteAnsi(p.Name, 29, ch.Name);
            WriteAnsi(p.Anbieter, 29, ch.Provider);
            p.freq = (uint)(freqUnit == 1 ? (ch.FrequencyKHz + 500) / 1000 : ch.FrequencyKHz);
            p.Typ = 0;
            switch (ch.Pol)
            {
                case Polarization.H: p.volt = 0x12; break;
                case Polarization.V: p.volt = 0x0D; break;
                case Polarization.L: p.volt = 0x92; break;
                case Polarization.R: p.volt = 0x8D; break;
            }
            p.diseqc = (byte)diseqcPort;
            p.srate = (uint)ch.SymbolRate;
            p.tp_id = (ushort)ch.Tsid;
            p.Video_pid = (ushort)ch.VideoPid;
            int audio = 0, ac3 = 0;
            foreach (var a in ch.Audio)
            {
                if (a.Codec == "AC3" || a.Codec == "E-AC3") { if (ac3 == 0) ac3 = a.Pid; }
                else if (audio == 0) audio = a.Pid;
            }
            if (audio == 0 && ch.Audio.Count > 0) audio = ch.Audio[0].Pid;
            p.Audio_pid = (ushort)audio;
            p.AC3_pid = (ushort)ac3;
            p.TeleText_pid = (ushort)ch.TeletextPid;
            p.PMT_pid = (ushort)ch.PmtPid;
            p.PCR_pid = (ushort)ch.PcrPid;
            p.SID_pid = (ushort)ch.Sid;
            p.ServiceTyp = (byte)ch.ServiceType;
            p.TVType = (byte)(ch.IsRadio ? 1 : 0);
            p.ECM_PID = 0x1FFF;
            int n = 0;
            byte* ca = (byte*)&p + 0x188;
            foreach (var c in ch.Ca)
            {
                if (n >= MdApiConst.MAX_CA_SYSTEMS) break;
                byte* e = ca + n * 12;
                *(ushort*)(e + 0) = (ushort)c.CaSystemId;
                *(ushort*)(e + 2) = (ushort)c.EcmPid;
                *(ushort*)(e + 4) = (ushort)c.EmmPid;
                *(uint*)(e + 8) = (uint)c.ProviderId;
                if (n == 0)
                {
                    p.CA_ID = (byte)(c.CaSystemId >> 8);
                    if (c.EcmPid > 0) p.ECM_PID = (ushort)c.EcmPid;
                }
                n++;
            }
            // an ECM chosen by a plugin (SET_PROGRAMM) takes precedence
            if (ch.PreferredEcmPid > 0 && ch.Ca.Exists(x => x.EcmPid == ch.PreferredEcmPid))
            {
                p.ECM_PID = (ushort)ch.PreferredEcmPid;
                var sel = ch.Ca.Find(x => x.EcmPid == ch.PreferredEcmPid);
                p.CA_ID = (byte)(sel.CaSystemId >> 8);
            }
            p.CA_Anzahl = (ushort)n;
            return p;
        }

        private static void WriteAnsi(byte* dst, int max, string s)
        {
            if (string.IsNullOrEmpty(s)) return;
            byte[] bytes = Ansi.Encoding.GetBytes(s);
            int n = Math.Min(max, bytes.Length);
            for (int i = 0; i < n; i++) dst[i] = bytes[i];
            dst[n] = 0;
        }
    }
}
