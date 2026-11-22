using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace MouadDVB.Plugins
{
    /// <summary>
    /// Minimal PE reader: architecture and exported function names of a DLL, read from the file
    /// without loading it (so a 64-bit or broken DLL can be reported honestly instead of failing silently).
    /// </summary>
    public sealed class PeInfo
    {
        public const ushort MachineI386 = 0x014C;
        public const ushort MachineAmd64 = 0x8664;
        public const ushort MachineArm64 = 0xAA64;

        public ushort Machine;
        public bool IsDll;
        public bool IsManaged;
        public readonly HashSet<string> Exports = new HashSet<string>(StringComparer.Ordinal);

        public bool Is32Bit { get { return Machine == MachineI386; } }

        public string MachineText
        {
            get
            {
                switch (Machine)
                {
                    case MachineI386: return "x86 (32-bit)";
                    case MachineAmd64: return "x64 (64-bit)";
                    case MachineArm64: return "ARM64";
                    default: return "0x" + Machine.ToString("X4");
                }
            }
        }

        /// <summary>Reads a PE file; returns null when the file is not a valid PE image.</summary>
        public static PeInfo Read(string file)
        {
            try
            {
                byte[] d = File.ReadAllBytes(file);
                if (d.Length < 0x40 || d[0] != 'M' || d[1] != 'Z') return null;
                int pe = BitConverter.ToInt32(d, 0x3C);
                if (pe <= 0 || pe + 24 > d.Length || d[pe] != 'P' || d[pe + 1] != 'E' || d[pe + 2] != 0 || d[pe + 3] != 0) return null;
                var info = new PeInfo();
                int coff = pe + 4;
                info.Machine = BitConverter.ToUInt16(d, coff);
                int sections = BitConverter.ToUInt16(d, coff + 2);
                int optSize = BitConverter.ToUInt16(d, coff + 16);
                ushort chars = BitConverter.ToUInt16(d, coff + 18);
                info.IsDll = (chars & 0x2000) != 0;
                int opt = coff + 20;
                if (opt + optSize > d.Length || optSize < 2) return info;
                ushort magic = BitConverter.ToUInt16(d, opt);
                int dirBase = magic == 0x20B ? opt + 112 : opt + 96; // PE32+ : PE32
                int dirCount = BitConverter.ToInt32(d, dirBase - 4);
                int secTable = opt + optSize;

                Func<int, int> rvaToOffset = rva =>
                {
                    for (int i = 0; i < sections; i++)
                    {
                        int s = secTable + i * 40;
                        if (s + 40 > d.Length) break;
                        int vsize = BitConverter.ToInt32(d, s + 8);
                        int va = BitConverter.ToInt32(d, s + 12);
                        int rawSize = BitConverter.ToInt32(d, s + 16);
                        int raw = BitConverter.ToInt32(d, s + 20);
                        int size = Math.Max(vsize, rawSize);
                        if (rva >= va && rva < va + size) return rva - va + raw;
                    }
                    return -1;
                };

                if (dirCount > 14 && dirBase + 15 * 8 <= d.Length)
                    info.IsManaged = BitConverter.ToInt32(d, dirBase + 14 * 8) != 0; // CLR runtime header

                if (dirCount < 1 || dirBase + 8 > d.Length) return info;
                int expRva = BitConverter.ToInt32(d, dirBase);
                if (expRva == 0) return info;
                int exp = rvaToOffset(expRva);
                if (exp < 0 || exp + 40 > d.Length) return info;
                int nNames = BitConverter.ToInt32(d, exp + 24);
                int namesOff = rvaToOffset(BitConverter.ToInt32(d, exp + 32));
                if (namesOff < 0 || nNames < 0 || nNames > 100000) return info;
                for (int i = 0; i < nNames; i++)
                {
                    int p = namesOff + i * 4;
                    if (p + 4 > d.Length) break;
                    int nameOff = rvaToOffset(BitConverter.ToInt32(d, p));
                    if (nameOff < 0 || nameOff >= d.Length) continue;
                    int end = nameOff;
                    while (end < d.Length && d[end] != 0 && end - nameOff < 256) end++;
                    info.Exports.Add(Encoding.ASCII.GetString(d, nameOff, end - nameOff));
                }
                return info;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>True when the DLL exports On_Start, plain or with a stdcall/cdecl decoration.</summary>
        public bool ExportsMdApi
        {
            get
            {
                foreach (var e in Exports)
                    if (e == "On_Start" || e == "_On_Start" || e.StartsWith("_On_Start@", StringComparison.Ordinal) || e.StartsWith("On_Start@", StringComparison.Ordinal))
                        return true;
                return false;
            }
        }

        /// <summary>Text for a Win32 LoadLibrary error code.</summary>
        public static string LoadErrorText(int err)
        {
            switch (err)
            {
                case 126: return "missing dependency DLL (error 126)";
                case 127: return "missing function in a dependency DLL (error 127)";
                case 193: return "not a 32-bit Windows DLL (error 193)";
                case 1114: return "DllMain initialisation failed (error 1114)";
                case 5: return "access denied (error 5)";
                default: return "LoadLibrary error " + err;
            }
        }
    }
}
