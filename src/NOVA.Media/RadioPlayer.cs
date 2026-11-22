using LibVLCSharp.Shared;
using NOVA.Logging;
using VlcMedia = LibVLCSharp.Shared.Media;

namespace NOVA.Media;

/// <summary>
/// Plays one internet audio station (IP Audio) at a time, without video. When the stream drops or cannot be
/// opened it tries again after 3, 5 and 10 seconds; after three failed tries in a row it gives up ("failed").
/// It uses its own audio output (DirectSound): LibVLC's default output (mmdevice) shares one Windows audio
/// session between all players of the app, so muting or turning down the TV also silenced the station.
/// </summary>
public sealed class RadioPlayer : IDisposable
{
    private static readonly int[] RetrySeconds = [3, 5, 10];
    private readonly LibVLC _vlc;
    private readonly MediaPlayer _player;
    private readonly object _gate = new();
    private VlcMedia? _media;
    private string? _url;
    private int _attempt, _volume = 70, _generation;
    private bool _wanted;
    private Timer? _retry;
    private bool _disposed;

    /// <summary>State for the interface: connecting, playing, retrying (with the try number), failed or stopped.</summary>
    public event Action<string, int>? StateChanged;

    public RadioPlayer()
    {
        VlcInit.Run();
        _vlc = new LibVLC("--no-video", "--quiet", "--network-caching=1500", "--aout=directsound,waveout,any");
        _player = new MediaPlayer(_vlc);
        _player.Playing += (_, _) =>
        {
            lock (_gate) { if (!_wanted || _disposed) return; }   // stopped meanwhile: the TV sound must stay on
            _attempt = 0;
            ThreadPool.QueueUserWorkItem(_ => { _player.Volume = _volume; });   // not from LibVLC's own event thread
            StateChanged?.Invoke("playing", 0);
        };
        _player.EncounteredError += (_, _) => Dropped("error");
        _player.EndReached += (_, _) => Dropped("ended");
    }

    public string? Url => _url;
    public bool Active => _wanted;

    /// <summary>Starts a station. Throws <see cref="ArgumentException"/> for an address LibVLC cannot open.</summary>
    public void Play(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https" or "rtsp" or "rtmp" or "mms" or "udp" or "rtp"))
            throw new ArgumentException("Unsupported station address");
        lock (_gate)
        {
            _wanted = true;
            _url = url;
            _attempt = 0;
            _generation++;
            _retry?.Dispose();
            _retry = null;
        }
        Start();
    }

    private void Start()
    {
        string? url;
        lock (_gate) { if (!_wanted || _disposed) return; url = _url; }
        if (url is null) return;
        StateChanged?.Invoke(_attempt == 0 ? "connecting" : "retrying", _attempt);
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                _player.Stop();
                _media?.Dispose();
                _media = new VlcMedia(_vlc, url, FromType.FromLocation, ":no-video");
                _player.Play(_media);
                Log.Info($"IP Audio: {Redact(url)} (attempt {_attempt + 1})");
            }
            catch (Exception ex) when (ex is VLCException or InvalidOperationException)
            {
                Log.Warn($"IP Audio start failed: {ex.Message}");
                Dropped("error");
            }
        });
    }

    /// <summary>The stream stopped without being asked: try again later while the user still wants it, three times.</summary>
    private void Dropped(string why)
    {
        int gen, delay;
        lock (_gate)
        {
            if (!_wanted || _disposed) return;
            if (_attempt >= RetrySeconds.Length)
            {
                _wanted = false;
                _generation++;
                _retry?.Dispose();
                _retry = null;
                gen = -1;
                delay = 0;
            }
            else
            {
                delay = RetrySeconds[_attempt];
                _attempt++;
                gen = _generation;
                _retry?.Dispose();
                _retry = new Timer(_ => { lock (_gate) { if (gen != _generation) return; } Start(); }, null, delay * 1000, Timeout.Infinite);
            }
        }
        if (gen == -1)
        {
            Log.Warn($"IP Audio {why}: gave up after {RetrySeconds.Length} tries");
            ThreadPool.QueueUserWorkItem(_ => { try { _player.Stop(); } catch (InvalidOperationException) { } });
            StateChanged?.Invoke("failed", RetrySeconds.Length);
            return;
        }
        Log.Warn($"IP Audio {why}, trying again in {delay} s ({_attempt}/{RetrySeconds.Length})");
        StateChanged?.Invoke("retrying", _attempt);
    }

    public void SetMute(bool mute) => ThreadPool.QueueUserWorkItem(_ => { try { _player.Mute = mute; } catch (InvalidOperationException) { } });

    public void Stop()
    {
        lock (_gate)
        {
            _wanted = false;
            _generation++;
            _retry?.Dispose();
            _retry = null;
        }
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try { _player.Stop(); } catch (InvalidOperationException) { /* already stopped */ }
            _media?.Dispose();
            _media = null;
        });
        StateChanged?.Invoke("stopped", 0);
    }

    public void SetVolume(int volume)
    {
        _volume = Math.Clamp(volume, 0, 100);
        _player.Volume = _volume;
    }

    /// <summary>Station addresses can carry tokens; the log keeps only scheme, host and path.</summary>
    private static string Redact(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) ? $"{u.Scheme}://{u.Host}{u.AbsolutePath}" : "?";

    public void Dispose()
    {
        lock (_gate) { _disposed = true; _wanted = false; _retry?.Dispose(); }
        _player.Stop();
        _media?.Dispose();
        _player.Dispose();
        _vlc.Dispose();
    }
}
