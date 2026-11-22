using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using NOVA.Logging;

namespace NOVA.UI;

/// <summary>
/// Second playback engine: DirectShow with LAV Filters (LAV Splitter Source, LAV Video, LAV Audio), the decoders
/// MPC-HC and MPC-BE use. Some feeds - H.264 4:2:2 in particular - decode more smoothly here than in LibVLC.
/// The channel comes from the loopback /live.ts stream; the picture is drawn by the Video Mixing Renderer 9
/// as a child of the video window. Everything runs on one STA thread of its own, so opening a stream never
/// freezes the interface. LAV is loaded from the LAV folder beside the app (portable, no registration),
/// or from an installed copy (LAV Filters, K-Lite) when that folder is missing.
/// </summary>
internal sealed class LavPlayer : IDisposable
{
    private static readonly Guid ClsidFilterGraph = new("E436EBB3-524F-11CE-9F53-0020AF0BA770");
    private static readonly Guid ClsidLavSplitterSource = new("B98D13E7-55DB-4385-A33D-09FD1BA26338");
    private static readonly Guid ClsidLavVideo = new("EE30215D-164F-4A92-A4EB-9D4C13390F9F");
    private static readonly Guid ClsidLavAudio = new("E8E73B6B-4CB3-44A4-BE99-4F7BCB96E491");
    private static readonly Guid ClsidVmr9 = new("51B4ABF3-748F-4E3B-A276-C828330E926A");
    private static readonly Guid ClsidDSoundRenderer = new("79376820-07D0-11CF-A24D-0020AFD79767");
    private static readonly Guid IidIBaseFilter = typeof(IBaseFilterL).GUID;
    private static readonly Guid IidIClassFactory = new("00000001-0000-0000-C000-000000000046");

    private const int WsChild = 0x40000000, WsClipSiblings = 0x04000000, WsClipChildren = 0x02000000;
    private const int RenderToExistingRenderers = 1;

    private readonly IntPtr _owner;
    private readonly Thread _thread;
    private Dispatcher? _disp;
    private readonly ManualResetEventSlim _ready = new();
    private DispatcherTimer? _sizeTimer;

    private IFilterGraph2L? _graph;
    private readonly List<object> _com = [];
    private int _w, _h;
    private int _volume = 100;
    private bool _mute;
    private volatile bool _disposed;

    /// <summary>"playing", "error: ...", "stopped" - raised on the player thread.</summary>
    public event Action<string>? StateChanged;

    public bool IsPlaying => _graph != null;

