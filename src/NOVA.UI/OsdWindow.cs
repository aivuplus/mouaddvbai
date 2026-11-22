using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using NOVA.Logging;
using Shapes = System.Windows.Shapes;

namespace NOVA.UI;

/// <summary>
/// The info bar over the live picture (2.0). The picture is a native LibVLC window, so the banner that the
/// interface draws in HTML cannot appear on top of it; this transparent window, owned by the video window, does.
/// The interface sends translated, ready text; this class only lays it out.
///
/// Layout: always from edge to edge of the picture. Design height is fixed (230 for the two-line designs, 116
/// for Slim) and the design width follows the picture, so the bar gets wider, not taller, on a wide picture; the
/// programme column takes the extra room. Five designs: "nova" (neon, theme colour), "glass", "classic" (gold),
/// "light" (white and blue) and "minimal" (slim, one line). Position and size are in physical pixels like the
/// video window, so the bar stays inside the picture on every screen and scale setting.
/// </summary>
internal sealed class OsdWindow : Window
{
    private const double TwoRowH = 230, SlimH = 116, TwoRowMinW = 1650, SlimMinW = 1450;
    private const uint SwpNoActivate = 0x0010, SwpNoZOrder = 0x0004;
    private readonly string _piconDir;
    private readonly FontFamily _font;
    private readonly FontFamily _glyphs = new("Segoe MDL2 Assets");

    // frame
    private readonly Grid _root = new();
    private readonly Border _panel = new() { Margin = new Thickness(10) };
    private readonly Grid _layout = new() { Margin = new Thickness(13, 12, 20, 9) };
    private readonly Grid _top = new();
    private readonly Shapes.Path _corner = new() { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    // logo
    private readonly Border _logoTile = new() { BorderThickness = new Thickness(1.5), ClipToBounds = true };
    private readonly Grid _logoInner = new();
    private readonly Image _logo = new() { Stretch = Stretch.Uniform, Margin = new Thickness(14, 18, 14, 18) };
    private readonly Border _logoFallback = new() { CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 4, 10, 6), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _logoCode = new();
    // sections of the top line
    private readonly Border _secId = new(), _secEpg = new(), _secSig = new(), _secQ = new(), _secBtns = new(), _secClock = new();
    private readonly TextBlock _name = new(), _ch = new(), _chStar = new(), _chLock = new(), _satLine = new();
    private readonly TextBlock _nowTime = new(), _nowTitle = new(), _left = new(), _nextTime = new(), _nextTitle = new(), _noEpg = new();
    private readonly StackPanel _epgRows = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _progTrack = new() { Height = 8, CornerRadius = new CornerRadius(4) }, _progFill = new() { CornerRadius = new CornerRadius(4) };
    private readonly ColumnDefinition _progDone = new(), _progRest = new();
    private readonly Grid _nextRow = new();
    private readonly SignalRow _sRow, _qRow;
    private readonly TextBlock _rate = new();
    private readonly Border _hd = new() { CornerRadius = new CornerRadius(5), Padding = new Thickness(10, 3, 10, 4), HorizontalAlignment = HorizontalAlignment.Center, BorderThickness = new Thickness(1.2) };
    private readonly TextBlock _hdText = new(), _codec = new();
    private readonly TextBlock _time = new(), _date = new();
    // buttons
    private readonly Border _strip = new() { Visibility = Visibility.Collapsed, IsHitTestVisible = false };
    private readonly Border _btnLine = new() { BorderThickness = new Thickness(0, 1.2, 0, 0), Padding = new Thickness(0, 6, 0, 0), Margin = new Thickness(0, 7, 0, 0) };
    private readonly StackPanel _btnRow = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly StackPanel _slimBtns = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    private readonly Dictionary<string, OsdButton> _buttons = [];

    private readonly Viewbox _viewbox;
    private Enigma2Bar? _e2;                 // the Enigma2 design, built the first time it is chosen
    private bool _e2Active;
    private FrameworkElement Current => _e2Active && _e2 != null ? _e2.Root : _root;

    private Palette _pal = Palette.For("nova", Color.FromRgb(0x78, 0x68, 0xF0), Color.FromRgb(0x28, 0xB8, 0xFF));
    private string _style = "nova", _paletteKey = "";
    private double _designH = TwoRowH, _minW = TwoRowMinW, _share = 0.2;
    private bool _small;
    private IntPtr _hwnd;
    private bool _want, _videoVisible, _shown;
    private double _x, _y, _w, _h, _dpr = 1;
    private string _logoKey = "";

    /// <summary>A button of the bar: "audio", "sub", "txt" (handled by the app), or "epg", "fav", "ipa", "wx", "set" (sent to the interface).</summary>
    public event Action<string>? ActionRequested;

    /// <summary>The mouse is over the bar (true) or left it (false): the bar stays while it is used.</summary>
    public event Action<bool>? Hovered;
    private long _lastHover;

    public OsdWindow(IntPtr owner, string piconDir)
    {
        _piconDir = piconDir;
        var fonts = Path.Combine(AppContext.BaseDirectory, "wwwroot", "fonts") + Path.DirectorySeparatorChar;
        _font = new FontFamily(new Uri(fonts), "./#IBM Plex Sans Arabic, Segoe UI");
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        FontFamily = _font;
        Width = 800;
        Height = 120;
        _sRow = new SignalRow(this, "M4,10 A7.31,7.31 0 0 0 14,20 Z M9,15 L12,12 M17,13 A6,6 0 0 0 11,7 M21,13 A10,10 0 0 0 11,3", stroke: true);
        _qRow = new SignalRow(this, "M2,15 h3 v5 h-3 Z M7.5,11 h3 v9 h-3 Z M13,7 h3 v13 h-3 Z M18.5,3 h3 v17 h-3 Z", stroke: false);
        _viewbox = new Viewbox { Stretch = Stretch.Uniform, Child = Build() };
        Content = _viewbox;
        _hwnd = new WindowInteropHelper(this) { Owner = owner }.EnsureHandle();
        MouseEnter += (_, _) => Hovered?.Invoke(true);
        MouseLeave += (_, _) => Hovered?.Invoke(false);
        MouseMove += (_, _) =>
        {
            long now = Environment.TickCount64;
            if (now - _lastHover < 700) return;
            _lastHover = now;
            Hovered?.Invoke(true);
        };
    }

    // ---------- Building blocks ----------

    private TextBlock Text(TextBlock t, double size, FontWeight weight)
    {
        t.FontFamily = _font;
        t.FontSize = size;
        t.FontWeight = weight;
        t.VerticalAlignment = VerticalAlignment.Center;
        t.TextTrimming = TextTrimming.CharacterEllipsis;
        return t;
    }

    private TextBlock Glyph(TextBlock t, string glyph, double size)
    {
        t.FontFamily = _glyphs;
        t.Text = glyph;
        t.FontSize = size;
        t.VerticalAlignment = VerticalAlignment.Center;
        return t;
    }

    private static T At<T>(T el, int row, int col, int rowSpan = 1, int colSpan = 1) where T : UIElement
    {
        Grid.SetRow(el, row);
        Grid.SetColumn(el, col);
        Grid.SetRowSpan(el, rowSpan);
        Grid.SetColumnSpan(el, colSpan);
        return el;
    }

    private static GridLength Px(double v) => new(v);
    private static GridLength Star(double v = 1) => new(v, GridUnitType.Star);

    private static void Section(Border b, UIElement child)
    {
        b.BorderThickness = new Thickness(1.5, 0, 0, 0);
        b.Padding = new Thickness(20, 4, 20, 4);
        b.Child = child;
    }

    private UIElement Build()
    {
        _root.Children.Add(_panel);
        _panel.BorderThickness = new Thickness(2);
        // the Light corner sits behind the content, inside the frame
        var inner = new Grid();
        inner.Children.Add(_corner);
        inner.Children.Add(_layout);
        _panel.Child = inner;

        _layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _layout.ColumnDefinitions.Add(new ColumnDefinition { Width = Star() });
        _layout.RowDefinitions.Add(new RowDefinition { Height = Star() });
        _layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // logo
        _logoTile.CornerRadius = new CornerRadius(16);
        _logoTile.Width = 120;
        _logoTile.Margin = new Thickness(0, 0, 20, 0);
        RenderOptions.SetBitmapScalingMode(_logo, BitmapScalingMode.HighQuality);
        _logoFallback.Child = Text(_logoCode, 32, FontWeights.Bold);
        _logoCode.Foreground = Brushes.White;
        _logoInner.Children.Add(_logoFallback);
        _logoInner.Children.Add(_logo);
        _logoTile.Child = _logoInner;
        _layout.Children.Add(At(_logoTile, 0, 0));

        // top line: name | programme | signal | quality | (slim buttons) | clock
        foreach (var w in new[] { GridLength.Auto, Star(), Px(232), GridLength.Auto, GridLength.Auto, GridLength.Auto })
            _top.ColumnDefinitions.Add(new ColumnDefinition { Width = w });
        _top.ColumnDefinitions[0].MinWidth = 200;
        _top.ColumnDefinitions[0].MaxWidth = 340;
        _layout.Children.Add(At(_top, 0, 1));

        var id = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        id.Children.Add(Text(_name, 31, FontWeights.Bold));
        var chRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        chRow.Children.Add(Text(_ch, 22, FontWeights.SemiBold));
        chRow.Children.Add(Glyph(_chStar, "", 16));
        _chStar.Margin = new Thickness(8, 0, 0, 0);
        _chStar.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xC5, 0x31));
        chRow.Children.Add(Glyph(_chLock, "", 15));
        _chLock.Margin = new Thickness(8, 0, 0, 0);
        id.Children.Add(chRow);
        id.Children.Add(Text(_satLine, 15, FontWeights.Medium));
        _satLine.Margin = new Thickness(0, 5, 0, 0);
        Section(_secId, id);
        _secId.BorderThickness = new Thickness(0);
        _secId.Padding = new Thickness(0, 4, 20, 4);
        _top.Children.Add(At(_secId, 0, 0));

