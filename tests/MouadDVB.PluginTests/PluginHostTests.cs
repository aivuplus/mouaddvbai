using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Threading;
using MouadDVB.Plugins;

namespace MouadDVB.PluginTests
{
    public static class World
    {
        public static SimCarrier Carrier(int mhz, Polarization pol, int sr, int tsid, params int[] sids)
        {
            var c = new SimCarrier { FrequencyKHz = mhz * 1000, Pol = pol, SymbolRate = sr, Tsid = tsid };
            foreach (int sid in sids)
                c.Services.Add(new SimService
                {
                    Sid = sid,
                    Name = "Sim " + sid,
                    PmtPid = 0x100 + (sid % 200) * 4,
                    VideoPid = sid % 10 == 9 ? 0 : 0x1000 + sid,
                    AudioPid = 0x1800 + sid,
                    ServiceType = sid % 10 == 9 ? 2 : 1
                });
            return c;
        }

        public static List<Channel> Channels()
        {
            var c = Carrier(11362, Polarization.H, 22000, 1101, 101, 102);
            var list = new List<Channel>();
            foreach (var sv in c.Services)
                list.Add(new Channel
                {
                    Name = sv.Name, SatPosition = 192, FrequencyKHz = c.FrequencyKHz, Pol = c.Pol, SymbolRate = c.SymbolRate,
                    Tsid = c.Tsid, Onid = 1, Sid = sv.Sid, PmtPid = sv.PmtPid, VideoPid = sv.VideoPid, PcrPid = sv.VideoPid > 0 ? sv.VideoPid : sv.AudioPid,
                    Audio = new List<AudioStream> { new AudioStream { Pid = sv.AudioPid } }, ServiceType = sv.ServiceType, Number = list.Count + 1
                });
            return list;
        }

