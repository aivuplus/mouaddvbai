using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
using NOVA.Core;
using NOVA.Database;
using NOVA.Logging;
using NOVA.Media;
using NOVA.UI.Iptv;

namespace NOVA.UI;

/// <summary>Hosts the interface and connects it to the engine, the player and local storage.</summary>
public partial class MainWindow : Window
{
    private const string StateKey = "app_state", EpgKey = "epg_cache";
    private static readonly string PiconDir = Path.Combine(App.DataDir, "picons");
    private static readonly string PluginDir = Path.Combine(App.DataDir, "addons");
    private readonly Store _store = new(Path.Combine(App.DataDir, "nova.db"));
    private readonly EngineClient _engine = new();
    private readonly SystemStats _stats = new();
    private readonly DispatcherTimer _statsTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private VideoWindow? _video;
    private OsdWindow? _osd;
    private TsStreamer? _streamer;
    /// <summary>Stream source for OSCam Stream Relay: OSCam reads the channel here (Enigma2 style address).</summary>
    private TsStreamer? _relaySrc;
    private int _relayPlayGeneration;
    private double[] _pic = [1, 1, 1, 1, 0];  // brightness, contrast, saturation, gamma, hue (neutral)
    private string _stereo = "stereo";
    private TsStreamer? _extStreamer;
    private volatile UdpOut? _udpOut;
    private volatile PipWindow[] _pips = [];   // picture-in-picture windows (channels of the tuned transponder); replaced, never changed in place
    private const int MaxPips = 4;
    private LavPlayer? _lav;                  // DirectShow + LAV engine (Settings, Playback); null until first used
    private volatile string? _lastSnapshot;   // the last screenshot written (Show in folder opens only this file)
    private TsStreamer? _lavStreamer;         // loopback /live.ts that LAV Splitter reads
    private JsonObject? _lavFallback;         // the play message, replayed in LibVLC if LAV fails     // MPEG-TS over UDP (udp://@127.0.0.1:1234 by default) for VLC, a restreamer or a recorder     // loopback-only /live.ts for an external player (MPC-HC, MPC-BE, PotPlayer, VLC)
    private LanServer? _remote;
    private string _remotePin = "";
    private volatile string _remoteState = "{}";
    private byte[]? _remotePage;
    private int _currentSid;
    private TvPlayer? _player;
    private RadioPlayer? _radio;
    private string? _stateScript;
    private bool _restoring;                 // after a database restore, until the reloaded page is ready
    private string? _radioId;
    private Task<RadioPlayer>? _radioTask;
    private License.LicenseService? _license;
    private bool _licenseOkThisSession;      // once allowed in this session, an expiry never stops what is playing
    private readonly DispatcherTimer _licenseTimer = new() { Interval = TimeSpan.FromHours(6) };
    private Update.UpdateService? _update;
    private readonly DispatcherTimer _updateTimer = new() { Interval = TimeSpan.FromHours(6) };
    private JsonObject? _pendingPlay;          // a channel asked for before LibVLC finished starting
    private readonly System.Diagnostics.Stopwatch _startClock = System.Diagnostics.Stopwatch.StartNew();
    // the tuner is opened while the interface loads; its "opened" event is replayed when the page is ready
    private int _earlyIndex = -1;
    private string? _earlyOpened, _heldOpen;
    private bool _earlyDone;
    private CoreWebView2? _core;
    private static readonly HttpClient Http = CreateHttp();
    private IptvService? _iptv;
    private IptvService IptvSvc => _iptv ??= new IptvService(_store, Http, App.DataDir);
    private WeatherService? _weather;
    private bool _webReady, _fullscreen;
    private readonly DispatcherTimer _uiWatchdog = new() { Interval = TimeSpan.FromSeconds(12) };
    // When set, WebView2 runs without GPU acceleration (fixes a black interface on some GPUs / VMs / remote desktop).
    private static readonly string GpuOffFlag = Path.Combine(App.DataDir, "webview-gpu-off.flag");
    private const string WebView2DownloadUrl = "https://go.microsoft.com/fwlink/p/?LinkId=2124703";
    private WindowState _beforeFullscreen;
    private Rect _beforeBounds = Rect.Empty;
    private bool _muted = true;
    private int _volume = 40;

