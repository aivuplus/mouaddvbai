using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using NOVA.Core;
using NOVA.Core.Psi;
using NOVA.DVB;
using NOVA.Logging;
using Plug = MouadDVB.Plugins;

namespace NOVA.DVB.Host;

/// <summary>
/// The DVB engine runs in this separate process, so a driver or plugin crash cannot freeze the app.
/// It is a 32-bit process because MD-API plugins (AltDVB compatible) and FFDecsa.dll are 32-bit DLLs.
/// Commands arrive as JSON lines on stdin, events leave on stdout, and the transport stream
/// leaves on a named pipe whose name is the first argument: the whole transponder until the played
/// program's PMT is known, then only that program, descrambled.
/// </summary>
internal static class Program
{
    private static readonly object OutGate = new();
    private static readonly BlockingCollection<JsonObject> Commands = new();
    private static ITunerDevice? _tuner;
    private static NamedPipeServerStream? _pipe;
    private static volatile bool _pipeReady;
    private static ServiceScanner? _scanner;
    private static readonly SiMonitor Guide = new();
    private static TsAligner? _aligner;
    /// <summary>T2-MI decapsulation of the tuned transponder, or null for an ordinary transport stream.</summary>
    private static volatile T2miDemux? _t2mi;
    /// <summary>BISS on the T2-MI PID: descrambles that PID before T2-MI decapsulation (when a key is given).</summary>
    private static readonly T2miKeyStage T2miKey = new();
    private static FileStream? _recording;
    private static bool _mock;
    private static Plug.PluginEngine? _plugins;
    /// <summary>An Enigma2 receiver sends channels it has already descrambled: plugins (MD-API, softcams) are not
    /// given that stream at all - they have nothing to do there, and a plugin that crashes on it took the whole
    /// engine down (the picture then fell back to the satellite card).</summary>
    private static volatile bool _bypassPlugins;
    /// <summary>The program goes to OSCam Stream Relay (ICAM channels): plugins still get its ECMs, but the player
    /// side receives the packets untouched, because OSCam descrambles them itself (a plugin key would spoil them).</summary>
    private static volatile bool _relayRaw;
    // Channel change measurements and the signal of the current tuning only
    private static int _tuneSeq;
    private static long _tuneAt, _programAt, _fastPollUntil;
    private static bool _lockLogged, _programLogged;
    private static long _programBytes, _programBytesAt, _programBytesLast;

    [MTAThread]
    private static int Main(string[] args)
    {
        var dataDir = DataFolder.Path;                     // the same folder the interface uses
        Plug.AppPaths.SetRoots(null!, dataDir);             // Plugins and Csa (FFDecsa.dll) live in it
        Log.Init(dataDir, "engine");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Error("Unhandled", e.ExceptionObject as Exception);
        Log.Info($"YOURINADVB engine starting ({(Environment.Is64BitProcess ? "64" : "32")}-bit process)");
        if (Environment.Is64BitProcess) Log.Warn("The engine runs as 64-bit: 32-bit MD-API plugins and FFDecsa.dll cannot load");

        _mock = args.Contains("--mock");
        var pipeName = args.FirstOrDefault(a => !a.StartsWith("--")) ?? "nova-ts";
        StartPipe(pipeName);
        new Thread(ReadCommands) { IsBackground = true, Name = "stdin" }.Start();
        using var signalTimer = new System.Threading.Timer(_ => Commands.TryAdd(new JsonObject { ["cmd"] = "pollSignal" }), null, 1000, 1000);
        // right after a tune the signal is read every 150 ms for 4 s, so lock is seen (and measured) quickly
        using var fastTimer = new System.Threading.Timer(_ => { if (Environment.TickCount64 < Interlocked.Read(ref _fastPollUntil)) Commands.TryAdd(new JsonObject { ["cmd"] = "pollSignal", ["fast"] = true }); }, null, 150, 150);
        using var epgTimer = new System.Threading.Timer(_ => Commands.TryAdd(new JsonObject { ["cmd"] = "flushEpg" }), null, 2500, 2500);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        StartPlugins(dataDir);
        Log.Info($"Startup: plugins loaded in {sw.ElapsedMilliseconds} ms");
        Emit("ready", new JsonObject { ["pid"] = Environment.ProcessId, ["bits"] = Environment.Is64BitProcess ? 64 : 32 });
        foreach (var cmd in Commands.GetConsumingEnumerable())
        {
            var name = (string?)cmd["cmd"] ?? "";
            if (name == "quit") break;
            try { Handle(name, cmd); }
            catch (Exception ex)
            {
                Log.Error($"Command {name}", ex);
                Emit("error", new JsonObject { ["cmd"] = name, ["message"] = ex.Message });
            }
        }
        Close();
        try { _plugins?.Dispose(); } catch (Exception ex) { Log.Error("Plugin shutdown", ex); }
        return 0;
    }