        // programme
        var nowRow = new Grid();
        nowRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        nowRow.ColumnDefinitions.Add(new ColumnDefinition { Width = Star() });
        nowRow.Children.Add(At(Text(_nowTime, 22, FontWeights.Medium), 0, 0));
        _nowTime.Margin = new Thickness(0, 0, 12, 0);
        nowRow.Children.Add(At(Text(_nowTitle, 22, FontWeights.SemiBold), 0, 1));
        _epgRows.Children.Add(nowRow);
        var progRow = new Grid { Margin = new Thickness(0, 9, 0, 9) };
        progRow.ColumnDefinitions.Add(new ColumnDefinition { Width = Star() });
        progRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var bar = new Grid { VerticalAlignment = VerticalAlignment.Center };
        bar.Children.Add(_progTrack);
        var fill = new Grid();
        fill.ColumnDefinitions.Add(_progDone);
        fill.ColumnDefinitions.Add(_progRest);
        fill.Children.Add(_progFill);
        bar.Children.Add(fill);
        progRow.Children.Add(At(bar, 0, 0));
        progRow.Children.Add(At(Text(_left, 20, FontWeights.SemiBold), 0, 1));
        _left.Margin = new Thickness(14, 0, 0, 0);
        _epgRows.Children.Add(progRow);
        _nextRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _nextRow.ColumnDefinitions.Add(new ColumnDefinition { Width = Star() });
        _nextRow.Children.Add(At(Text(_nextTime, 20.5, FontWeights.Medium), 0, 0));
        _nextTime.Margin = new Thickness(0, 0, 12, 0);
        _nextRow.Children.Add(At(Text(_nextTitle, 20.5, FontWeights.Medium), 0, 1));
        _epgRows.Children.Add(_nextRow);
        var epg = new Grid();
        epg.Children.Add(_epgRows);
        epg.Children.Add(Text(_noEpg, 19, FontWeights.Medium));
        _noEpg.TextWrapping = TextWrapping.Wrap;
        Section(_secEpg, epg);
        _top.Children.Add(At(_secEpg, 0, 1));

        // signal: S (strength) and Q (quality) with 10 segments, and the channel bit rate
        var sig = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        sig.Children.Add(_sRow.Root);
        _qRow.Root.Margin = new Thickness(0, 7, 0, 0);
        sig.Children.Add(_qRow.Root);
        sig.Children.Add(Text(_rate, 16, FontWeights.Medium));
        _rate.Margin = new Thickness(0, 8, 0, 0);
        Section(_secSig, sig);
        _top.Children.Add(At(_secSig, 0, 2));

        // picture quality
        var q = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        _hd.Child = Text(_hdText, 26, FontWeights.ExtraBold);
        q.Children.Add(_hd);
        q.Children.Add(Text(_codec, 14, FontWeights.Medium));
        _codec.HorizontalAlignment = HorizontalAlignment.Center;
        _codec.Margin = new Thickness(0, 6, 0, 0);
        Section(_secQ, q);
        _top.Children.Add(At(_secQ, 0, 3));

        Section(_secBtns, _slimBtns);
        _secBtns.Padding = new Thickness(12, 0, 12, 0);
        _secBtns.Visibility = Visibility.Collapsed;
        _top.Children.Add(At(_secBtns, 0, 4));

        var clock = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        clock.Children.Add(Text(_time, 50, FontWeights.Bold));
        _time.HorizontalAlignment = HorizontalAlignment.Right;
        clock.Children.Add(Text(_date, 20, FontWeights.Medium));
        _date.HorizontalAlignment = HorizontalAlignment.Right;
        Section(_secClock, clock);
        _secClock.Padding = new Thickness(20, 4, 2, 4);
        _top.Children.Add(At(_secClock, 0, 5));

