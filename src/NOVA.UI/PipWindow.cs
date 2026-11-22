using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using NOVA.Logging;
using NOVA.Media;

namespace NOVA.UI;

/// <summary>
/// Picture-in-picture: a small always-on-top window that plays another channel of the transponder that is tuned.
/// It gets the same transport stream as the main picture (no second tuner is needed) and its own LibVLC player,
/// muted. Double-click it to make it the main channel; close it with its title bar.
/// </summary>
internal sealed class PipWindow : Window
{
    private TvPlayer? _player;
    private bool _closed;

    public int Sid { get; }
    public string ChannelName { get; }

    /// <summary>The user double-clicked the picture: watch this channel in the main window.</summary>
    public event Action<PipWindow>? Promote;

    public PipWindow(Window owner, int sid, string name, int index)
    {
        Sid = sid;
        ChannelName = name;
        Owner = owner;
        Title = string.IsNullOrWhiteSpace(name) ? $"PIP {sid}" : name;
        WindowStyle = WindowStyle.ToolWindow;
        ResizeMode = ResizeMode.CanResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Background = Brushes.Black;
        Width = 400;
        Height = 248;
        MinWidth = 192;
        MinHeight = 128;
        // cascade along the right edge of the work area, one under the other
        var wa = SystemParameters.WorkArea;
        Left = Math.Max(wa.Left, wa.Right - Width - 16);
        Top = Math.Min(wa.Bottom - Height, wa.Top + 16 + index * (Height + 8));
        MouseLeftButtonDown += (_, e) => { if (e.ClickCount == 2) Promote?.Invoke(this); };
        Closed += (_, _) => { _closed = true; DisposePlayer(); };
    }

    /// <summary>Creates the player and starts the channel. False when LibVLC could not start (the window then closes).</summary>
    public bool Start(bool hardwareDecoding, PlayOptions options)
    {
        try
        {
            var handle = new WindowInteropHelper(this).EnsureHandle();
            _player = new TvPlayer(handle, hardwareDecoding, ["--no-audio"]);
            _player.SetMute(true);
            _player.Play(Sid, options);
            Show();
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"PIP {Sid}: could not start ({ex.Message})");
            DisposePlayer();
            return false;
        }
    }

    /// <summary>Called on the engine reader thread for every block of the transponder.</summary>
    public void Push(byte[] data, int length)
    {
        if (!_closed) _player?.Push(data, length);
    }

    private void DisposePlayer()
    {
        var p = _player;
        _player = null;
        if (p == null) return;
        // LibVLC's teardown can take a moment; do it off the interface thread
        Task.Run(() => { try { p.Dispose(); } catch (Exception ex) { Log.Warn($"PIP {Sid}: dispose ({ex.Message})"); } });
    }
}
