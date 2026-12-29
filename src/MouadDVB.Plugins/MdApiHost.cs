using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace MouadDVB.Plugins
{
    /// <summary>Callbacks the MD-API host needs from the application.</summary>
    public interface IMdApiApplication
    {
        Channel CurrentChannel { get; }
        int CurrentDiseqcPort { get; }
        TsRouter Router { get; }
        CsaDescrambler Csa { get; }
        AppSettings Settings { get; }
        void RequestChannelNumber(int number);
        void RequestCatScan();
        void RequestSaveChannels();
        /// <summary>Finds a stored channel by service id and frequency (kHz, ±3 MHz); pol null = any. Null when not found.</summary>
        Channel FindChannel(int sid, int frequencyKHz, Polarization? pol);
    }

    /// <summary>Plugin life-cycle state (shown in the plugin list).</summary>
    public enum PluginState { Found, Disabled, Incompatible, LoadFailed, Loaded, Running, StartFailed, NotResponding, Stopped }

    public sealed class MdPlugin
    {
        public string File;
        public string FileName { get { return Path.GetFileName(File); } }
        public string Name = "";
        public int DllId;
        public bool Enabled = true;
        public bool Started;
        public PluginState State = PluginState.Found;
        /// <summary>Human readable state + reason, e.g. "Load failed: missing dependency DLL (error 126)".</summary>
        public string Status = "";
        public string Architecture = "";
        public int StartResult;
        public int FilterCount;
        public long SectionsDelivered;
        public long PacketsDelivered;
        public long DroppedItems;
        public IntPtr Module;
        public string HotKey = "";

        /// <summary>Name of the plugin call currently running (host thread or filter thread), null when idle.</summary>
        internal volatile string BusyCall;
        internal long BusySinceTicks;
        internal bool HangReported;
        internal PluginState StateBeforeHang;
        internal string StatusBeforeHang;

        internal MdPluginExports X = new MdPluginExports();
        internal IntPtr HotKeyBuf, VersionBuf, ReturnBuf;
        internal FilterDispatcher Dispatcher;
        /// <summary>The plugin's own window (like AltDVB: one window per plugin, so requests are attributed to their sender).</summary>
        internal NativeWindow Window;
        /// <summary>Stopwatch timestamp while a TS-filter callback runs on the capture thread (0 = idle).</summary>
        internal long SyncBusySince;
        internal int SyncBusyPid;

        // callback duration statistics (Stopwatch ticks)
        public long CallbackCount;
        public long CallbackTicksTotal;
        public long CallbackTicksMax;
        public long SlowCallbacks;
        private long _lastSlowLog;

        /// <summary>A callback slower than this is counted (and logged at most every 5 s): it delays every other filter and the picture.</summary>
        public const int SlowCallbackMs = 20;

        public double CallbackAvgUs { get { long n = Interlocked.Read(ref CallbackCount); return n == 0 ? 0 : Interlocked.Read(ref CallbackTicksTotal) * 1e6 / Stopwatch.Frequency / n; } }
        public double CallbackMaxMs { get { return Interlocked.Read(ref CallbackTicksMax) * 1000.0 / Stopwatch.Frequency; } }

        internal void RecordCallback(long ticks, int pid)
        {
            Interlocked.Increment(ref CallbackCount);
            Interlocked.Add(ref CallbackTicksTotal, ticks);
            long max;
            while (ticks > (max = Interlocked.Read(ref CallbackTicksMax)) && Interlocked.CompareExchange(ref CallbackTicksMax, ticks, max) != max) { }
            double ms = ticks * 1000.0 / Stopwatch.Frequency;
            if (ms < SlowCallbackMs) return;
            long n = Interlocked.Increment(ref SlowCallbacks);
            long now = Environment.TickCount;
            if (now - Interlocked.Read(ref _lastSlowLog) < 5000) return;
            Interlocked.Exchange(ref _lastSlowLog, now);
            Log.Warn("MD-API", FileName + ": slow filter callback " + ms.ToString("0.0") + " ms (PID 0x" + pid.ToString("X4") + ", " + n + " slow call(s) so far, avg " + CallbackAvgUs.ToString("0") + " us)");
        }

        internal void SetState(PluginState s, string text)
        {
            State = s;
            Status = text;
        }
    }

    internal sealed class MdPluginExports
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void OnStartFn(IntPtr hInst, IntPtr hWnd, int logSet, int dllId, IntPtr hotKey, IntPtr apiVersion, IntPtr keepRunning);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void OnExitFn(IntPtr hInst, IntPtr hWnd, int logSet);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void OnChannelChangeFn(TProgramm82 programm);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void OnSendNameFn(IntPtr name);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void OnFilterCloseFn(int filterOffset);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void OnMenuSelectFn(int menuId);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void OnHotKeyFn();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void OnOsdKeyFn(int key);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void OnRecPlayFn(int mode);

        public OnStartFn OnStart;
        public OnExitFn OnExit;
        public OnChannelChangeFn OnChannelChange;
        public OnSendNameFn OnSendName;
        public OnFilterCloseFn OnFilterClose;
        public OnMenuSelectFn OnMenuSelect;
        public OnHotKeyFn OnHotKey;
        public OnOsdKeyFn OnOsdKey;
        public OnRecPlayFn OnRecPlay;
    }

    /// <summary>
    /// A filter started by a plugin (MDAPI_START_FILTER).
    /// Packets arrive on the capture thread; they are only copied there and handed to the plugin's own
    /// <see cref="FilterDispatcher"/> thread, so a slow or blocked plugin can never stall the transport stream.
    /// </summary>
    internal sealed unsafe class MdFilter : IPacketSink
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void IrqFn(int filterId, int length, IntPtr data);

        public int Slot;
        public int DllId;
        public int FilterId;
        public int Pid;
        public bool TsMode;
        public string Name = "";
        public int RunningId;
        public IrqFn Callback;
        public MdPlugin Plugin;
        public volatile bool Active = true;

        /// <summary>Timing diagnostic: set once, when the first packet of this PID is handed to the plugin.</summary>
        private int _firstFed;

        /// <summary>Bytes per TS-mode callback: 188 (whole packet, AltDVB) or 184 (payload after the 4-byte header).</summary>
        public int TsPacketSize = 188;
        /// <summary>
        /// Section-mode filters (PID without 0x8000) get the RAW payload of every packet of the PID (bytes 4..187),
        /// accumulated to this many bytes per call - exactly like AltDVB 2.4 (184 by default, or 368 / 920).
        /// The plugin re-assembles the sections itself (mdvbapi: "Using 184 bytes analyser").
        /// </summary>
        public int ChunkSize = 184;
        /// <summary>true = callbacks on the capture thread, synchronously (AltDVB); false = on the plugin's own thread.</summary>
        public bool Synchronous = true;

        private readonly byte[] _chunk = new byte[920];
        private int _chunkLen;

        /// <summary>
        /// Capture thread. In AltDVB mode every callback (TS and section filters, all plugins) runs here, on one thread,
        /// synchronously - plugins rely on that (single-producer queues, in-place changes of TS packets before the
        /// program stream is built). Packets with the transport error flag are not delivered (as in AltDVB).
        /// </summary>
        [HandleProcessCorruptedStateExceptions, SecurityCritical]
        public void OnPacket(byte* packet)
        {
            if (!Active || (packet[1] & 0x80) != 0) return;
            if (System.Threading.Interlocked.Exchange(ref _firstFed, 1) == 0)
            {
                long ch = MdApiHost.ChChangeMs;
                Log.Info("MD-API", Plugin.Name + ": first data on filter #" + FilterId + " PID 0x" + Pid.ToString("X4") +
                                   (ch > 0 ? " at +" + (System.Environment.TickCount64 - ch) + " ms after channel change" : ""));
            }
            if (TsMode)
            {
                // TS filters are always synchronous: the plugin may change the packet in place
                if (TsPacketSize == 184) CallSync(184, packet + 4);
                else CallSync(188, packet);
                Interlocked.Increment(ref Plugin.PacketsDelivered);
                return;
            }
            // section mode: raw payload chunks (bytes 4..187 of each packet), as AltDVB delivers them
            for (int i = 4; i < 188; i++) _chunk[_chunkLen++] = packet[i];
            if (_chunkLen < ChunkSize) return;
            int len = _chunkLen;
            _chunkLen = 0;
            if (Synchronous)
            {
                fixed (byte* p = _chunk) CallSync(len, p);
                Interlocked.Increment(ref Plugin.SectionsDelivered);
            }
            else
            {
                var copy = new byte[len];
                Buffer.BlockCopy(_chunk, 0, copy, 0, len);
                Plugin.Dispatcher.Enqueue(this, copy, len);
            }
        }

        /// <summary>Calls the plugin's IRQ on the capture thread, with hang detection and duration statistics.</summary>
        [HandleProcessCorruptedStateExceptions, SecurityCritical]
        private void CallSync(int length, byte* data)
        {
            long t0 = Stopwatch.GetTimestamp();
            Interlocked.Exchange(ref Plugin.SyncBusySince, t0);
            Plugin.SyncBusyPid = Pid;
            try { Callback(FilterId, length, (IntPtr)data); }
            catch (Exception ex) { Fault(ex); }
            finally
            {
                Interlocked.Exchange(ref Plugin.SyncBusySince, 0);
                Plugin.RecordCallback(Stopwatch.GetTimestamp() - t0, Pid);
            }
        }

        /// <summary>Plugin filter thread: calls the plugin's IRQ callback.</summary>
        [HandleProcessCorruptedStateExceptions, SecurityCritical]
        public void Deliver(byte[] data, int length)
        {
            if (!Active) return;
            long t0 = Stopwatch.GetTimestamp();
            fixed (byte* p = data)
            {
                try { Callback(FilterId, length, (IntPtr)p); }
                catch (Exception ex) { Fault(ex); return; }
            }
            Plugin.RecordCallback(Stopwatch.GetTimestamp() - t0, Pid);
            Interlocked.Increment(ref Plugin.SectionsDelivered);
        }

        private void Fault(Exception ex)
        {
            Active = false;
            Log.Error("MD-API", Plugin.FileName + " filter " + FilterId + " (PID 0x" + Pid.ToString("X4") + ") crashed - filter disabled", ex);
        }
    }

    /// <summary>One delivery thread per plugin, with a bounded queue (data is dropped, never blocked, when the plugin is too slow).</summary>
    internal sealed class FilterDispatcher : IDisposable
    {
        private struct Item { public MdFilter Filter; public byte[] Data; public int Length; }

        private const int MaxQueuedBytes = 16 * 1024 * 1024;
        private readonly MdPlugin _plugin;
        private readonly Queue<Item> _queue = new Queue<Item>();
        private readonly object _sync = new object();
        private readonly Thread _thread;
        private int _queuedBytes;
        private bool _stop;
        private long _dropped;

        public FilterDispatcher(MdPlugin plugin)
        {
            _plugin = plugin;
            _thread = new Thread(Run) { IsBackground = true, Name = "MD-API filters: " + plugin.FileName };
            _thread.Start();
        }

        public void Enqueue(MdFilter f, byte[] data, int length)
        {
            lock (_sync)
            {
                if (_stop) return;
                if (_queuedBytes + length > MaxQueuedBytes)
                {
                    _dropped++;
                    _plugin.DroppedItems = _dropped;
                    if (_dropped == 1 || _dropped % 10000 == 0)
                        Log.Warn("MD-API", _plugin.FileName + ": plugin is not consuming its filter data - " + _dropped + " item(s) dropped");
                    return;
                }
                _queue.Enqueue(new Item { Filter = f, Data = data, Length = length });
                _queuedBytes += length;
                if (_queue.Count == 1) Monitor.Pulse(_sync);
            }
        }

        private void Run()
        {
            while (true)
            {
                Item it;
                lock (_sync)
                {
                    while (_queue.Count == 0 && !_stop) Monitor.Wait(_sync, 500);
                    if (_stop) return;
                    it = _queue.Dequeue();
                    _queuedBytes -= it.Length;
                }
                if (!it.Filter.Active) continue;
                lock (_plugin)
                {
                    _plugin.BusySinceTicks = Stopwatch.GetTimestamp();
                    _plugin.BusyCall = "filter callback (PID 0x" + it.Filter.Pid.ToString("X4") + ")";
                }
                try { it.Filter.Deliver(it.Data, it.Length); }
                catch (Exception ex) { Log.Error("MD-API", _plugin.FileName + ": filter delivery", ex); }
                finally { lock (_plugin) _plugin.BusyCall = null; }
            }
        }

        public void Dispose()
        {
            lock (_sync) { _stop = true; _queue.Clear(); _queuedBytes = 0; Monitor.PulseAll(_sync); }
            // never wait long: a plugin stuck in its callback must not block shutdown
            try { _thread.Join(500); } catch { }
        }
    }

    /// <summary>
    /// MD-API (MultiDec) plugin host for 32-bit AltDVB-style plugins.
    /// Runs its own window + message loop on a dedicated STA thread so that plugins calling
    /// SendMessage from any thread never deadlock the UI. Filter data is delivered on one thread per plugin.
    /// A watchdog reports plugins that stop responding.
    /// </summary>
    public sealed class MdApiHost : IDisposable
    {
        private const int MaxFilters = 100;
        private const int WM_INVOKE = 0x0400 + 0x7F0; // private, outside MD-API range (plugins use WM_USER exactly)
        /// <summary>A plugin call that has not returned after this time is reported as "not responding".</summary>
        public const int HangTimeoutMs = 5000;

        private readonly IMdApiApplication _app;
        private Thread _thread;
        private HostWindow _window;
        private readonly ManualResetEvent _ready = new ManualResetEvent(false);
        private readonly Queue<Action> _invokeQueue = new Queue<Action>();
        private readonly MdFilter[] _filters = new MdFilter[MaxFilters + 1];
        private readonly object _filterSync = new object();
        private readonly List<MdPlugin> _plugins = new List<MdPlugin>();
        private readonly object _pluginSync = new object();
        private int _unsupportedLogged;
        private System.Threading.Timer _watchdog;

        /// <summary>Timing diagnostics: ms (Environment.TickCount64) of the last channel change, and how many CWs after it have been logged.</summary>
        internal static long ChChangeMs;
        private int _cwLogCount;
        private volatile bool _loading;

        public event Action PluginsChanged;
        public IntPtr WindowHandle { get { var w = _window; return w != null ? w.Handle : IntPtr.Zero; } }
        public int ActiveFilterCount { get { lock (_filterSync) return _filters.Count(f => f != null); } }
        /// <summary>True while plugins are being loaded in the background.</summary>
        public bool Loading { get { return _loading; } }

        /// <summary>Snapshot of the plugin list (safe to enumerate from any thread).</summary>
        public List<MdPlugin> Plugins { get { lock (_pluginSync) return new List<MdPlugin>(_plugins); } }

        public MdApiHost(IMdApiApplication app)
        {
            _app = app;
            int size = Marshal.SizeOf(typeof(TProgramm82));
            if (size != TProgramm82.ExpectedSize)
                Log.Error("MD-API", "TProgramm82 size is " + size + " (expected " + TProgramm82.ExpectedSize + ")");
        }

        private void RaiseChanged()
        {
            var h = PluginsChanged; if (h != null) { try { h(); } catch (Exception ex) { Log.Error("MD-API", "PluginsChanged handler", ex); } }
        }

        // ------------------------------------------------------------ host thread

        public void Start()
        {
            if (_thread != null) return;
            _thread = new Thread(ThreadMain) { IsBackground = true, Name = "MD-API host" };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
            _ready.WaitOne(5000);
            _watchdog = new System.Threading.Timer(_ => Watchdog(), null, 1000, 1000);
        }

        private void ThreadMain()
        {
            try
            {
                _window = new HostWindow(this, null);
                _ready.Set();
                Application.Run();
            }
            catch (Exception ex)
            {
                Log.Error("MD-API", "Host thread ended", ex);
                _ready.Set();
            }
        }

        /// <summary>Runs an action on the plugin host thread (asynchronously).</summary>
        public void Post(Action a)
        {
            var w = _window;
            if (w == null) return;
            lock (_invokeQueue) _invokeQueue.Enqueue(a);
            PostMessage(w.Handle, WM_INVOKE, IntPtr.Zero, IntPtr.Zero);
        }

        /// <summary>Runs an action on the plugin host thread and waits (with timeout). Never used from the UI thread.</summary>
        public bool Send(Action a, int timeoutMs)
        {
            if (_window == null) return false;
            if (Thread.CurrentThread == _thread) { a(); return true; }
            var done = new ManualResetEvent(false);
            Post(() => { try { a(); } finally { done.Set(); } });
            return done.WaitOne(timeoutMs);
        }

        private void RunQueue()
        {
            while (true)
            {
                Action a;
                lock (_invokeQueue)
                {
                    if (_invokeQueue.Count == 0) return;
                    a = _invokeQueue.Dequeue();
                }
                try { a(); } catch (Exception ex) { Log.Error("MD-API", "Plugin call failed", ex); }
            }
        }

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        /// <summary>
        /// Hidden window on the host thread. The host's own window runs queued actions; every plugin gets its own
        /// window (passed to On_Start), so an MD-API request is always attributed to the plugin that sent it.
        /// </summary>
        private sealed class HostWindow : NativeWindow
        {
            private readonly MdApiHost _host;
            private readonly MdPlugin _plugin;
            public HostWindow(MdApiHost host, MdPlugin plugin)
            {
                _host = host;
                _plugin = plugin;
                CreateHandle(new CreateParams { Caption = plugin == null ? "YOURINADVB MD-API" : "MD-API " + plugin.FileName, ClassName = null, Style = 0, ExStyle = 0x80 /* WS_EX_TOOLWINDOW */ });
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == WM_INVOKE && _plugin == null) { _host.RunQueue(); m.Result = IntPtr.Zero; return; }
                if (m.Msg == MdApiConst.WM_USER)
                {
                    try { m.Result = (IntPtr)_host.HandleApi(_plugin, m.WParam.ToInt32(), m.LParam); }
                    catch (Exception ex) { Log.Error("MD-API", "Request " + MdApiConst.Name(m.WParam.ToInt32()), ex); m.Result = IntPtr.Zero; }
                    return;
                }
                base.WndProc(ref m);
            }
        }

        /// <summary>Runs a plugin entry point with busy tracking (for the watchdog) and timing logs.</summary>
        private void PluginCall(MdPlugin pl, string what, Action call)
        {
            lock (pl)
            {
                pl.BusySinceTicks = Stopwatch.GetTimestamp();
                pl.BusyCall = what;
            }
            var sw = Stopwatch.StartNew();
            try { call(); }
            finally
            {
                bool recovered;
                lock (pl)
                {
                    pl.BusyCall = null;
                    recovered = RestoreAfterHang(pl);
                }
                if (recovered)
                {
                    Log.Warn("MD-API", pl.FileName + ": " + what + " returned after " + sw.ElapsedMilliseconds + " ms - responding again");
                    RaiseChanged();
                }
                else if (sw.ElapsedMilliseconds > 1000)
                    Log.Warn("MD-API", pl.FileName + ": " + what + " took " + sw.ElapsedMilliseconds + " ms");
            }
        }

        /// <summary>Puts back the state a plugin had before it was reported "not responding". Caller holds lock(pl).</summary>
        private static bool RestoreAfterHang(MdPlugin pl)
        {
            if (!pl.HangReported) return false;
            pl.HangReported = false;
            pl.SetState(pl.StateBeforeHang, pl.StatusBeforeHang);
            return true;
        }

        /// <summary>
        /// Runs every second: reports a plugin call that has not returned for <see cref="HangTimeoutMs"/>, and reports the
        /// recovery once that call has returned (also for calls on the plugin's filter thread, which end without the host).
        /// </summary>
        private void Watchdog()
        {
            bool changed = false;
            foreach (var pl in Plugins)
            {
                string logHang = null, logBack = null;
                lock (pl)
                {
                    long now = Stopwatch.GetTimestamp();
                    string busy = pl.BusyCall;
                    long ms = busy == null ? 0 : (now - pl.BusySinceTicks) * 1000 / Stopwatch.Frequency;
                    long syncSince = Interlocked.Read(ref pl.SyncBusySince);
                    if (syncSince != 0)
                    {
                        long sms = (now - syncSince) * 1000 / Stopwatch.Frequency;
                        if (sms > ms) { ms = sms; busy = "filter callback on the capture thread (PID 0x" + pl.SyncBusyPid.ToString("X4") + ") - picture and other plugins wait for it, as in AltDVB"; }
                    }
                    if (pl.HangReported)
                    {
                        // the blocked call returned (no call running, or a newer one that is still young)
                        if (busy == null || ms < HangTimeoutMs)
                        {
                            string what = pl.Status;
                            RestoreAfterHang(pl);
                            logBack = pl.FileName + ": responding again (" + what + " has returned)";
                        }
                    }
                    else if (busy != null && ms >= HangTimeoutMs)
                    {
                        pl.HangReported = true;
                        pl.StateBeforeHang = pl.State;
                        pl.StatusBeforeHang = pl.Status;
                        pl.SetState(PluginState.NotResponding, "Not responding: " + busy);
                        logHang = pl.FileName + ": " + busy + " has not returned for " + (ms / 1000) + " s - the plugin is not responding" +
                                  (syncSince != 0 ? "" : " (the transport stream and the rest of the program keep running)");
                    }
                }
                if (logHang != null) { Log.Error("MD-API", logHang); changed = true; }
                if (logBack != null) { Log.Warn("MD-API", logBack); changed = true; }
            }
            if (changed) RaiseChanged();
        }

        // ------------------------------------------------------------ plugin loading

        /// <summary>
        /// Discovers and starts plugins in the background (the caller is never blocked).
        /// <see cref="PluginsChanged"/> is raised when done.
        /// </summary>
        public void LoadPlugins()
        {
            Start();
            CheckCrashGuard();   // synchronous, so the UI can report a crashed plugin right away
            _loading = true;
            Post(() =>
            {
                try { LoadPluginsOnThread(); }
                catch (Exception ex) { Log.Error("MD-API", "Plugin loading failed", ex); }
                finally { _loading = false; RaiseChanged(); }
            });
        }

        /// <summary>A plugin that crashed the program during the previous start is disabled automatically.</summary>
        private void CheckCrashGuard()
        {
            try
            {
                if (!File.Exists(GuardFile)) return;
                string bad = File.ReadAllText(GuardFile).Trim();
                File.Delete(GuardFile);
                if (bad.Length > 0 && !_app.Settings.DisabledPlugins.Contains(bad, StringComparer.OrdinalIgnoreCase))
                {
                    _app.Settings.DisabledPlugins.Add(bad);
                    CrashedPlugin = bad;
                    Log.Error("MD-API", "Plugin '" + bad + "' crashed the program during the last start - it has been disabled");
                }
            }
            catch { }
        }

        private void LoadPluginsOnThread()
        {
            var files = new List<string>();
            try
            {
                files.AddRange(Directory.GetFiles(AppPaths.Plugins, "*.dll"));
                foreach (var dir in Directory.GetDirectories(AppPaths.Plugins))
                    files.AddRange(Directory.GetFiles(dir, "*.dll"));
            }
            catch (Exception ex) { Log.Error("MD-API", "Cannot list plugins", ex); }
            Log.Info("MD-API", "Scanning " + AppPaths.Plugins + ": " + files.Count + " DLL file(s)");

            var disabled = new HashSet<string>(_app.Settings.DisabledPlugins, StringComparer.OrdinalIgnoreCase);
            int id;
            lock (_pluginSync) id = _plugins.Count;
            foreach (var f in files)
            {
                lock (_pluginSync)
                    if (_plugins.Any(p => string.Equals(p.File, f, StringComparison.OrdinalIgnoreCase))) continue;

                // inspect the file before loading it: architecture + MD-API exports
                var pe = PeInfo.Read(f);
                if (pe == null) { Log.Info("MD-API", Path.GetFileName(f) + ": not a valid DLL - skipped"); continue; }
                if (!pe.ExportsMdApi)
                {
                    // helper DLL of a plugin (dependency), FFDecsa, etc.
                    Log.Debug("MD-API", Path.GetFileName(f) + ": no On_Start export - not an MD-API plugin");
                    continue;
                }
                var pl = new MdPlugin { File = f, DllId = ++id, Name = Path.GetFileNameWithoutExtension(f), Architecture = pe.MachineText };
                lock (_pluginSync) _plugins.Add(pl);

                if (!pe.Is32Bit)
                {
                    pl.Enabled = false;
                    pl.SetState(PluginState.Incompatible, "Incompatible: " + pe.MachineText + " DLL, the YOURINADVB engine is 32-bit");
                    Log.Warn("MD-API", pl.FileName + ": " + pl.Status);
                    continue;
                }
                if (pe.IsManaged) Log.Warn("MD-API", pl.FileName + ": managed (.NET) DLL exporting On_Start - loading it as a native plugin");

                pl.Enabled = !disabled.Contains(pl.FileName);
                if (!pl.Enabled)
                {
                    // do not even load a disabled plugin (its DllMain may be the problem)
                    pl.SetState(PluginState.Disabled, "Disabled");
                    continue;
                }
                Guard(pl.FileName);
                bool ok = LoadModule(pl, pe);
                Unguard();
                if (!ok) continue;
                if (_app.Settings.PluginsEnabled) StartPlugin(pl);
                else pl.SetState(PluginState.Disabled, "Disabled (plugins are switched off in the settings)");
            }
            var all = Plugins;
            Log.Info("MD-API", all.Count + " MD-API plugin(s): " + all.Count(p => p.State == PluginState.Running) + " running, " +
                               all.Count(p => p.State == PluginState.LoadFailed || p.State == PluginState.StartFailed || p.State == PluginState.Incompatible) + " failed, " +
                               all.Count(p => p.State == PluginState.Disabled) + " disabled");
        }

        /// <summary>Name of a plugin that crashed during the previous start (it was disabled).</summary>
        public string CrashedPlugin { get; private set; }

        private static string GuardFile { get { return Path.Combine(AppPaths.Data, "plugin_starting.txt"); } }

        private static void Guard(string name)
        {
            try { File.WriteAllText(GuardFile, name); } catch { }
        }

        private static void Unguard()
        {
            try { if (File.Exists(GuardFile)) File.Delete(GuardFile); } catch { }
        }

        /// <summary>Actual exported name for an MD-API entry point (plain or decorated), or null.</summary>
        private static string ExportName(PeInfo pe, string name)
        {
            if (pe == null) return name;
            if (pe.Exports.Contains(name)) return name;
            if (pe.Exports.Contains("_" + name)) return "_" + name;
            foreach (var e in pe.Exports)
                if (e.StartsWith(name + "@", StringComparison.Ordinal) || e.StartsWith("_" + name + "@", StringComparison.Ordinal)) return e;
            return null;
        }

        [HandleProcessCorruptedStateExceptions, SecurityCritical]
        private bool LoadModule(MdPlugin pl, PeInfo pe)
        {
            string dir = Path.GetDirectoryName(pl.File);
            string oldCwd = Environment.CurrentDirectory;
            try
            {
                NativeMethods.SetDllDirectory(dir);
                Environment.CurrentDirectory = dir;
                IntPtr h = NativeMethods.LoadLibraryEx(pl.File, IntPtr.Zero, NativeMethods.LOAD_WITH_ALTERED_SEARCH_PATH);
                if (h == IntPtr.Zero)
                {
                    int err = Marshal.GetLastWin32Error();
                    pl.SetState(PluginState.LoadFailed, "Load failed: " + PeInfo.LoadErrorText(err));
                    Log.Error("MD-API", pl.FileName + ": " + pl.Status);
                    return false;
                }
                pl.X.OnStart = Bind<MdPluginExports.OnStartFn>(h, ExportName(pe, "On_Start"));
                if (pl.X.OnStart == null)
                {
                    NativeMethods.FreeLibrary(h);
                    pl.SetState(PluginState.LoadFailed, "Load failed: On_Start not found");
                    Log.Error("MD-API", pl.FileName + ": " + pl.Status);
                    return false;
                }
                pl.Module = h;
                pl.X.OnExit = Bind<MdPluginExports.OnExitFn>(h, ExportName(pe, "On_Exit"));
                pl.X.OnChannelChange = Bind<MdPluginExports.OnChannelChangeFn>(h, ExportName(pe, "On_Channel_Change"));
                pl.X.OnSendName = Bind<MdPluginExports.OnSendNameFn>(h, ExportName(pe, "On_Send_Dll_ID_Name"));
                pl.X.OnFilterClose = Bind<MdPluginExports.OnFilterCloseFn>(h, ExportName(pe, "On_Filter_Close"));
                pl.X.OnMenuSelect = Bind<MdPluginExports.OnMenuSelectFn>(h, ExportName(pe, "On_Menu_Select"));
                pl.X.OnHotKey = Bind<MdPluginExports.OnHotKeyFn>(h, ExportName(pe, "On_Hot_Key"));
                pl.X.OnOsdKey = Bind<MdPluginExports.OnOsdKeyFn>(h, ExportName(pe, "On_Osd_Key"));
                pl.X.OnRecPlay = Bind<MdPluginExports.OnRecPlayFn>(h, ExportName(pe, "On_Rec_Play"));

                if (pl.X.OnSendName != null)
                {
                    IntPtr buf = Marshal.AllocHGlobal(256);
                    try
                    {
                        Zero(buf, 256);
                        PluginCall(pl, "On_Send_Dll_ID_Name", () => pl.X.OnSendName(buf));
                        string n = Marshal.PtrToStringAnsi(buf);
                        if (!string.IsNullOrWhiteSpace(n)) pl.Name = n.Trim();
                    }
                    finally { Marshal.FreeHGlobal(buf); }
                }
                pl.SetState(PluginState.Loaded, "Loaded");
                Log.Info("MD-API", "Plugin loaded: " + pl.Name + " (" + pl.FileName + ", " + pl.Architecture + ")" +
                                   " exports: On_Start" + (pl.X.OnExit != null ? ", On_Exit" : "") + (pl.X.OnChannelChange != null ? ", On_Channel_Change" : "") +
                                   (pl.X.OnFilterClose != null ? ", On_Filter_Close" : "") + (pl.X.OnHotKey != null ? ", On_Hot_Key" : "") +
                                   (pl.X.OnMenuSelect != null ? ", On_Menu_Select" : "") + (pl.X.OnOsdKey != null ? ", On_Osd_Key" : "") +
                                   (pl.X.OnRecPlay != null ? ", On_Rec_Play" : ""));
                return true;
            }
            catch (Exception ex)
            {
                pl.SetState(PluginState.LoadFailed, "Load failed: " + ex.Message);
                Log.Error("MD-API", pl.FileName + ": load failed", ex);
                return false;
            }
            finally
            {
                try { Environment.CurrentDirectory = oldCwd; } catch { }
                NativeMethods.SetDllDirectory(null);
            }
        }

        private static T Bind<T>(IntPtr module, string name) where T : class
        {
            if (string.IsNullOrEmpty(name)) return null;
            IntPtr p = NativeMethods.GetProcAddress(module, name);
            if (p == IntPtr.Zero) return null;
            return Marshal.GetDelegateForFunctionPointer(p, typeof(T)) as T;
        }

        private static void Zero(IntPtr p, int n)
        {
            for (int i = 0; i < n; i++) Marshal.WriteByte(p, i, 0);
        }

        [HandleProcessCorruptedStateExceptions, SecurityCritical]
        private void StartPlugin(MdPlugin pl)
        {
            if (pl.Started) return;
            if (pl.Module == IntPtr.Zero)
            {
                var pe = PeInfo.Read(pl.File);
                Guard(pl.FileName);
                bool loaded = LoadModule(pl, pe);
                Unguard();
                if (!loaded) return;
            }
            if (pl.X.OnStart == null) { pl.SetState(PluginState.LoadFailed, "Load failed: On_Start not found"); return; }
            if (pl.Dispatcher == null) pl.Dispatcher = new FilterDispatcher(pl);
            Guard(pl.FileName);
            string oldCwd = Environment.CurrentDirectory;
            try
            {
                Environment.CurrentDirectory = Path.GetDirectoryName(pl.File);
                if (pl.HotKeyBuf == IntPtr.Zero) pl.HotKeyBuf = Marshal.AllocHGlobal(256);
                if (pl.VersionBuf == IntPtr.Zero) pl.VersionBuf = Marshal.AllocHGlobal(256);
                if (pl.ReturnBuf == IntPtr.Zero) pl.ReturnBuf = Marshal.AllocHGlobal(16);
                Zero(pl.HotKeyBuf, 256);
                Zero(pl.VersionBuf, 256);
                byte[] v = Encoding.ASCII.GetBytes(MdApiConst.VersionString);
                Marshal.Copy(v, 0, pl.VersionBuf, v.Length);
                Marshal.WriteInt32(pl.ReturnBuf, -1);

                IntPtr hInst = NativeMethods.GetModuleHandle(null);
                if (pl.Window == null) pl.Window = new HostWindow(this, pl);
                IntPtr hwnd = pl.Window.Handle;
                PluginCall(pl, "On_Start", () => pl.X.OnStart(hInst, hwnd, -1, pl.DllId, pl.HotKeyBuf, pl.VersionBuf, pl.ReturnBuf));   // Log_Set = -1 (TRUE) as AltDVB passes it
                pl.StartResult = Marshal.ReadInt32(pl.ReturnBuf);
                pl.HotKey = Marshal.PtrToStringAnsi(pl.HotKeyBuf) ?? "";
                pl.Started = true;
                // Keep_Running: -1 = the plugin did not write it, otherwise its own value (logged, not interpreted further)
                pl.SetState(PluginState.Running, "Running");
                Log.Info("MD-API", pl.Name + " started (Keep_Running " + (pl.StartResult == -1 ? "not set" : pl.StartResult.ToString()) +
                                   (pl.HotKey.Length > 0 ? ", hotkey '" + pl.HotKey + "'" : "") + ")");
                var ch = _app.CurrentChannel;
                if (ch != null) NotifyChannel(pl, ch);
            }
            catch (Exception ex)
            {
                pl.Started = false;
                pl.SetState(PluginState.StartFailed, "Start failed: " + ex.Message);
                Log.Error("MD-API", pl.Name + ": On_Start failed", ex);
            }
            finally
            {
                Unguard();
                try { Environment.CurrentDirectory = oldCwd; } catch { }
            }
        }

        private void StopPlugin(MdPlugin pl)
        {
            if (!pl.Started) return;
            CloseFilters(pl, false);
            try
            {
                if (pl.X.OnExit != null)
                {
                    IntPtr hInst = NativeMethods.GetModuleHandle(null);
                    IntPtr hwnd = pl.Window != null ? pl.Window.Handle : (_window != null ? _window.Handle : IntPtr.Zero);
                    PluginCall(pl, "On_Exit", () => pl.X.OnExit(hInst, hwnd, -1));
                }
            }
            catch (Exception ex) { Log.Error("MD-API", pl.Name + ": On_Exit failed", ex); }
            pl.Started = false;
            pl.SetState(PluginState.Stopped, "Stopped");
        }

        /// <summary>Enables / disables a plugin. The setting changes at once; start/stop runs on the host thread.</summary>
        public void SetEnabled(MdPlugin pl, bool enabled)
        {
            if (pl.State == PluginState.Incompatible) { Log.Warn("MD-API", pl.FileName + ": " + pl.Status); return; }
            pl.Enabled = enabled;
            var dis = _app.Settings.DisabledPlugins;
            dis.RemoveAll(x => string.Equals(x, pl.FileName, StringComparison.OrdinalIgnoreCase));
            if (!enabled) dis.Add(pl.FileName);
            Post(() =>
            {
                if (enabled && _app.Settings.PluginsEnabled) StartPlugin(pl);
                if (!enabled) { StopPlugin(pl); pl.SetState(PluginState.Disabled, "Disabled"); }
                RaiseChanged();
            });
        }

        /// <summary>Opens the plugin's own window / menu (On_Hot_Key). Returns false (with the reason) when that is not possible.</summary>
        public bool OpenPlugin(MdPlugin pl, out string reason)
        {
            reason = null;
            if (!pl.Started) { reason = pl.Status; Log.Warn("MD-API", pl.Name + " is not running: " + pl.Status); return false; }
            if (pl.X.OnHotKey == null) { reason = "no On_Hot_Key export"; Log.Warn("MD-API", pl.Name + " has no On_Hot_Key"); return false; }
            Post(() =>
            {
                try { PluginCall(pl, "On_Hot_Key", () => pl.X.OnHotKey()); } catch (Exception ex) { Log.Error("MD-API", pl.Name + ": On_Hot_Key", ex); }
            });
            return true;
        }

        public void SendMenu(MdPlugin pl, int menuId)
        {
            Post(() =>
            {
                if (pl.Started && pl.X.OnMenuSelect != null)
                {
                    try { PluginCall(pl, "On_Menu_Select", () => pl.X.OnMenuSelect(menuId)); } catch (Exception ex) { Log.Error("MD-API", pl.Name + ": On_Menu_Select", ex); }
                }
            });
        }

        public void NotifyRecord(int mode)
        {
            Post(() =>
            {
                foreach (var pl in Plugins)
                    if (pl.Started && pl.X.OnRecPlay != null)
                    {
                        try { PluginCall(pl, "On_Rec_Play", () => pl.X.OnRecPlay(mode)); } catch (Exception ex) { Log.Error("MD-API", pl.Name + ": On_Rec_Play", ex); }
                    }
            });
        }

        // ------------------------------------------------------------ channel change

        /// <summary>Called by the application after a channel is tuned and its PMT is known.</summary>
        public void ChannelChanged(Channel ch)
        {
            if (ch == null) return;
            ChChangeMs = System.Environment.TickCount64;
            _cwLogCount = 0;
            var copy = ch.Clone();
            Post(() =>
            {
                foreach (var pl in Plugins)
                {
                    if (!pl.Started) continue;
                    CloseFilters(pl, true);
                    NotifyChannel(pl, copy);
                }
                RaiseChanged();
            });
        }

        [HandleProcessCorruptedStateExceptions, SecurityCritical]
        private void NotifyChannel(MdPlugin pl, Channel ch)
        {
            if (pl.X.OnChannelChange == null) return;
            var prog = TProgramm82.FromChannel(ch, _app.Settings.MdApiFreqUnit, _app.CurrentDiseqcPort);
            string oldCwd = Environment.CurrentDirectory;
            try
            {
                Environment.CurrentDirectory = Path.GetDirectoryName(pl.File);
                PluginCall(pl, "On_Channel_Change", () => pl.X.OnChannelChange(prog));
                // what the plugin received (compare with AltDVB when a plugin does not open its ECM filter)
                Log.Info("MD-API", pl.Name + ": On_Channel_Change " + ch.Name + " - SID " + ch.Sid + ", PMT 0x" + ch.PmtPid.ToString("X4") +
                                   ", freq " + prog.freq + ", CA " + (ch.Ca.Count == 0 ? "none" : string.Join(" ", ch.Ca.Select(c => c.CaSystemId.ToString("X4") + "/ECM 0x" + c.EcmPid.ToString("X4")))) +
                                   ", ECM field 0x" + prog.ECM_PID.ToString("X4"));
            }
            catch (Exception ex) { Log.Error("MD-API", pl.Name + ": On_Channel_Change", ex); }
            finally { try { Environment.CurrentDirectory = oldCwd; } catch { } }
        }

        private void CloseFilters(MdPlugin pl, bool notify)
        {
            var closed = new List<MdFilter>();
            lock (_filterSync)
            {
                for (int i = 1; i <= MaxFilters; i++)
                {
                    var f = _filters[i];
                    if (f == null || f.Plugin != pl) continue;
                    f.Active = false;
                    _app.Router.Unsubscribe(f.TsMode && f.Pid == 0x2000 ? TsRouter.AllPids : f.Pid, f);
                    _filters[i] = null;
                    closed.Add(f);
                }
                pl.FilterCount = 0;
            }
            if (notify && pl.X.OnFilterClose != null)
            {
                foreach (var f in closed)
                {
                    var fid = f.FilterId;
                    try { PluginCall(pl, "On_Filter_Close", () => pl.X.OnFilterClose(fid)); } catch (Exception ex) { Log.Error("MD-API", pl.Name + ": On_Filter_Close", ex); }
                }
            }
        }

        // ------------------------------------------------------------ API requests from plugins

        private unsafe int HandleApi(MdPlugin sender, int cmd, IntPtr lp)
        {
            Log.Debug("MD-API", "<- " + MdApiConst.Name(cmd) + (sender != null ? " from " + sender.FileName : ""));
            switch (cmd)
            {
                case MdApiConst.MDAPI_GET_VERSION:
                    {
                        if (lp == IntPtr.Zero) return 0;
                        byte[] v = Encoding.ASCII.GetBytes(MdApiConst.VersionString + "\0");
                        Marshal.Copy(v, 0, lp, v.Length);
                        return 1;
                    }
                case MdApiConst.MDAPI_GET_PROGRAMM:
                case MdApiConst.MDAPI_RESCAN_PROGRAMM:
                    {
                        // The PMT of the current program is monitored continuously, so a "rescan" returns the current data.
                        if (lp == IntPtr.Zero) return 0;
                        var cur = _app.CurrentChannel;
                        if (cur == null) return 0;
                        var prog = TProgramm82.FromChannel(cur, _app.Settings.MdApiFreqUnit, _app.CurrentDiseqcPort);
                        *(TProgramm82*)lp = prog;
                        return 1;
                    }
                case MdApiConst.MDAPI_SET_PROGRAMM:
                    return SetProgramm(sender, lp);
                case MdApiConst.MDAPI_SAVE_PROGRAMM:
                    _app.RequestSaveChannels();
                    return 1;
                case MdApiConst.MDAPI_GET_PROGRAMM_NUMMER:
                    {
                        if (lp == IntPtr.Zero) return 0;
                        var ch = _app.CurrentChannel;
                        if (ch == null) return 0;
                        Marshal.WriteInt32(lp, 0, ch.Number);
                        Marshal.WriteInt32(lp, 4, ch.Number);
                        return 1;
                    }
                case MdApiConst.MDAPI_SET_PROGRAMM_NUMMER:
                    // AltDVB 2.4 answers 1 and does nothing (plugins cannot switch channels there); same here, so a
                    // plugin that sends it on every channel change cannot start a re-tune loop
                    Log.Info("MD-API", (sender != null ? sender.FileName : "plugin") + ": SET_PROGRAMM_NUMMER " + lp.ToInt32() + " ignored (as AltDVB)");
                    return 1;
                case MdApiConst.MDAPI_START_FILTER:
                    return StartFilter(sender, lp);
                case MdApiConst.MDAPI_STOP_FILTER:
                    return StopFilter(lp.ToInt32());
                case MdApiConst.MDAPI_SCAN_CURRENT_CAT:
                    _app.RequestCatScan();
                    return 1;
                case MdApiConst.MDAPI_DVB_COMMAND:
                    return DvbCommand(lp);
                default:
                    // includes SCAN_CURRENT_TP, GET/SET_TRANSPONDER, OSD and GET_SIGNAL_INFO: answered "not supported" (0), never fake success
                    if (_unsupportedLogged++ < 50) Log.Warn("MD-API", "Unsupported request " + MdApiConst.Name(cmd) + " (0x" + cmd.ToString("X8") + ") - answered 0");
                    return 0;
            }
        }

        /// <summary>
        /// MDAPI_SET_PROGRAMM, as AltDVB implements it: the plugin hands back the current program with the ECM PID it
        /// selected (TProgramm82.ECM_PID); the host stores that choice for the current channel. It never re-tunes.
        /// </summary>
        private unsafe int SetProgramm(MdPlugin sender, IntPtr lp)
        {
            if (lp == IntPtr.Zero) return 0;
            var p = (TProgramm82*)lp;
            var cur = _app.CurrentChannel;
            int sid = p->SID_pid;
            int ecm = p->ECM_PID;
            if (cur == null || cur.Sid != sid)
            {
                Log.Warn("MD-API", "SET_PROGRAMM for SID " + sid + " ignored (current channel: " + (cur != null ? cur.Sid.ToString() : "none") + ")");
                return 0;
            }
            if (ecm > 0 && ecm < 0x1FFF && cur.Ca.Any(c => c.EcmPid == ecm))
            {
                cur.PreferredEcmPid = ecm;
                Log.Info("MD-API", (sender != null ? sender.FileName : "plugin") + ": set channel ECM=0x" + ecm.ToString("X4") + " (" + cur.Name + ")");
            }
            else Log.Info("MD-API", (sender != null ? sender.FileName : "plugin") + ": SET_PROGRAMM for " + cur.Name + " (ECM 0x" + ecm.ToString("X4") + " not in the CA list, kept)");
            return 1;
        }

        private unsafe int StartFilter(MdPlugin sender, IntPtr lp)
        {
            if (lp == IntPtr.Zero) return 0;
            byte* p = (byte*)lp;
            int dllId = *(ushort*)(p + MdApiConst.SF_DLL_ID);
            int filterId = *(ushort*)(p + MdApiConst.SF_FILTER_ID);
            int rawPid = *(ushort*)(p + MdApiConst.SF_PID);
            IntPtr irq = new IntPtr(*(int*)(p + MdApiConst.SF_IRQ));
            bool ts = (rawPid & 0x8000) != 0;
            int pid = rawPid & 0x7FFF;
            if (pid > 0x2000)
            {
                Log.Warn("MD-API", "Invalid PID 0x" + pid.ToString("X4"));
                return 0;
            }
            if (pid == 0x2000) ts = true;
            if (irq == IntPtr.Zero) return 0;
            string name = Marshal.PtrToStringAnsi(lp + MdApiConst.SF_NAME) ?? "";
            if (name.Length > 32) name = name.Substring(0, 32);

            var all = Plugins;
            var plugin = sender ?? all.FirstOrDefault(x => x.DllId == dllId && x.Started) ?? all.FirstOrDefault(x => x.Started && x.BusyCall != null) ?? all.FirstOrDefault(x => x.Started);
            if (plugin == null) return 0;
            if (plugin.Dispatcher == null) plugin.Dispatcher = new FilterDispatcher(plugin);

            // AltDVB: a filter with the same DLL_ID + FILTER_ID replaces the old one ("Add filter without delete")
            var replaced = new List<MdFilter>();
            lock (_filterSync)
            {
                for (int i = 1; i <= MaxFilters; i++)
                {
                    var old = _filters[i];
                    if (old == null || old.DllId != dllId || old.FilterId != filterId || old.Plugin != plugin) continue;
                    old.Active = false;
                    _filters[i] = null;
                    if (plugin.FilterCount > 0) plugin.FilterCount--;
                    replaced.Add(old);
                }
            }
            foreach (var old in replaced)
            {
                _app.Router.Unsubscribe(old.TsMode && old.Pid == 0x2000 ? TsRouter.AllPids : old.Pid, old);
                Log.Debug("MD-API", plugin.Name + ": filter #" + filterId + " restarted without STOP_FILTER - old one removed");
            }

            MdFilter f;
            lock (_filterSync)
            {
                int slot = -1;
                for (int i = 1; i <= MaxFilters; i++) if (_filters[i] == null) { slot = i; break; }
                if (slot < 0)
                {
                    Log.Warn("MD-API", "No more filters available !");
                    return 0;
                }
                f = new MdFilter
                {
                    Slot = slot,
                    DllId = dllId,
                    FilterId = filterId,
                    Pid = pid,
                    TsMode = ts,
                    Name = name,
                    Plugin = plugin,
                    Callback = (MdFilter.IrqFn)Marshal.GetDelegateForFunctionPointer(irq, typeof(MdFilter.IrqFn))
                };
                // AltDVB layout: FILTER_ID << 16 | DLL_ID << 8 | slot (1..100)
                f.RunningId = ((filterId & 0xFFFF) << 16) | ((dllId & 0xFF) << 8) | slot;
                f.TsPacketSize = _app.Settings.MdApiTsPacketSize == 184 ? 184 : 188;
                int chunk = _app.Settings.MdApiSectionChunk;
                f.ChunkSize = chunk == 368 || chunk == 920 ? chunk : 184;
                f.Synchronous = _app.Settings.MdApiCallbackThread == 0;
                _filters[slot] = f;
                plugin.FilterCount++;
            }
            *(int*)(p + MdApiConst.SF_RUNNING_ID) = f.RunningId;
            _app.Router.Subscribe(ts && pid == 0x2000 ? TsRouter.AllPids : pid, f);
            long chMs = ChChangeMs;
            Log.Info("MD-API", plugin.Name + ": filter #" + filterId + " '" + name + "' PID 0x" + pid.ToString("X4") +
                               (ts ? " (TS, " + f.TsPacketSize + " bytes)" : " (payload chunks of " + f.ChunkSize + " bytes)") +
                               (f.Synchronous ? ", capture thread" : ", plugin thread") + " -> id 0x" + f.RunningId.ToString("X8") +
                               (chMs > 0 ? " [opened +" + (System.Environment.TickCount64 - chMs) + " ms after channel change]" : ""));
            return 1;
        }

        private int StopFilter(int runningId)
        {
            int slot = runningId & 0xFF;
            if (slot < 1 || slot > MaxFilters) return 0;
            MdFilter f;
            lock (_filterSync)
            {
                f = _filters[slot];
                if (f == null || f.RunningId != runningId) return 0;
                _filters[slot] = null;
                f.Active = false;
                if (f.Plugin.FilterCount > 0) f.Plugin.FilterCount--;
            }
            _app.Router.Unsubscribe(f.TsMode && f.Pid == 0x2000 ? TsRouter.AllPids : f.Pid, f);
            Log.Debug("MD-API", f.Plugin.Name + ": filter #" + f.FilterId + " stopped");
            return 1;
        }

        /// <summary>
        /// TDVB_COMMAND { WORD Cmd_laenge; BYTE Cmd_Buffer[64]; }.
        /// Control word: Cmd_laenge = 7, Cmd_Buffer[4] = parity (0 even / else odd), Cmd_Buffer[6..13] = CW.
        /// </summary>
        private int _cwWithoutCsa;

        private unsafe int DvbCommand(IntPtr lp)
        {
            if (lp == IntPtr.Zero) return 0;
            byte* p = (byte*)lp;
            int len = *(ushort*)p;
            byte* buf = p + 2;
            if (len == 7)
            {
                int parity = buf[4] == 0 ? 0 : 1;
                // The control word comes as four 16-bit little-endian words: the bytes of each pair are swapped.
                // AltDVB 2.4 swaps them back before using the key (and checks the checksums at raw positions 2 and 6).
                // Taking the bytes in raw order gave a wrong key: the stream was "descrambled" into garbage (no picture).
                var cw = new byte[8];
                for (int i = 0; i < 4; i++)
                {
                    cw[2 * i] = buf[6 + 2 * i + 1];
                    cw[2 * i + 1] = buf[6 + 2 * i];
                }
                // the key is always recorded (the card page shows that the plugin delivers keys), but without
                // FFDecsa.dll nothing can be descrambled - answered 0, never a fake success.
                // The plugin delivers the final 8-byte control word: it is applied verbatim, never with the checksum
                // bytes rewritten. Many providers (e.g. CANAL+ EXTRA) use all 8 bytes as key material with no CSA
                // checksum, and rewriting bytes 3 and 7 would corrupt the key - the stream "descrambles" to garbage
                // (bits cleared, no valid PES). Channels whose CW happens to carry the checksum (e.g. DAZN) are
                // unaffected, so verbatim is always correct here - like AltDVB and SmartDVB.
                // ICAM / constant-CW systems (Sky 19.2E 098C/098D/09F0, and others): each ECM delivers only ONE
                // parity; the other 8 bytes arrive all-zero. Applying that zero would overwrite the good key of that
                // parity and leave half the packets scrambled (a black picture) - which is why these channels fail
                // without OSCam Stream Relay. A real control word is never all-zero, so an all-zero CW is ignored and
                // the previous key of that parity is kept. After the first two ECMs both parities are valid and the
                // card descrambles the channel locally, exactly as Stream Relay would, with no relay at all.
                bool zeroCw = cw[0] == 0 && cw[1] == 0 && cw[2] == 0 && cw[3] == 0
                           && cw[4] == 0 && cw[5] == 0 && cw[6] == 0 && cw[7] == 0;
                if (!zeroCw)
                    _app.Csa.SetControlWord(parity, cw, "MD-API plugin", false);
                if (_cwLogCount < 8)
                {
                    _cwLogCount++;
                    long chMs = ChChangeMs;
                    // Diagnostic: the first few control words with parity, raw parity byte and value, so a late/wrong
                    // key (e.g. a channel with two ECM PIDs) can be compared against what OSCam reports it found.
                    Log.Info("MD-API", "CW #" + _cwLogCount + " " + (parity == 0 ? "even" : "odd") +
                                       " (pbyte 0x" + buf[4].ToString("X2") + ") " + CsaDescrambler.Hex(cw) +
                                       (zeroCw ? " [ICAM zero - kept previous key]" : "") +
                                       (chMs > 0 ? " at +" + (System.Environment.TickCount64 - chMs) + " ms" : ""));
                }
                if (!_app.Csa.Loaded)
                {
                    if (_cwWithoutCsa++ % 50 == 0)
                        Log.Warn("MD-API", "Control word received from the plugin (" + _cwWithoutCsa + " so far) but FFDecsa.dll is not loaded - the channel cannot be descrambled. " +
                                           "Copy FFDecsa.dll (32-bit, e.g. from AltDVB\\Devices) in the Csa folder of YOURINADVB");
                    return 0;
                }
                Log.Debug("MD-API", "CW " + (parity == 0 ? "even" : "odd") + " " + CsaDescrambler.Hex(cw));
                return 1;
            }
            Log.Warn("MD-API", "DVB_COMMAND with length " + len + " is not supported - answered 0");
            return 0;
        }

        // ------------------------------------------------------------ shutdown

        public void Dispose()
        {
            try { if (_watchdog != null) _watchdog.Dispose(); } catch { }
            _watchdog = null;
            if (_window == null) return;
            bool done = Send(() =>
            {
                foreach (var pl in Plugins) StopPlugin(pl);
                foreach (var pl in Plugins)
                {
                    if (pl.Dispatcher != null) { pl.Dispatcher.Dispose(); pl.Dispatcher = null; }
                    if (pl.Window != null) { try { pl.Window.DestroyHandle(); } catch { } pl.Window = null; }
                    if (pl.Module != IntPtr.Zero)
                    {
                        try { NativeMethods.FreeLibrary(pl.Module); } catch { }
                        pl.Module = IntPtr.Zero;
                    }
                    if (pl.HotKeyBuf != IntPtr.Zero) Marshal.FreeHGlobal(pl.HotKeyBuf);
                    if (pl.VersionBuf != IntPtr.Zero) Marshal.FreeHGlobal(pl.VersionBuf);
                    if (pl.ReturnBuf != IntPtr.Zero) Marshal.FreeHGlobal(pl.ReturnBuf);
                    pl.HotKeyBuf = pl.VersionBuf = pl.ReturnBuf = IntPtr.Zero;
                }
                try { _window.DestroyHandle(); } catch { }
                Application.ExitThread();
            }, 8000);
            if (!done) Log.Error("MD-API", "Plugin shutdown did not finish within 8 s (a plugin is not responding)");
            _window = null;
        }
    }
}