    public MainWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => FitToScreen();
        Loaded += async (_, _) => await StartAsync();
        Closed += (_, _) => Shutdown();
        LocationChanged += (_, _) => _video?.Reposition();
        SizeChanged += (_, _) => _video?.Reposition();
        StateChanged += (_, _) => _video?.Reposition();
        _engine.Event += line => Dispatcher.BeginInvoke(() => OnEngineEvent(line));
        _engine.TsData += (buf, n) =>
        {
            _player?.Push(buf, n);
            _streamer?.Push(buf, n);
            _relaySrc?.Push(buf, n);
            _extStreamer?.Push(buf, n);
            _udpOut?.Push(buf, n);
            foreach (var pw in _pips) pw.Push(buf, n);
            _lavStreamer?.Push(buf, n);
        };
        _statsTimer.Tick += (_, _) => Post(_stats.Read(App.DataDir));
    }

    private async Task StartAsync()
    {
        // The tuner engine and LibVLC start first and in parallel with the web view: opening the BDA graph and
        // loading LibVLC's plugins take the longest. Each step is timed in the log ("Startup:").
        _engine.Start();
        _engine.Send("{\"cmd\":\"list\"}");
        _license = new License.LicenseService(_store, Http);
        _license.Changed += d => Dispatcher.BeginInvoke(() => OnLicense(d));
        _ = _license.CheckAsync();
        _licenseTimer.Tick += (_, _) => { if (_license != null) _ = _license.CheckAsync(); };
        _licenseTimer.Start();
        _update = new Update.UpdateService(Http);
        _update.Changed += () => Dispatcher.BeginInvoke(() => OnUpdate());
        _updateTimer.Tick += (_, _) => { if (_update != null) _ = _update.CheckAsync(); };   // the first check runs at uiReady (keeps start-up light)
        _uiWatchdog.Tick += OnUiWatchdog;     // if the interface never signals ready, fall back to safe graphics mode
        Log.Info($"Startup: engine started at {_startClock.ElapsedMilliseconds} ms");
        // Safe graphics mode (set by the user or by the watchdog): also decode video in software, because the same
        // weak / virtual GPUs that give a black WebView2 also give black video with d3d11va hardware decoding.
        bool gpuOff = File.Exists(GpuOffFlag) || Environment.GetEnvironmentVariable("MOUADDVB_DISABLE_GPU") == "1";
        if (gpuOff) Log.Info("Video: hardware decoding disabled (safe graphics mode).");
        _video = new VideoWindow(this, Web);
        var videoHandle = _video.Handle;
        var subArgs = SubtitleArgs();
        var playerTask = Task.Run(() =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var p = new TvPlayer(videoHandle, hardwareDecoding: !gpuOff, subArgs);
            Log.Info($"Startup: LibVLC ready in {sw.ElapsedMilliseconds} ms");
            return p;
        });

        try
        {
            // Some machines (old or virtual GPUs, remote desktop) render a black WebView2 unless GPU acceleration is off.
            // The flag is set by the user or automatically by the start-up watchdog below, and persists for next launch.
            var opts = new CoreWebView2EnvironmentOptions();
            if (gpuOff) opts.AdditionalBrowserArguments = "--disable-gpu --disable-gpu-compositing";
            var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(App.DataDir, "webview"), opts);
            await Web.EnsureCoreWebView2Async(env);
            if (gpuOff) Log.Info("WebView2: GPU acceleration disabled (safe graphics mode).");
        }
        catch (WebView2RuntimeNotFoundException)
        {
            MessageBox.Show(this, $"YOURINADVB needs the Microsoft Edge WebView2 Runtime.\n\nInstall it from:\n{WebView2DownloadUrl}\n\nthen start YOURINADVB again.", "YOURINADVB");
            try { Process.Start(new ProcessStartInfo(WebView2DownloadUrl) { UseShellExecute = true }); } catch (Exception ex) { Log.Warn($"Open WebView2 download page: {ex.Message}"); }
            Close();
            return;
        }
        catch (Exception ex)
        {
            Log.Error("WebView2 failed to initialize", ex);
            if (!gpuOff)
            {
                try { File.WriteAllText(GpuOffFlag, "1"); } catch (Exception wex) { Log.Warn($"Write GPU-off flag: {wex.Message}"); }
                MessageBox.Show(this, "YOURINADVB could not start its interface. It will use safe graphics mode next time — please start YOURINADVB again.", "YOURINADVB");
            }
            else
            {
                MessageBox.Show(this, "YOURINADVB could not start its interface (WebView2). Please reinstall the Microsoft Edge WebView2 Runtime, then try again.", "YOURINADVB");
            }
            Close();
            return;
        }
        Log.Info($"Startup: web view ready at {_startClock.ElapsedMilliseconds} ms");

        _core = Web.CoreWebView2;
        var s = _core.Settings;
        s.AreDefaultContextMenusEnabled = false;
        s.AreDevToolsEnabled = false;
        s.IsZoomControlEnabled = false;
        s.IsStatusBarEnabled = false;
        s.AreBrowserAcceleratorKeysEnabled = false;
        // Needs a recent WebView2 Runtime (ICoreWebView2Settings9); on an older runtime it throws and would otherwise
        // abort start-up before the page loads (a black window). It only enables dragging the custom title bar, so
        // skip it when unsupported and let the interface load normally.
        try { s.IsNonClientRegionSupportEnabled = true; }
        catch (Exception ex) { Log.Warn($"WebView2: IsNonClientRegionSupportEnabled unsupported — update the WebView2 Runtime for a draggable title bar ({ex.Message})"); }

        var www = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        _core.SetVirtualHostNameToFolderMapping("nova.app", www, CoreWebView2HostResourceAccessKind.Deny);
        Directory.CreateDirectory(PiconDir);
        _core.SetVirtualHostNameToFolderMapping("picons.nova.app", PiconDir, CoreWebView2HostResourceAccessKind.Allow);
        var state = _store.Get(StateKey) ?? "null";
        _stateScript = await _core.AddScriptToExecuteOnDocumentCreatedAsync($"window.__NOVA_STATE={state};");
        _core.WebMessageReceived += OnMessage;
        _core.Navigate("https://nova.app/index.html");
        _uiWatchdog.Start();      // expects a "uiReady" message soon; a black interface never sends one
        Log.Info($"Startup: interface loading at {_startClock.ElapsedMilliseconds} ms ({state.Length / 1024} KB of saved state)");

        _osd = new OsdWindow(_video.Handle, PiconDir);
        _video.Osd = _osd;
        _osd.ActionRequested += OnTrackAction;
        _osd.Hovered += on => Post(new JsonObject { ["evt"] = "osdHover", ["on"] = on }.ToJsonString());
        _video.FullscreenToggle += () => Post("{\"evt\":\"toggleFs\"}");
        _video.PointerMoved += () => Post("{\"evt\":\"videoMouse\"}");
        _video.KeyPressed += k => Post(new JsonObject { ["evt"] = "videoKey", ["key"] = k }.ToJsonString());
        _video.Wheel += d => Post(new JsonObject { ["evt"] = "videoWheel", ["delta"] = d }.ToJsonString());
        _statsTimer.Start();

        try { _player = await playerTask; }
        catch (Exception ex)
        {
            Log.Error("LibVLC could not start", ex);
            return;
        }
        _player.SetPicture(_pic[0], _pic[1], _pic[2], _pic[3], _pic[4]);    // picture and audio channel chosen before LibVLC was ready
        _player.SetStereo(_stereo);
        _player.VideoSizeKnown += (w, h, sid) => Dispatcher.BeginInvoke(() => Post(new JsonObject { ["evt"] = "videoInfo", ["width"] = w, ["height"] = h, ["sid"] = sid }.ToJsonString()));
        _player.AudioDelayApplied += ms => Dispatcher.BeginInvoke(() => Post(new JsonObject { ["evt"] = "audioDelay", ["ok"] = ms != null, ["ms"] = ms }.ToJsonString()));
        _player.StateChanged += st => Dispatcher.BeginInvoke(() => Post(new JsonObject { ["evt"] = "player", ["state"] = st }.ToJsonString()));
        // A black picture with sound means the GPU's hardware decoder failed. Switch to software decoding, remember
        // it for next launch, and replay the channel.
        _player.HardwareDecodeFailed += () => Dispatcher.BeginInvoke(() =>
        {
            Log.Warn("Video: hardware decoder failed - using software decoding and replaying the channel.");
            try { if (!File.Exists(GpuOffFlag)) File.WriteAllText(GpuOffFlag, "1"); } catch (Exception ex) { Log.Warn($"Write GPU-off flag: {ex.Message}"); }
            _player?.Replay();
        });
        if (_pendingPlay != null)
        {
            var p = _pendingPlay;
            _pendingPlay = null;
            _player.Play(_currentSid, ReadPlayOptions(p["opts"] as JsonObject));   // the engine already has the program
            _player.SetVolume(_volume);
            _player.SetMute(_muted);
        }

        // not needed to show the interface: copied in the background once it runs
        _ = Task.Run(() =>
        {
            try { var daily = _store.DailyBackup(); if (daily != null) Log.Info($"Database copy: {daily}"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException) { Log.Warn($"Daily database copy failed: {ex.Message}"); }
        });
    }

    /// <summary>
    /// Engine events go to the interface. Before the page is ready the tuner list arrives here, and the tuner the
    /// viewer used last is opened at once, so the slow graph build overlaps with the page loading.
    /// </summary>
    private void OnEngineEvent(string line)
    {
        if (!_earlyDone && !_webReady && _earlyIndex < 0 && line.Contains("\"evt\":\"devices\""))
        {
            try
            {
                int count = (JsonNode.Parse(line)?["tuners"] as JsonArray)?.Count ?? 0;
                if (count > 0)
                {
                    _earlyIndex = SavedDeviceIndex(count);
                    _engine.Send(new JsonObject { ["cmd"] = "open", ["index"] = _earlyIndex }.ToJsonString());
                    Log.Info($"Startup: opening tuner {_earlyIndex} at {_startClock.ElapsedMilliseconds} ms");
                }
            }
            catch (JsonException) { }
        }
        else if (_earlyIndex >= 0 && _earlyOpened == null && line.Contains("\"evt\":\"opened\""))
        {
            _earlyOpened = line;
            _heldOpen = null;
            Log.Info($"Startup: tuner open at {_startClock.ElapsedMilliseconds} ms");
        }
        else if (_earlyIndex >= 0 && _earlyOpened == null && line.Contains("\"evt\":\"error\"") && line.Contains("\"cmd\":\"open\""))
        {
            // the early open failed: from now on the interface opens the tuner itself
            Log.Warn("Startup: early tuner open failed");
            _earlyIndex = -1;
            _earlyDone = true;
            if (_heldOpen != null) { _engine.Send(_heldOpen); _heldOpen = null; }
        }
        Post(line);
    }

    /// <summary>
    /// Subtitle size, position and file encoding from Settings. LibVLC takes them when it starts, so a change
    /// applies from the next start of YOURINADVB (the Settings page says so).
    /// </summary>
    private List<string> SubtitleArgs()
    {
        var args = new List<string>();
        try
        {
            var set = JsonNode.Parse(_store.Get(StateKey) ?? "null")?["settings"];
            static int Int(JsonNode? n, int def) => n is JsonValue v ? (v.TryGetValue(out int i) ? i : int.TryParse((string?)v, out var j) ? j : def) : def;
            int size = Math.Clamp(Int(set?["subSize"], 100), 50, 300);
            int margin = Math.Clamp(Int(set?["subMargin"], 0), 0, 300);
            string enc = (string?)set?["subEnc"] ?? "";
            if (size != 100) args.Add($"--sub-text-scale={size}");
            if (margin > 0) args.Add($"--sub-margin={margin}");
            if (enc is "Windows-1256" or "Windows-1252" or "UTF-8" or "ISO-8859-6") args.Add($"--subsdec-encoding={enc}");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { Log.Warn($"Subtitle settings not read: {ex.Message}"); }
        if (args.Count > 0) Log.Info($"Subtitles: {string.Join(' ', args)}");
        return args;
    }

    /// <summary>The user picks a subtitle file for what plays now.</summary>
    private void PickSubtitleFile()
    {
        var dlg = new OpenFileDialog { Filter = "Subtitles (*.srt;*.ass;*.ssa;*.vtt;*.sub;*.smi)|*.srt;*.ass;*.ssa;*.vtt;*.sub;*.smi|All files|*.*", Title = "YOURINADVB" };
        if (dlg.ShowDialog(this) != true) return;
        bool ok = _player?.AddSubtitleFile(dlg.FileName) ?? false;
        Log.Info($"Subtitle file {(ok ? "added" : "refused")}: {Path.GetFileName(dlg.FileName)}");
        Post(new JsonObject { ["evt"] = "subFileLoaded", ["ok"] = ok, ["name"] = Path.GetFileName(dlg.FileName) }.ToJsonString());
    }

    /// <summary>The tuner chosen in Settings (settings.device in the saved state), as the interface would pick it.</summary>
    private int SavedDeviceIndex(int count)
    {
        try
        {
            var dev = JsonNode.Parse(_store.Get(StateKey) ?? "null")?["settings"]?["device"];
            int i = dev is JsonValue v ? (v.TryGetValue(out int n) ? n : int.TryParse((string?)v, out var p) ? p : 0) : 0;
            return i >= 0 && i < count ? i : 0;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException) { return 0; }
    }

    private void Post(string json)
    {
        if (_webReady) _core?.PostWebMessageAsJson(json);
    }

    private void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            var msg = JsonNode.Parse(e.WebMessageAsJson)!.AsObject();
            var cmd = (string?)msg["cmd"] ?? "";
            if ((string?)msg["to"] == "engine")
            {
                msg.Remove("to");
                string? openSrc = (string?)msg["source"];
                bool plainOpen = string.IsNullOrEmpty(openSrc) || openSrc.Equals("bda", StringComparison.OrdinalIgnoreCase);
                if (cmd == "open" && !_earlyDone && _earlyIndex >= 0 && !plainOpen) _earlyDone = true;   // another source: a real open
                if (cmd == "open" && !_earlyDone && _earlyIndex >= 0)
                {
                    _earlyDone = true;
                    if (((int?)msg["index"] ?? 0) == _earlyIndex)
                    {
                        // already opening or open: no second graph build
                        if (_earlyOpened != null) Post(_earlyOpened);
                        else _heldOpen = msg.ToJsonString();     // sent after all if the early open fails
                        return;
                    }
                }
                _engine.Send(msg.ToJsonString());
                return;
            }
            Handle(cmd, msg);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException or UnauthorizedAccessException or FormatException or ArgumentException)
        {
            Log.Error("Interface message", ex);
        }
    }

    /// <summary>Playing needs a valid trial or license, checked here and not only in the page.</summary>
    private bool LicenseBlocked => _license != null && !_license.Decision.Allowed && !_licenseOkThisSession && _license.Decision.State != "checking";

    private void OnLicense(LicenseDecision d)
    {
        if (d.Allowed && d.State != "checking") _licenseOkThisSession = true;
        if (_license != null) Post(_license.ToJson().ToJsonString());
    }

    private void OnUpdate()
    {
        if (_update == null) return;
        Post(_update.ToJson().ToJsonString());
        if (_update.State == "ready") RunInstaller();      // the download finished and verified: install and quit
    }

    /// <summary>If the interface never reported ready, it is likely a black-screen graphics issue: enable safe graphics mode for next launch.</summary>
    private void OnUiWatchdog(object? sender, EventArgs e)
    {
        _uiWatchdog.Stop();
        if (_webReady) return;
        Log.Warn("Startup: the interface did not signal ready in time (possible graphics issue).");
        if (!File.Exists(GpuOffFlag) && Environment.GetEnvironmentVariable("MOUADDVB_DISABLE_GPU") != "1")
        {
            try { File.WriteAllText(GpuOffFlag, "1"); } catch (Exception ex) { Log.Warn($"Write GPU-off flag: {ex.Message}"); }
            MessageBox.Show(this, "The YOURINADVB interface did not load (this can be a graphics problem). Safe graphics mode has been enabled — please close and reopen YOURINADVB.", "YOURINADVB");
        }
    }

    /// <summary>Runs the downloaded installer silently and closes the app so it can replace the files, then it relaunches us.</summary>
    private void RunInstaller()
    {
        var path = _update?.InstallerPath;
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
        try
        {
            Log.Info($"Update: launching installer {path}");
            Process.Start(new ProcessStartInfo(path) { Arguments = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART", UseShellExecute = true });
        }
        catch (Exception ex) { Log.Error("Update: could not start the installer", ex); return; }
        Application.Current.Shutdown();
    }

    private void Handle(string cmd, JsonObject m)
    {
        if (cmd is "play" or "playFile" or "iptvPlay" or "radioPlay" && LicenseBlocked)
        {
            Post(new JsonObject { ["evt"] = "licenseRequired" }.ToJsonString());
            return;
        }
        switch (cmd)
        {
            case "licenseCheck":
                if (_license != null) _ = _license.CheckAsync();
                break;
            case "licenseActivate":
                _ = ActivateLicenseAsync((string?)m["key"] ?? "");
                break;
            case "updateCheck":
                if (_update != null) _ = _update.CheckAsync();
                break;
            case "updateInstall":
                if (_update != null) _ = _update.DownloadAsync();
                break;
            case "updatePage":
                {
                    var u = (string?)m["url"];
                    if (!string.IsNullOrEmpty(u) && Uri.TryCreate(u, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http")
                        Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
                }
                break;
            case "uiReady":
                _webReady = true;
                _uiWatchdog.Stop();
                _restoring = false;
                Log.Info($"Startup: interface ready at {_startClock.ElapsedMilliseconds} ms (page script {(int?)m["bootMs"] ?? -1} ms)");
                if (!_earlyDone && _earlyOpened != null) { _earlyDone = true; Post(_earlyOpened); }
                if (_license != null) Post(_license.ToJson().ToJsonString());
                Post(new JsonObject { ["evt"] = "appInfo", ["version"] = _update?.CurrentVersion ?? "" }.ToJsonString());
                if (_update != null) { Post(_update.ToJson().ToJsonString()); if (_update.AutoCheck) _ = _update.CheckAsync(); _updateTimer.Start(); }
                _engine.Send("{\"cmd\":\"list\"}");
                break;
            case "saveState":
                if (_restoring) break;           // the old page must not write over the restored database
                // "json": the page sends its state already as text (one serialization); "state": older pages
                var json = (string?)m["json"] ?? m["state"]?.ToJsonString();
                if (json != null) _store.SetLater(StateKey, json);
                break;
            case "videoRect":
                _video?.SetRect((double)m["x"]!, (double)m["y"]!, (double)m["w"]!, (double)m["h"]!, (double)m["dpr"]!, (bool)m["show"]!);
                _player?.SetWindowSize((int)(double)m["w"]!, (int)(double)m["h"]!);
                break;
            case "play":
                int relayGeneration = Interlocked.Increment(ref _relayPlayGeneration);
                _currentSid = (int)m["sid"]!;
                _streamer?.SetService(_currentSid);
                _extStreamer?.SetService(_currentSid);
                _udpOut?.SetService(_currentSid);
                if (m["relay"] is JsonObject relay && _player != null)
                {
                    _pendingPlay = null;
                    _ = PlayRelayAsync(relay, m, relayGeneration);
                }
                else if (!PlayWithLav(m))
                {
                    if (_player is null) { _pendingPlay = m; Log.Info("Channel asked for before LibVLC was ready: played when it is"); }
                    else _pendingPlay = null;
                    _player?.Play(_currentSid, ReadPlayOptions(m["opts"] as JsonObject));
                    _player?.SetVolume(_volume);
                    _player?.SetMute(_muted);
                }
                // the engine watches this program's PMT and tells the MD-API plugins about it
                var prog = (JsonObject)m.DeepClone();
                prog["cmd"] = "program";
                _engine.Send(prog.ToJsonString());
                break;
            case "playFile":
                _engine.Send("{\"cmd\":\"programStop\"}");
                _lav?.Stop();
                _player?.PlayFile((string)m["path"]!, ReadPlayOptions(m["opts"] as JsonObject));
                _player?.SetVolume(_volume);
                _player?.SetMute(_muted);
                break;
            case "stop":
                _player?.Stop();
                _lav?.Stop();
                _engine.Send("{\"cmd\":\"programStop\"}");
                break;
            case "volume":
                _volume = (int)m["value"]!;
                _player?.SetVolume(_volume);
                _lav?.SetVolume(_volume);
                break;
            case "mute":
                _muted = (bool)m["value"]!;
                _player?.SetMute(_muted);
                _lav?.SetMute(_muted);
                break;
            case "aspect":
                _player?.SetAspect((string)m["value"]!);
                break;
            case "picture":
                _pic = [(double?)m["brightness"] ?? 1, (double?)m["contrast"] ?? 1, (double?)m["saturation"] ?? 1, (double?)m["gamma"] ?? 1, (double?)m["hue"] ?? 0];
                _player?.SetPicture(_pic[0], _pic[1], _pic[2], _pic[3], _pic[4]);
                break;
            case "stereo":
                _stereo = (string?)m["mode"] ?? "stereo";
                _player?.SetStereo(_stereo);
                break;
            case "tracks":
                SendTracks();
                break;
            case "subFile":
                PickSubtitleFile();
                break;
            case "setAudio":
                _player?.SetAudioTrack((int)m["id"]!);
                break;
            case "setSub":
                _player?.SetSubtitle((int)m["id"]!);
                break;
            case "windowMin":
                WindowState = WindowState.Minimized;
                break;
            case "windowMax":
                WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
                break;
            case "windowClose":
                Close();
                break;
            case "fullscreen":
                SetFullscreen((bool)m["on"]!);
                break;
            case "e2Api":
                _ = E2ApiAsync(m);
                break;
            case "playStream":
            {
                // a direct network stream (an IPTV service inside an Enigma2 bouquet): http(s), rtsp, rtmp, udp only
                string url = ((string?)m["url"] ?? "").Trim();
                bool okScheme = Uri.TryCreate(url, UriKind.Absolute, out var su) && su.Scheme is "http" or "https" or "rtsp" or "rtmp" or "udp" or "rtp";
                if (!okScheme || _player is null) { Post(new JsonObject { ["evt"] = "streamError", ["error"] = okScheme ? "player" : "address" }.ToJsonString()); break; }
                _engine.Send("{\"cmd\":\"programStop\"}");
                _lav?.Stop();
                _player.PlayUrl(url, ReadPlayOptions(m["opts"] as JsonObject), $"stream {NOVA.Core.Iptv.Redact(url)}");
                _player.SetVolume(_volume);
                _player.SetMute(_muted);
                break;
            }
            case "fetchText":
                _ = FetchAsync((string)m["url"]!, (string?)m["id"], (string?)m["cache"], (bool?)m["preferCache"] ?? false);
                break;
            case "feedsFetch":
                _ = FeedsFetchAsync();
                break;
            case "osd":
                _osd?.Update(m["data"] as JsonObject, (bool?)m["show"] ?? false);
                break;
            case "cycleAudio":
                OnTrackAction("audio");
                break;
            case "cycleSub":
                OnTrackAction("sub");
                break;
            case "teletext":
                OnTrackAction("txt");
                break;
            case "piconFetch":
                _ = PiconFetchAsync(m);
                break;
            case "piconWrite":
                PiconWrite(m);
                break;
            case "epgSave":
                if (_restoring) break;
                _store.SetLater(EpgKey, m["data"]!.ToJsonString());
                break;
            case "epgLoad":
                // read off the interface thread; the guide can be several megabytes
                _ = Task.Run(() => _store.Get(EpgKey) ?? "null").ContinueWith(t =>
                    Dispatcher.BeginInvoke(() => Post("{\"evt\":\"epgData\",\"data\":" + (t.IsCompletedSuccessfully ? t.Result : "null") + "}")), TaskScheduler.Default);
                break;
            case "dbBackups":
                PostBackups();
                break;
            case "dbBackupNow":
                try { _store.Backup("manual"); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException) { Log.Error("Database copy", ex); }
                PostBackups();
                break;
            case "dbRestore":
                _ = RestoreDatabaseAsync((string?)m["name"] ?? "");
                break;
            case "iptvSubs" or "iptvSave" or "iptvImport" or "iptvDelete" or "iptvRefresh" or "iptvCats" or "iptvItems"
                or "iptvSearch" or "iptvSeries" or "iptvInfo" or "iptvPlay":
                _ = IptvAsync(cmd, m);
                break;
            case "weather" or "weatherFind":
                _ = WeatherAsync(cmd, m);
                break;
            case "radioPlay":
                _ = RadioPlayAsync((string?)m["station"], (string?)m["url"] ?? "", (int?)m["volume"] ?? 70);
                break;
            case "radioStop":
                _radio?.Stop();
                _player?.SuspendAudio(false);    // also when the station had not started yet
                break;
            case "radioVolume":
                _radio?.SetVolume((int?)m["value"] ?? 70);
                break;
            case "radioMute":
                _radio?.SetMute((bool?)m["value"] ?? false);
                break;
            case "piconClear":
                Post(new JsonObject { ["evt"] = "piconCleared", ["id"] = (string?)m["id"], ["count"] = PiconClear() }.ToJsonString());
                break;
            case "audioDelay":
                _player?.SetAudioDelay((int?)m["ms"] ?? 0);
                break;
            case "autostart":
                SetAutostart((bool?)m["on"] ?? false);
                break;
            case "logDays":
                Log.Cleanup(Math.Clamp((int?)m["days"] ?? 14, 1, 365));
                break;
            case "openUrl":
                OpenUrl((string?)m["url"]);
                break;
            case "snapshot":
                TakeSnapshot(m);
                break;
            case "showSnapshot":
                if (_lastSnapshot is { } snap && File.Exists(snap)) Process.Start("explorer.exe", $"/select,\"{snap}\"");
                break;
            case "openFolder":
                if (m["path"] != null) { OpenDataFolder((string?)m["path"]); break; }   // MD-API plugins and Csa folders
                var folder = (string?)m["key"] switch { "picons" => PiconDir, "plugins" => PluginDir, _ => App.DataDir };
                Directory.CreateDirectory(folder);
                Process.Start("explorer.exe", folder);
                break;
            case "pluginsList":
                ListPlugins();
                break;
            case "pluginInstall":
                InstallPlugin(m);
                break;
            case "pluginRemove":
                var dir = Path.Combine(PluginDir, SafeId((string?)m["dir"] ?? ""));
                if (dir != PluginDir && Directory.Exists(dir)) Directory.Delete(dir, true);
                ListPlugins();
                break;
            case "pluginExec":
                _ = ExecAsync(m);
                break;
            case "serverStream":
                ServerStream(m);
                break;
            case "extPlayers":
                Post(new JsonObject { ["evt"] = "extPlayers", ["list"] = DetectPlayers() }.ToJsonString());
                break;
            case "extBrowse":
                ExtBrowse();
                break;
            case "extOpen":
                ExtOpen(m);
                break;
            case "lavInfo":
                Post(new JsonObject { ["evt"] = "lavInfo", ["source"] = LavPlayer.Source() }.ToJsonString());
                break;
            case "pipOpen":
                PipOpen(m);
                break;
            case "pipClose":
                PipClose((int?)m["sid"] ?? 0);
                break;
            case "pipCloseAll":
                PipCloseAll();
                break;
            case "udpStart":
                UdpStart(m);
                break;
            case "udpStop":
                UdpStop();
                break;
            case "serverRemote":
                ServerRemote(m);
                break;
            case "remoteState":
                _remoteState = m["state"]?.ToJsonString() ?? "{}";
                break;
            case "saveFile":
                SaveFile((string)m["name"]!, (string)m["text"]!);
                break;
            case "pickFolder":
                PickFolder((string)m["key"]!);
                break;
            case "recPath":
                Post(new JsonObject { ["evt"] = "recPath", ["path"] = RecordingPath((string)m["folder"]!, (string)m["title"]!) }.ToJsonString());
                break;
            case "openLogs":
                System.Diagnostics.Process.Start("explorer.exe", Log.Directory_);
                break;
        }
    }

    /// <summary>
    /// IP Audio. The station player is created the first time it is needed (it is a second LibVLC). One sound at a
    /// time: when the station actually plays, the DVB audio track is switched off; when it stops, fails or drops,
    /// the DVB sound comes back at once (it is switched off again if a retry succeeds).
    /// </summary>
    private async Task RadioPlayAsync(string? station, string url, int volume)
    {
        _radioId = station;
        try
        {
            _radioTask ??= Task.Run(() =>
            {
                var r = new RadioPlayer();
                r.StateChanged += (st, n) => Dispatcher.BeginInvoke(() => OnRadioState(st, n));
                return r;
            });
            _radio = await _radioTask;
            _radio.SetVolume(volume);
            _radio.SetMute(false);
            _radio.Play(url);
        }
        catch (ArgumentException)
        {
            OnRadioState("failed", 0, "address");
        }
        catch (Exception ex) when (ex is LibVLCSharp.Shared.VLCException or InvalidOperationException)
        {
            Log.Error("IP Audio player", ex);
            OnRadioState("failed", 0, "player");
        }
    }

    private void OnRadioState(string state, int retry, string? message = null)
    {
        // playing: DVB sound off; anything else (connecting, retrying, failed, stopped): DVB sound on
        _player?.SuspendAudio(state == "playing");
        var o = new JsonObject { ["evt"] = "ipaudio", ["state"] = state, ["retry"] = retry, ["id"] = _radioId };
        if (message != null) o["message"] = message;
        Post(o.ToJsonString());
    }

    /// <summary>
    /// IPTV commands from the page. Each one answers with {reply:true, id, ok, ...}. Passwords and stream addresses
    /// stay in IptvService; errors are reported by kind only (no address, no user name in the log or the page).
    /// </summary>
    private async Task IptvAsync(string cmd, JsonObject m)
    {
        var reply = new JsonObject { ["reply"] = true, ["id"] = (string?)m["id"], ["ok"] = true };
        var svc = IptvSvc;
        string sub = (string?)m["sub"] ?? "", section = (string?)m["section"] ?? "live", item = (string?)m["item"] ?? "";
        try
        {
            switch (cmd)
            {
                case "iptvSubs":
                    reply["subs"] = await Task.Run(() => svc.List());
                    break;
                case "iptvSave":
                case "iptvImport":
                {
                    var data = m["data"] as JsonObject ?? new JsonObject();
                    var text = cmd == "iptvImport" ? (string?)m["text"] ?? "" : null;
                    if (text != null) { data["kind"] = "m3u"; data["fromFile"] = true; data["url"] = ""; }
                    var id = svc.Save(data);
                    reply["sub"] = id;
                    // a list kept on this PC is read again only when the user picks the file again
                    bool fromFile = text is null && (bool?)data["fromFile"] == true && ((string?)data["url"] ?? "").Length == 0;
                    try { if (!fromFile) reply["counts"] = await svc.RefreshAsync(id, text); }
                    catch when (data["id"] is null)
                    {
                        svc.Delete(id);              // a new subscription that does not work is not kept
                        reply.Remove("sub");
                        throw;
                    }
                    break;
                }
                case "iptvDelete":
                    svc.Delete(sub);
                    break;
                case "iptvRefresh":
                    reply["counts"] = await svc.RefreshAsync(sub);
                    break;
                case "iptvCats":
                    reply["cats"] = await Task.Run(() => svc.Categories(sub, section));
                    break;
                case "iptvItems":
                {
                    string? cat = m.ContainsKey("cat") && m["cat"] is not null ? (string?)m["cat"] : null;
                    var res = await Task.Run(() => svc.Items(sub, section, cat, (string?)m["q"], (int?)m["offset"] ?? 0, (int?)m["limit"] ?? 120));
                    reply["items"] = res["items"]!.DeepClone();
                    reply["total"] = res["total"]!.DeepClone();
                    break;
                }
                case "iptvSearch":
                    reply["items"] = await Task.Run(() => svc.Search((string?)m["q"] ?? "", 200));
                    break;
                case "iptvSeries":
                    reply["info"] = await svc.SeriesInfoAsync(sub, item);
                    break;
                case "iptvInfo":
                    reply["info"] = await svc.VodInfoAsync(sub, item);
                    break;
                case "iptvPlay":
                {
                    var url = svc.StreamUrl(sub, section, item, (string?)m["ext"]);
                    if (_player is null) throw new InvalidOperationException("player");
                    _engine.Send("{\"cmd\":\"programStop\"}");
                    _lav?.Stop();
                    _player.PlayUrl(url, ReadPlayOptions(m["opts"] as JsonObject), $"{section} {NOVA.Core.Iptv.Redact(url)}");
                    _player.SetVolume(_volume);
                    _player.SetMute(_muted);
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidDataException or ArgumentException
            or JsonException or IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or InvalidOperationException)
        {
            reply["ok"] = false;
            reply["error"] = ex switch
            {
                HttpRequestException h when h.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden => "login",
                HttpRequestException h when h.StatusCode != null || h.Message.StartsWith("HTTP", StringComparison.Ordinal) => "http",
                HttpRequestException => "network",
                TaskCanceledException => "timeout",
                InvalidDataException d => d.Message,            // login, empty, file
                ArgumentException a => "bad_" + a.Message.Split(' ')[0],
                JsonException => "format",
                InvalidOperationException => "player",
                _ => "storage",
            };
            Log.Warn($"IPTV {cmd}: {ex.GetType().Name} ({reply["error"]})");
        }
        Post(reply.ToJsonString());
    }

    /// <summary>Weather (MET Norway) and city search (OpenStreetMap Nominatim) for the page.</summary>
    private async Task WeatherAsync(string cmd, JsonObject m)
    {
        var reply = new JsonObject { ["reply"] = true, ["id"] = (string?)m["id"], ["ok"] = true };
        _weather ??= new WeatherService(Http, App.DataDir);
        try
        {
            if (cmd == "weatherFind") reply["places"] = await _weather.SearchAsync((string?)m["q"] ?? "", (string?)m["lang"] ?? "en");
            else reply["data"] = await _weather.ForecastAsync((double?)m["lat"] ?? throw new FormatException("lat"), (double?)m["lon"] ?? throw new FormatException("lon"));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or FormatException)
        {
            reply["ok"] = false;
            reply["error"] = ex switch { HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests } => "busy", HttpRequestException { StatusCode: not null } => "http", HttpRequestException => "network", TaskCanceledException => "timeout", JsonException => "format", _ => "bad" };
            Log.Warn($"Weather {cmd}: {ex.GetType().Name}");
        }
        Post(reply.ToJsonString());
    }

    private async Task ActivateLicenseAsync(string key)
    {
        if (_license is null) return;
        var error = await _license.ActivateAsync(key);
        Post(new JsonObject { ["evt"] = "licenseResult", ["ok"] = error is null, ["error"] = error }.ToJsonString());
    }

    private void PostBackups()
    {
        var list = new JsonArray(_store.Backups().Select(f => (JsonNode)new JsonObject { ["name"] = f.Name, ["size"] = f.Length, ["at"] = new DateTimeOffset(f.LastWriteTimeUtc).ToUnixTimeMilliseconds() }).ToArray());
        Post(new JsonObject { ["evt"] = "dbBackups", ["list"] = list, ["folder"] = _store.BackupDir }.ToJsonString());
    }

    /// <summary>Restores a database copy and reloads the interface with the restored channels and settings.</summary>
    private async Task RestoreDatabaseAsync(string name)
    {
        try
        {
            _restoring = true;
            _store.RestoreFrom(name);
            Log.Info($"Database restored from {name}");
            if (_core is null) return;
            if (_stateScript != null) _core.RemoveScriptToExecuteOnDocumentCreated(_stateScript);
            _stateScript = await _core.AddScriptToExecuteOnDocumentCreatedAsync($"window.__NOVA_STATE={_store.Get(StateKey) ?? "null"};");
            _webReady = false;
            _core.Reload();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            _restoring = false;
            Log.Error("Database restore", ex);
            Post(new JsonObject { ["evt"] = "dbRestoreFailed", ["message"] = ex.Message }.ToJsonString());
        }
    }

    /// <summary>Playback settings sent with "play"; missing fields keep the defaults.</summary>
    private static PlayOptions ReadPlayOptions(JsonObject? o)
    {
        var p = new PlayOptions();
        if (o is null) return p;
        p.HardwareDecoding = (bool?)o["hw"] ?? true;
        p.BufferMs = (int?)o["buffer"] ?? 600;
        p.Deinterlace = (string?)o["deint"] ?? "Auto";
        p.AudioLanguage = (string?)o["alang"] ?? "";
        p.SubtitleLanguage = (string?)o["slang"] ?? "";
        p.AudioDelayMs = (int?)o["delayMs"] ?? 0;
        return p;
    }

    /// <summary>Start with Windows: a value under HKCU Run that points to this exe, removed when turned off.</summary>
    private void SetAutostart(bool on)
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        bool ok = false;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (key != null)
            {
                var exe = Environment.ProcessPath ?? "";
                key.DeleteValue("MouadDVB", throwOnMissingValue: false);          // the entry of the old name
                if (on && exe.Length > 0) key.SetValue("YOURINADVB", $"\"{exe}\"");
                else key.DeleteValue("YOURINADVB", throwOnMissingValue: false);
                ok = true;
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            Log.Warn($"Autostart: {ex.Message}");
        }
        Post(new JsonObject { ["evt"] = "autostart", ["on"] = on, ["ok"] = ok }.ToJsonString());
    }

    /// <summary>Opens a folder of the app's data directory (plugins, Csa) in Explorer; other paths are refused.</summary>
    private static void OpenDataFolder(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        var full = Path.GetFullPath(path);
        if (!full.StartsWith(Path.GetFullPath(App.DataDir), StringComparison.OrdinalIgnoreCase)) { Log.Warn($"Folder outside the data directory refused: {full}"); return; }
        Directory.CreateDirectory(full);
        Process.Start("explorer.exe", $"\"{full}\"");
    }

    private static string RecordingPath(string folder, string title)
    {
        Directory.CreateDirectory(folder);
        foreach (var c in Path.GetInvalidFileNameChars()) title = title.Replace(c, '_');
        return Path.Combine(folder, $"{DateTime.Now:yyyy-MM-dd HHmm} {title}.ts");
    }

    private void SendTracks()
    {
        if (_player is null) return;
        var msg = new JsonObject
        {
            ["evt"] = "tracks",
            ["audio"] = new JsonArray(_player.AudioTracks().Select(t => (JsonNode)new JsonObject { ["id"] = t.Id, ["name"] = t.Name }).ToArray()),
            ["subs"] = new JsonArray(_player.Subtitles().Select(t => (JsonNode)new JsonObject { ["id"] = t.Id, ["name"] = t.Name }).ToArray()),
        };
        Post(msg.ToJsonString());
    }

    /// <summary>Keeps the window inside the screen's work area on startup. The design size (1672x941) is larger than
    /// many laptops/TVs; with a borderless window centred on a smaller screen the top edge - where the
    /// minimise/maximise/close buttons live - falls off-screen, so the window can't be grabbed or resized. This
    /// shrinks it to fit, lowers the minimum size on small screens, maximises as a last resort, and re-centres.
    /// Values are device-independent pixels, so Windows display scaling (DPI) is already handled.</summary>
    private void FitToScreen()
    {
        try
        {
            var wa = SystemParameters.WorkArea;
            if (wa.Width <= 0 || wa.Height <= 0) return;
            const double margin = 24;
            double maxW = wa.Width - margin, maxH = wa.Height - margin;
            if (MinWidth > maxW) MinWidth = Math.Max(720, maxW);
            if (MinHeight > maxH) MinHeight = Math.Max(460, maxH);
            if (Width > wa.Width || Height > wa.Height)
            {
                if (maxW < MinWidth || maxH < MinHeight) { WindowState = WindowState.Maximized; return; }
                Width = Math.Min(Width, maxW);
                Height = Math.Min(Height, maxH);
            }
            Left = wa.Left + (wa.Width - Width) / 2;
            Top = wa.Top + (wa.Height - Height) / 2;
        }
        catch (Exception ex) { Log.Warn($"FitToScreen: {ex.Message}"); }
    }

    private void SetFullscreen(bool on)
    {
        if (on == _fullscreen) return;
        _fullscreen = on;
        if (on)
        {
            _beforeFullscreen = WindowState;
            _beforeBounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        }
        WindowState = WindowState.Normal;
        ResizeMode = on ? ResizeMode.NoResize : ResizeMode.CanResize;
        Topmost = on;
        var screen = on ? ScreenBounds.Of(this) : null;
        if (screen is { } r)
        {
            // the whole monitor, taskbar included: the picture keeps its own shape with no side bars
            Left = r.Left; Top = r.Top; Width = r.Width; Height = r.Height;
        }
        else if (on) WindowState = WindowState.Maximized;
        else
        {
            if (!_beforeBounds.IsEmpty && _beforeBounds.Width > 100) { Left = _beforeBounds.Left; Top = _beforeBounds.Top; Width = _beforeBounds.Width; Height = _beforeBounds.Height; }
            WindowState = _beforeFullscreen;
        }
    }

    private static HttpClient CreateHttp()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("YOURINADVB/1.1");
        return http;
    }

    private static string CachePath(string name) => Path.Combine(PiconDir, Path.GetFileName(name));

    /// <summary>
    /// Downloads text for the interface. Gzip files (XMLTV guides) are unpacked. With a cache name the text
    /// is also kept on disk, so logo indexes work offline; preferCache uses a copy younger than a week.
    /// </summary>
    /// <summary>
    /// Feed keys (Feed Keys screen): the posts of the owner's key channel through the license server. The last good
    /// answer is kept in feeds-cache.json and sent when the server cannot be reached, marked "cached".
    /// </summary>
    private async Task FeedsFetchAsync()
    {
        var reply = new JsonObject { ["evt"] = "feeds", ["ok"] = false };
        var cacheFile = Path.Combine(App.DataDir, "feeds-cache.json");
        try
        {
            if (_license is null) { reply["error"] = "unconfigured"; Post(reply.ToJsonString()); return; }
            var (text, error) = await _license.FeedsAsync();
            if (text != null)
            {
                reply["ok"] = true;
                reply["text"] = text;
                try { Directory.CreateDirectory(Path.GetDirectoryName(cacheFile)!); await File.WriteAllTextAsync(cacheFile, text); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Warn($"Feed keys cache: {ex.Message}"); }
            }
            else
            {
                reply["error"] = error ?? "offline";
                if (File.Exists(cacheFile))
                {
                    try { reply["text"] = await File.ReadAllTextAsync(cacheFile); reply["ok"] = true; reply["cached"] = true; }
                    catch (IOException) { /* stays a failure */ }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            reply["error"] = ex.Message;
        }
        Post(reply.ToJsonString());
    }

    private async Task FetchAsync(string url, string? id, string? cache, bool preferCache)
    {
        var reply = new JsonObject { ["evt"] = "fetched", ["ok"] = false, ["id"] = id };
        try
        {
            if (cache is not null && preferCache && File.Exists(CachePath(cache)) && File.GetLastWriteTimeUtc(CachePath(cache)) > DateTime.UtcNow.AddDays(-7))
            {
                reply["text"] = await File.ReadAllTextAsync(CachePath(cache));
                reply["ok"] = true;
                reply["cached"] = true;
                Post(reply.ToJsonString());
                return;
            }
            if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                throw new HttpRequestException("Only http and https addresses are allowed");
            var bytes = await Http.GetByteArrayAsync(url);
            if (bytes.Length > 2 && bytes[0] == 0x1F && bytes[1] == 0x8B)
            {
                using var gz = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
                using var plain = new MemoryStream();
                await gz.CopyToAsync(plain);
                bytes = plain.ToArray();
            }
            var text = Encoding.UTF8.GetString(bytes);
            reply["text"] = text;
            reply["ok"] = true;
            if (cache is not null) await File.WriteAllTextAsync(CachePath(cache), text);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Log.Warn($"Download failed: {ex.Message}");
            if (cache is not null && File.Exists(CachePath(cache)))
            {
                try
                {
                    reply["text"] = await File.ReadAllTextAsync(CachePath(cache));
                    reply["ok"] = true;
                    reply["cached"] = true;
                }
                catch (IOException) { /* the reply stays a failure */ }
            }
        }
        Post(reply.ToJsonString());
    }

    private static string SafeName(string name)
    {
        var sb = new StringBuilder();
        foreach (var c in name.ToLowerInvariant())
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-') sb.Append(c);
        var s = sb.ToString();
        return s.Length == 0 ? "logo" : s.Length > 80 ? s[..80] : s;
    }

    /// <summary>
    /// Downloads a channel logo, trying each address in turn. PNG and JPEG are checked and saved in the picon folder;
    /// SVG text goes back to the interface, which turns it into a PNG (the info bar window cannot draw SVG).
    /// A logo already in the folder is reused instead of downloaded again, unless "force" is set.
    /// Each address gets 20 seconds and one retry after a timeout or a server error.
    /// </summary>
    private async Task PiconFetchAsync(JsonObject m)
    {
        var reply = new JsonObject { ["evt"] = "piconFetched", ["id"] = (string?)m["id"], ["ok"] = false };
        var name = SafeName((string?)m["name"] ?? "logo");
        if ((bool?)m["force"] != true)
        {
            foreach (var ext in new[] { ".png", ".jpg" })
            {
                var have = new FileInfo(Path.Combine(PiconDir, name + ext));
                if (have.Exists && have.Length > 0 && IsImage(File.ReadAllBytes(have.FullName)) != null)
                {
                    reply["ok"] = true; reply["file"] = have.Name; reply["cached"] = true;
                    Post(reply.ToJsonString());
                    return;
                }
            }
        }
        foreach (var node in (m["urls"] as JsonArray) ?? new JsonArray())
        {
            var url = (string?)node;
            if (url is null || !(url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))) continue;
            byte[]? bytes = null;
            for (int attempt = 0; attempt < 2 && bytes is null; attempt++)
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                    using var resp = await Http.GetAsync(url, cts.Token);
                    if ((int)resp.StatusCode >= 500) continue;               // server trouble: one more try
                    if (!resp.IsSuccessStatusCode) break;                   // 404 and the like: next address
                    bytes = await resp.Content.ReadAsByteArrayAsync(cts.Token);
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
                {
                    Log.Warn($"Logo download failed ({attempt + 1}/2): {ex.Message}");
                }
            }
            if (bytes is null || bytes.Length < 8 || bytes.Length > 4_000_000) continue;
            try
            {
                var ext = IsImage(bytes);
                if (ext != null)
                {
                    var file = name + ext;
                    await File.WriteAllBytesAsync(Path.Combine(PiconDir, file), bytes);
                    reply["file"] = file;
                }
                else
                {
                    var text = Encoding.UTF8.GetString(bytes);
                    if (!text.Contains("<svg", StringComparison.OrdinalIgnoreCase)) continue;
                    reply["svg"] = text;
                }
                reply["ok"] = true;
                reply["url"] = url;
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"Logo could not be saved: {ex.Message}");
            }
        }
        Post(reply.ToJsonString());
    }

    private static string? IsImage(byte[] b) => NOVA.Core.ImageCheck.Extension(b);

    /// <summary>Deletes the downloaded logo files (PNG and JPEG); logo indexes stay. Returns how many were deleted.</summary>
    private int PiconClear()
    {
        int n = 0;
        if (!Directory.Exists(PiconDir)) return 0;
        foreach (var f in Directory.EnumerateFiles(PiconDir).Where(f => f.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)))
        {
            try { File.Delete(f); n++; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Warn($"Logo not deleted: {ex.Message}"); }
        }
        Log.Info($"Logo cache cleared: {n} files");
        return n;
    }

    private void PiconWrite(JsonObject m)
    {
        var file = SafeName((string?)m["name"] ?? "logo") + ".png";
        var bytes = Convert.FromBase64String((string)m["b64"]!);
        if (IsImage(bytes) != ".png") { Post(new JsonObject { ["evt"] = "piconSaved", ["id"] = (string?)m["id"] }.ToJsonString()); return; }
        File.WriteAllBytes(Path.Combine(PiconDir, file), bytes);
        Post(new JsonObject { ["evt"] = "piconSaved", ["id"] = (string?)m["id"], ["file"] = file }.ToJsonString());
    }

    private static void OpenUrl(string? url)
    {
        if (url is null || !Uri.TryCreate(url, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttps && u.Scheme != Uri.UriSchemeHttp)) return;
        Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true });
    }

    // ---------- Plugins ----------

    private static string SafeId(string id)
    {
        var sb = new StringBuilder();
        foreach (var c in id.ToLowerInvariant())
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_' or '.') sb.Append(c);
        var s = sb.ToString().Trim('.');
        return s.Length > 60 ? s[..60] : s;
    }

    /// <summary>
    /// Plugins live in %LOCALAPPDATA%\YOURINADVB\addons, one folder each with plugin.json and main.js.
    /// The interface runs them; this only reads the files. A guide is placed in the folder the first time.
    /// </summary>
    private void ListPlugins()
    {
        Directory.CreateDirectory(PluginDir);
        var guide = Path.Combine(AppContext.BaseDirectory, "wwwroot", "plugins-guide.md");
        var readme = Path.Combine(PluginDir, "README.md");
        if (File.Exists(guide) && !File.Exists(readme)) File.Copy(guide, readme);
        var list = new JsonArray();
        foreach (var dir in Directory.GetDirectories(PluginDir))
        {
            var name = Path.GetFileName(dir);
            var manifest = Path.Combine(dir, "plugin.json");
            if (name.StartsWith('.') || !File.Exists(manifest)) continue;
            var main = Path.Combine(dir, "main.js");
            list.Add(new JsonObject
            {
                ["dir"] = name,
                ["manifest"] = File.ReadAllText(manifest),
                ["code"] = File.Exists(main) ? File.ReadAllText(main) : "",
            });
        }
        Post(new JsonObject { ["evt"] = "plugins", ["list"] = list, ["folder"] = PluginDir }.ToJsonString());
    }

    /// <summary>Unpacks a plugin .zip (plugin.json at the top or in one folder) into the plugin folder.</summary>
    private void InstallPlugin(JsonObject m)
    {
        var reply = new JsonObject { ["evt"] = "pluginInstalled", ["id"] = (string?)m["id"], ["ok"] = false };
        Directory.CreateDirectory(PluginDir);
        var tmp = Path.Combine(PluginDir, ".incoming-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var zip = new ZipArchive(new MemoryStream(Convert.FromBase64String((string)m["b64"]!)), ZipArchiveMode.Read))
                zip.ExtractToDirectory(tmp, true);
            var root = File.Exists(Path.Combine(tmp, "plugin.json"))
                ? tmp
                : Directory.GetDirectories(tmp).FirstOrDefault(d => File.Exists(Path.Combine(d, "plugin.json")));
            if (root is null) throw new InvalidDataException("The archive has no plugin.json");
            var id = SafeId((string?)JsonNode.Parse(File.ReadAllText(Path.Combine(root, "plugin.json")))?["id"] ?? "");
            if (id.Length == 0) throw new InvalidDataException("plugin.json has no id");
            var target = Path.Combine(PluginDir, id);
            if (Directory.Exists(target)) Directory.Delete(target, true);
            Directory.Move(root, target);
            reply["ok"] = true;
            reply["dir"] = id;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException or JsonException or UnauthorizedAccessException or InvalidOperationException)
        {
            reply["error"] = ex.Message;
        }
        finally
        {
            try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); }
            catch (IOException) { /* left for the next start */ }
        }
        Post(reply.ToJsonString());
        ListPlugins();
    }

    /// <summary>Runs a program for a plugin that has the "exec" permission, without a shell, and reports its exit code.</summary>
    private async Task ExecAsync(JsonObject m)
    {
        var reply = new JsonObject { ["evt"] = "pluginExecDone", ["id"] = (string?)m["id"], ["ok"] = false };
        try
        {
            var psi = new ProcessStartInfo((string)m["file"]!)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var a in (m["args"] as JsonArray) ?? new JsonArray()) psi.ArgumentList.Add((string?)a ?? "");
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("The program did not start");
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            using var limit = new CancellationTokenSource(TimeSpan.FromHours(6));
            await p.WaitForExitAsync(limit.Token);
            var text = await stdout + await stderr;
            reply["ok"] = true;
            reply["code"] = p.ExitCode;
            reply["out"] = text.Length > 4000 ? text[^4000..] : text;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or OperationCanceledException)
        {
            reply["error"] = ex.Message;
        }
        Post(reply.ToJsonString());
    }

    // ---- External players: some streams (e.g. H.264 4:2:2 feeds) decode more smoothly in MPC-HC / MPC-BE (LAV)
    // ---- than in LibVLC. The live channel is served on 127.0.0.1 only and the chosen player opens it.

    private static readonly (string Id, string Name, string[] Paths)[] KnownPlayers = new (string, string, string[])[]
    {
        ("mpc-hc", "MPC-HC", new[] { @"MPC-HC\mpc-hc64.exe", @"MPC-HC\mpc-hc.exe", @"K-Lite Codec Pack\MPC-HC64\mpc-hc64.exe", @"K-Lite Codec Pack\MPC-HC\mpc-hc.exe" }),
        ("mpc-be", "MPC-BE", new[] { @"MPC-BE x64\mpc-be64.exe", @"MPC-BE\mpc-be64.exe", @"MPC-BE\mpc-be.exe" }),
        ("potplayer", "PotPlayer", new[] { @"DAUM\PotPlayer\PotPlayerMini64.exe", @"DAUM\PotPlayer\PotPlayerMini.exe", @"PotPlayer\PotPlayerMini64.exe" }),
        ("vlc", "VLC", new[] { @"VideoLAN\VLC\vlc.exe" }),
    };

    /// <summary>Players installed in the usual Program Files folders, first match per player.</summary>
    private static JsonArray DetectPlayers()
    {
        var list = new JsonArray();
        var roots = new List<string>();
        foreach (var f in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
        {
            string r = Environment.GetFolderPath(f);
            if (!string.IsNullOrEmpty(r) && !roots.Exists(x => string.Equals(x, r, StringComparison.OrdinalIgnoreCase))) roots.Add(r);
        }
        foreach (var (id, name, paths) in KnownPlayers)
        {
            string? hit = null;
            foreach (var rel in paths)
            {
                foreach (var root in roots)
                {
                    string full = Path.Combine(root, rel);
                    if (File.Exists(full)) { hit = full; break; }
                }
                if (hit != null) break;
            }
            if (hit != null) list.Add(new JsonObject { ["id"] = id, ["name"] = name, ["path"] = hit });
        }
        return list;
    }

    /// <summary>The user picks a player program by hand.</summary>
    private void ExtBrowse()
    {
        var dlg = new OpenFileDialog { Filter = "Programs (*.exe)|*.exe", Title = "YOURINADVB" };
        var reply = new JsonObject { ["evt"] = "extBrowse" };
        if (dlg.ShowDialog(this) == true) reply["path"] = dlg.FileName;
        Post(reply.ToJsonString());
    }

    /// <summary>Opens the channel on screen in an external player. The tuner keeps streaming; the built-in player stops
    /// so the picture is decoded once (a weak CPU cannot decode a heavy feed twice).</summary>
    private void ExtOpen(JsonObject m)
    {
        var reply = new JsonObject { ["evt"] = "extOpened", ["ok"] = false };
        string path = (string?)m["path"] ?? "";
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
                reply["error"] = "notFound";
            else if (_currentSid <= 0)
                reply["error"] = "noChannel";
            else
            {
                _extStreamer ??= new TsStreamer(FreeTcpPort(), loopbackOnly: true);
                _extStreamer.SetService(_currentSid);
                string url = $"http://127.0.0.1:{_extStreamer.Port}/live.ts";
                Process.Start(new ProcessStartInfo(path, url) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(path) ?? "" });
                _player?.Stop();
                _lav?.Stop();
                reply["ok"] = true;
                reply["url"] = url;
                Log.Info($"External player started: {Path.GetFileName(path)} {url}");
            }
        }
        catch (Exception ex)
        {
            reply["error"] = ex.Message;
            Log.Warn($"External player: {ex.Message}");
        }
        Post(reply.ToJsonString());
    }

    /// <summary>Starts (or restarts) the UDP output to the given address. A multicast address (239.x.x.x) reaches the whole network.</summary>
    private void UdpStart(JsonObject m)
    {
        var reply = new JsonObject { ["evt"] = "udp", ["on"] = false };
        try
        {
            string host = ((string?)m["host"] ?? "127.0.0.1").Trim();
            int port = (int?)m["port"] ?? 1234;
            bool whole = (bool?)m["whole"] ?? false;
            var next = new UdpOut(host, port, whole);
            next.SetService(_currentSid);
            var old = _udpOut;
            _udpOut = next;
            old?.Dispose();
            reply["on"] = true;
            reply["target"] = next.Target;
            reply["whole"] = whole;
            Log.Info($"UDP output: {next.Target} ({(whole ? "whole transponder" : "channel on screen")})");
        }
        catch (Exception ex)
        {
            reply["error"] = ex.Message;
            Log.Warn($"UDP output: {ex.Message}");
        }
        Post(reply.ToJsonString());
    }

    private void UdpStop()
    {
        var old = _udpOut;
        _udpOut = null;
        old?.Dispose();
        Post(new JsonObject { ["evt"] = "udp", ["on"] = false }.ToJsonString());
    }

    // ---- DirectShow + LAV engine (opts.engine == "lav"). Returns false when LibVLC should play the channel instead.

    private bool PlayWithLav(JsonObject m)
    {
        bool wanted = (string?)(m["opts"] as JsonObject)?["engine"] == "lav";
        if (!wanted)
        {
            if (_lav?.IsPlaying == true) _lav.Stop();
            return false;
        }
        if (LavPlayer.Source().Length == 0 || _video is null)
        {
            Post(new JsonObject { ["evt"] = "lav", ["state"] = "missing" }.ToJsonString());
            return false;
        }
        try
        {
            _lavStreamer ??= new TsStreamer(FreeTcpPort(), loopbackOnly: true);
            _lavStreamer.SetService(_currentSid);
            if (_lav is null)
            {
                _lav = new LavPlayer(_video.Handle);
                _lav.StateChanged += st => Dispatcher.BeginInvoke(() => OnLavState(st));
            }
            _player?.Stop();                       // one decoder at a time
            _lavFallback = (JsonObject)m.DeepClone();
            _lav.SetVolume(_volume);
            _lav.SetMute(_muted);
            _lav.Play($"http://127.0.0.1:{_lavStreamer.Port}/live.ts");
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"LAV engine: {ex.Message} - playing with LibVLC");
            Post(new JsonObject { ["evt"] = "lav", ["state"] = "error", ["error"] = ex.Message }.ToJsonString());
            return false;
        }
    }

    private void OnLavState(string st)
    {
        bool error = st.StartsWith("error", StringComparison.Ordinal);
        Post(new JsonObject { ["evt"] = "lav", ["state"] = error ? "error" : st, ["error"] = error ? st[Math.Min(st.Length, 7)..] : null }.ToJsonString());
        if (error && _lavFallback is { } f && (int?)f["sid"] == _currentSid)
        {
            // LAV could not play this channel: LibVLC plays it, so the viewer still gets a picture
            _player?.Play(_currentSid, ReadPlayOptions(f["opts"] as JsonObject));
            _player?.SetVolume(_volume);
            _player?.SetMute(_muted);
        }
    }

    // ---- Picture-in-picture: other channels of the same transponder in small windows (same stream, no second tuner).

    private void PipOpen(JsonObject m)
    {
        int sid = (int?)m["sid"] ?? 0;
        if (sid <= 0) return;
        var open = _pips.FirstOrDefault(p => p.Sid == sid);
        if (open != null) { open.Activate(); return; }
        if (_pips.Length >= MaxPips)
        {
            Post(new JsonObject { ["evt"] = "pip", ["list"] = PipList(), ["error"] = "max" }.ToJsonString());
            return;
        }
        var w = new PipWindow(this, sid, (string?)m["name"] ?? "", _pips.Length);
        w.Closed += (_, _) =>
        {
            _pips = _pips.Where(p => p != w).ToArray();
            Post(new JsonObject { ["evt"] = "pip", ["list"] = PipList() }.ToJsonString());
        };
        w.Promote += pw => Post(new JsonObject { ["evt"] = "pipPromote", ["sid"] = pw.Sid }.ToJsonString());
        bool hw = !File.Exists(GpuOffFlag);
        if (!w.Start(hw, ReadPlayOptions(m["opts"] as JsonObject)))
        {
            try { w.Close(); } catch (InvalidOperationException) { }
            Post(new JsonObject { ["evt"] = "pip", ["list"] = PipList(), ["error"] = "start" }.ToJsonString());
            return;
        }
        _pips = [.. _pips, w];
        Log.Info($"PIP opened: {sid} {(string?)m["name"]}");
        Post(new JsonObject { ["evt"] = "pip", ["list"] = PipList() }.ToJsonString());
    }

    private void PipClose(int sid)
    {
        foreach (var w in _pips.Where(p => p.Sid == sid).ToArray())
            try { w.Close(); } catch (InvalidOperationException) { }
    }

    private void PipCloseAll()
    {
        foreach (var w in _pips.ToArray())
            try { w.Close(); } catch (InvalidOperationException) { }
        _pips = [];
        Post(new JsonObject { ["evt"] = "pip", ["list"] = PipList() }.ToJsonString());
    }

    private JsonArray PipList()
    {
        var a = new JsonArray();
        foreach (var w in _pips) a.Add(w.Sid);
        return a;
    }

    /// <summary>
    /// Screenshot of the picture on screen (LibVLC), as PNG in the chosen folder or Pictures\YOURINADVB, named after
    /// the channel and the time. LibVLC writes the file a moment after the call; the reply follows once it exists.
    /// </summary>
    private void TakeSnapshot(JsonObject m)
    {
        var reply = new JsonObject { ["evt"] = "snapshot", ["ok"] = false };
        try
        {
            string folder = ((string?)m["folder"] ?? "").Trim();
            if (folder.Length == 0) folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "YOURINADVB");
            Directory.CreateDirectory(folder);
            string name = (string?)m["name"] ?? "YOURINADVB";
            foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            name = name.Trim().Length == 0 ? "YOURINADVB" : name.Trim();
            string path = Path.Combine(folder, $"{name}_{DateTime.Now:yyyyMMdd_HHmmss}.png");
            if (_lav?.IsPlaying == true) { reply["error"] = "lav"; Post(reply.ToJsonString()); return; }
            if (_player is null || !_player.Snapshot(path)) { reply["error"] = "noPicture"; Post(reply.ToJsonString()); return; }
            _ = Task.Run(async () =>
            {
                for (int i = 0; i < 30 && !File.Exists(path); i++) await Task.Delay(100);
                bool ok = File.Exists(path);
                if (ok) { Log.Info($"Snapshot: {path}"); _lastSnapshot = path; }
                Dispatcher.BeginInvoke(() => Post(new JsonObject { ["evt"] = "snapshot", ["ok"] = ok, ["path"] = path, ["folder"] = folder, ["error"] = ok ? null : "notWritten" }.ToJsonString()));
            });
        }
        catch (Exception ex)
        {
            reply["error"] = ex.Message;
            Post(reply.ToJsonString());
        }
    }

    // ---- Enigma2 receivers (OpenWebif): channels, zapping, remote control, power, messages, screenshot

    private static readonly HttpClient E2Http = new() { Timeout = TimeSpan.FromSeconds(60) };   // the page sets its own, shorter wait per request

    /// <summary>
    /// One OpenWebif request to a receiver on the network, with Basic authentication when a user is given. Only the
    /// OpenWebif paths are allowed (/api/, /web/, /grab), so this cannot be used to reach anything else. /grab
    /// (the receiver's screenshot) comes back as a data URL; everything else as text (JSON or XML).
    /// </summary>
    private async Task E2ApiAsync(JsonObject m)
    {
        var reply = new JsonObject { ["evt"] = "e2Reply", ["id"] = m["id"]?.DeepClone(), ["ok"] = false };
        try
        {
            string host = ((string?)m["host"] ?? "").Trim(), path = ((string?)m["path"] ?? "").Trim();
            int port = (int?)m["port"] ?? 80;
            bool https = (bool?)m["https"] ?? false;
            if (host.Length == 0 || host.Contains('/') || host.Contains('@') || port is < 1 or > 65535) throw new ArgumentException("bad receiver address");
            if (!(path.StartsWith("/api/", StringComparison.Ordinal) || path.StartsWith("/web/", StringComparison.Ordinal) || path.StartsWith("/grab", StringComparison.Ordinal)))
                throw new ArgumentException("not an OpenWebif path");
            var uri = new Uri($"{(https ? "https" : "http")}://{host}:{port}{path}");
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            string user = (string?)m["user"] ?? "", pass = (string?)m["pass"] ?? "";
            if (user.Length > 0)
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{user}:{pass}")));
            using var resp = await E2Http.SendAsync(req);
            reply["status"] = (int)resp.StatusCode;
            if (path.StartsWith("/grab", StringComparison.Ordinal) && resp.IsSuccessStatusCode)
            {
                var bytes = await resp.Content.ReadAsByteArrayAsync();
                string type = resp.Content.Headers.ContentType?.MediaType ?? "image/jpeg";
                reply["dataUrl"] = $"data:{type};base64,{Convert.ToBase64String(bytes)}";
            }
            else reply["text"] = await resp.Content.ReadAsStringAsync();
            reply["ok"] = resp.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            reply["error"] = ex is TaskCanceledException ? "timeout" : ex.Message;
        }
        Post(reply.ToJsonString());
    }

    /// <summary>
    /// OSCam Stream Relay (ICAM channels): YOURINADVB serves the channel as it comes from the card on the source port
    /// (as an Enigma2 receiver does on 8001), OSCam reads it there, descrambles it and sends it back on its relay port,
    /// which the player opens. The ECMs still reach OSCam through the MD-API plugin.
    /// </summary>
    private async Task PlayRelayAsync(JsonObject r, JsonObject m, int generation)
    {
        string host = ((string?)r["host"] ?? "127.0.0.1").Trim();
        int port = (int?)r["port"] ?? 17999, src = (int?)r["sourcePort"] ?? 8001;
        string sref = ((string?)r["ref"] ?? "").Trim();
        if (host.Length == 0 || port is < 1 or > 65535 || src is < 1 or > 65535 || !sref.StartsWith("1:", StringComparison.Ordinal))
        {
            PlayDirect(m);
            return;
        }
        bool local = host is "127.0.0.1" or "localhost" or "::1";
        if (_streamer is { } net && net.Port == src) { _relaySrc?.Dispose(); _relaySrc = null; }   // the network stream already serves this port
        else if (_relaySrc is null || _relaySrc.Port != src)
        {
            _relaySrc?.Dispose();
            _relaySrc = null;
            try { _relaySrc = new TsStreamer(src, loopbackOnly: local); }
            catch (SocketException ex)
            {
                Log.Warn($"Stream Relay: source port {src} cannot be opened: {ex.Message}");
                Post(new JsonObject { ["evt"] = "relayError", ["error"] = "source", ["port"] = src, ["detail"] = ex.Message }.ToJsonString());
                PlayDirect(m);
                return;
            }
        }
        _relaySrc?.SetService(_currentSid);
        if (!await RelayPortAvailableAsync(host.Trim('[', ']'), port))
        {
            if (generation != Volatile.Read(ref _relayPlayGeneration)) return;
            Log.Warn($"Stream Relay: nothing answers on {host}:{port}; using direct playback");
            Post(new JsonObject { ["evt"] = "relayError", ["error"] = "relay", ["host"] = host, ["port"] = port }.ToJsonString());
            PlayDirect(m);
            return;
        }
        if (generation != Volatile.Read(ref _relayPlayGeneration)) return;
        _lav?.Stop();
        string url = $"http://{(host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host)}:{port}/{sref}";
        Log.Info($"Stream Relay: source http://{(local ? "127.0.0.1" : "*")}:{src}/{sref}, player {url}");
        _player!.PlayUrl(url, ReadPlayOptions(m["opts"] as JsonObject), "Stream Relay");
        _player.SetVolume(_volume);
        _player.SetMute(_muted);
    }

    private async Task<bool> RelayPortAvailableAsync(string host, int port)
    {
        try
        {
            using var tcp = new TcpClient();
            using var timeout = new CancellationTokenSource(1000);
            await tcp.ConnectAsync(host, port, timeout.Token);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
            return false;
        }
    }

    private void PlayDirect(JsonObject m)
    {
        if (!PlayWithLav(m))
        {
            if (_player is null) { _pendingPlay = m; Log.Info("Channel asked for before LibVLC was ready: played when it is"); }
            else _pendingPlay = null;
            _player?.Play(_currentSid, ReadPlayOptions(m["opts"] as JsonObject));
            _player?.SetVolume(_volume);
            _player?.SetMute(_muted);
        }
    }

    private static int FreeTcpPort()
    {
        var l = new TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        int port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static JsonArray Urls(int port, string path)
    {
        var list = new JsonArray();
        foreach (var ip in LanServer.LocalAddresses()) list.Add($"http://{ip}:{port}{path}");
        return list;
    }

    /// <summary>Starts or stops the network stream (/live.ts and /transponder.ts).</summary>
    private void ServerStream(JsonObject m)
    {
        var reply = new JsonObject { ["evt"] = "serverStatus", ["id"] = (string?)m["id"], ["ok"] = true };
        _streamer?.Dispose();
        _streamer = null;
        if ((bool?)m["on"] == true)
        {
            int port = (int?)m["port"] ?? 8001;
            try
            {
                var streamer = new TsStreamer(port);
                if (_currentSid > 0) streamer.SetService(_currentSid);
                _streamer = streamer;
                reply["urls"] = Urls(port, "/live.ts");
                reply["whole"] = Urls(port, "/transponder.ts");
            }
            catch (SocketException ex)
            {
                reply["ok"] = false;
                reply["error"] = ex.Message;
            }
        }
        Post(reply.ToJsonString());
    }

    /// <summary>Starts or stops the phone remote: a small web page plus /api/state and /api/cmd, guarded by a PIN.</summary>
    private void ServerRemote(JsonObject m)
    {
        var reply = new JsonObject { ["evt"] = "serverStatus", ["id"] = (string?)m["id"], ["ok"] = true };
        _remote?.Dispose();
        _remote = null;
        if ((bool?)m["on"] == true)
        {
            int port = (int?)m["port"] ?? 8080;
            _remotePin = (string?)m["pin"] ?? "";
            try
            {
                _remote = new LanServer(port, RemoteHandle);
                reply["urls"] = Urls(port, "/");
            }
            catch (SocketException ex)
            {
                reply["ok"] = false;
                reply["error"] = ex.Message;
            }
        }
        Post(reply.ToJsonString());
    }

    private async Task RemoteHandle(LanRequest req, Stream s, CancellationToken ct)
    {
        if (req.Path is "/" or "/index.html")
        {
            _remotePage ??= File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "wwwroot", "remote", "index.html"));
            await LanServer.Reply(s, 200, "text/html; charset=utf-8", _remotePage, ct);
            return;
        }
        if (!req.Query.TryGetValue("pin", out var pin) || _remotePin.Length == 0 || pin != _remotePin)
        {
            await LanServer.Reply(s, 403, "application/json", "{\"error\":\"pin\"}", ct);
            return;
        }
        if (req.Path == "/api/state")
        {
            await LanServer.Reply(s, 200, "application/json; charset=utf-8", _remoteState, ct);
            return;
        }
        if (req.Path == "/api/cmd" && req.Method == "POST")
        {
            JsonNode? cmd = null;
            try { cmd = JsonNode.Parse(req.Body); }
            catch (JsonException) { /* ignored below */ }
            if (cmd is JsonObject o)
            {
                var msg = new JsonObject { ["evt"] = "remoteCmd", ["act"] = o["act"]?.ToString(), ["v"] = o["v"]?.DeepClone() }.ToJsonString();
                await Dispatcher.InvokeAsync(() => Post(msg));
            }
            await LanServer.Reply(s, 204, "text/plain", Array.Empty<byte>(), ct);
            return;
        }
        await LanServer.Reply(s, 404, "text/plain", "Not found", ct);
    }

    /// <summary>Audio, subtitle and teletext buttons on the info bar, or their keyboard shortcuts.</summary>
    private void OnTrackAction(string act)
    {
        // the other buttons of the info bar (guide, favorite, IP Audio, weather, settings) are handled by the interface
        if (act is not ("audio" or "sub" or "txt"))
        {
            Post(new JsonObject { ["evt"] = "osdAction", ["act"] = act }.ToJsonString());
            return;
        }
        if (_player is null) return;
        string? name = act switch
        {
            "audio" => _player.CycleAudio(),
            "sub" => _player.CycleSubtitle(),
            "txt" => _player.ToggleTeletext() ? "on" : "off",
            _ => null,
        };
        Post(new JsonObject { ["evt"] = "trackChanged", ["act"] = act, ["name"] = name }.ToJsonString());
    }

    private void SaveFile(string name, string text)
    {
        var dlg = new SaveFileDialog { FileName = name, Filter = "JSON|*.json|All files|*.*" };
        if (dlg.ShowDialog(this) != true) return;
        File.WriteAllText(dlg.FileName, text);
        Post(new JsonObject { ["evt"] = "fileSaved", ["path"] = dlg.FileName }.ToJsonString());
    }

    private void PickFolder(string key)
    {
        var dlg = new OpenFolderDialog();
        if (dlg.ShowDialog(this) != true) return;
        Post(new JsonObject { ["evt"] = "folderPicked", ["key"] = key, ["path"] = dlg.FolderName }.ToJsonString());
    }

    private void Shutdown()
    {
        _statsTimer.Stop();
        _licenseTimer.Stop();
        _streamer?.Dispose();
        _relaySrc?.Dispose();
        _extStreamer?.Dispose();
        _udpOut?.Dispose();
        foreach (var w in _pips.ToArray())
            try { w.Close(); } catch (InvalidOperationException) { }
        _lav?.Dispose();
        _lavStreamer?.Dispose();
        _remote?.Dispose();
        try { _osd?.Close(); }
        catch (InvalidOperationException) { /* already closed with the video window */ }
        _player?.Dispose();
        _radio?.Dispose();
        _engine.Dispose();
        _store.Dispose();                // waits for state and guide writes still in the background
        Log.Info("YOURINADVB closed");
    }
}
