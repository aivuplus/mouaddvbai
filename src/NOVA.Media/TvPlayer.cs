using LibVLCSharp.Shared;
using NOVA.Logging;
using VlcMedia = LibVLCSharp.Shared.Media;

namespace NOVA.Media;

/// <summary>Settings from the interface that change how a channel is played. Every field maps to a LibVLC option.</summary>
public sealed class PlayOptions
{
    public bool HardwareDecoding { get; set; } = true;
    /// <summary>LibVLC network cache in milliseconds (100 to 5000). 1000 absorbs jitter on a slow CPU/HDD.</summary>
    public int BufferMs { get; set; } = 1000;
    /// <summary>Auto, Off, Bob or Yadif.</summary>
    public string Deinterlace { get; set; } = "Auto";
    /// <summary>LibVLC language list such as "ara,ar", or empty.</summary>
    public string AudioLanguage { get; set; } = "";
    public string SubtitleLanguage { get; set; } = "";
    /// <summary>Audio delay in milliseconds; positive plays the sound later.</summary>
    public int AudioDelayMs { get; set; }

    public IEnumerable<string> MediaOptions()
    {
        yield return $":network-caching={Math.Clamp(BufferMs, 100, 5000)}";
        yield return HardwareDecoding ? ":avcodec-hw=any" : ":avcodec-hw=none";
        // On a weak CPU the H.264 loop filter is the heaviest step. When decoding in software, skip it on
        // non-reference frames to remove most of the stutter at a cost in quality too small to see in motion.
        if (!HardwareDecoding) yield return ":avcodec-skiploopfilter=nonref";
        switch (Deinterlace)
        {
            case "Off": yield return ":deinterlace=0"; break;
            case "Bob": yield return ":deinterlace=1"; yield return ":deinterlace-mode=bob"; break;
            case "Yadif2x": yield return ":deinterlace=1"; yield return ":deinterlace-mode=yadif2x"; break;
            case "Yadif": yield return ":deinterlace=1"; yield return ":deinterlace-mode=yadif"; break;
            // Auto: single-rate yadif - half the cost of yadif2x (which doubled the frame rate), so 1080i stops
            // stuttering on a dual-core CPU, with no visible difference on live TV.
            default: yield return ":deinterlace=-1"; yield return ":deinterlace-mode=yadif"; break;
        }
        if (IsLangList(AudioLanguage)) yield return $":audio-language={AudioLanguage}";
        if (IsLangList(SubtitleLanguage)) yield return $":sub-language={SubtitleLanguage}";
    }

    private static bool IsLangList(string s) => s.Length is > 0 and < 40 && s.All(c => c is >= 'a' and <= 'z' || c == ',');
}

/// <summary>
/// Plays the live transport stream with LibVLC into a window handle.
/// Starting and stopping run on a worker thread: LibVLC's Stop waits for its decoders, which used to freeze the
/// interface on every channel change. Only the newest request is carried out, so quick zapping skips channels
/// the viewer has already left. Times of every channel change are written to the log ("Zap:").
/// </summary>
public sealed class TvPlayer : IDisposable
{
    private readonly LibVLC _vlc;
    private readonly MediaPlayer _player;
    private volatile UdpPump? _pump;
    private VlcMedia? _media;
    private int _volume = 40;
    private bool _mute;
    private string _aspect = "Fill";
    private int _windowWidth, _windowHeight;
    private bool _teletext;

    private PlayOptions _options = new();

    // hardware vs software video decoding
    private readonly bool _hwAllowed;             // false in safe graphics mode: never use the GPU decoder
    private volatile bool _softwareForced;        // set after the GPU decoder fails at runtime
    private int _hwFailSignaled;                  // 0/1 guard so the automatic fallback fires only once
    private int _lastServiceId = -1;              // the live channel to replay after switching to software
    /// <summary>Raised once when the GPU's hardware video decoder cannot produce a picture; the app then
    /// switches to software decoding and replays the channel. Fired from a LibVLC log thread.</summary>
    public event Action? HardwareDecodeFailed;