        public static bool WaitUntil(Func<bool> cond, int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                if (cond()) return true;
                Thread.Sleep(25);
            }
            return cond();
        }
    }

    public static partial class TestCases
    {
        private static void CleanFolder(string dir)
        {
            try { foreach (var f in Directory.GetFiles(dir)) File.Delete(f); } catch { }
        }

        private static unsafe void Push(TsRouter r, List<byte[]> packets)
        {
            var buf = new byte[packets.Count * 188];
            for (int i = 0; i < packets.Count; i++) Buffer.BlockCopy(packets[i], 0, buf, i * 188, 188);
            fixed (byte* p = buf) r.Push((IntPtr)p, buf.Length);
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int IntFn();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void BlockFn(int ms);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int SetProgFn(int sid, uint freqKHz, int volt, int ecm);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int IntIntFn(int v);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr LoadLibraryW(string file);
        [DllImport("kernel32.dll")] private static extern int GetCurrentThreadId();
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] private static extern IntPtr GetProcAddress(IntPtr h, string name);

        private sealed class FakeApp : IMdApiApplication
        {
            public Channel Current;
            public int RequestedNumber;
            public TsRouter RouterObj = new TsRouter();
            public CsaDescrambler CsaObj = new CsaDescrambler();
            public AppSettings SettingsObj = new AppSettings { PluginsEnabled = true };
            public List<Channel> Channels = World.Channels();
            public Channel CurrentChannel { get { return Current; } }
            public int CurrentDiseqcPort { get { return 1; } }
            public TsRouter Router { get { return RouterObj; } }
            public CsaDescrambler Csa { get { return CsaObj; } }
            public AppSettings Settings { get { return SettingsObj; } }
            public void RequestChannelNumber(int number) { RequestedNumber = number; }
            public void RequestCatScan() { }
            public void RequestSaveChannels() { }
            public Channel FindChannel(int sid, int frequencyKHz, Polarization? pol)
            {
                return Channels.FirstOrDefault(c => c.Sid == sid && Math.Abs(c.FrequencyKHz - frequencyKHz) <= 3000 && (pol == null || c.Pol == pol.Value));
            }
        }

        private sealed class CaptureSink : IProgramSink
        {
            public volatile byte[] Last;
            public void OnProgramData(byte[] data, int offset, int length)
            {
                var c = new byte[length];
                Buffer.BlockCopy(data, offset, c, 0, length);
                Last = c;
            }
        }

        private static T Probe<T>(IntPtr module, string name) where T : class
        {
            IntPtr p = GetProcAddress(module, name);
            if (p == IntPtr.Zero) throw new TestFailure("test plugin export " + name + " missing");
            return Marshal.GetDelegateForFunctionPointer(p, typeof(T)) as T;
        }

        private const int HangMs = MdApiHost.HangTimeoutMs + 1500;


        public static void Plugins()
        {
            if (string.IsNullOrEmpty(Program.Plugin32) || !File.Exists(Program.Plugin32))
                throw new TestSkipped("native test plugin not available (built by CI with MSVC: --plugin mdtest.dll)");
            CleanFolder(AppPaths.Plugins);
            string dll = Path.Combine(AppPaths.Plugins, "mdtest.dll");
            File.Copy(Program.Plugin32, dll, true);
            bool has64 = !string.IsNullOrEmpty(Program.Plugin64) && File.Exists(Program.Plugin64);
            if (has64) File.Copy(Program.Plugin64, Path.Combine(AppPaths.Plugins, "mdtest64.dll"), true);

            var app = new FakeApp();
            app.Current = app.Channels.First(c => c.Sid == 101);
            var host = new MdApiHost(app);
            try
            {
                var sw = Stopwatch.StartNew();
                host.LoadPlugins();
                long callMs = sw.ElapsedMilliseconds;
                Assert.True(callMs < 1500, "LoadPlugins returns at once (took " + callMs + " ms) - the UI is never blocked");
                Assert.True(World.WaitUntil(() => !host.Loading, 15000), "plugins loaded in the background");

                var pl = host.Plugins.FirstOrDefault(p => p.FileName == "mdtest.dll");
                Assert.True(pl != null, "32-bit plugin listed");
                Assert.Equal(PluginState.Running, pl.State, "32-bit plugin state (" + pl.Status + ")");
                Assert.Equal("MD-API Test Plugin", pl.Name, "name from On_Send_Dll_ID_Name");
                Assert.Equal("Ctrl+T", pl.HotKey, "hotkey from On_Start");
                if (has64)
                {
                    var p64 = host.Plugins.FirstOrDefault(p => p.FileName == "mdtest64.dll");
                    Assert.True(p64 != null && p64.State == PluginState.Incompatible && !p64.Started, "64-bit plugin refused with a clear status (" + (p64 != null ? p64.Status : "missing") + ")");
                }

                IntPtr mod = LoadLibraryW(dll);   // same module as loaded by the host
                var started = Probe<IntFn>(mod, "Test_Started");
                var versionOk = Probe<IntFn>(mod, "Test_VersionOk");
                var changes = Probe<IntFn>(mod, "Test_ChannelChanges");
                var lastSid = Probe<IntFn>(mod, "Test_LastSid");
                var filterOk = Probe<IntFn>(mod, "Test_FilterOk");
                var sections = Probe<IntFn>(mod, "Test_Sections");
                var exits = Probe<IntFn>(mod, "Test_Exits");
                var block = Probe<BlockFn>(mod, "Test_BlockNextCallback");
                var setProg = Probe<SetProgFn>(mod, "Test_SetProgramm");
                var scanTp = Probe<IntFn>(mod, "Test_ScanCurrentTp");
                var tsPackets = Probe<IntFn>(mod, "Test_TsPackets");
                var startTs = Probe<IntIntFn>(mod, "Test_StartTsFilter");
                var restartPat = Probe<IntFn>(mod, "Test_RestartPatFilter");
                var stopFilter = Probe<IntIntFn>(mod, "Test_StopFilter");
                var lastLength = Probe<IntFn>(mod, "Test_LastLength");
                var badChunks = Probe<IntFn>(mod, "Test_BadChunks");
                var cbThread = Probe<IntFn>(mod, "Test_CallbackThread");

                Assert.Equal(1, started(), "On_Start called once");
                Assert.Equal(1, versionOk(), "MDAPI_GET_VERSION answered");
                Assert.True(World.WaitUntil(() => changes() >= 1, 5000), "On_Channel_Change called for the current channel");
                Assert.Equal(101, lastSid(), "TProgramm82 SID passed to the plugin");
                Assert.Equal(1, filterOk(), "MDAPI_START_FILTER accepted with a running id");

                // AltDVB delivery (default): raw 184-byte payload chunks, synchronously on the capture thread
                var carrier = World.Carrier(11362, Polarization.H, 22000, 1101, 101, 102);
                var pk = new List<byte[]>();
                int cc = 0;
                for (int i = 0; i < 5; i++) TsGen.Packetize(0, TsGen.Pat(carrier), ref cc, pk);
                Push(app.Router, pk);
                Assert.True(sections() >= 5, "PAT payload chunks delivered synchronously, before Push returned (" + sections() + ")");
                Assert.Equal(184, lastLength(), "section filter gets the raw 184-byte payload per packet (AltDVB)");
                Assert.Equal(0, badChunks(), "no chunk of another size / without pointer field");
                Assert.Equal(GetCurrentThreadId(), cbThread(), "callback ran on the capture (pushing) thread, like AltDVB");
                Assert.True(pl.CallbackCount >= 5 && pl.CallbackMaxMs >= 0, "callback durations measured (" + pl.CallbackCount + " calls, avg " + pl.CallbackAvgUs.ToString("0") + " us)");

                // 368-byte chunks (AltDVB option): two packets per call
                app.Settings.MdApiSectionChunk = 368;
                Assert.True(restartPat() != 0, "PAT filter restarted with 368-byte chunks");
                int s0 = sections();
                Push(app.Router, pk);
                Assert.Equal(368, lastLength(), "368-byte chunks");
                Assert.True(sections() > s0, "PAT found in 368-byte chunks");
                app.Settings.MdApiSectionChunk = 184;
                Assert.True(restartPat() != 0, "PAT filter back to 184-byte chunks");

                // a synchronous callback that hangs is detected and reported (the capture thread waits, as in AltDVB)
                block(HangMs);
                var pusher = new Thread(() => Push(app.Router, pk)) { IsBackground = true, Name = "test capture thread" };
                pusher.Start();
                Assert.True(World.WaitUntil(() => pl.State == PluginState.NotResponding, MdApiHost.HangTimeoutMs + 3000), "hung synchronous callback reported as not responding (" + pl.Status + ")");
                Assert.True(pusher.Join(HangMs + 3000), "capture thread continues after the callback returned");
                Assert.True(World.WaitUntil(() => pl.State == PluginState.Running, 4000), "plugin back to running after its synchronous callback returned (" + pl.Status + ")");

                // isolation mode (setting): section callbacks on the plugin's own thread - a hung plugin cannot stop the stream
                app.Settings.MdApiCallbackThread = 1;
                Assert.True(restartPat() != 0, "PAT filter restarted in isolation mode");
                block(7000);
                Push(app.Router, pk);                         // this delivery blocks inside the plugin for 7 s
                long worst = 0;
                var t0 = Stopwatch.StartNew();
                while (t0.ElapsedMilliseconds < 6500)
                {
                    var one = Stopwatch.StartNew();
                    Push(app.Router, pk);
                    worst = Math.Max(worst, one.ElapsedMilliseconds);
                    Thread.Sleep(50);
                }
                Assert.True(worst < 200, "isolation mode: TS delivery never blocked by the plugin (worst push " + worst + " ms)");
                Assert.Equal(PluginState.NotResponding, pl.State, "blocked plugin reported as not responding (" + pl.Status + ")");
                Assert.True(World.WaitUntil(() => pl.State == PluginState.Running, 6000), "plugin back to running after its callback returned (" + pl.Status + ")");
                Assert.True(World.WaitUntil(() => cbThread() != GetCurrentThreadId(), 3000), "isolation mode: callback on the plugin thread");
                app.Settings.MdApiCallbackThread = 0;
                Assert.True(restartPat() != 0, "PAT filter back to synchronous delivery");

                // TS filter: called synchronously, the plugin's in-place change reaches the program stream (descrambler plugins)
                int tsId = startTs(0x200);
                Assert.True(tsId != 0, "TS filter accepted");
                Assert.Equal(2, tsId >> 16, "running id carries the filter id (AltDVB layout)");
                var sink = new CaptureSink();
                app.Router.SetProgramPids(new[] { 0x200 });
                app.Router.AddProgramSink(sink);
                var scr = new List<byte[]>();
                int ccs = 0;
                for (int i = 0; i < 20; i++) { var pkt = TsGen.Payload(0x200, ref ccs); pkt[3] |= 0xC0; pkt[4] = 0x11; scr.Add(pkt); }
                Push(app.Router, scr);
                Assert.Equal(20, tsPackets(), "TS packets seen by the plugin");
                byte[] outData = sink.Last;
                Assert.True(outData != null && outData.Length >= 188, "program stream produced");
                Assert.True((outData[3] & 0xC0) == 0 && outData[4] == 0xAB, "the plugin's change is in the program stream (scrambling bits " + (outData[3] >> 6) + ", byte4 0x" + outData[4].ToString("X2") + ")");
                Assert.Equal(1, stopFilter(tsId), "STOP_FILTER with the running id");
                Assert.Equal(0, stopFilter(tsId), "a stopped filter cannot be stopped twice");

                // the same filter id started again replaces the old filter (AltDVB) instead of piling up
                int before = pl.FilterCount;
                Assert.True(restartPat() != 0 && restartPat() != 0, "PAT filter restarted twice");
                Assert.Equal(before, pl.FilterCount, "filter count unchanged after restarting the same filter id");

                // SET_PROGRAMM as AltDVB: updates the current channel (ECM choice), never re-tunes
                Assert.Equal(1, setProg(101, 11362000, 0x12, 0x1FFF), "SET_PROGRAMM for the current channel");
                Assert.Equal(0, app.RequestedNumber, "SET_PROGRAMM did not switch channels");
                Assert.Equal(0, setProg(999, 11000000, 0x12, 0), "SET_PROGRAMM for another SID is refused");
                Assert.Equal(0, scanTp(), "unsupported request answered 0 (no fake success)");

                // DVB_COMMAND: the control word arrives as 16-bit words (bytes of each pair swapped), as AltDVB reads it
                var sendCw = Probe<IntIntFn>(mod, "Test_SendCw");
                sendCw(0);
                sendCw(1);
                string expected = CsaDescrambler.Hex(new byte[] { 0x11, 0x22, 0x33, 0x66, 0x44, 0x55, 0x66, 0xFF });
                Assert.Equal(expected, app.Csa.EvenHex, "even control word in the right byte order");
                Assert.Equal(expected, app.Csa.OddHex, "odd control word in the right byte order");

                host.Dispose();
                host = null;
                Assert.Equal(1, exits(), "On_Exit called on shutdown");
            }
            finally { if (host != null) host.Dispose(); }
        }

        // ================================================================== 7b: diagnostic plugin (tools\MdApiDiag), repeated

        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool FreeLibrary(IntPtr h);

        /// <summary>
        /// Loads the shipped diagnostic plugin MdApiDiag.dll (built by CI) in the real host, feeds PAT / SDT / PMT
        /// packets and reads the plugin's own verdict (Diag_Result) - 3 complete load / run / shutdown cycles.
        /// </summary>
        public static void DiagPlugin()
        {
            if (string.IsNullOrEmpty(Program.Diag) || !File.Exists(Program.Diag))
                throw new TestSkipped("MdApiDiag.dll not available (built by CI with MSVC: --diag MdApiDiag.dll)");
            for (int cycle = 1; cycle <= 3; cycle++)
            {
                CleanFolder(AppPaths.Plugins);
                string dll = Path.Combine(AppPaths.Plugins, "MdApiDiag.dll");
                File.Copy(Program.Diag, dll, true);
                string logFile = Path.Combine(AppPaths.Plugins, "MdApiDiag.log");
                var app = new FakeApp();
                app.Current = app.Channels.First(c => c.Sid == 101);
                var host = new MdApiHost(app);
                IntPtr mod = IntPtr.Zero;
                try
                {
                    host.LoadPlugins();
                    Assert.True(World.WaitUntil(() => !host.Loading, 15000), "cycle " + cycle + ": plugins loaded");
                    var pl = host.Plugins.FirstOrDefault(p => p.FileName == "MdApiDiag.dll");
                    Assert.True(pl != null && pl.State == PluginState.Running, "cycle " + cycle + ": diagnostic plugin running (" + (pl != null ? pl.Status : "missing") + ")");
                    mod = LoadLibraryW(dll);
                    var result = Probe<IntFn>(mod, "Diag_Result");
                    Assert.True(World.WaitUntil(() => pl.FilterCount >= 3, 5000), "cycle " + cycle + ": the plugin registered its 3 filters (" + pl.FilterCount + ")");

                    var carrier = World.Carrier(11362, Polarization.H, 22000, 1101, 101, 102);
                    var svc = carrier.Services.First(x => x.Sid == 101);
                    svc.PmtPid = app.Current.PmtPid;
                    int ccPat = 0, ccSdt = 0, ccPmt = 0;
                    const int want = 0xFF;                   // checks 1..8 passed
                    var sw = Stopwatch.StartNew();
                    while (sw.ElapsedMilliseconds < 15000 && (result() & want) != want && (result() >> 16) == 0)
                    {
                        var pk = new List<byte[]>();
                        TsGen.Packetize(0x00, TsGen.Pat(carrier), ref ccPat, pk);
                        TsGen.Packetize(0x11, TsGen.Sdt(carrier), ref ccSdt, pk);
                        TsGen.Packetize(svc.PmtPid, TsGen.Pmt(svc), ref ccPmt, pk);
                        Push(app.Router, pk);
                        Thread.Sleep(40);
                    }
                    int r = result();
                    Assert.True((r >> 16) == 0, "cycle " + cycle + ": no check failed (failed mask 0x" + (r >> 16).ToString("X") + ") - see " + logFile);
                    Assert.Equal(want, r & want, "cycle " + cycle + ": checks 1-8 passed (mask)");

                    host.Dispose();
                    host = null;
                    r = result();
                    Assert.True((r & 0x100) != 0 && (r >> 16) == 0, "cycle " + cycle + ": shutdown check passed (0x" + r.ToString("X") + ")");
                }
                finally
                {
                    if (host != null) host.Dispose();
                    if (mod != IntPtr.Zero) FreeLibrary(mod);   // last reference: the DLL unloads and writes its summary
                }
                string log = File.Exists(logFile) ? File.ReadAllText(logFile) : "";
                Assert.True(log.Contains("summary:") && log.Contains("unloaded"), "cycle " + cycle + ": diagnostic log written and DLL unloaded");
                Assert.True(!log.Contains("AFTER On_Exit"), "cycle " + cycle + ": no callback after On_Exit");
                Program.Out("          cycle " + cycle + ": all 9 checks passed");
            }
        }

    }
}