    public LavPlayer(IntPtr ownerWindow)
    {
        _owner = ownerWindow;
        _thread = new Thread(() =>
        {
            _disp = Dispatcher.CurrentDispatcher;
            _sizeTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) => FollowSize(), _disp);
            _ready.Set();
            Dispatcher.Run();
        }) { IsBackground = true, Name = "lav-player" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(5000);
    }

    // ---------------------------------------------------------------- where LAV is

    /// <summary>The folder with LAVSplitter.ax, LAVVideo.ax and LAVAudio.ax beside the app, or null.</summary>
    public static string? PortableFolder()
    {
        foreach (var sub in new[] { "LAV", Path.Combine("LAV", "x64"), Path.Combine("Filters", "LAV") })
        {
            var dir = Path.Combine(AppContext.BaseDirectory, sub);
            if (File.Exists(Path.Combine(dir, "LAVSplitter.ax")) && File.Exists(Path.Combine(dir, "LAVVideo.ax")) && File.Exists(Path.Combine(dir, "LAVAudio.ax")))
                return dir;
        }
        return null;
    }

    /// <summary>True when LAV Splitter is installed (registered) on this PC.</summary>
    public static bool Registered() => RegistryHasClsid(ClsidLavSplitterSource) && RegistryHasClsid(ClsidLavVideo) && RegistryHasClsid(ClsidLavAudio);

    private static bool RegistryHasClsid(Guid clsid)
    {
        try
        {
            using var k = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey($@"CLSID\{{{clsid}}}\InprocServer32");
            return k?.GetValue(null) is string p && File.Exists(Environment.ExpandEnvironmentVariables(p));
        }
        catch (Exception) { return false; }
    }

    /// <summary>"portable", "installed" or "" (not found).</summary>
    public static string Source() => PortableFolder() != null ? "portable" : Registered() ? "installed" : "";

    // ---------------------------------------------------------------- control (any thread)

    /// <summary>Opens the stream and starts playing. Returns at once; the result comes as StateChanged.</summary>
    public void Play(string url) => Post(() => PlayNow(url));

    public void Stop() => Post(StopNow);

    public void SetVolume(int volume) { _volume = Math.Clamp(volume, 0, 100); Post(ApplyVolume); }

    public void SetMute(bool mute) { _mute = mute; Post(ApplyVolume); }

    private void Post(Action a)
    {
        if (_disposed || _disp == null) return;
        _disp.BeginInvoke(() =>
        {
            try { a(); }
            catch (Exception ex) { Log.Warn($"LAV player: {ex.Message}"); }
        });
    }

    // ---------------------------------------------------------------- player thread

    private void PlayNow(string url)
    {
        StopNow();
        try
        {
            var graph = (IFilterGraph2L)Create(ClsidFilterGraph, registeredOnly: true);
            _graph = graph;
            _com.Add(graph);

            var src = Add(graph, ClsidLavSplitterSource, "LAV Splitter Source");
            Check(((IFileSourceFilterL)src).Load(url, IntPtr.Zero), "LAV Splitter could not open the stream");
            Add(graph, ClsidLavVideo, "LAV Video Decoder");
            Add(graph, ClsidLavAudio, "LAV Audio Decoder");
            Add(graph, ClsidVmr9, "Video Renderer", registeredOnly: true);
            Add(graph, ClsidDSoundRenderer, "Audio Renderer", registeredOnly: true);

            int rendered = 0;
            foreach (var pin in OutputPins(src))
            {
                if (graph.RenderEx(pin, RenderToExistingRenderers, IntPtr.Zero) >= 0) rendered++;
                Marshal.ReleaseComObject(pin);
            }
            if (rendered == 0) throw new InvalidOperationException("no stream of this channel could be decoded");

            var vw = graph as IVideoWindowL;
            if (vw != null && vw.put_Owner(_owner) >= 0)
            {
                vw.put_WindowStyle(WsChild | WsClipSiblings | WsClipChildren);
                vw.put_MessageDrain(_owner);
                _w = _h = 0;
                FollowSize();
                vw.put_Visible(-1);
            }
            ApplyVolume();
            Check(((IMediaControlL)graph).Run(), "the graph did not start");
            _sizeTimer?.Start();
            Log.Info($"LAV player: playing {url} ({rendered} stream(s), LAV {Source()})");
            StateChanged?.Invoke("playing");
        }
        catch (Exception ex)
        {
            Log.Warn($"LAV player: {ex.Message}");
            StopNow();
            StateChanged?.Invoke("error: " + ex.Message);
        }
    }

    private void StopNow()
    {
        _sizeTimer?.Stop();
        var g = _graph;
        _graph = null;
        if (g != null)
        {
            try { ((IMediaControlL)g).Stop(); } catch (Exception) { }
            try
            {
                if (g is IVideoWindowL vw)
                {
                    vw.put_Visible(0);
                    vw.put_MessageDrain(IntPtr.Zero);
                    vw.put_Owner(IntPtr.Zero);
                }
            }
            catch (Exception) { }
        }
        for (int i = _com.Count - 1; i >= 0; i--)
            try { Marshal.FinalReleaseComObject(_com[i]); } catch (Exception) { }
        _com.Clear();
    }

    private void FollowSize()
    {
        if (_graph is not IVideoWindowL vw || !GetClientRect(_owner, out var r)) return;
        int w = r.Right - r.Left, h = r.Bottom - r.Top;
        if (w == _w && h == _h) return;
        (_w, _h) = (w, h);
        vw.SetWindowPosition(0, 0, Math.Max(1, w), Math.Max(1, h));
    }

    private void ApplyVolume()
    {
        if (_graph is not IBasicAudioL a) return;
        int db = _mute || _volume <= 0 ? -10000 : (int)Math.Clamp(Math.Log10(_volume / 100.0) * 2000, -10000, 0);
        a.put_Volume(db);
    }

    private IBaseFilterL Add(IFilterGraph2L graph, Guid clsid, string name, bool registeredOnly = false)
    {
        var f = (IBaseFilterL)Create(clsid, registeredOnly);
        _com.Add(f);
        Check(graph.AddFilter(f, name), $"could not add {name}");
        return f;
    }

    private static IEnumerable<IPinL> OutputPins(IBaseFilterL f)
    {
        var list = new List<IPinL>();
        if (f.EnumPins(out var e) < 0 || e == null) return list;
        var one = new IPinL?[1];
        while (e.Next(1, one, IntPtr.Zero) == 0 && one[0] is { } p)
        {
            if (p.QueryDirection(out int dir) >= 0 && dir == 1) list.Add(p);
            else Marshal.ReleaseComObject(p);
            one[0] = null;
        }
        Marshal.ReleaseComObject(e);
        return list;
    }

    private static void Check(int hr, string what)
    {
        if (hr < 0) throw new InvalidOperationException($"{what} (0x{hr:X8})");
    }

    // ---------------------------------------------------------------- creating filters

    private static readonly Dictionary<string, IntPtr> Loaded = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A LAV filter from the portable folder when it is there, otherwise the registered one.</summary>
    private static object Create(Guid clsid, bool registeredOnly)
    {
        if (!registeredOnly && PortableFolder() is { } dir)
        {
            string file = clsid == ClsidLavSplitterSource ? "LAVSplitter.ax" : clsid == ClsidLavVideo ? "LAVVideo.ax" : clsid == ClsidLavAudio ? "LAVAudio.ax" : "";
            if (file.Length > 0) return CreateFromFile(Path.Combine(dir, file), clsid);
        }
        var type = Type.GetTypeFromCLSID(clsid, throwOnError: true)!;
        return Activator.CreateInstance(type) ?? throw new InvalidOperationException($"could not create {clsid}");
    }

    private delegate int DllGetClassObjectFn(ref Guid clsid, ref Guid iid, out IntPtr factory);

    private static object CreateFromFile(string path, Guid clsid)
    {
        IntPtr lib;
        lock (Loaded)
        {
            if (!Loaded.TryGetValue(path, out lib))
            {
                lib = LoadLibraryEx(path, IntPtr.Zero, LoadWithAlteredSearchPath);   // its FFmpeg DLLs load from the same folder
                if (lib == IntPtr.Zero) throw new InvalidOperationException($"could not load {Path.GetFileName(path)} (error {Marshal.GetLastWin32Error()})");
                Loaded[path] = lib;
            }
        }
        var proc = GetProcAddress(lib, "DllGetClassObject");
        if (proc == IntPtr.Zero) throw new InvalidOperationException($"{Path.GetFileName(path)} has no DllGetClassObject");
        var get = Marshal.GetDelegateForFunctionPointer<DllGetClassObjectFn>(proc);
        Guid c = clsid, iidFactory = IidIClassFactory;
        Check(get(ref c, ref iidFactory, out var pFactory), $"{Path.GetFileName(path)}: no class factory");
        try
        {
            var factory = (IClassFactoryL)Marshal.GetObjectForIUnknown(pFactory);
            try
            {
                Guid iid = IidIBaseFilter;
                Check(factory.CreateInstance(IntPtr.Zero, ref iid, out var pObj), $"{Path.GetFileName(path)}: CreateInstance");
                try { return Marshal.GetObjectForIUnknown(pObj); }
                finally { Marshal.Release(pObj); }
            }
            finally { Marshal.ReleaseComObject(factory); }
        }
        finally { Marshal.Release(pFactory); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        try { _disp?.Invoke(StopNow, DispatcherPriority.Send, CancellationToken.None, TimeSpan.FromSeconds(3)); } catch (Exception) { }
        _disposed = true;
        try { _disp?.InvokeShutdown(); } catch (Exception) { }
        _ready.Dispose();
    }

    // ---------------------------------------------------------------- Win32 and DirectShow declarations

    private const uint LoadWithAlteredSearchPath = 0x00000008;
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern IntPtr LoadLibraryEx(string path, IntPtr file, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)] private static extern IntPtr GetProcAddress(IntPtr module, string name);
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hwnd, out Rect rect);

    [ComImport, Guid("00000001-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IClassFactoryL
    {
        [PreserveSig] int CreateInstance(IntPtr outer, ref Guid iid, out IntPtr obj);
        [PreserveSig] int LockServer([MarshalAs(UnmanagedType.Bool)] bool lockIt);
    }

    [ComImport, Guid("56A86895-0AD4-11CE-B03A-0020AF0BA770"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IBaseFilterL
    {
        // IPersist
        [PreserveSig] int GetClassID(out Guid id);
        // IMediaFilter
        [PreserveSig] int Stop();
        [PreserveSig] int Pause();
        [PreserveSig] int Run(long start);
        [PreserveSig] int GetState(int timeoutMs, out int state);
        [PreserveSig] int SetSyncSource(IntPtr clock);
        [PreserveSig] int GetSyncSource(out IntPtr clock);
        // IBaseFilter
        [PreserveSig] int EnumPins(out IEnumPinsL pins);
        [PreserveSig] int FindPin([MarshalAs(UnmanagedType.LPWStr)] string id, out IPinL? pin);
        [PreserveSig] int QueryFilterInfo(IntPtr info);
        [PreserveSig] int JoinFilterGraph(IntPtr graph, [MarshalAs(UnmanagedType.LPWStr)] string? name);
        [PreserveSig] int QueryVendorInfo(out IntPtr info);
    }

    [ComImport, Guid("56A86892-0AD4-11CE-B03A-0020AF0BA770"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEnumPinsL
    {
        [PreserveSig] int Next(int count, [Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.Interface, SizeParamIndex = 0)] IPinL?[] pins, IntPtr fetched);
        [PreserveSig] int Skip(int count);
        [PreserveSig] int Reset();
        [PreserveSig] int Clone(out IEnumPinsL copy);
    }

    [ComImport, Guid("56A86891-0AD4-11CE-B03A-0020AF0BA770"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPinL
    {
        [PreserveSig] int Connect(IPinL receiver, IntPtr type);
        [PreserveSig] int ReceiveConnection(IPinL connector, IntPtr type);
        [PreserveSig] int Disconnect();
        [PreserveSig] int ConnectedTo(out IPinL? pin);
        [PreserveSig] int ConnectionMediaType(IntPtr type);
        [PreserveSig] int QueryPinInfo(IntPtr info);
        [PreserveSig] int QueryDirection(out int direction);   // 0 = input, 1 = output
        [PreserveSig] int QueryId(out IntPtr id);
        [PreserveSig] int QueryAccept(IntPtr type);
        [PreserveSig] int EnumMediaTypes(out IntPtr types);
        [PreserveSig] int QueryInternalConnections(IntPtr pins, ref int count);
        [PreserveSig] int EndOfStream();
        [PreserveSig] int BeginFlush();
        [PreserveSig] int EndFlush();
        [PreserveSig] int NewSegment(long start, long stop, double rate);
    }

    [ComImport, Guid("56A868A6-0AD4-11CE-B03A-0020AF0BA770"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileSourceFilterL
    {
        [PreserveSig] int Load([MarshalAs(UnmanagedType.LPWStr)] string fileName, IntPtr mediaType);
        [PreserveSig] int GetCurFile(out IntPtr fileName, IntPtr mediaType);
    }

    [ComImport, Guid("36B73882-C2C8-11CF-8B46-00805F6CEF60"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFilterGraph2L
    {
        // IFilterGraph
        [PreserveSig] int AddFilter(IBaseFilterL filter, [MarshalAs(UnmanagedType.LPWStr)] string name);
        [PreserveSig] int RemoveFilter(IBaseFilterL filter);
        void _EnumFilters();
        void _FindFilterByName();
        void _ConnectDirect();
        void _Reconnect();
        void _Disconnect();
        void _SetDefaultSyncSource();
        // IGraphBuilder
        void _Connect();
        void _Render();
        void _RenderFile();
        void _AddSourceFilter();
        void _SetLogFile();
        void _Abort();
        void _ShouldOperationContinue();
        // IFilterGraph2
        void _AddSourceFilterForMoniker();
        void _ReconnectEx();
        [PreserveSig] int RenderEx(IPinL pin, int flags, IntPtr reserved);
    }

    [ComImport, Guid("56A868B1-0AD4-11CE-B03A-0020AF0BA770"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IMediaControlL
    {
        [PreserveSig] int Run();
        [PreserveSig] int Pause();
        [PreserveSig] int Stop();
    }

    [ComImport, Guid("56A868B3-0AD4-11CE-B03A-0020AF0BA770"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IBasicAudioL
    {
        [PreserveSig] int put_Volume(int volume);
        [PreserveSig] int get_Volume(out int volume);
        [PreserveSig] int put_Balance(int balance);
        [PreserveSig] int get_Balance(out int balance);
    }

    [ComImport, Guid("56A868B4-0AD4-11CE-B03A-0020AF0BA770"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IVideoWindowL
    {
        [PreserveSig] int put_Caption([MarshalAs(UnmanagedType.BStr)] string caption);
        [PreserveSig] int get_Caption([MarshalAs(UnmanagedType.BStr)] out string caption);
        [PreserveSig] int put_WindowStyle(int style);
        [PreserveSig] int get_WindowStyle(out int style);
        [PreserveSig] int put_WindowStyleEx(int style);
        [PreserveSig] int get_WindowStyleEx(out int style);
        [PreserveSig] int put_AutoShow(int on);
        [PreserveSig] int get_AutoShow(out int on);
        [PreserveSig] int put_WindowState(int state);
        [PreserveSig] int get_WindowState(out int state);
        [PreserveSig] int put_BackgroundPalette(int on);
        [PreserveSig] int get_BackgroundPalette(out int on);
        [PreserveSig] int put_Visible(int visible);
        [PreserveSig] int get_Visible(out int visible);
        [PreserveSig] int put_Left(int left);
        [PreserveSig] int get_Left(out int left);
        [PreserveSig] int put_Width(int width);
        [PreserveSig] int get_Width(out int width);
        [PreserveSig] int put_Top(int top);
        [PreserveSig] int get_Top(out int top);
        [PreserveSig] int put_Height(int height);
        [PreserveSig] int get_Height(out int height);
        [PreserveSig] int put_Owner(IntPtr owner);
        [PreserveSig] int get_Owner(out IntPtr owner);
        [PreserveSig] int put_MessageDrain(IntPtr drain);
        [PreserveSig] int get_MessageDrain(out IntPtr drain);
        [PreserveSig] int get_BorderColor(out int color);
        [PreserveSig] int put_BorderColor(int color);
        [PreserveSig] int get_FullScreenMode(out int mode);
        [PreserveSig] int put_FullScreenMode(int mode);
        [PreserveSig] int SetWindowForeground(int focus);
        [PreserveSig] int NotifyOwnerMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);
        [PreserveSig] int SetWindowPosition(int left, int top, int width, int height);
        [PreserveSig] int GetWindowPosition(out int left, out int top, out int width, out int height);
    }
}