    // worker: newest request wins
    private readonly object _reqGate = new();
    private Action? _next;
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _worker;
    private volatile bool _disposed;

    // channel change timing
    private long _zapAt;
    private int _generation;
    private bool _pictureLogged;

    // IP Audio plays: the DVB sound is switched off (audio track disabled), not only made quiet
    private volatile bool _audioSuspended;
    private volatile bool _restoreTrack;          // the track was switched off by IP Audio and must come back
    private int _trackBeforeSuspend = -1;

    public event Action<string>? StateChanged;
    /// <summary>Picture size of what is playing: width, height, and the service id (-1 for a file or URL).</summary>
    public event Action<int, int, int>? VideoSizeKnown;
    private volatile int _sizeSid = -1;
    /// <summary>The audio delay LibVLC accepted (milliseconds), or null when it refused it.</summary>
    public event Action<int?>? AudioDelayApplied;

    /// <param name="extraArgs">More LibVLC options for the whole session (subtitle size, position, file encoding).</param>
    public TvPlayer(IntPtr hwnd, bool hardwareDecoding, IEnumerable<string>? extraArgs = null)
    {
        VlcInit.Run();
        _hwAllowed = hardwareDecoding;
        var args = new List<string>
        {
            "--no-osd", "--no-video-title-show", "--no-snapshot-preview",
            "--network-caching=1000", "--live-caching=1000", "--clock-jitter=0",
            "--avcodec-skiploopfilter=0",
            // (no "--no-skip-frames": let VLC drop a late frame instead of piling them up, which smooths playback
            //  on a busy CPU without adding latency.)
            hardwareDecoding ? "--avcodec-hw=d3d11va" : "--avcodec-hw=none",
        };
        if (extraArgs != null) args.AddRange(extraArgs);
        _vlc = new LibVLC(args.ToArray());
        // VLC's own messages (why a stream will not open or decode). Warnings and errors only, so the log stays small.
        try
        {
            _vlc.Log += (_, e) =>
            {
                if (e.Level is LogLevel.Warning or LogLevel.Error)
                    Log.Info($"[VLC] {e.Level}: {e.Message}");
                // A GPU whose hardware (DXVA / D3D11) decoder cannot allocate picture surfaces plays sound but
                // shows a black screen. Detect that and fall back to software decoding automatically, once.
                var msg = e.Message;
                if (!_softwareForced && _options.HardwareDecoding && msg != null
                    && (msg.Contains("hardware acceleration picture allocation failed", StringComparison.OrdinalIgnoreCase)
                        || msg.Contains("not enough decoding slices in the texture", StringComparison.OrdinalIgnoreCase))
                    && Interlocked.Exchange(ref _hwFailSignaled, 1) == 0)
                {
                    _softwareForced = true;
                    Log.Warn("[VLC] hardware video decoding failed on this GPU - switching to software decoding.");
                    try { HardwareDecodeFailed?.Invoke(); } catch (Exception hx) { Log.Warn($"HardwareDecodeFailed handler: {hx.Message}"); }
                }
            };
        }
        catch (Exception ex) { Log.Warn($"VLC logging not available: {ex.Message}"); }
        _player = new MediaPlayer(_vlc) { Hwnd = hwnd, EnableHardwareDecoding = hardwareDecoding, EnableKeyInput = false, EnableMouseInput = false };
        _player.Playing += (_, _) =>
        {
            Log.Info($"Zap: playing {Environment.TickCount64 - Interlocked.Read(ref _zapAt)} ms after the request");
            StateChanged?.Invoke("playing");
            int gen = Volatile.Read(ref _generation);
            // LibVLC must not be called from its own event thread.
            ThreadPool.QueueUserWorkItem(_ => AfterStart(gen));
        };
        _player.Vout += (_, e) =>
        {
            if (e.Count <= 0 || _pictureLogged) return;
            _pictureLogged = true;
            Log.Info($"Zap: first picture {Environment.TickCount64 - Interlocked.Read(ref _zapAt)} ms after the request");
        };
        _player.EncounteredError += (_, _) => StateChanged?.Invoke("error");
        _player.EndReached += (_, _) => StateChanged?.Invoke("ended");
        _worker = new Thread(WorkLoop) { IsBackground = true, Name = "tv-player" };
        _worker.Start();
    }