    private static void ReadCommands()
    {
        string? line;
        while ((line = Console.In.ReadLine()) != null)
        {
            try { if (JsonNode.Parse(line) is JsonObject o) Commands.Add(o); }
            catch (JsonException ex) { Log.Warn($"Bad command line: {ex.Message}"); }
        }
        Commands.Add(new JsonObject { ["cmd"] = "quit" });      // the app went away
    }

    private static void Handle(string name, JsonObject c)
    {
        switch (name)
        {
            case "list":
                var tuners = _mock ? [new TunerInfo { Name = "Mock tuner (tests only)" }] : Bda.ListTuners();
                Emit("devices", new JsonObject { ["tuners"] = JsonSerializer.SerializeToNode(tuners, Wire.Json) });
                break;
            case "open":
                Open(c);
                break;
            case "satipDiscover":
                SatIpDiscover(c);
                break;
            case "satipProbe":
                SatIpProbe(c);
                break;
            case "enigma2Load":
                Enigma2Load(c);
                break;
            case "close":
                Close();
                Emit("closed", new JsonObject());
                break;
            case "tune":
                _tuneSeq++;
                _tuneAt = Environment.TickCount64;
                _lockLogged = false;
                var tuneSw = System.Diagnostics.Stopwatch.StartNew();
                var treq = c.Deserialize<TuneRequest>(Wire.Json)!;
                SetT2mi(treq);
                Require().Tune(treq);
                Guide.Retuned();
                Log.Info($"Zap: tune call {tuneSw.ElapsedMilliseconds} ms (seq {_tuneSeq})");
                Interlocked.Exchange(ref _fastPollUntil, Environment.TickCount64 + 4000);
                Emit("tuned", new JsonObject { ["freqMHz"] = (int?)c["freqMHz"], ["seq"] = _tuneSeq, ["stream"] = _tuner?.StreamStatus ?? "" });
                break;
            case "epgConfig":
                Guide.Enabled = (bool?)c["on"] ?? true;
                Guide.PreferredLanguages = (string?)c["lang"] ?? "";
                break;
            case "flushEpg":
                FlushEpg();
                break;
            case "pollSignal":
                if (_tuner != null && !_srBusy)       // StreamReader blind/RF scan running: the card is busy, no readings
                {
                    bool fast = (bool?)c["fast"] ?? false;
                    var sig = _tuner.ReadSignal();
                    if (fast && !sig.Locked) break;               // fast polls only report the moment of lock
                    if (sig.Locked && !_lockLogged && _tuneAt > 0)
                    {
                        _lockLogged = true;
                        Interlocked.Exchange(ref _fastPollUntil, 0);
                        Log.Info($"Zap: lock {Environment.TickCount64 - _tuneAt} ms after the tune (seq {_tuneSeq})");
                    }
                    var o = (JsonObject)JsonSerializer.SerializeToNode(sig, Wire.Json)!;
                    o["seq"] = _tuneSeq;                             // the interface drops readings of an older tuning
                    o["programKbps"] = ProgramKbps();
                    if (_t2mi is { } t2) o["t2mi"] = T2miState(t2);
                    if (_tuner is NetworkTsTuner net)               // live monitor for a network source (no RF signal)
                        o["net"] = new JsonObject { ["bytes"] = net.BytesReceived, ["packets"] = net.PacketsReceived, ["reconnects"] = net.Reconnects, ["errors"] = net.Errors, ["idleMs"] = net.IdleMs, ["lastError"] = net.LastError };
                    if (_tuner is SatIpTuner sat)                   // live monitor for a SAT>IP source (RTSP + TS)
                        o["satip"] = new JsonObject { ["state"] = sat.RtspState, ["session"] = sat.SessionId, ["bytes"] = sat.BytesReceived, ["packets"] = sat.PacketsReceived, ["errors"] = sat.Errors, ["idleMs"] = sat.IdleMs,
                            ["lastError"] = sat.LastError, ["playingMs"] = sat.PlayingMs, ["rtpPort"] = sat.RtpPort };
                    Emit("signal", o);
                }
                if (!((bool?)c["fast"] ?? false)) EmitPlugins();
                break;
            case "program":
                _programAt = Environment.TickCount64;
                _programLogged = false;
                Interlocked.Exchange(ref _programBytes, 0);
                _programBytesLast = 0;
                _programBytesAt = Environment.TickCount64;
                _relayRaw = c["relay"] is JsonObject;
                if (_relayRaw) Log.Info("Program: Stream Relay - packets go out as received, OSCam descrambles them");
                if (!_bypassPlugins) _plugins?.SetProgram(c.Deserialize<Plug.ProgramRequest>(Wire.Json)!);
                break;
            case "programStop":
                _relayRaw = false;
                _plugins?.StopProgram();
                break;
            case "programKey":
                // BISS keys changed in the interface while this program plays: new key without restarting the program
                _plugins?.SetProgramKey((string?)c["biss"] ?? "", (string?)c["bissId"], (string?)c["bissLabel"], (int?)c["sid"] ?? -1);
                break;
            case "pluginStatus":
                EmitPlugins(force: true);
                break;
            case "pluginEnable":
                _plugins?.SetPluginEnabled((string?)c["file"] ?? "", (bool?)c["on"] ?? false);
                break;
            case "pluginOpen":
                var why = _plugins?.OpenPlugin((string?)c["file"] ?? "");
                if (why != null) Emit("error", new JsonObject { ["cmd"] = "pluginOpen", ["message"] = why });
                break;
            case "diseqc":
                var bytes = Convert.FromHexString((string?)c["hex"] ?? "");
                Emit("diseqcResult", new JsonObject { ["ok"] = Require().SendDiseqc(bytes), ["hex"] = (string?)c["hex"] });
                break;
            case "scan":
                Scan(c);
                break;
            case "srList":
                SrList();
                break;
            case "blindScan":
                SrBlindScan(c);
                break;
            case "rfScan":
                SrRfScan(c);
                break;
            case "srStop":
                _srStop = true;
                break;
            case "analyze":
                Analyze(c);
                break;
            case "recStart":
                _recording = new FileStream((string)c["path"]!, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1 << 18);
                Emit("recording", new JsonObject { ["active"] = true });
                break;
            case "recStop":
                var r = _recording;
                _recording = null;
                r?.Dispose();
                Emit("recording", new JsonObject { ["active"] = false });
                break;
            default:
                Log.Warn($"Unknown command {name}");
                break;
        }
    }

