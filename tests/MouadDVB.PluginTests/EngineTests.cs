using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using MouadDVB.Plugins;

namespace MouadDVB.PluginTests
{
    public static partial class TestCases
    {
        /// <summary>
        /// The engine path as YOURINADVB uses it: the interface sends "program" (SID, name, frequency), the engine finds
        /// the PMT through the PAT, hands the CA list to the plugin (On_Channel_Change), switches the output to the
        /// program's packets only, and applies a BISS key. Works without the native plugin too (then only the stream part).
        /// </summary>
        public static void EnginePipeline()
        {
            // own data folder and own DLL name: the earlier tests keep mdtest.dll loaded (and locked) in this process
            string oldData = AppPaths.Data;
            AppPaths.SetRoots(null, Path.Combine(oldData, "engine-test"));
            try { EnginePipelineRun(); }
            finally { AppPaths.SetRoots(null, oldData); }
        }

        private static unsafe void EnginePipelineRun()
        {
            CleanFolder(AppPaths.Plugins);
            bool havePlugin = !string.IsNullOrEmpty(Program.Plugin32) && File.Exists(Program.Plugin32);
            string dll = Path.Combine(AppPaths.Plugins, "mdtest_e.dll");
            if (havePlugin) File.Copy(Program.Plugin32, dll, true);
            string settings = Path.Combine(AppPaths.Data, "plugins-test.json");
            if (File.Exists(settings)) File.Delete(settings);

            var eng = new PluginEngine(settings);
            var output = new List<byte[]>();
            eng.ProgramData += (d, o, l) => { lock (output) for (int i = 0; i + 188 <= l; i += 188) { var p = new byte[188]; Buffer.BlockCopy(d, o + i, p, 0, 188); output.Add(p); } };
            try
            {
                eng.Start();
                Assert.True(World.WaitUntil(() => !eng.MdApi.Loading, 15000), "plugins loaded");
                var carrier = World.Carrier(11362, Polarization.H, 22000, 1101, 101, 102);
                var sv = carrier.Services.First(s => s.Sid == 101);
                var other = carrier.Services.First(s => s.Sid == 102);

                eng.SetProgram(new ProgramRequest { Sid = 101, Name = "Sim 101", FreqMHz = 11362, Pol = "H", SymbolRate = 22000, SatPosition = 192, Biss = "112233445566", BissId = "k1", BissLabel = "Test key" });
                Assert.True(!eng.ProgramActive, "before the PMT: the whole transponder is sent");
                Assert.Equal(TestBiss(), eng.Csa.EvenHex, "BISS key applied (checksums added)");
                var st0 = eng.Status();
                Assert.True(st0["biss"] != null && (string)st0["biss"]["id"] == "k1", "status: the BISS key in use is reported with its id");
                string bs0 = (string)st0["biss"]["state"];
                Assert.True(eng.Csa.Loaded ? bs0 == "waiting" || bs0 == "checking" : bs0 == "nocsa", "status: a set key is not reported as verified (" + bs0 + ")");
                Assert.True((string)st0["program"]["state"] != "descrambled", "status: no 'descrambled' before the check");
                // keys changed in the interface while the program plays: new key without a new program request
                eng.SetProgramKey("AABBCC112233", "k2", "Other", 101);
                Assert.Equal(CsaDescrambler.Hex(new byte[] { 0xAA, 0xBB, 0xCC, 0x31, 0x11, 0x22, 0x33, 0x66 }), eng.Csa.EvenHex, "programKey: new key used");
                Assert.True((string)eng.Status()["biss"]["id"] == "k2", "programKey: new key id reported");
                eng.SetProgramKey("AABBCC112233", "k3", "Wrong program", 999);
                Assert.True((string)eng.Status()["biss"]["id"] == "k2", "programKey for another program ignored");
                eng.SetProgramKey("00112233445566778899AABBCCDDEEFF", "k4", "Aes", 101);
                Assert.True((string)eng.Status()["biss"]["state"] == "invalid" && eng.Csa.EvenHex == "--", "BISS2 key refused by the engine, previous BISS key removed");
                eng.SetProgramKey("112233445566", "k1", "Test key", 101);
                Assert.Equal(TestBiss(), eng.Csa.EvenHex, "programKey: key back");

                int ccPat = 0, ccPmt = 0, ccV = 0, ccO = 0;
                // PAT and PMT repeat in a real stream: the PMT PID is only known after the PAT, so the PMT is read
                // from the next repetition (as on air, every ~100 ms)
                for (int rep = 0; rep < 3; rep++)
                {
                    var pk = new List<byte[]>();
                    TsGen.Packetize(0, TsGen.Pat(carrier), ref ccPat, pk);
                    TsGen.Packetize(sv.PmtPid, TsGen.PmtWithCa(sv, 0x0B00, 0x1BC1), ref ccPmt, pk);
                    Push(eng.Router, pk);
                }
                Assert.True(World.WaitUntil(() => eng.ProgramActive, 3000), "PMT found through the PAT: program output active");
                var ch = eng.CurrentChannel;
                Assert.Equal(sv.PmtPid, ch.PmtPid, "PMT PID from the PAT");
                Assert.Equal(sv.VideoPid, ch.VideoPid, "video PID from the PMT");
                Assert.True(ch.Ca.Count == 1 && ch.Ca[0].CaSystemId == 0x0B00 && ch.Ca[0].EcmPid == 0x1BC1, "CA descriptor (CAID 0B00, ECM 0x1BC1) from the PMT");

                lock (output) output.Clear();
                var mix = new List<byte[]>();
                for (int i = 0; i < 20; i++) { mix.Add(TsGen.Payload(sv.VideoPid, ref ccV)); mix.Add(TsGen.Payload(other.VideoPid, ref ccO)); }
                Push(eng.Router, mix);
                List<int> pids;
                lock (output) pids = output.Select(p => ((p[1] & 0x1F) << 8) | p[2]).ToList();
                Assert.Equal(20, pids.Count(p => p == sv.VideoPid), "all packets of the program are sent");
                Assert.Equal(0, pids.Count(p => p == other.VideoPid), "packets of other programs are not sent");

                var st = eng.Status();
                Assert.True(st["program"] != null && (int)st["program"]["sid"] == 101, "status: current program");
                Assert.True(((string)st["program"]["ca"]).Contains("0B00/0x1BC1"), "status: CA list (" + (string)st["program"]["ca"] + ")");

                if (havePlugin)
                {
                    var pl = eng.MdApi.Plugins.FirstOrDefault(p => p.FileName == "mdtest_e.dll");
                    Assert.True(pl != null && pl.State == PluginState.Running, "plugin running in the engine (" + (pl != null ? pl.Status : "missing") + ")");
                    IntPtr mod = LoadLibraryW(dll);
                    var lastSid = Probe<IntFn>(mod, "Test_LastSid");
                    var changes = Probe<IntFn>(mod, "Test_ChannelChanges");
                    Assert.True(World.WaitUntil(() => changes() >= 1 && lastSid() == 101, 5000), "On_Channel_Change with SID 101 (got " + lastSid() + ")");
                    var plugins = (JsonArray)st["plugins"];
                    Assert.True(plugins.Any(p => (string)p["file"] == "mdtest_e.dll"), "status lists the plugin");
                    // the program change closes the plugin's filters and notifies again
                    eng.SetProgram(new ProgramRequest { Sid = 102, Name = "Sim 102", FreqMHz = 11362, Pol = "H", SymbolRate = 22000 });
                    int ccPmt2 = 0;
                    for (int rep = 0; rep < 3; rep++)
                    {
                        var pk2 = new List<byte[]>();
                        TsGen.Packetize(0, TsGen.Pat(carrier), ref ccPat, pk2);
                        TsGen.Packetize(other.PmtPid, TsGen.Pmt(other), ref ccPmt2, pk2);
                        Push(eng.Router, pk2);
                    }
                    Assert.True(World.WaitUntil(() => lastSid() == 102, 5000), "On_Channel_Change after the program change (got " + lastSid() + ")");
                    Assert.Equal("--", eng.Csa.EvenHex, "keys of the previous channel cleared");
                }
                else Program.Out("          (native test plugin not available: plugin part skipped)");

                eng.StopProgram();
                Assert.True(!eng.ProgramActive, "after stop the whole transponder is sent again");
            }
            finally { eng.Dispose(); }
            Assert.True(File.Exists(settings), "plugin settings saved");
        }

        private static string TestBiss()
        {
            return CsaDescrambler.Hex(new byte[] { 0x11, 0x22, 0x33, 0x66, 0x44, 0x55, 0x66, 0xFF });
        }
    }
}