    private void Enqueue(Action request)
    {
        lock (_reqGate) _next = request;              // an older request that has not started is dropped
        _wake.Set();
    }

    private void WorkLoop()
    {
        while (!_disposed)
        {
            _wake.WaitOne();
            Action? request;
            lock (_reqGate) { request = _next; _next = null; }
            if (request is null || _disposed) continue;
            try { request(); }
            catch (Exception ex) when (ex is VLCException or InvalidOperationException or ObjectDisposedException or ArgumentException)
            {
                Log.Error("Player", ex);
                StateChanged?.Invoke("error");
            }
        }
    }

    /// <summary>Sound settings only stick once audio output exists, so they are applied again here.</summary>
    private void AfterStart(int gen)
    {
        if (gen != Volatile.Read(ref _generation)) return;          // another channel has started since
        ApplyAudioRouting();
        ApplyAudioDelay();
        ApplyPicture();
        ApplyStereo();
        int sid = _sizeSid;
        // a slow channel (BISS, a weak signal) may show its first picture later: ask a few times
        for (int attempt = 0; attempt < 5; attempt++)
        {
            Thread.Sleep(attempt == 0 ? 1500 : 1200);
            if (gen != Volatile.Read(ref _generation) || sid != _sizeSid) return;
            uint width = 0, height = 0;
            if (_player.Size(0, ref width, ref height) && width > 0 && height > 0)
            {
                Log.Info($"Video size {width} x {height}");
                VideoSizeKnown?.Invoke((int)width, (int)height, sid);
                return;
            }
        }
    }

    public void Push(byte[] data, int length) => _pump?.Push(data, length);

    /// <summary>Forces software decoding when the GPU decoder is off (safe mode) or has already failed this session.</summary>
    private PlayOptions ClampHw(PlayOptions o)
    {
        if (!_hwAllowed || _softwareForced) o.HardwareDecoding = false;
        return o;
    }

    /// <summary>Replays the current live channel - used after the automatic switch to software decoding.</summary>
    public void Replay()
    {
        if (_lastServiceId >= 0) Play(_lastServiceId, _options);
    }

    public void Play(int serviceId, PlayOptions? options = null)
    {
        var o = ClampHw(options ?? new PlayOptions());
        _lastServiceId = serviceId;
        long requested = Environment.TickCount64;
        Enqueue(() => PlayNow(serviceId, o, requested));
    }

    private void PlayNow(int serviceId, PlayOptions o, long requested)
    {
        long started = Environment.TickCount64;
        StopNow();
        long stopped = Environment.TickCount64;
        _options = o;
        _sizeSid = serviceId;
        Interlocked.Exchange(ref _zapAt, requested);
        Interlocked.Increment(ref _generation);
        _pictureLogged = false;
        var pump = new UdpPump();
        // live UDP input: VLC paces to the broadcast clock (no lag build-up, no starvation stutter)
        var opts = new List<string> { ":demux=ts", $":program={serviceId}" };
        opts.AddRange(_options.MediaOptions());
        _player.EnableHardwareDecoding = _options.HardwareDecoding;
        _media = new VlcMedia(_vlc, pump.Url, FromType.FromLocation, opts.ToArray());
        if (_audioSuspended) _player.Mute = true;                    // until the audio track is switched off
        _player.Play(_media);
        _pump = pump;                                                // packets flow to the new stream from now on
        Log.Info($"Zap: service {serviceId}: waited {started - requested} ms, stop {stopped - started} ms, start {Environment.TickCount64 - stopped} ms ({string.Join(' ', opts.Skip(2))})");
    }

    public void PlayFile(string path, PlayOptions? options = null)
    {
        var o = ClampHw(options ?? new PlayOptions());
        Enqueue(() =>
        {
            StopNow();
            _sizeSid = -1;
            _options = o;
            Interlocked.Exchange(ref _zapAt, Environment.TickCount64);
            Interlocked.Increment(ref _generation);
            _player.EnableHardwareDecoding = _options.HardwareDecoding;
            _media = new VlcMedia(_vlc, new Uri(path), _options.MediaOptions().ToArray());
            _player.Play(_media);
        });
    }