        // buttons line (two-line designs); the Light design puts a slanted blue strip behind it
        _strip.RenderTransform = new SkewTransform(-22, 0);
        _strip.RenderTransformOrigin = new Point(0.5, 0.5);
        _strip.CornerRadius = new CornerRadius(8);
        _strip.Margin = new Thickness(-4, 6, -10, -5);
        _layout.Children.Add(At(_strip, 1, 1));
        _btnLine.Child = _btnRow;
        _layout.Children.Add(At(_btnLine, 1, 1));
        return _root;
    }

    // ---------- Data ----------

    private static string Str(JsonNode? o, string key) => o is JsonObject j && j[key] is JsonValue v && v.TryGetValue(out string? s) ? s ?? "" : "";
    private static bool Bool(JsonNode? o, string key) => o is JsonObject j && j[key] is JsonValue v && v.TryGetValue(out bool b) && b;
    private static double? Num(JsonNode? o, string key) => o is JsonObject j && j[key] is JsonValue v && v.TryGetValue(out double d) ? d : null;

    private static Color ColorOf(string text, Color fallback)
    {
        try { return string.IsNullOrEmpty(text) ? fallback : (Color)ColorConverter.ConvertFromString(text); }
        catch (FormatException) { return fallback; }
    }

    /// <summary>New content from the interface, and whether the bar should be visible.</summary>
    public void Update(JsonObject? d, bool show)
    {
        _want = show && d is not null;
        if (d is not null) Apply(d);
        Sync();
    }

    private void Apply(JsonObject d)
    {
        if (Str(d, "layout") == "enigma2" || Str(d, "style") == "enigma2")
        {
            // every design is the receiver-skin layout; the design only picks its colours and shape
            string variant = Str(d, "style") is "nova" or "glass" or "classic" or "light" or "minimal" ? Str(d, "style") : "enigma2";
            if (_e2 is null || _e2.Variant != variant) { _e2 = new Enigma2Bar(this, variant); _e2Active = false; }
            _e2.Apply(d);
            if (!_e2Active || _viewbox.Child != _e2.Root) { _viewbox.Child = _e2.Root; _e2Active = true; }
            _designH = Enigma2Bar.DesignH;
            _minW = Enigma2Bar.MinW;
            _share = Str(d, "size") switch { "normal" => 0.27, "large" => 0.32, _ => 0.23 };
            return;
        }
        if (_e2Active) { _viewbox.Child = _root; _e2Active = false; _paletteKey = ""; }
        var accent = ColorOf(Str(d, "accent"), Color.FromRgb(0x78, 0x68, 0xF0));
        var accent2 = ColorOf(Str(d, "accent2"), Color.FromRgb(0x28, 0xB8, 0xFF));
        string style = Str(d, "style") is "glass" or "classic" or "light" or "minimal" ? Str(d, "style") : "nova";
        bool slim = style == "minimal";
        _share = Str(d, "size") switch { "normal" => slim ? 0.13 : 0.24, "large" => slim ? 0.16 : 0.29, _ => slim ? 0.11 : 0.2 };

        _name.Text = Str(d, "name");
        _ch.Text = Str(d, "ch").Length > 0 ? Str(d, "ch") : Str(d, "num");
        _chStar.Visibility = Bool(d, "fav") ? Visibility.Visible : Visibility.Collapsed;
        _chLock.Text = Bool(d, "fta") ? "" : "";
        _satLine.Text = Str(d, "satLine");

        var now = d["now"] as JsonObject;
        var next = d["next"] as JsonObject;
        bool hasEpg = now is not null || next is not null;
        _epgRows.Visibility = hasEpg ? Visibility.Visible : Visibility.Collapsed;
        _noEpg.Visibility = hasEpg ? Visibility.Collapsed : Visibility.Visible;
        _noEpg.Text = Str(d, "noEpg");
        _nowTime.Text = Str(now, "time");
        _nowTitle.Text = now is null ? "—" : Str(now, "title");
        _left.Text = Str(now, "left");
        double pct = Math.Clamp(Num(now, "pct") ?? 0, 0, 100);
        _progDone.Width = Star(Math.Max(pct, 0.001));
        _progRest.Width = Star(Math.Max(100 - pct, 0.001));
        _nextTime.Text = Str(next, "time");
        _nextTitle.Text = next is null ? "—" : Str(next, "title");

        _sRow.Set(Str(d, "sLabel").Length > 0 ? Str(d, "sLabel") : "S", d["agc"]);
        _qRow.Set(Str(d, "qLabel").Length > 0 ? Str(d, "qLabel") : "Q", d["snr"]);
        _rate.Text = Str(d, "rate");
        _rate.Visibility = _rate.Text.Length > 0 && !slim && !_small ? Visibility.Visible : Visibility.Collapsed;

        _hdText.Text = Str(d, "q");
        _hd.Visibility = _hdText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _codec.Text = Str(d, "codec");
        _secQ.Visibility = _hdText.Text.Length > 0 || (_codec.Text.Length > 0 && !slim) ? Visibility.Visible : Visibility.Collapsed;

        _time.Text = Str(d, "time");
        _date.Text = Str(d, "date");

        ApplyStyle(style, accent, accent2);
        SetButtons(d["btns"] as JsonArray);
        SetLogo(d["picon"] as JsonObject);
    }

    /// <summary>The buttons, in the order the interface sends them; Slim shows a few as icons in the line.</summary>
    private void SetButtons(JsonArray? list)
    {
        bool slim = _style == "minimal";
        var target = slim ? _slimBtns : _btnRow;
        var other = slim ? _btnRow : _slimBtns;
        other.Children.Clear();
        target.Children.Clear();
        foreach (var b in list ?? new JsonArray())
        {
            string id = Str(b, "id");
            if (id.Length == 0) continue;
            if (slim && id is not ("ipa" or "audio" or "sub" or "fav" or "wx")) continue;
            if (!_buttons.TryGetValue(id, out var btn)) _buttons[id] = btn = new OsdButton(this, id, () => ActionRequested?.Invoke(id));
            btn.Set(b, _pal, iconOnly: slim, hideSub: _small);
            target.Children.Add(btn.Root);
        }
    }

    private void SetLogo(JsonObject? p)
    {
        string src = Str(p, "src"), code = Str(p, "code");
        string key = $"{src}|{code}|{Str(p, "c1")}";
        if (key == _logoKey) return;
        _logoKey = key;
        _logo.Source = LoadImage(src);
        _logoFallback.Visibility = _logo.Source is null ? Visibility.Visible : Visibility.Collapsed;
        _logoCode.Text = code.Length > 0 ? code : "TV";
        _logoFallback.Background = new LinearGradientBrush(ColorOf(Str(p, "c1"), Color.FromRgb(0x3A, 0x46, 0x78)), ColorOf(Str(p, "c2"), Color.FromRgb(0x1D, 0x25, 0x47)), 30);
    }

    /// <summary>Logos come from the picon folder (https://picons.nova.app/...) or as PNG/JPEG data. SVG data is left to the fallback tile.</summary>
    private ImageSource? LoadImage(string src)
    {
        if (string.IsNullOrEmpty(src)) return null;
        try
        {
            var bmp = new BitmapImage();
            if (src.StartsWith("https://picons.nova.app/", StringComparison.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(new Uri(src).AbsolutePath);
                var path = Path.Combine(_piconDir, name);
                if (!File.Exists(path) || path.EndsWith(".svg", StringComparison.OrdinalIgnoreCase)) return null;
                bmp.BeginInit();
                bmp.UriSource = new Uri(path);
            }
            else if (src.StartsWith("data:image/png;base64,", StringComparison.OrdinalIgnoreCase) || src.StartsWith("data:image/jpeg;base64,", StringComparison.OrdinalIgnoreCase))
            {
                var bytes = Convert.FromBase64String(src[(src.IndexOf(',') + 1)..]);
                bmp.BeginInit();
                bmp.StreamSource = new MemoryStream(bytes);
            }
            else return null;
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or FormatException or ArgumentException or InvalidOperationException)
        {
            Log.Warn($"Info bar logo: {ex.Message}");
            return null;
        }
    }

    // ---------- Designs ----------

    /// <summary>Colours of one design. Brushes are frozen, so they can be shared by every element.</summary>
    private sealed class Palette
    {
        public Brush Bg = Brushes.Black, Edge = Brushes.White, Fg = Brushes.White, Fg2 = Brushes.Gray, Acc = Brushes.White, Name = Brushes.White;
        public Brush Prog = Brushes.White, Track = Brushes.Gray, Sep = Brushes.Gray, SegOn = Brushes.Green, SegOff = Brushes.Gray;
        public Brush HdBg = Brushes.Blue, HdFg = Brushes.White, HdEdge = Brushes.Transparent, LogoBg = Brushes.Black, LogoEdge = Brushes.Gray;
        public Brush Clock = Brushes.White, BtnFg = Brushes.White, BtnIcon = Brushes.White, BtnHover = Brushes.Transparent, Strip = Brushes.Transparent;
        public Effect? Glow;
        public double Radius = 26;

        private static SolidColorBrush S(byte a, byte r, byte g, byte b) { var x = new SolidColorBrush(Color.FromArgb(a, r, g, b)); x.Freeze(); return x; }
        private static SolidColorBrush S(Color c) { var x = new SolidColorBrush(c); x.Freeze(); return x; }
        private static LinearGradientBrush L(Color a, Color b, double angle) { var x = new LinearGradientBrush(a, b, angle); x.Freeze(); return x; }
        private static Color Mix(Color a, Color b, double t) => Color.FromRgb((byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));

        public static Palette For(string style, Color accent, Color accent2)
        {
            var white = Colors.White;
            switch (style)
            {
                case "glass":
                    return new Palette
                    {
                        Bg = L(Color.FromArgb(0x70, 0x9C, 0xB8, 0xE8), Color.FromArgb(0x8C, 0x2A, 0x3C, 0x68), 90), Edge = S(0x99, 0xFF, 0xFF, 0xFF),
                        Fg = S(white), Fg2 = S(0xDD, 0xFF, 0xFF, 0xFF), Acc = S(Color.FromRgb(0xA9, 0xD1, 0xFF)), Name = S(white),
                        Prog = L(Color.FromRgb(0x2F, 0x80, 0xED), Color.FromRgb(0x56, 0xCC, 0xF2), 0), Track = S(0x52, 0xFF, 0xFF, 0xFF), Sep = S(0x5A, 0xFF, 0xFF, 0xFF),
                        SegOn = S(Color.FromRgb(0x34, 0xD0, 0x58)), SegOff = S(0x48, 0xFF, 0xFF, 0xFF), HdBg = S(Color.FromRgb(0x1F, 0x6F, 0xEB)), HdFg = S(white),
                        LogoBg = S(0x2A, 0xFF, 0xFF, 0xFF), LogoEdge = S(0x73, 0xFF, 0xFF, 0xFF), Clock = S(white), BtnFg = S(white), BtnIcon = S(white), BtnHover = S(0x2E, 0xFF, 0xFF, 0xFF),
                        Glow = new DropShadowEffect { Color = Colors.Black, BlurRadius = 22, ShadowDepth = 4, Opacity = 0.35 },
                    };
                case "classic":
                    {
                        var gold = Color.FromRgb(0xF5, 0xC4, 0x51);
                        var edge = new LinearGradientBrush(new GradientStopCollection { new(Color.FromRgb(0xB8, 0x86, 0x0B), 0), new(Color.FromRgb(0xFF, 0xD5, 0x6A), 0.5), new(Color.FromRgb(0xB8, 0x86, 0x0B), 1) }, 0);
                        edge.Freeze();
                        return new Palette
                        {
                            Bg = L(Color.FromArgb(0xF2, 0x14, 0x11, 0x0A), Color.FromArgb(0xF5, 0x05, 0x05, 0x05), 90), Edge = edge,
                            Fg = S(white), Fg2 = S(Color.FromRgb(0xD8, 0xCF, 0xBF)), Acc = S(gold), Name = S(gold),
                            Prog = L(Color.FromRgb(0xD9, 0x9A, 0x12), Color.FromRgb(0xFF, 0xD5, 0x6A), 0), Track = S(0x29, 0xFF, 0xFF, 0xFF), Sep = S(0x59, 0xF5, 0xC4, 0x51),
                            SegOn = S(Color.FromRgb(0x8F, 0xD9, 0x4E)), SegOff = S(0x24, 0xFF, 0xFF, 0xFF), HdBg = S(Color.FromRgb(0x1A, 0x14, 0x08)), HdFg = S(gold), HdEdge = S(gold),
                            LogoBg = new RadialGradientBrush(Color.FromRgb(0x2E, 0x27, 0x14), Color.FromRgb(0x0A, 0x09, 0x06)), LogoEdge = S(gold),
                            Clock = S(gold), BtnFg = S(white), BtnIcon = S(gold), BtnHover = S(0x1A, 0xFF, 0xFF, 0xFF),
                            Glow = new DropShadowEffect { Color = gold, BlurRadius = 18, ShadowDepth = 0, Opacity = 0.45 }, Radius = 22,
                        };
                    }
                case "light":
                    {
                        var blue = Color.FromRgb(0x1D, 0x4E, 0xD8);
                        return new Palette
                        {
                            Bg = L(Color.FromRgb(0xFF, 0xFF, 0xFF), Color.FromRgb(0xE8, 0xF0, 0xFB), 90), Edge = S(0xE6, 0xFF, 0xFF, 0xFF),
                            Fg = S(Color.FromRgb(0x0F, 0x17, 0x2A)), Fg2 = S(Color.FromRgb(0x47, 0x55, 0x69)), Acc = S(blue), Name = S(Color.FromRgb(0x0F, 0x17, 0x2A)),
                            Prog = L(blue, Color.FromRgb(0x3B, 0x82, 0xF6), 0), Track = S(Color.FromRgb(0xCB, 0xD5, 0xE1)), Sep = S(Color.FromRgb(0xCB, 0xD5, 0xE1)),
                            SegOn = S(Color.FromRgb(0x25, 0x63, 0xEB)), SegOff = S(Color.FromRgb(0xCB, 0xD5, 0xE1)), HdBg = S(blue), HdFg = S(white),
                            LogoBg = S(Color.FromRgb(0xF1, 0xF5, 0xF9)), LogoEdge = S(Color.FromRgb(0xE2, 0xE8, 0xF0)), Clock = S(Color.FromRgb(0x0F, 0x17, 0x2A)),
                            BtnFg = S(white), BtnIcon = S(white), BtnHover = S(0x29, 0xFF, 0xFF, 0xFF), Strip = L(blue, Color.FromRgb(0x25, 0x63, 0xEB), 0),
                            Glow = new DropShadowEffect { Color = Colors.Black, BlurRadius = 22, ShadowDepth = 4, Opacity = 0.35 },
                        };
                    }
                case "minimal":
                    return new Palette
                    {
                        Bg = S(0xE6, 0x08, 0x0B, 0x14), Edge = S(0x33, 0xFF, 0xFF, 0xFF), Fg = S(white), Fg2 = S(Color.FromRgb(0xC9, 0xCD, 0xE0)),
                        Acc = S(Mix(accent, white, 0.3)), Name = S(white), Prog = L(Mix(accent, Colors.Black, 0.25), accent, 0), Track = S(0x2E, 0xFF, 0xFF, 0xFF), Sep = S(0x29, 0xFF, 0xFF, 0xFF),
                        SegOn = S(Color.FromRgb(0x22, 0xC5, 0x5E)), SegOff = S(0x24, 0xFF, 0xFF, 0xFF), HdBg = S(Mix(accent, Color.FromRgb(0x16, 0x0C, 0x36), 0.38)), HdFg = S(white), HdEdge = S(0x4D, 0xFF, 0xFF, 0xFF),
                        LogoBg = S(0x26, 0xFF, 0xFF, 0xFF), LogoEdge = S(0x40, 0xFF, 0xFF, 0xFF), Clock = S(white), BtnFg = S(white), BtnIcon = S(Mix(accent, white, 0.3)), BtnHover = S(0x1A, 0xFF, 0xFF, 0xFF),
                        Glow = new DropShadowEffect { Color = Colors.Black, BlurRadius = 18, ShadowDepth = 3, Opacity = 0.5 }, Radius = 20,
                    };
                default:
                    {
                        // Neon: frame and glow in the colour of the app theme
                        var edge = new LinearGradientBrush(new GradientStopCollection { new(accent, 0), new(Mix(accent, white, 0.55), 0.5), new(accent, 1) }, 0);
                        edge.Freeze();
                        var logo = new RadialGradientBrush(Mix(accent, Color.FromRgb(0x1A, 0x12, 0x40), 0.55), Color.FromRgb(0x0D, 0x0A, 0x26));
                        logo.Freeze();
                        return new Palette
                        {
                            Bg = L(Color.FromArgb(0xF2, 0x18, 0x0E, 0x3A), Color.FromArgb(0xF5, 0x08, 0x07, 0x18), 90), Edge = edge,
                            Fg = S(white), Fg2 = S(Color.FromRgb(0xC9, 0xCD, 0xE0)), Acc = S(Mix(accent, white, 0.3)), Name = S(white),
                            Prog = L(Mix(accent, Colors.Black, 0.25), accent, 0), Track = S(0x2E, 0xFF, 0xFF, 0xFF), Sep = S(0x29, 0xFF, 0xFF, 0xFF),
                            SegOn = S(Color.FromRgb(0x22, 0xC5, 0x5E)), SegOff = S(0x24, 0xFF, 0xFF, 0xFF), HdBg = S(Mix(accent, Color.FromRgb(0x16, 0x0C, 0x36), 0.38)), HdFg = S(white), HdEdge = S(0x4D, 0xFF, 0xFF, 0xFF),
                            LogoBg = logo, LogoEdge = S(Color.FromArgb(0x99, accent.R, accent.G, accent.B)), Clock = S(white), BtnFg = S(white), BtnIcon = S(Mix(accent, white, 0.3)), BtnHover = S(0x1A, 0xFF, 0xFF, 0xFF),
                            Glow = new DropShadowEffect { Color = accent, BlurRadius = 24, ShadowDepth = 0, Opacity = 0.65 },
                        };
                    }
            }
        }
    }

    private void ApplyStyle(string style, Color accent, Color accent2)
    {
        string key = $"{style}|{accent}|{accent2}|{_small}";
        if (key == _paletteKey) return;
        _paletteKey = key;
        _style = style;
        var p = _pal = Palette.For(style, accent, accent2);
        bool slim = style == "minimal", gold = style == "classic", light = style == "light";

        _designH = slim ? SlimH : TwoRowH;
        _minW = slim ? SlimMinW : TwoRowMinW;
        _root.Height = _designH;
        _panel.CornerRadius = new CornerRadius(p.Radius);
        _panel.Background = p.Bg;
        _panel.BorderBrush = p.Edge;
        _panel.Effect = p.Glow;
        _layout.Margin = slim ? new Thickness(10, 9, 18, 9) : gold ? new Thickness(16, 12, 20, 9) : new Thickness(13, 12, 20, 9);

        // logo: in the top line, or (Gold) a slanted panel over both lines
        _logoTile.Background = p.LogoBg;
        _logoTile.BorderBrush = p.LogoEdge;
        _logoTile.BorderThickness = new Thickness(gold ? 2.5 : 1.5);
        _logoTile.Width = slim ? 104 : gold ? 196 : 120;
        _logoTile.Margin = slim ? new Thickness(0, 0, 16, 0) : gold ? new Thickness(4, 0, 30, 0) : new Thickness(0, 0, 20, 0);
        _logoTile.CornerRadius = new CornerRadius(slim ? 12 : 16);
        _logoTile.RenderTransform = gold ? new SkewTransform(-12, 0) : Transform.Identity;
        _logoTile.RenderTransformOrigin = new Point(0.5, 0.5);
        _logoInner.RenderTransform = gold ? new SkewTransform(12, 0) : Transform.Identity;
        _logoInner.RenderTransformOrigin = new Point(0.5, 0.5);
        Grid.SetRowSpan(_logoTile, gold ? 2 : 1);
        _logo.Margin = slim ? new Thickness(10, 10, 10, 10) : new Thickness(14, 18, 14, 18);

        // Light: blue corner at the top left and a blue strip behind the buttons
        _corner.Visibility = light ? Visibility.Visible : Visibility.Collapsed;
        if (light)
        {
            double r = p.Radius - 2;
            _corner.Data = Geometry.Parse(FormattableString.Invariant($"M{r},0 L96,0 L0,74 L0,{r} A{r},{r} 0 0 1 {r},0 Z"));
            _corner.Fill = p.Strip;
            _corner.HorizontalAlignment = HorizontalAlignment.Left;
            _corner.VerticalAlignment = VerticalAlignment.Top;
        }
        _strip.Visibility = light ? Visibility.Visible : Visibility.Collapsed;
        _strip.Background = p.Strip;
        _btnLine.BorderBrush = light ? Brushes.Transparent : p.Sep;
        _btnLine.Visibility = slim ? Visibility.Collapsed : Visibility.Visible;
        _secBtns.Visibility = slim ? Visibility.Visible : Visibility.Collapsed;

        // the top line
        foreach (var s in new[] { _secEpg, _secSig, _secQ, _secBtns, _secClock }) s.BorderBrush = p.Sep;
        _secSig.Visibility = Visibility.Visible;
        _top.ColumnDefinitions[2].Width = Px(slim ? 176 : 232);
        _top.ColumnDefinitions[0].MinWidth = slim ? 150 : 200;
        _top.ColumnDefinitions[0].MaxWidth = slim ? 260 : 340;
        _name.FontSize = slim ? 26 : 31;
        _name.Foreground = p.Name;
        _ch.FontSize = slim ? 19 : 22;
        _ch.Foreground = p.Acc;
        _chLock.Foreground = p.Fg2;
        _satLine.Foreground = p.Fg2;
        _satLine.Visibility = slim || _small ? Visibility.Collapsed : Visibility.Visible;
        _nowTime.Foreground = p.Fg;
        _nowTitle.Foreground = p.Fg;
        _nowTime.FontSize = _nowTitle.FontSize = slim ? 20 : 22;
        _left.Foreground = p.Fg;
        _nextTime.Foreground = _nextTitle.Foreground = p.Fg2;
        _nextRow.Visibility = slim ? Visibility.Collapsed : Visibility.Visible;
        _noEpg.Foreground = p.Fg2;
        _progTrack.Background = p.Track;
        _progFill.Background = p.Prog;
        _sRow.Style(p, slim ? 17 : 20);
        _qRow.Style(p, slim ? 17 : 20);
        _rate.Foreground = p.Fg2;
        _hd.Background = p.HdBg;
        _hd.BorderBrush = p.HdEdge;
        _hdText.Foreground = p.HdFg;
        _hdText.FontSize = slim ? 22 : 26;
        _codec.Foreground = p.Fg2;
        _codec.Visibility = slim || _small ? Visibility.Collapsed : Visibility.Visible;
        _time.Foreground = p.Clock;
        _time.FontSize = slim ? 38 : 50;
        _date.Foreground = p.Fg2;
        _date.FontSize = slim ? 17 : 20;
    }

    // ---------- Placement ----------

    /// <summary>Called with the picture rectangle in screen pixels whenever the video window moves.</summary>
    public void Follow(double x, double y, double w, double h, double dpr, bool videoVisible)
    {
        (_x, _y, _w, _h, _dpr, _videoVisible) = (x, y, w, h, dpr <= 0 ? 1 : dpr, videoVisible);
        Sync();
    }

    private void Sync()
    {
        bool visible = _want && _videoVisible && _w > 200 && _h > 120;
        if (!visible)
        {
            if (_shown) { Hide(); _shown = false; }
            return;
        }
        // from edge to edge of the picture: the width is the picture's; the size setting decides the height
        double margin = Math.Max(4, Math.Round(_w * 0.012));
        double width = _w - margin * 2;
        SetSmall(width < 900);
        double scale = Math.Min(_h * _share / _designH, width / _minW);
        double height = Math.Max(40, _designH * scale);
        double designW = width / scale;
        var cur = Current;
        if (Math.Abs(cur.Width - designW) > 0.5 || double.IsNaN(cur.Width)) cur.Width = designW;
        int pw = (int)Math.Round(width), ph = (int)Math.Round(height);
        int px = (int)Math.Round(_x + margin), py = (int)Math.Round(_y + _h - height - margin);
        py = (int)Math.Clamp(py, _y, Math.Max(_y, _y + _h - ph));
        if (!_shown)
        {
            Opacity = 0;
            Show();
            _shown = true;
            BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
        }
        // physical pixels, like the video window: right on every monitor and scale setting
        SetWindowPos(_hwnd, IntPtr.Zero, px, py, pw, ph, SwpNoActivate | SwpNoZOrder);
    }

    /// <summary>On a small picture the least important text (satellite line, codec, bit rate, button details) is left out.</summary>
    private void SetSmall(bool small)
    {
        if (small == _small) return;
        _small = small;
        _paletteKey = "";
        var v = small ? Visibility.Collapsed : Visibility.Visible;
        _satLine.Visibility = _style == "minimal" ? Visibility.Collapsed : v;
        _codec.Visibility = _style == "minimal" ? Visibility.Collapsed : v;
        if (small) _rate.Visibility = Visibility.Collapsed;
        foreach (var b in _buttons.Values) b.HideSub(small);
    }

    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);

    // ---------- Parts ----------

    /// <summary>"S 92%" or "Q 96%" with ten segments. No value from the driver: the text the interface sends (N/A) and no lit segment.</summary>
    /// <summary>
    /// The Enigma2 design (like a receiver skin): logo and channel number on the left; name, provider, the full
    /// transponder line, now/next with minutes left and duration, IDs and audio in the middle; clock and lock,
    /// flag boxes, the conditional-access letters, SNR and AGC with bars and the tuner letters on the right.
    /// Same data as the HTML bar (d["e2"]); the design is 260 high and follows the picture's width.
    /// </summary>
    private sealed class Enigma2Bar
    {
        public const double DesignH = 260, MinW = 1650;
        // Every design of the bar is this same receiver-skin layout; a design only changes colours and shape.
        private readonly Brush Fg, Muted, Cyan, Yellow, Green, Orange, Red, Bad, Dim, Tile, TileOn, Track, Line, PanelBg, PanelEdge;
        private readonly Thickness _edge;
        private readonly CornerRadius _radius, _tileRadius;
        private readonly Effect? _glow;
        private readonly Palette _btnPal;
        public string Variant { get; }
        private static readonly FontFamily Mono = new("Consolas, Cascadia Mono, Segoe UI");
        private readonly StackPanel _btns = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 12, 0) };
        private readonly Dictionary<string, OsdButton> _buttons = [];

        private readonly OsdWindow _o;
        public Grid Root { get; } = new() { Height = DesignH };
        private readonly Image _logo = new() { Stretch = Stretch.Uniform, Margin = new Thickness(14) };
        private readonly TextBlock _logoCode = new(), _num = new(), _name = new(), _prov = new(), _tp = new();
        private readonly TextBlock _nowStart = new(), _nowEnd = new(), _nowTitle = new(), _nowLeft = new();
        private readonly TextBlock _nextLbl = new(), _nextStart = new(), _nextEnd = new(), _nextTitle = new(), _nextDur = new(), _ids = new(), _audio = new();
        private readonly TextBlock _time = new(), _date = new(), _lock = new(), _crypt = new(), _snrPct = new(), _snrDb = new(), _agcPct = new(), _tunLbl = new(), _res = new();
        private readonly ColumnDefinition _progDone = new(), _progRest = new(), _snrDone = new(), _snrRest = new(), _agcDone = new(), _agcRest = new();
        private readonly Border _cryptBox = new() { CornerRadius = new CornerRadius(3), Padding = new Thickness(8, 1, 8, 2), Margin = new Thickness(0, 0, 8, 0) };
        private readonly TextBlock[] _flags = new TextBlock[8];
        private readonly Border[] _flagBoxes = new Border[8];
        private readonly StackPanel _ca = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        private readonly StackPanel _tuners = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        private string _logoKey = "";

        private static Brush Frozen(byte r, byte g, byte b) { var x = new SolidColorBrush(Color.FromRgb(r, g, b)); x.Freeze(); return x; }
        private static Brush FrozenA(byte a, byte r, byte g, byte b) { var x = new SolidColorBrush(Color.FromArgb(a, r, g, b)); x.Freeze(); return x; }

        private TextBlock T(TextBlock t, double size, Brush color, FontWeight weight, bool mono = false)
        {
            _o.Text(t, size, weight);
            if (mono) t.FontFamily = Mono;
            t.Foreground = color;
            return t;
        }

        private Grid Bar(ColumnDefinition done, ColumnDefinition rest, Brush fill, double height)
        {
            var g = new Grid { Height = height, Background = Track, VerticalAlignment = VerticalAlignment.Center };
            done.Width = Star(0.001);
            rest.Width = Star(100);
            g.ColumnDefinitions.Add(done);
            g.ColumnDefinitions.Add(rest);
            g.Children.Add(new Border { Background = fill });
            return g;
        }

        private static void SetBar(ColumnDefinition done, ColumnDefinition rest, double? pct)
        {
            double p = Math.Clamp(pct ?? 0, 0, 100);
            done.Width = Star(Math.Max(p, 0.001));
            rest.Width = Star(Math.Max(100 - p, 0.001));
        }

        private static Brush Grad(byte a1, byte r1, byte g1, byte b1, byte a2, byte r2, byte g2, byte b2)
        {
            var x = new LinearGradientBrush(Color.FromArgb(a1, r1, g1, b1), Color.FromArgb(a2, r2, g2, b2), 90);
            x.Freeze();
            return x;
        }

        public Enigma2Bar(OsdWindow o, string variant)
        {
            _o = o;
            Variant = variant;
            // the receiver-skin colours (the "enigma2" design), then each design's own colours and shape
            Fg = Frozen(0xE8, 0xED, 0xF6); Muted = Frozen(0xA8, 0xB4, 0xC8); Cyan = Frozen(0x2A, 0xD4, 0xFF); Yellow = Frozen(0xFF, 0xC9, 0x3C);
            Green = Frozen(0x2F, 0xDC, 0x9A); Orange = Frozen(0xFF, 0xB6, 0x48); Red = Frozen(0xC3, 0x20, 0x3A); Bad = Frozen(0xFF, 0x54, 0x68);
            Dim = Frozen(0x55, 0x5E, 0x70); Tile = FrozenA(0x10, 0xFF, 0xFF, 0xFF); TileOn = FrozenA(0x22, 0xFF, 0xFF, 0xFF);
            Track = FrozenA(0x1C, 0xFF, 0xFF, 0xFF); Line = FrozenA(0x1C, 0xFF, 0xFF, 0xFF);
            PanelBg = Grad(0xF4, 0x0E, 0x16, 0x26, 0xF6, 0x06, 0x0A, 0x14); PanelEdge = FrozenA(0x30, 0xFF, 0xFF, 0xFF);
            _edge = new Thickness(1.5); _radius = new CornerRadius(10); _tileRadius = new CornerRadius(6);
            switch (variant)
            {
                case "nova":      // Neon: deep purple, violet glow, round
                    PanelBg = Grad(0xF2, 0x1C, 0x0D, 0x38, 0xF6, 0x0B, 0x06, 0x1A); PanelEdge = Frozen(0xB0, 0x6C, 0xFF);
                    Cyan = Frozen(0xD5, 0x8C, 0xFF); Yellow = Frozen(0xFF, 0x6B, 0xD6); Green = Frozen(0x5C, 0xF2, 0xC8); Muted = Frozen(0xB9, 0xA8, 0xD6);
                    Orange = Frozen(0xFF, 0x9E, 0xE6); Tile = FrozenA(0x1A, 0xC0, 0x84, 0xFF); TileOn = FrozenA(0x38, 0xC0, 0x84, 0xFF);
                    Track = FrozenA(0x26, 0xC0, 0x84, 0xFF); Line = FrozenA(0x30, 0xC0, 0x84, 0xFF);
                    _edge = new Thickness(2.5); _radius = new CornerRadius(30); _tileRadius = new CornerRadius(14);
                    _glow = new DropShadowEffect { Color = Color.FromRgb(0xA8, 0x55, 0xF7), BlurRadius = 28, ShadowDepth = 0, Opacity = 0.8 };
                    break;
                case "glass":     // Glass: see-through frosted blue, soft round
                    PanelBg = Grad(0x70, 0xA8, 0xC4, 0xF0, 0x58, 0x4A, 0x66, 0xA8); PanelEdge = FrozenA(0xA0, 0xFF, 0xFF, 0xFF);
                    Fg = Brushes.White; Muted = Frozen(0xE2, 0xEB, 0xFA); Cyan = Frozen(0xA6, 0xEC, 0xFF); Yellow = Frozen(0xFF, 0xE0, 0x8A);
                    Green = Frozen(0x8C, 0xFF, 0xCB); Orange = Frozen(0xFF, 0xD3, 0x9A); Dim = FrozenA(0x80, 0xFF, 0xFF, 0xFF);
                    Tile = FrozenA(0x26, 0xFF, 0xFF, 0xFF); TileOn = FrozenA(0x48, 0xFF, 0xFF, 0xFF); Track = FrozenA(0x30, 0xFF, 0xFF, 0xFF); Line = FrozenA(0x50, 0xFF, 0xFF, 0xFF);
                    _edge = new Thickness(2); _radius = new CornerRadius(24); _tileRadius = new CornerRadius(12);
                    break;
                case "classic":   // Gold: black and gold, sharp corners
                    PanelBg = Grad(0xF6, 0x16, 0x12, 0x0A, 0xF8, 0x05, 0x05, 0x05); PanelEdge = Frozen(0xD4, 0xA4, 0x29);
                    Fg = Frozen(0xF7, 0xEE, 0xD6); Muted = Frozen(0xBF, 0xAE, 0x85); Cyan = Frozen(0xF5, 0xC4, 0x51); Yellow = Frozen(0xFF, 0xD5, 0x6A);
                    Green = Frozen(0xB8, 0xE0, 0x5A); Orange = Frozen(0xE0, 0xA8, 0x30); Dim = Frozen(0x5E, 0x54, 0x3C);
                    Tile = FrozenA(0x1A, 0xF5, 0xC4, 0x51); TileOn = FrozenA(0x3A, 0xF5, 0xC4, 0x51); Track = FrozenA(0x2A, 0xF5, 0xC4, 0x51); Line = FrozenA(0x50, 0xD4, 0xA4, 0x29);
                    _edge = new Thickness(2.5); _radius = new CornerRadius(4); _tileRadius = new CornerRadius(2);
                    break;
                case "light":     // Light: white and blue
                    PanelBg = Grad(0xF8, 0xFF, 0xFF, 0xFF, 0xF8, 0xE6, 0xEE, 0xFA); PanelEdge = Frozen(0x25, 0x63, 0xEB);
                    Fg = Frozen(0x0F, 0x1B, 0x33); Muted = Frozen(0x4A, 0x5B, 0x78); Cyan = Frozen(0x1D, 0x4E, 0xD8); Yellow = Frozen(0xD9, 0x77, 0x06);
                    Green = Frozen(0x05, 0x96, 0x69); Orange = Frozen(0xB4, 0x53, 0x09); Red = Frozen(0xDC, 0x26, 0x26); Bad = Frozen(0xDC, 0x26, 0x26); Dim = Frozen(0xA4, 0xAF, 0xC2);
                    Tile = FrozenA(0x10, 0x0F, 0x1B, 0x33); TileOn = FrozenA(0x24, 0x1D, 0x4E, 0xD8); Track = FrozenA(0x1E, 0x0F, 0x1B, 0x33); Line = FrozenA(0x2A, 0x0F, 0x1B, 0x33);
                    _edge = new Thickness(2, 2, 2, 6); _radius = new CornerRadius(18); _tileRadius = new CornerRadius(8);
                    break;
                case "minimal":   // Slim: flat dark, square, an accent line on the left
                    PanelBg = Grad(0xE8, 0x08, 0x0B, 0x14, 0xE8, 0x08, 0x0B, 0x14); PanelEdge = Frozen(0x22, 0xC5, 0x5E);
                    Cyan = Frozen(0x4A, 0xDE, 0x80); Green = Frozen(0x4A, 0xDE, 0x80);
                    _edge = new Thickness(8, 0, 0, 0); _radius = new CornerRadius(0); _tileRadius = new CornerRadius(0);
                    break;
            }
            _btnPal = new Palette { BtnFg = Fg, BtnIcon = Fg, BtnHover = TileOn };
            var panel = new Border
            {
                Margin = new Thickness(10),
                CornerRadius = _radius,
                BorderThickness = _edge,
                BorderBrush = PanelEdge,
                Background = PanelBg,
                Effect = _glow,
                Padding = new Thickness(16, 12, 18, 12),
            };
            Root.Children.Add(panel);
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = Px(190) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = Star() });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = Px(430) });
            panel.Child = g;

            // left: logo tile and channel number
            var left = new Grid { Margin = new Thickness(0, 0, 18, 0) };
            left.RowDefinitions.Add(new RowDefinition { Height = Star() });
            left.RowDefinitions.Add(new RowDefinition { Height = Px(62) });
            var logoTile = new Border { Background = Tile, CornerRadius = _tileRadius, Margin = new Thickness(0, 0, 0, 8) };
            var logoGrid = new Grid();
            logoGrid.Children.Add(T(_logoCode, 40, Fg, FontWeights.Bold));
            _logoCode.HorizontalAlignment = HorizontalAlignment.Center;
            logoGrid.Children.Add(_logo);
            logoTile.Child = logoGrid;
            left.Children.Add(At(logoTile, 0, 0));
            var numTile = new Border { Background = Tile, CornerRadius = _tileRadius, Child = T(_num, 34, Green, FontWeights.Bold, mono: true) };
            _num.HorizontalAlignment = HorizontalAlignment.Center;
            left.Children.Add(At(numTile, 1, 0));
            g.Children.Add(At(left, 0, 0));

            // middle
            var mid = new StackPanel { VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 0, 20, 0) };
            var row1 = new Grid();
            row1.ColumnDefinitions.Add(new ColumnDefinition { Width = Star() });
            row1.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row1.Children.Add(At(T(_name, 52, Fg, FontWeights.SemiBold), 0, 0));
            row1.Children.Add(At(T(_prov, 26, Fg, FontWeights.Normal), 0, 1));
            mid.Children.Add(row1);
            mid.Children.Add(T(_tp, 27, Muted, FontWeights.Normal, mono: true));
            var now = new Grid { Margin = new Thickness(0, 6, 0, 0) };
            foreach (var w in new[] { GridLength.Auto, GridLength.Auto, Star(), GridLength.Auto }) now.ColumnDefinitions.Add(new ColumnDefinition { Width = w });
            now.Children.Add(At(T(_nowStart, 30, Fg, FontWeights.SemiBold, mono: true), 0, 0));
            now.Children.Add(At(T(_nowEnd, 30, Muted, FontWeights.Normal, mono: true), 0, 1));
            _nowEnd.Margin = new Thickness(14, 0, 22, 0);
            now.Children.Add(At(T(_nowTitle, 44, Cyan, FontWeights.Bold), 0, 2));
            now.Children.Add(At(T(_nowLeft, 30, Yellow, FontWeights.Bold, mono: true), 0, 3));
            mid.Children.Add(now);
            var prog = Bar(_progDone, _progRest, Cyan, 9);
            prog.Margin = new Thickness(0, 6, 0, 8);
            mid.Children.Add(prog);
            var next = new Grid();
            foreach (var w in new[] { GridLength.Auto, GridLength.Auto, GridLength.Auto, Star(), GridLength.Auto }) next.ColumnDefinitions.Add(new ColumnDefinition { Width = w });
            next.Children.Add(At(T(_nextLbl, 22, Muted, FontWeights.SemiBold, mono: true), 0, 0));
            next.Children.Add(At(T(_nextStart, 29, Cyan, FontWeights.Bold, mono: true), 0, 1));
            next.Children.Add(At(T(_nextEnd, 29, Cyan, FontWeights.Bold, mono: true), 0, 2));
            _nextStart.Margin = new Thickness(22, 0, 14, 0);
            next.Children.Add(At(T(_nextTitle, 34, Fg, FontWeights.Normal), 0, 3));
            _nextTitle.Margin = new Thickness(26, 0, 12, 0);
            next.Children.Add(At(T(_nextDur, 28, Muted, FontWeights.Normal, mono: true), 0, 4));
            mid.Children.Add(next);
            mid.Children.Add(new Border { Height = 1.5, Background = Line, Margin = new Thickness(0, 7, 0, 7) });
            var foot = new Grid();
            foot.ColumnDefinitions.Add(new ColumnDefinition { Width = Star() });
            foot.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            foot.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            foot.Children.Add(At(T(_ids, 24, Orange, FontWeights.Normal, mono: true), 0, 0));
            foot.Children.Add(At(_btns, 0, 1));      // the bar's buttons (guide, favourite, IP audio, audio, subtitles...) as icons
            foot.Children.Add(At(T(_audio, 24, Fg, FontWeights.Normal, mono: true), 0, 2));
            mid.Children.Add(foot);
            g.Children.Add(At(mid, 0, 1));

            // right
            var right = new Border { BorderBrush = Line, BorderThickness = new Thickness(1.5, 0, 0, 0), Padding = new Thickness(18, 0, 0, 0) };
            var rs = new StackPanel();
            right.Child = rs;
            var clock = new Grid();
            clock.ColumnDefinitions.Add(new ColumnDefinition { Width = Star() });
            clock.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            clock.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            clock.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var time = T(_time, 50, Fg, FontWeights.Medium);
            time.HorizontalAlignment = HorizontalAlignment.Right;
            clock.Children.Add(At(time, 0, 0, 1, 2));
            clock.Children.Add(At(T(_date, 20, Muted, FontWeights.Normal, mono: true), 1, 0));
            clock.Children.Add(At(T(_lock, 20, Green, FontWeights.Bold, mono: true), 1, 1));
            rs.Children.Add(clock);
            var flags = new Grid { Margin = new Thickness(0, 8, 0, 6) };
            for (int i = 0; i < 5; i++) flags.ColumnDefinitions.Add(new ColumnDefinition { Width = Star() });
            flags.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            flags.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            // row 1: quality, resolution (2), codec (2); row 2: DOLBY, aspect, TXT, SUB, HBBTV
            var place = new[] { new[] { 0, 0, 1 }, new[] { 0, 1, 2 }, new[] { 0, 3, 2 }, new[] { 1, 0, 1 }, new[] { 1, 1, 1 }, new[] { 1, 2, 1 }, new[] { 1, 3, 1 }, new[] { 1, 4, 1 } };
            for (int i = 0; i < 8; i++)
            {
                _flags[i] = T(new TextBlock(), 18, Dim, FontWeights.Bold, mono: true);
                _flags[i].HorizontalAlignment = HorizontalAlignment.Center;
                _flagBoxes[i] = new Border { CornerRadius = new CornerRadius(Math.Min(3, _tileRadius.TopLeft)), Margin = new Thickness(2), Padding = new Thickness(4, 3, 4, 4), Background = Tile, Child = _flags[i] };
                flags.Children.Add(At(_flagBoxes[i], place[i][0], place[i][1], 1, place[i][2]));
            }
            rs.Children.Add(flags);
            var caRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
            _cryptBox.Child = T(_crypt, 20, Fg, FontWeights.Bold, mono: true);
            caRow.Children.Add(_cryptBox);
            caRow.Children.Add(_ca);
            rs.Children.Add(caRow);
            rs.Children.Add(SignalLine("SNR", _snrPct, _snrDb, _snrDone, _snrRest, Cyan));
            rs.Children.Add(SignalLine("AGC", _agcPct, null, _agcDone, _agcRest, Yellow));
            var tun = new Grid { Margin = new Thickness(0, 6, 0, 0) };
            tun.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            tun.ColumnDefinitions.Add(new ColumnDefinition { Width = Star() });
            tun.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            tun.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            tun.Children.Add(At(T(_tunLbl, 18, Muted, FontWeights.SemiBold, mono: true), 0, 0));
            tun.Children.Add(At(_tuners, 0, 1));
            var res = T(_res, 18, Fg, FontWeights.Normal, mono: true);
            res.HorizontalAlignment = HorizontalAlignment.Right;
            tun.Children.Add(At(res, 1, 0, 1, 2));
            rs.Children.Add(tun);
            g.Children.Add(At(right, 0, 2));
        }

        private StackPanel SignalLine(string label, TextBlock pct, TextBlock? db, ColumnDefinition done, ColumnDefinition rest, Brush fill)
        {
            var sp = new StackPanel { Margin = new Thickness(0, 2, 0, 4) };
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = Px(64) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = Px(110) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = Star() });
            g.Children.Add(At(T(new TextBlock { Text = label }, 20, Muted, FontWeights.SemiBold, mono: true), 0, 0));
            g.Children.Add(At(T(pct, 22, Cyan, FontWeights.Bold, mono: true), 0, 1));
            if (db != null) g.Children.Add(At(T(db, 20, Muted, FontWeights.Normal, mono: true), 0, 2));
            sp.Children.Add(g);
            var bar = Bar(done, rest, fill, 7);
            bar.Margin = new Thickness(0, 3, 0, 0);
            sp.Children.Add(bar);
            return sp;
        }

        public void Apply(JsonObject d)
        {
            var e = d["e2"] as JsonObject;
            _num.Text = Str(d, "num");
            _name.Text = Str(d, "name");
            _prov.Text = Str(e, "provider");
            _tp.Text = Str(e, "tpLine");
            var now = d["now"] as JsonObject;
            var next = d["next"] as JsonObject;
            _nowStart.Text = Str(e, "nowStart");
            _nowEnd.Text = Str(e, "nowEnd").Length > 0 ? "- " + Str(e, "nowEnd") : "";
            _nowTitle.Text = now is null ? Str(d, "noEpg") : Str(now, "title");
            _nowTitle.Foreground = now is null ? Muted : Cyan;
            _nowTitle.FontSize = now is null ? 26 : 44;
            _nowLeft.Text = Str(e, "nowLeft");
            SetBar(_progDone, _progRest, Num(now, "pct"));
            _nextLbl.Text = Str(d, "e2Next").Length > 0 ? Str(d, "e2Next") : "NEXT";
            _nextStart.Text = Str(e, "nextStart");
            _nextEnd.Text = Str(e, "nextEnd").Length > 0 ? "- " + Str(e, "nextEnd") : "";
            _nextTitle.Text = next is null ? "" : Str(next, "title");
            _nextDur.Text = Str(e, "nextDur");
            _ids.Text = Str(e, "ids");
            _audio.Text = Str(e, "audioLine");
            _time.Text = Str(d, "time");
            _date.Text = Str(d, "date");
            bool locked = Bool(e, "lock");
            _lock.Text = locked ? "LOCK" : "NO LOCK";
            _lock.Foreground = locked ? Green : Bad;
            if (e?["flags"] is JsonArray flags)
                for (int i = 0; i < 8 && i < flags.Count; i++)
                {
                    bool on = Bool(flags[i], "on");
                    _flags[i].Text = Str(flags[i], "t");
                    bool wide = Bool(flags[i], "wide");
                    _flags[i].Foreground = on ? (wide ? Cyan : Fg) : Dim;
                    _flagBoxes[i].Background = wide ? Brushes.Transparent : on ? TileOn : Tile;
                }
            bool crypt = Bool(e, "crypt");
            _crypt.Text = crypt ? "CRYPT" : "FTA";
            _crypt.Foreground = crypt ? Brushes.White : Green;
            _cryptBox.CornerRadius = new CornerRadius(Math.Min(3, _tileRadius.TopLeft));
            _cryptBox.Background = crypt ? Red : Tile;
            _ca.Children.Clear();
            if (e?["ca"] is JsonArray ca)
                foreach (var c in ca)
                    _ca.Children.Add(T(new TextBlock { Text = Str(c, "t"), Margin = new Thickness(0, 0, 10, 0) }, 21, Bool(c, "on") ? Green : Dim, FontWeights.Bold, mono: true));
            double? snr = Num(e, "snrPct"), agc = Num(e, "agcPct"), snrDb = Num(e, "snrDb"), rf = Num(e, "rfDbm");
            _snrPct.Text = snr is null ? "—" : $"{snr:0}%";
            _snrDb.Text = snrDb is null ? "" : $"{snrDb:0.0} dB";
            SetBar(_snrDone, _snrRest, snr);
            _agcPct.Text = agc is not null ? $"{agc:0}%" : rf is not null ? $"{rf:0} dBm" : "—";
            SetBar(_agcDone, _agcRest, agc);
            _tunLbl.Text = Str(d, "e2Tuners").Length > 0 ? Str(d, "e2Tuners") : "TUNERS";
            _tuners.Children.Clear();
            if (e?["tuners"] is JsonArray tuners)
                foreach (var x in tuners)
                    _tuners.Children.Add(T(new TextBlock { Text = Str(x, "t"), Margin = new Thickness(4, 0, 0, 0) }, 26, Bool(x, "on") ? Green : Dim, FontWeights.Bold, mono: true));
            _res.Text = Str(e, "res");
            SetLogo(d["picon"] as JsonObject);
            SetButtons(d["btns"] as JsonArray);
        }

        private void SetButtons(JsonArray? list)
        {
            _btns.Children.Clear();
            foreach (var b in list ?? new JsonArray())
            {
                string id = Str(b, "id");
                if (id.Length == 0) continue;
                if (!_buttons.TryGetValue(id, out var btn)) _buttons[id] = btn = new OsdButton(_o, id, () => _o.ActionRequested?.Invoke(id));
                btn.Set(b, _btnPal, iconOnly: true, hideSub: true);
                _btns.Children.Add(btn.Root);
            }
        }

        private void SetLogo(JsonObject? p)
        {
            string src = Str(p, "src"), code = Str(p, "code");
            string key = $"{src}|{code}";
            if (key == _logoKey) return;
            _logoKey = key;
            _logo.Source = _o.LoadImage(src);
            _logoCode.Text = code.Length > 0 ? code : "TV";
            _logoCode.Visibility = _logo.Source is null ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private sealed class SignalRow
    {
        private readonly Shapes.Path _icon;
        private readonly TextBlock _label = new(), _value = new();
        private readonly UniformGrid _seg = new() { Columns = 10, Rows = 1, Height = 11, VerticalAlignment = VerticalAlignment.Center };
        private readonly Border[] _cells = new Border[10];
        private readonly bool _stroke;
        private int _lit;
        private Palette? _pal;
        public Grid Root { get; } = new();

        public SignalRow(OsdWindow w, string iconData, bool stroke)
        {
            _stroke = stroke;
            foreach (var width in new[] { Px(28), Px(20), Px(62), Star() }) Root.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
            _icon = new Shapes.Path { Data = Geometry.Parse(iconData), Stretch = Stretch.Uniform, Width = 18, Height = 18, StrokeThickness = 2, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
            Root.Children.Add(At(_icon, 0, 0));
            Root.Children.Add(At(w.Text(_label, 20, FontWeights.Bold), 0, 1));
            Root.Children.Add(At(w.Text(_value, 20, FontWeights.SemiBold), 0, 2));
            for (int i = 0; i < 10; i++) { _cells[i] = new Border { Margin = new Thickness(i == 0 ? 0 : 1.2, 0, 0, 0), CornerRadius = new CornerRadius(1) }; _seg.Children.Add(_cells[i]); }
            Root.Children.Add(At(_seg, 0, 3));
        }

        public void Style(Palette p, double size)
        {
            _pal = p;
            if (_stroke) { _icon.Stroke = p.Acc; _icon.Fill = null; } else { _icon.Fill = p.Acc; _icon.Stroke = null; }
            _label.Foreground = _value.Foreground = p.Fg;
            _label.FontSize = _value.FontSize = size;
            Paint();
        }

        public void Set(string label, JsonNode? m)
        {
            _label.Text = label;
            double? pct = Num(m, "pct");
            var text = Str(m, "text");
            _value.Text = pct is double v ? $"{Math.Round(v)}%" : text.Length > 0 ? text : "—";
            _lit = pct is double q ? (int)Math.Round(Math.Clamp(q, 0, 100) / 10) : 0;
            Paint();
        }

        private void Paint()
        {
            if (_pal is null) return;
            for (int i = 0; i < 10; i++) _cells[i].Background = i < _lit ? _pal.SegOn : _pal.SegOff;
        }
    }

    /// <summary>A button of the bar: icon, label and an optional detail (audio language, subtitle count, station state...).</summary>
    private sealed class OsdButton
    {
        private readonly string _id;
        private readonly TextBlock _glyph = new(), _label = new(), _sub = new();
        private Palette? _pal;
        private bool _hideSub, _iconOnly;
        public Border Root { get; } = new() { CornerRadius = new CornerRadius(14), Padding = new Thickness(12, 4, 14, 5), Margin = new Thickness(6, 0, 6, 0), Background = Brushes.Transparent, Cursor = Cursors.Hand };

        public OsdButton(OsdWindow w, string id, Action click)
        {
            _id = id;
            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(w.Glyph(_glyph, "", 22));
            row.Children.Add(w.Text(_label, 20, FontWeights.SemiBold));
            _label.Margin = new Thickness(8, 0, 0, 0);
            row.Children.Add(w.Text(_sub, 14, FontWeights.Medium));
            _sub.Margin = new Thickness(8, 1, 0, 0);
            _sub.MaxWidth = 150;
            Root.Child = row;
            Root.MouseEnter += (_, _) => { if (_pal != null) Root.Background = _pal.BtnHover; };
            Root.MouseLeave += (_, _) => Root.Background = Brushes.Transparent;
            Root.MouseLeftButtonUp += (_, e) => { e.Handled = true; click(); };
        }

        private static string GlyphOf(string id, bool active, string sym) => id switch
        {
            "epg" => "",
            "fav" => active ? "" : "",
            "ipa" => "",
            "audio" => "",
            "sub" => "",
            "txt" => "",
            "wx" => sym switch { "wx-sun" => "", "wx-moon" => "", _ => "" },
            "set" => "",
            _ => "",
        };

        public void Set(JsonNode? b, Palette p, bool iconOnly, bool hideSub)
        {
            _pal = p;
            _iconOnly = iconOnly;
            _hideSub = hideSub;
            bool active = Bool(b, "active");
            string state = Str(b, "state");
            _glyph.Text = GlyphOf(_id, active, Str(b, "sym"));
            _glyph.FontSize = iconOnly ? 26 : 22;
            _glyph.Foreground = _id == "fav" && active ? new SolidColorBrush(Color.FromRgb(0xFF, 0xC5, 0x31))
                : _id == "ipa" && state.Length > 0 ? new SolidColorBrush(state switch
                {
                    "playing" => Color.FromRgb(0x3D, 0xDC, 0x84),
                    "connecting" or "retrying" => Color.FromRgb(0xFF, 0xC5, 0x31),
                    "failed" => Color.FromRgb(0xFF, 0x6B, 0x78),
                    _ => Color.FromRgb(0xA3, 0xAD, 0xC2),
                })
                : p.BtnIcon;
            _label.Text = Str(b, "label");
            _label.Foreground = p.BtnFg;
            _sub.Text = Str(b, "sub");
            _sub.Foreground = p.BtnFg;
            _sub.Opacity = 0.75;
            Root.Padding = iconOnly ? new Thickness(6, 4, 6, 4) : new Thickness(12, 4, 14, 5);
            Root.Margin = iconOnly ? new Thickness(2, 0, 2, 0) : new Thickness(6, 0, 6, 0);
            Root.Opacity = Bool(b, "on") ? 1 : 0.45;
            Root.ToolTip = iconOnly ? _label.Text : null;
            Visible();
        }

        public void HideSub(bool hide) { _hideSub = hide; Visible(); }

        private void Visible()
        {
            _label.Visibility = _iconOnly ? Visibility.Collapsed : Visibility.Visible;
            _sub.Visibility = !_iconOnly && !_hideSub && _sub.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