    private static ITunerDevice Require() => _tuner ?? throw new InvalidOperationException("No tuner is open");

    private static void Open(JsonObject c)
    {
        Close();
        // a T2-MI demux (and its BISS key) left from the last tuned transponder must not swallow the new source's stream
        _t2mi = null;
        T2miKey.Clear();
        // Default source is BDA; an "open" with only "index" behaves exactly as before. "source" selects a
        // network source (currently networkts) and "url" carries its address. The rest of the engine is unchanged.
        var settings = new TunerConnectionSettings
        {
            Source = Enum.TryParse<TunerSource>((string?)c["source"], ignoreCase: true, out var src) ? src : TunerSource.Bda,
            Index = (int?)c["index"] ?? 0,
            Url = (string?)c["url"] ?? "",
        };
        _tuner = TunerManager.Create(settings, _mock);
        _bypassPlugins = _tuner.Capabilities.SourceKind == "enigma2";
        _relayRaw = false;
        if (_bypassPlugins) { try { _plugins?.StopProgram(); } catch (Exception ex) { Log.Warn($"Plugins: stop for Enigma2: {ex.Message}"); } }
        _tuner.Data += OnData;
        _aligner = new TsAligner((p, o) =>
        {
            _scanner?.FeedPacket(p, o);
            Guide.FeedPacket(p, o);
        });
        Emit("opened", new JsonObject { ["name"] = _tuner.Name, ["capabilities"] = JsonSerializer.SerializeToNode(_tuner.Capabilities, Wire.Json) });
    }

    /// <summary>Discovers SAT&gt;IP servers on the network (SSDP) off the command thread, then emits the list.</summary>
    /// <summary>
    /// Is there a SAT&gt;IP (RTSP) server at this address? Connects to the RTSP port and sends OPTIONS. The answer tells
    /// apart a wrong address, a device without a SAT&gt;IP server (connection refused / no answer) and a real server.
    /// </summary>
    private static void SatIpProbe(JsonObject c)
    {
        string host = ((string?)c["host"] ?? "").Trim();
        int port = (int?)c["port"] ?? 554;
        _ = Task.Run(async () =>
        {
            var r = new JsonObject { ["host"] = host, ["port"] = port };
            try
            {
                using var cts = new CancellationTokenSource(4000);
                using var tcp = new System.Net.Sockets.TcpClient();
                await tcp.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
                var ns = tcp.GetStream();
                var req = System.Text.Encoding.ASCII.GetBytes($"OPTIONS rtsp://{host}:{port}/ RTSP/1.0\r\nCSeq: 1\r\nUser-Agent: YOURINADVB\r\n\r\n");
                await ns.WriteAsync(req, cts.Token).ConfigureAwait(false);
                var buf = new byte[2048];
                int n = await ns.ReadAsync(buf, cts.Token).ConfigureAwait(false);
                string text = System.Text.Encoding.ASCII.GetString(buf, 0, Math.Max(0, n));
                var lines = text.Split("\r\n");
                r["ok"] = lines.Length > 0 && lines[0].StartsWith("RTSP/", StringComparison.OrdinalIgnoreCase);
                r["status"] = lines.Length > 0 ? lines[0] : "";
                r["public"] = lines.FirstOrDefault(l => l.StartsWith("Public:", StringComparison.OrdinalIgnoreCase))?[7..].Trim() ?? "";
                r["server"] = lines.FirstOrDefault(l => l.StartsWith("Server:", StringComparison.OrdinalIgnoreCase))?[7..].Trim() ?? "";
            }
            catch (OperationCanceledException) { r["ok"] = false; r["error"] = "no answer within 4 s"; }
            catch (Exception ex) { r["ok"] = false; r["error"] = ex.Message; }
            Log.Info($"SAT>IP probe {host}:{port}: {r.ToJsonString()}");
            Emit("satipProbe", r);
        });
    }