    /// <summary>
    /// An internet stream (IPTV live channel, movie or episode). Internet streams get at least 1.5 s of buffer and
    /// reconnect on a dropped HTTP connection. <paramref name="label"/> is what goes to the log (never the address,
    /// which carries the subscription's user name and password).
    /// </summary>
    public void PlayUrl(string url, PlayOptions? options, string label)
    {
        var o = ClampHw(options ?? new PlayOptions());
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) throw new ArgumentException("url");
        long requested = Environment.TickCount64;
        Enqueue(() =>
        {
            StopNow();
            _sizeSid = -1;
            _options = o;
            Interlocked.Exchange(ref _zapAt, requested);
            Interlocked.Increment(ref _generation);
            _pictureLogged = false;
            var opts = _options.MediaOptions().Where(x => !x.StartsWith(":network-caching=", StringComparison.Ordinal)).ToList();
            opts.Insert(0, $":network-caching={Math.Clamp(Math.Max(_options.BufferMs, 1500), 1500, 10000)}");
            opts.Add(":http-reconnect");
            _player.EnableHardwareDecoding = _options.HardwareDecoding;
            _media = new VlcMedia(_vlc, uri, opts.ToArray());
            if (_audioSuspended) _player.Mute = true;
            _player.Play(_media);
            Log.Info($"Zap: IPTV {label}: start {Environment.TickCount64 - requested} ms");
        });
    }

    /// <summary>
    /// IP Audio on (true) or off (false). On: the DVB audio track is disabled, so its sound is not decoded at all.
    /// Off: the track that played before comes back (or the first track), with the viewer's own mute and volume.
    /// Calling it twice with the same value does nothing.
    /// </summary>
    public void SuspendAudio(bool suspend)
    {
        if (_audioSuspended == suspend) return;
        _audioSuspended = suspend;
        if (!suspend) _restoreTrack = true;
        ThreadPool.QueueUserWorkItem(_ => ApplyAudioRouting());
    }

    public bool AudioSuspended => _audioSuspended;

    private void ApplyAudioRouting()
    {
        try
        {
            if (_audioSuspended)
            {
                int cur = _player.AudioTrack;
                if (cur >= 0) _trackBeforeSuspend = cur;
                _player.SetAudioTrack(-1);
                _player.Mute = true;
                Log.Info("DVB sound off (IP Audio plays)");
            }
            else
            {
                // only after IP Audio: a normal channel start keeps the track LibVLC chose (preferred language)
                if (_restoreTrack && _player.AudioTrack < 0)
                {
                    var tracks = _player.AudioTrackDescription.Where(t => t.Id >= 0).Select(t => t.Id).ToList();
                    int id = tracks.Contains(_trackBeforeSuspend) ? _trackBeforeSuspend : tracks.Count > 0 ? tracks[0] : -1;
                    if (id >= 0) { _player.SetAudioTrack(id); _restoreTrack = false; }
                }
                else if (_restoreTrack && _player.AudioTrack >= 0) _restoreTrack = false;
                _player.Volume = _volume;
                _player.Mute = _mute;
            }
        }
        catch (Exception ex) when (ex is VLCException or InvalidOperationException or ObjectDisposedException)
        {
            Log.Warn($"Audio routing: {ex.Message}");
        }
    }

    /// <summary>Changes the audio delay of what is playing now and of the next channels until changed again.</summary>
    public void SetAudioDelay(int milliseconds)
    {
        _options.AudioDelayMs = Math.Clamp(milliseconds, -5000, 5000);
        if (_player.IsPlaying) ThreadPool.QueueUserWorkItem(_ => ApplyAudioDelay());
    }

    private void ApplyAudioDelay()
    {
        long us = _options.AudioDelayMs * 1000L;
        bool ok = _player.SetAudioDelay(us);
        if (ok && _options.AudioDelayMs != 0) Log.Info($"Audio delay {_options.AudioDelayMs} ms");
        if (!ok) Log.Warn($"LibVLC refused audio delay {_options.AudioDelayMs} ms");
        AudioDelayApplied?.Invoke(ok ? (int)(_player.AudioDelay / 1000) : null);
    }

    public void Stop() => Enqueue(StopNow);

    private void StopNow()
    {
        _teletext = false;
        var pump = _pump;
        _pump = null;
        pump?.Dispose();
        _player.Stop();
        _media?.Dispose();
        _media = null;
    }

    public void SetVolume(int volume)
    {
        _volume = Math.Clamp(volume, 0, 100);
        if (!_audioSuspended) _player.Volume = _volume;
    }

    /// <summary>The viewer's mute. While IP Audio plays the DVB sound stays off and this is applied afterwards.</summary>
    public void SetMute(bool mute)
    {
        _mute = mute;
        if (!_audioSuspended) _player.Mute = mute;
    }

    // ---- Picture (brightness, contrast, saturation, gamma, hue) and the audio channel (stereo / left / right).
    // ---- All neutral by default; neutral values switch VLC's adjust filter off so nothing extra runs.
    private float _brightness = 1f, _contrast = 1f, _saturation = 1f, _gamma = 1f, _hue;
    private string _stereo = "stereo";

    /// <summary>Picture adjustment. 1 = unchanged for brightness, contrast, saturation and gamma; hue in degrees (0 = unchanged).</summary>
    public void SetPicture(double brightness, double contrast, double saturation, double gamma, double hue)
    {
        _brightness = (float)Math.Clamp(brightness, 0, 2);
        _contrast = (float)Math.Clamp(contrast, 0, 2);
        _saturation = (float)Math.Clamp(saturation, 0, 3);
        _gamma = (float)Math.Clamp(gamma, 0.01, 10);
        _hue = (float)Math.Clamp(hue, -180, 180);
        ApplyPicture();
    }

    private void ApplyPicture()
    {
        try
        {
            bool neutral = _brightness == 1f && _contrast == 1f && _saturation == 1f && _gamma == 1f && _hue == 0f;
            if (neutral) { _player.SetAdjustInt(VideoAdjustOption.Enable, 0); return; }
            _player.SetAdjustInt(VideoAdjustOption.Enable, 1);
            _player.SetAdjustFloat(VideoAdjustOption.Brightness, _brightness);
            _player.SetAdjustFloat(VideoAdjustOption.Contrast, _contrast);
            _player.SetAdjustFloat(VideoAdjustOption.Saturation, _saturation);
            _player.SetAdjustFloat(VideoAdjustOption.Gamma, _gamma);
            _player.SetAdjustFloat(VideoAdjustOption.Hue, _hue);
        }
        catch (Exception ex) { Log.Warn($"Picture adjust: {ex.Message}"); }
    }

    /// <summary>"stereo", "left" (left channel on both speakers), "right", or "reverse" (left and right swapped).</summary>
    public void SetStereo(string mode)
    {
        _stereo = mode is "left" or "right" or "reverse" ? mode : "stereo";
        ApplyStereo();
    }

    private void ApplyStereo()
    {
        try
        {
            var ch = _stereo switch { "left" => AudioOutputChannel.Left, "right" => AudioOutputChannel.Right, "reverse" => AudioOutputChannel.RStereo, _ => AudioOutputChannel.Stereo };
            _player.SetChannel(ch);
        }
        catch (Exception ex) { Log.Warn($"Audio channel: {ex.Message}"); }
    }

    /// <summary>Saves the frame on screen as PNG at its own size. LibVLC writes the file a moment later; false when no picture is playing.</summary>
    public bool Snapshot(string path)
    {
        try { return _player.IsPlaying && _player.TakeSnapshot(0, path, 0, 0); }
        catch (Exception ex) { Log.Warn($"Snapshot: {ex.Message}"); return false; }
    }

    public void SetAudioTrack(int id) => _player.SetAudioTrack(id);
    public void SetSubtitle(int id) => _player.SetSpu(id);

    public void SetAspect(string mode)
    {
        _aspect = mode;
        ApplyAspect();
    }

    public void SetWindowSize(int width, int height)
    {
        if (width == _windowWidth && height == _windowHeight) return;
        (_windowWidth, _windowHeight) = (width, height);
        ApplyAspect();
    }

    /// <summary>Fill crops to the window's shape, so the picture covers it without being stretched.</summary>
    private void ApplyAspect()
    {
        bool fill = _aspect == "Fill" && _windowWidth > 0 && _windowHeight > 0;
        _player.AspectRatio = _aspect == "Fill" ? null : _aspect;
        _player.CropGeometry = fill ? $"{_windowWidth}:{_windowHeight}" : null;
    }

    /// <summary>Switches to the next audio track and returns its name, or null when the stream has none.</summary>
    public string? CycleAudio()
    {
        var list = _player.AudioTrackDescription.Where(t => t.Id >= 0).ToArray();
        if (list.Length == 0) return null;
        int i = Array.FindIndex(list, t => t.Id == _player.AudioTrack);
        var next = list[(i + 1) % list.Length];
        _player.SetAudioTrack(next.Id);
        return next.Name;
    }

    /// <summary>
    /// Adds a subtitle file (SRT, ASS, SSA, VTT...) to what plays now and selects it. Returns false when nothing
    /// plays or LibVLC refuses the file.
    /// </summary>
    public bool AddSubtitleFile(string path)
    {
        if (!File.Exists(path) || _media is null) return false;
        return _player.AddSlave(MediaSlaveType.Subtitle, new Uri(path).AbsoluteUri, true);
    }

    /// <summary>Steps through the subtitle tracks and then off. Returns the new track name, or "Off".</summary>
    public string CycleSubtitle()
    {
        var list = _player.SpuDescription.Where(t => t.Id >= 0 && !IsTeletext(t.Name)).ToArray();
        int i = Array.FindIndex(list, t => t.Id == _player.Spu);
        if (i + 1 >= list.Length)
        {
            _player.SetSpu(-1);
            return "Off";
        }
        var next = list[i + 1];
        _player.SetSpu(next.Id);
        return next.Name ?? "";
    }

    /// <summary>Shows teletext page 100 when the stream carries teletext, or hides it again. Returns the new state.</summary>
    public bool ToggleTeletext()
    {
        if (_teletext)
        {
            SetTeletextPage(0);
            _player.SetSpu(-1);
            _teletext = false;
            return false;
        }
        var track = _player.SpuDescription.FirstOrDefault(t => t.Id >= 0 && IsTeletext(t.Name));
        if (track.Name is null) return false;
        _player.SetSpu(track.Id);
        SetTeletextPage(100);
        _teletext = true;
        return true;
    }

    private static bool IsTeletext(string? name) => name?.Contains("teletext", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>LibVLCSharp versions differ on how the page is set, so the call is found at run time.</summary>
    private void SetTeletextPage(int page)
    {
        try
        {
            var method = typeof(MediaPlayer).GetMethod("SetTeletext", [typeof(int)]);
            if (method != null) { method.Invoke(_player, [page]); return; }
            var prop = typeof(MediaPlayer).GetProperty("Teletext");
            if (prop?.CanWrite == true) prop.SetValue(_player, page);
        }
        catch (System.Reflection.TargetInvocationException ex)
        {
            Log.Warn($"Teletext page: {ex.InnerException?.Message}");
        }
    }

    public IEnumerable<(int Id, string Name)> AudioTracks() => _player.AudioTrackDescription.Select(t => (t.Id, t.Name));
    public IEnumerable<(int Id, string Name)> Subtitles() => _player.SpuDescription.Select(t => (t.Id, t.Name));

    public void Dispose()
    {
        _disposed = true;
        _wake.Set();
        _worker.Join(3000);
        try { StopNow(); } catch (Exception ex) when (ex is VLCException or InvalidOperationException or ObjectDisposedException) { }
        _player.Dispose();
        _vlc.Dispose();
        _wake.Dispose();
    }
}