    private static void SatIpDiscover(JsonObject c)
    {
        int timeout = (int?)c["timeoutMs"] ?? 3000;
        _ = Task.Run(async () =>
        {
            try
            {
                var servers = await SatIpDiscovery.DiscoverAsync(timeout).ConfigureAwait(false);
                Emit("satipServers", new JsonObject { ["servers"] = JsonSerializer.SerializeToNode(servers, Wire.Json) });
            }
            catch (Exception ex)
            {
                Log.Warn($"SAT>IP discovery failed: {ex.Message}");
                Emit("satipServers", new JsonObject { ["servers"] = new JsonArray(), ["error"] = ex.Message });
            }
        });
    }

    /// <summary>Reads an Enigma2 receiver's channels over OpenWebif (off the command thread), then emits them.</summary>
    private static void Enigma2Load(JsonObject c)
    {
        string host = ((string?)c["host"] ?? "").Trim();
        int webPort = (int?)c["webPort"] ?? 80;
        int streamPort = (int?)c["streamPort"] ?? 8001;
        if (host.Length == 0) { Emit("enigma2Services", new JsonObject { ["services"] = new JsonArray(), ["error"] = "No receiver address" }); return; }
        _ = Task.Run(async () =>
        {
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };   // a big list on a busy receiver takes time
                var client = new Enigma2Client(http, host, webPort, streamPort);
                string name = await client.AboutAsync().ConfigureAwait(false);
                var services = await client.ChannelsAsync().ConfigureAwait(false);
                Emit("enigma2Services", new JsonObject { ["name"] = name, ["services"] = JsonSerializer.SerializeToNode(services, Wire.Json) });
            }
            catch (Exception ex)
            {
                Log.Warn($"Enigma2 load failed: {ex.Message}");
                Emit("enigma2Services", new JsonObject { ["services"] = new JsonArray(), ["error"] = ex.Message });
            }
        });
    }

    private static void Close()
    {
        var r = _recording;
        _recording = null;
        r?.Dispose();
        var t = _tuner;
        _tuner = null;
        if (t != null) { t.Data -= OnData; t.Dispose(); }
    }

    /// <summary>Waits for lock, reads PAT, PMT and SDT, and returns the services found.</summary>
    // ---- StreamReader.dll (TunerSource.StreamReader): devices, BLScan2 blind scan, RF scan

    private static volatile bool _srBusy, _srStop;

    private static void SrList()
    {
        var path = StreamReaderTuner.FindLibrary();
        var devices = StreamReaderTuner.ListDevices(out var error);
        var arr = new JsonArray();
        foreach (var d in devices) arr.Add(new JsonObject { ["index"] = d.Index, ["name"] = d.Name, ["type"] = d.Type });
        Emit("srDevices", new JsonObject { ["path"] = path, ["devices"] = arr, ["error"] = error.Length > 0 ? error : null });
    }

    /// <summary>The part of a tune request that drives switching (LNB, DiSEqC), from c["tune"].</summary>
    private static TuneRequest SrSwitching(JsonObject c) => c["tune"] is JsonObject t ? t.Deserialize<TuneRequest>(Wire.Json)! : new TuneRequest();

    private static void SrBlindScan(JsonObject c)
    {
        if (_tuner is not StreamReaderTuner sr || !sr.Capabilities.BlindScan) { Emit("blindResult", new JsonObject { ["error"] = "notSupported", ["carriers"] = new JsonArray() }); return; }
        if (_srBusy) return;
        int start = (int?)c["startMHz"] ?? 10700, stop = (int?)c["stopMHz"] ?? 12750;
        var pols = (c["pols"] as JsonArray)?.Select(x => (string?)x ?? "H").ToArray() ?? new[] { "H", "V" };
        var sw = SrSwitching(c);
        _srBusy = true;
        _srStop = false;
        _scanner = null;
        _ = Task.Run(() =>
        {
            var all = new JsonArray();
            try
            {
                int i = 0;
                foreach (var pol in pols)
                {
                    if (_srStop) break;
                    Emit("blindProgress", new JsonObject { ["pol"] = pol, ["step"] = i++, ["steps"] = pols.Length });
                    foreach (var k in sr.BlindScan(start, stop, pol, sw.Lnb, sw, () => _srStop))
                        all.Add(JsonSerializer.SerializeToNode(k, Wire.Json));
                }
                Emit("blindResult", new JsonObject { ["carriers"] = all, ["stopped"] = _srStop });
            }
            catch (Exception ex)
            {
                Log.Warn($"Blind scan: {ex.Message}");
                Emit("blindResult", new JsonObject { ["carriers"] = all, ["error"] = ex.Message });
            }
            finally { _srBusy = false; }
        });
    }

    private static void SrRfScan(JsonObject c)
    {
        if (_tuner is not StreamReaderTuner sr || !sr.Capabilities.Spectrum) { Emit("rfScanResult", new JsonObject { ["error"] = "notSupported" }); return; }
        if (_srBusy) return;
        int start = (int?)c["startMHz"] ?? 10700, stop = (int?)c["stopMHz"] ?? 12750, step = Math.Clamp((int?)c["stepMHz"] ?? 4, 1, 50);
        var pols = (c["pols"] as JsonArray)?.Select(x => (string?)x ?? "H").ToArray() ?? new[] { "H", "V" };
        var sw = SrSwitching(c);
        _srBusy = true;
        _srStop = false;
        _ = Task.Run(() =>
        {
            var series = new JsonObject();
            try
            {
                foreach (var pol in pols)
                {
                    if (_srStop) break;
                    var pts = new JsonArray();
                    foreach (var (f, dbm) in sr.RfScan(start, stop, step, pol, sw.Lnb, sw, () => _srStop)) pts.Add(new JsonArray(JsonValue.Create(f), JsonValue.Create(dbm)));
                    series[pol] = pts;
                    Emit("rfScanProgress", new JsonObject { ["pol"] = pol, ["points"] = pts.DeepClone() });
                }
                Emit("rfScanResult", new JsonObject { ["series"] = series, ["stopped"] = _srStop });
            }
            catch (Exception ex)
            {
                Log.Warn($"RF scan: {ex.Message}");
                Emit("rfScanResult", new JsonObject { ["series"] = series, ["error"] = ex.Message });
            }
            finally { _srBusy = false; }
        });
    }

    private static void Scan(JsonObject c)
    {
        var tuner = Require();
        int timeout = (int?)c["timeoutMs"] ?? 12000;
        bool wantNit = (bool?)c["nit"] ?? false;
        var scanner = new ServiceScanner();
        _scanner = scanner;
        var sreq = c["tune"].Deserialize<TuneRequest>(Wire.Json)!;
        SetT2mi(sreq);
        // Optional T2-MI detection: the analyzer watches the same packets while the transponder is scanned, so a
        // T2-MI feed is found without a second tuning. Off unless the scan asks for it; never on a T2-MI scan itself.
        bool detectT2mi = ((bool?)c["detectT2mi"] ?? false) && !sreq.T2mi;
        var probe = detectT2mi ? new StreamAnalyzer() : null;
        if (probe != null) _analyzer = probe;
        long scanStart = Environment.TickCount64;
        tuner.Tune(sreq);
        Guide.Retuned();

        // Faster scan, all tunable from the caller so nothing is hard-coded:
        //  lockMs      - give up a transponder that never locks and shows no PAT (default 2.5s)
        //  psiSettleMs - once PAT and the service names (SDT) are in, stop waiting for a PMT that never repeats,
        //                instead of burning the whole timeout on one stuck mux (default 3.5s after the PAT)
        //  nitMs       - extra grace for the slower-repeating NIT, only when a network search asked for it
        int lockMs = (int?)c["lockMs"] ?? 2500;
        int psiSettleMs = (int?)c["psiSettleMs"] ?? 3500;
        int nitGraceMs = (int?)c["nitMs"] ?? 1500;
        int pollMs = Math.Clamp((int?)c["pollMs"] ?? 150, 40, 300);
        // noCarrierMs: the tuner reports no carrier at all (signal not present) - give up sooner than lockMs.
        // Only used when the driver reports presence; a driver that does not keeps the full lockMs.
        int noCarrierMs = (int?)c["noCarrierMs"] ?? 0;
        long deadline = Environment.TickCount64 + timeout, lockDeadline = Environment.TickCount64 + lockMs, completeAt = 0, patAt = 0;
        bool locked = false, present = false, reportsPresence = false, anyQuality = false;
        bool nestReset = false;
        while (Environment.TickCount64 < deadline)
        {
            Thread.Sleep(pollMs);
            var sig = tuner.ReadSignal();
            locked |= sig.Locked;
            present |= sig.Present;
            reportsPresence |= sig.Available;
            anyQuality |= sig.Quality > 0;
            long now = Environment.TickCount64;
            if (!locked && !scanner.HasPat && now > lockDeadline) break;      // nothing is broadcasting here
            if (noCarrierMs > 0 && reportsPresence && !present && !anyQuality && !locked && !scanner.HasPat && now > scanStart + noCarrierMs) break;
            // TS - T2: while a TS-in-TS is checked for T2-MI inside, its own tables are not the channels yet; once the
            // T2-MI inside is found the tables are read again, from the final stream
            if (_t2mi is { DirectDecap: true } t2n)
            {
                if (t2n.NestState == "deciding") { patAt = 0; completeAt = 0; continue; }
                if (t2n.Nested != null && !nestReset)
                {
                    nestReset = true;
                    scanner = new ServiceScanner();
                    _scanner = scanner;
                    patAt = 0; completeAt = 0;
                    Log.Info($"Scan: T2-MI found inside the TS-in-TS on PID {t2n.Nested.Pid}, reading the channels from it");
                    continue;
                }
            }
            if (probe != null && now < scanStart + 1200 && scanner.IsComplete) continue;   // a moment for the T2-MI probe
            if (probe != null && now < scanStart + 2600 && scanner.IsComplete && probe.Undecided) continue;   // a PID still being tried as T2-MI / TS-in-TS
            if (scanner.HasPat && patAt == 0) patAt = now;
            if (!scanner.IsComplete)
            {
                // PAT and names are in but a PMT is not repeating: return what was found rather than stall.
                if (patAt > 0 && scanner.HasSdt && now > patAt + psiSettleMs) break;
                continue;
            }
            if (completeAt == 0) completeAt = now;
            // The NIT repeats less often than the PAT and SDT, so it gets a little more time.
            if (!wantNit || scanner.HasNit || now > completeAt + nitGraceMs) break;
        }
        // videoMs: a short extra moment for the clear video streams to show their sequence header, so HD/SD comes
        // from the real picture size and not from the declared service type. Off unless the caller asks for it.
        int videoMs = Math.Clamp((int?)c["videoMs"] ?? 0, 0, 4000);
        if (videoMs > 0 && scanner.HasPat)
        {
            long vEnd = Environment.TickCount64 + videoMs;
            try { while (scanner.PendingVideo > 0 && Environment.TickCount64 < vEnd) Thread.Sleep(40); }
            catch (InvalidOperationException) { }            // the capture thread added a PID meanwhile: go on
        }
        _scanner = null;
        try { scanner.FinishVideoRates(); } catch (InvalidOperationException) { }
        if (probe != null) _analyzer = null;
        var t2Found = new JsonArray();
        if (probe != null)
            foreach (var f in probe.T2mi().Where(f => f.InnerPackets > 0))
            {
                t2Found.Add(new JsonObject { ["pid"] = f.Pid, ["plp"] = f.Plp, ["plps"] = new JsonArray(f.Plps.Select(x => (JsonNode)x).ToArray()), ["innerPackets"] = f.InnerPackets });
                Log.Info(f.Direct ? $"Scan: TS-in-TS found on PID {f.Pid}, {f.InnerPackets} inner TS packets"
                                  : $"Scan: T2-MI found on PID {f.Pid}, PLPs [{string.Join(",", f.Plps)}], {f.InnerPackets} inner TS packets");
            }
        var services = scanner.Services.Where(s => s.Name.Length > 0 || s.Streams.Count > 0).ToList();
        // A BISS-scrambled T2-MI PID (Abertis feeds) cannot be recognised from its payload. What can be seen: one
        // scrambled PID carrying a large share of the transponder that is no video or audio of any service. Reported
        // as a candidate; the app scans inside it only when it holds a T2-MI key that fits this transponder.
        var t2Cand = new JsonArray();
        if (probe != null && probe.TotalPackets >= 1500)
        {
            var used = new HashSet<int>(services.SelectMany(s => s.Streams.Select(x => x.Pid)).Concat(services.Select(s => s.PmtPid)));
            var found = new HashSet<int>(t2Found.Select(x => (int?)x?["pid"] ?? -1));
            foreach (var ps in probe.Pids())
            {
                if (ps.Pid < 0x20 || ps.Pid == 0x1FFF || used.Contains(ps.Pid) || found.Contains(ps.Pid)) continue;
                // several T2-MI streams may share one transponder (Abertis: one PID per DVB-T multiplex), so a few
                // percent is enough; the app only scans inside a PID when it holds a key for exactly that PID
                if (ps.Packets < 50 || ps.Scrambled * 10 < ps.Packets * 9 || ps.Packets * 100 < probe.TotalPackets * 3) continue;
                t2Cand.Add(new JsonObject { ["pid"] = ps.Pid, ["share"] = Math.Round(100.0 * ps.Packets / probe.TotalPackets) });
                Log.Info($"Scan: PID {ps.Pid} is scrambled, carries {100 * ps.Packets / probe.TotalPackets}% of the transponder and belongs to no service: possible scrambled T2-MI");
            }
        }
        if (_t2mi is { } t2s)
            Log.Info($"Scan T2-MI PID {t2s.Pid}: {(t2s.DirectDecap ? "TS-in-TS (no T2-MI), " : "")}{t2s.T2miPackets} T2-MI packets (CRC ok), {t2s.CrcErrors} CRC errors, PLPs [{string.Join(",", t2s.Plps)}], " +
                     $"{t2s.TsPackets} inner TS packets, {services.Count} services{T2miKey.Summary()}");
        Emit("scanResult", new JsonObject
        {
            ["id"] = c["id"]?.DeepClone(),
            ["locked"] = locked || scanner.HasPat,
            ["complete"] = scanner.IsComplete,
            ["onid"] = scanner.Onid,
            ["services"] = JsonSerializer.SerializeToNode(services, Wire.Json),
            ["transponders"] = JsonSerializer.SerializeToNode(scanner.Transponders.ToList(), Wire.Json),
            ["stream"] = tuner.StreamStatus,
            ["t2mi"] = _t2mi is { } t2 ? T2miState(t2) : null,
            ["t2miFound"] = t2Found,
            ["t2miCandidates"] = t2Cand,
        });
    }

    /// <summary>
    /// Tunes the transponder as it is (no T2-MI assumed), captures a few seconds and reports what is really in the
    /// stream: PIDs, scrambling per PID, and T2-MI only where CRC-verified packets were found.
    /// </summary>
    private static void Analyze(JsonObject c)
    {
        var tuner = Require();
        int seconds = Math.Clamp((int?)c["seconds"] ?? 8, 3, 30);
        var req = c["tune"].Deserialize<TuneRequest>(Wire.Json)!;
        req.T2mi = false;
        SetT2mi(req);
        var an = new StreamAnalyzer();
        tuner.Tune(req);
        Guide.Retuned();
        long start = Environment.TickCount64, lockBy = start + 4000;
        bool locked = false;
        _analyzer = an;
        while (Environment.TickCount64 < start + seconds * 1000L)
        {
            Thread.Sleep(150);
            locked |= tuner.ReadSignal().Locked;
            if (!locked && Environment.TickCount64 > lockBy) break;
        }
        _analyzer = null;
        double secs = Math.Max(0.1, (Environment.TickCount64 - start) / 1000.0);
        var pids = an.Pids();
        JsonNode PidJson(PidStat x) => new JsonObject { ["pid"] = x.Pid, ["name"] = StreamAnalyzer.PidName(x.Pid), ["packets"] = x.Packets, ["scrambled"] = x.Scrambled };
        long Count(IEnumerable<PidStat> l, int pid) => l.FirstOrDefault(x => x.Pid == pid)?.Packets ?? 0;
        Emit("analyzeResult", new JsonObject
        {
            ["id"] = c["id"]?.DeepClone(),
            ["locked"] = locked,
            ["seconds"] = Math.Round(secs, 1),
            ["bytes"] = an.Bytes,
            ["packets"] = an.TotalPackets,
            ["pat"] = Count(pids, 0) > 0,
            ["sdt"] = Count(pids, 0x11) > 0,
            ["pids"] = new JsonArray(pids.Where(x => x.Pid != 0x1FFF).Take(24).Select(PidJson).ToArray()),
            ["nullPackets"] = Count(pids, 0x1FFF),
            ["stream"] = tuner.StreamStatus,
            ["t2mi"] = new JsonArray(an.T2mi().Select(f => (JsonNode)new JsonObject
            {
                ["pid"] = f.Pid, ["packets"] = f.Packets, ["frames"] = f.BasebandFrames, ["crcErrors"] = f.CrcErrors, ["plp"] = f.Plp,
                ["plps"] = new JsonArray(f.Plps.Select(x => (JsonNode)x).ToArray()), ["innerPackets"] = f.InnerPackets,
                ["pat"] = Count(f.InnerPids, 0) > 0, ["sdt"] = Count(f.InnerPids, 0x11) > 0,
                ["innerPids"] = new JsonArray(f.InnerPids.Where(x => x.Pid != 0x1FFF).Take(24).Select(PidJson).ToArray()),
            }).ToArray()),
        });
    }

    /// <summary>Starts T2-MI decapsulation for a transponder that carries it (or stops it for one that does not).</summary>
    private static void SetT2mi(TuneRequest r)
    {
        if (r.T2mi && !string.IsNullOrWhiteSpace(r.T2miBiss))
        {
            string? why = T2miKey.SetKey(r.T2miPid, r.T2miBiss, r.T2miBissId, r.T2miBissLabel);
            if (why != null) Log.Warn($"[BISS] T2-MI PID {r.T2miPid}: key not usable: {why}");
        }
        else T2miKey.Clear();
        _t2mi = r.T2mi ? new T2miDemux(r.T2miPid, r.T2miPlp, Process) : null;
        if (r.T2mi) Log.Info($"T2-MI: PID {r.T2miPid}, PLP {(r.T2miPlp >= 0 ? r.T2miPlp.ToString() : "first found")}{(T2miKey.Active ? ", PID descrambled with a BISS key first" : "")}");
    }

    private static JsonObject T2miState(T2miDemux t)
    {
        // TS - T2 (double encapsulation): the PLPs and frames are those of the T2-MI found inside the TS-in-TS
        var n = t.Nested ?? t;
        return new()
        {
            ["pid"] = t.Pid, ["plp"] = n.Plp, ["plps"] = new JsonArray(n.Plps.Select(x => (JsonNode)x).ToArray()),
            ["packets"] = n.T2miPackets, ["frames"] = n.BasebandFrames, ["ts"] = t.TsPackets, ["crcErrors"] = n.CrcErrors,
            ["mode"] = t.Nested != null ? $"TS-in-TS + T2-MI (PID {t.Nested.Pid})" : t.DirectDecap ? (t.NestState == "deciding" ? "TS-in-TS (looking for T2-MI inside)" : "TS-in-TS") : "T2-MI",
            ["key"] = T2miKey.State(t),
        };
    }

    /// <summary>Sends guide events read since the last call, in pieces small enough for one message.</summary>
    private static void FlushEpg()
    {
        var events = Guide.Drain();
        for (int i = 0; i < events.Count; i += 1500)
        {
            var part = events.GetRange(i, Math.Min(1500, events.Count - i));
            Emit("epg", new JsonObject { ["events"] = JsonSerializer.SerializeToNode(part, Wire.Json) });
        }
    }

    private static volatile StreamAnalyzer? _analyzer;

    private static void OnData(byte[] data, int length)
    {
        _analyzer?.Feed(data, length);                          // analysis sees the raw transponder stream
        var t2 = _t2mi;
        if (t2 != null)
        {
            if (T2miKey.Active) T2miKey.Feed(data, length, t2);  // T2-MI PID descrambled first (BISS), then decapsulated
            else t2.Feed(data, length);                         // the inner transport stream goes on from Process
        }
        else Process(data, length);
    }

    /// <summary>The transport stream of the transponder (or, with T2-MI, the one rebuilt from it): scan, guide, plugins, player.</summary>
    private static void Process(byte[] data, int length)
    {
        if (_scanner != null || Guide.Enabled) _aligner?.Feed(data, length);
        var plugins = _bypassPlugins ? null : _plugins;
        if (plugins != null)
        {
            plugins.Push(data, length);                  // plugin filters, PMT watcher, descrambling -> OnProgram
            if (plugins.ProgramActive && !_relayRaw) return;   // the program stream is sent from OnProgram
        }
        Output(data, 0, length);
    }

    /// <summary>The descrambled packets of the played program (capture thread).</summary>
    private static void OnProgram(byte[] data, int offset, int length)
    {
        if (!_programLogged && _programAt > 0)
        {
            _programLogged = true;
            Log.Info($"Zap: program stream (PMT known) {Environment.TickCount64 - _programAt} ms after the channel request");
        }
        Interlocked.Add(ref _programBytes, length);
        if (_relayRaw) return;                          // Stream Relay: the untouched packets were already sent by Process
        Output(data, offset, length);
    }

    /// <summary>
    /// Bitrate of the played program alone (its PIDs from the PMT), measured from the packets sent to the player
    /// since the last reading. Null until the program's PMT is known (then only the whole transponder is measured).
    /// </summary>
    private static int? ProgramKbps()
    {
        if (_plugins?.ProgramActive != true) return null;
        long now = Environment.TickCount64, total = Interlocked.Read(ref _programBytes);
        long ms = now - _programBytesAt;
        if (ms < 300) return null;
        int kbps = (int)((total - _programBytesLast) * 8 / ms);
        _programBytesLast = total;
        _programBytesAt = now;
        return kbps;
    }

    private static void Output(byte[] data, int offset, int length)
    {
        try { _recording?.Write(data, offset, length); }
        catch (IOException ex)
        {
            Log.Error("Recording stopped", ex);
            _recording = null;
            Emit("error", new JsonObject { ["cmd"] = "recording", ["message"] = ex.Message });
        }
        if (!_pipeReady) return;
        try { _pipe!.Write(data, offset, length); }
        catch (IOException) { _pipeReady = false; }      // the player went away, it reconnects
    }

    private static void StartPlugins(string dataDir)
    {
        try
        {
            var p = new Plug.PluginEngine(Path.Combine(dataDir, "plugins.json"));
            p.ProgramData += OnProgram;
            p.StatusChanged += () => Commands.TryAdd(new JsonObject { ["cmd"] = "pluginStatus" });
            p.Start();
            _plugins = p;
        }
        catch (Exception ex)
        {
            Log.Error("Plugin system could not start", ex);
            Emit("error", new JsonObject { ["cmd"] = "plugins", ["message"] = ex.Message });
        }
    }

    private static string _lastPluginJson = "";

    /// <summary>Sends plugin / FFDecsa / key status to the interface when it changed (or when asked).</summary>
    private static void EmitPlugins(bool force = false)
    {
        var p = _plugins;
        if (p == null) return;
        var st = p.Status();
        string json = st.ToJsonString();
        if (!force && json == _lastPluginJson) return;
        _lastPluginJson = json;
        Emit("mdapi", st);
    }

    private static void StartPipe(string name)
    {
        new Thread(() =>
        {
            while (true)
            {
                var pipe = new NamedPipeServerStream(name, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.None, 0, 4 << 20);
                pipe.WaitForConnection();
                _pipe = pipe;
                _pipeReady = true;
                while (_pipeReady && pipe.IsConnected) Thread.Sleep(200);
                _pipeReady = false;
                pipe.Dispose();
            }
        }) { IsBackground = true, Name = "ts-pipe" }.Start();
    }

    private static void Emit(string evt, JsonObject data)
    {
        data["evt"] = evt;
        lock (OutGate)
        {
            Console.Out.WriteLine(data.ToJsonString());
            Console.Out.Flush();
        }
    }
}
