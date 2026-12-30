using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using Depot.Core;

namespace Depot.App;

/// Neutral greys so pictures are judged in true colour, and one accent for "do this" and "this is on". The same values as the Mac app.
static class Ink {
    static IBrush C(uint v) => new ImmutableSolidColorBrush(Color.FromUInt32(0xFF000000 | v));
    public static readonly IBrush Bg = C(0x141414), Side = C(0x0E0E0E), Panel = C(0x1A1A1A), Raised = C(0x262626), Field = C(0x0E0E0E), Box = C(0x1E1E1E), Text = C(0xE8E8E8), Dim = C(0x9C9C9C), Line = C(0x2A2A2A), Edge = C(0x4A4A4A), Guide = C(0x565656),
        Accent = C(0xF5B82E), OnAccent = C(0x171304), Added = C(0x62C67A), Updated = C(0x7AAEFF), Deleted = C(0xFF7A6E), Moved = C(0xB9A3F0), Alarm = C(0xFF8F84), Box2 = C(0x6E6E6E), Track = C(0x333333), Clear = Brushes.Transparent;
    public static readonly FontFamily Font = new("fonts:Inter#Inter");
    public static Color Of(IBrush b) => ((ISolidColorBrush)b).Color;
}

static class Glyph {
    static readonly Dictionary<string, Geometry> made = [];
    static readonly Dictionary<string, string> paths = new() {
        ["plus"] = "M8 3V13M3 8H13", ["minus"] = "M3 8H13", ["check"] = "M3 8.5L6.5 12L13 4.5", ["x"] = "M4 4L12 12M12 4L4 12", ["to"] = "M2.5 8H13M8.5 3.5L13 8L8.5 12.5", ["right"] = "M6 3.5L10.5 8L6 12.5", ["open"] = "M3.5 6L8 10.5L12.5 6", ["up"] = "M3.5 10L8 5.5L12.5 10",
        ["down"] = "M8 2.5V13M3.5 8.5L8 13L12.5 8.5", ["folder"] = "M1.5 12.2V4.3Q1.5 3 2.8 3H5.8L7.4 4.6H13.2Q14.5 4.6 14.5 5.9V12.2Q14.5 13.5 13.2 13.5H2.8Q1.5 13.5 1.5 12.2ZM1.5 7H14.5",
        ["refresh"] = "M13.4 8.4A5.4 5.4 0 1 1 11.6 4.3L13.3 5.8M13.5 2.6V6H10.1", ["lock"] = "M4 7.2H12V13.6H4ZM5.5 7.2V5A2.5 2.5 0 0 1 10.5 5V7.2", ["pencil"] = "M3 13L3.8 10.2L11 3L13 5L5.8 12.2Z",
        ["trash"] = "M3 4.5H13M6.3 4.5V3H9.7V4.5M4.2 4.5L4.8 13.5H11.2L11.8 4.5", ["cloud"] = "M4.5 12.5A2.9 2.9 0 0 1 4.3 6.8A3.9 3.9 0 0 1 11.7 6.3A3.1 3.1 0 0 1 11.8 12.5Z", ["warning"] = "M8 2.5L14.5 13.5H1.5ZM8 6.5V9.6M8 11.3V11.7",
        ["bang"] = "M8 3V9.3M8 12.1V12.7", ["store"] = "M2.5 3H13.5V6H2.5ZM3.5 6V13H12.5V6M6.5 8.5H9.5", ["away"] = "M2 3.5H14V12.5H2ZM5.5 8H10.5", ["page"] = "M4 2H9.5L12.5 5V14H4ZM9.5 2V5H12.5", ["gear"] = Gear(),
    };
    static string Gear() {
        var s = new System.Text.StringBuilder();
        for (var i = 0; i < 8; i++) foreach (var (a, r) in new[] { (-17.0, 4.9), (-10, 6.6), (10, 6.6), (17, 4.9) }) {
            var t = (i * 45 + a) * Math.PI / 180; s.Append(FormattableString.Invariant($"{(s.Length == 0 ? 'M' : 'L')}{8 + r * Math.Sin(t):0.##} {8 - r * Math.Cos(t):0.##}"));
        }
        return s + "ZM10.1 8A2.1 2.1 0 1 1 5.9 8A2.1 2.1 0 1 1 10.1 8Z";
    }
    /// Draws an icon in a square of the given size.
    public static void Draw(DrawingContext d, string name, Point at, double size, IBrush color, double weight = 1.2) {
        if (!made.TryGetValue(name, out var g)) made[name] = g = Geometry.Parse(paths[name]);
        var k = size / 16;
        using (d.PushTransform(Matrix.CreateScale(k, k) * Matrix.CreateTranslation(at.X, at.Y))) d.DrawGeometry(null, new Pen(color, weight / k, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), g);
    }
}
sealed class Icon : Control {
    readonly string name; readonly double weight; IBrush color; public IBrush Color { set { color = value; InvalidateVisual(); } }
    public Icon(string name, double size, IBrush color, double weight = 1.2) { this.name = name; this.color = color; this.weight = weight; Width = Height = size; VerticalAlignment = VerticalAlignment.Center; }
    public override void Render(DrawingContext d) => Glyph.Draw(d, name, default, Width, color, weight);
}
sealed class Spinner : Control {
    readonly DispatcherTimer t; double at;
    public Spinner(double size = 14) { Width = Height = size; VerticalAlignment = VerticalAlignment.Center; t = new(TimeSpan.FromMilliseconds(40), DispatcherPriority.Render, (_, _) => { at += 14; InvalidateVisual(); }); }
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) { base.OnAttachedToVisualTree(e); t.Start(); }
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) { base.OnDetachedFromVisualTree(e); t.Stop(); }
    public override void Render(DrawingContext d) {
        var r = Width / 2 - 1; var g = new StreamGeometry(); double a = at * Math.PI / 180, b = a + 4.6;
        using (var c = g.Open()) { c.BeginFigure(new(r + 1 + r * Math.Cos(a), r + 1 + r * Math.Sin(a)), false); c.ArcTo(new(r + 1 + r * Math.Cos(b), r + 1 + r * Math.Sin(b)), new(r, r), 0, true, SweepDirection.Clockwise); }
        d.DrawGeometry(null, new Pen(Ink.Dim, 1.6, lineCap: PenLineCap.Round), g);
    }
}

/// Short names for the building blocks of a screen.
static class Ui {
    public static TextBlock T(string s, double size = 13, FontWeight w = FontWeight.Normal, IBrush? c = null, bool wrap = false, bool select = false) {
        var t = select ? new SelectableTextBlock { SelectionBrush = Ink.Edge, ContextMenu = null } : new TextBlock();
        t.Text = s; t.FontSize = size; t.FontWeight = w; t.Foreground = c ?? Ink.Text; t.VerticalAlignment = VerticalAlignment.Center; t.TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap; if (!wrap) t.TextTrimming = TextTrimming.CharacterEllipsis;
        if (wrap) t.LineHeight = Math.Round(size * 1.42); return t;
    }
    public static StackPanel H(double gap, params Control?[] c) => Stack(Orientation.Horizontal, gap, c);
    public static StackPanel V(double gap, params Control?[] c) => Stack(Orientation.Vertical, gap, c);
    static StackPanel Stack(Orientation o, double gap, Control?[] c) { var s = new StackPanel { Orientation = o, Spacing = gap }; s.Children.AddRange(c.OfType<Control>()); return s; }
    /// Side by side, with the marked one taking the room that is left.
    public static Grid Line(double gap, params Control?[] c) => Fill(false, gap, c);
    /// One above the other, with the marked one taking the room that is left.
    public static Grid Column(params Control?[] c) => Fill(true, 0, c);
    static Grid Fill(bool down, double gap, Control?[] c) {
        var g = new Grid(); var i = 0;
        foreach (var x in c.OfType<Control>()) {
            var size = Equals(x.Tag, "grow") ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
            if (down) { g.RowDefinitions.Add(new(size)); Grid.SetRow(x, i); } else { g.ColumnDefinitions.Add(new(size)); Grid.SetColumn(x, i); if (i > 0 && gap > 0) x.Margin = new(x.Margin.Left + gap, x.Margin.Top, x.Margin.Right, x.Margin.Bottom); }
            g.Children.Add(x); i++;
        }
        return g;
    }
    public static T Grow<T>(this T c) where T : Control { c.Tag = "grow"; return c; }
    public static Control Space() => new Control().Grow();
    public static T Pad<T>(this T c, double l, double t, double r, double b) where T : Control { c.Margin = new(l, t, r, b); return c; }
    public static T Pad<T>(this T c, double x, double y) where T : Control => c.Pad(x, y, x, y);
    public static T Tall<T>(this T c, double h) where T : Control { c.Height = h; return c; }
    public static T Wide<T>(this T c, double w) where T : Control { c.Width = w; return c; }
    public static T Tip<T>(this T c, string? s) where T : Control { ToolTip.SetTip(c, s); return c; }
    public static T Off<T>(this T c, bool off) where T : Control { c.IsEnabled = !off; return c; }
    public static T At<T>(this T c, HorizontalAlignment h = HorizontalAlignment.Stretch, VerticalAlignment v = VerticalAlignment.Stretch) where T : Control { c.HorizontalAlignment = h; c.VerticalAlignment = v; return c; }
    public static Border Rule() => new() { Height = 1, Background = Ink.Line };
    public static Border Upright() => new() { Width = 1, Background = Ink.Line };
    public static Border On(this Control c, IBrush b, double radius = 0) => new() { Background = b, Child = c, CornerRadius = new(radius) };
    /// Rows in one bordered box.
    public static Border Boxed(Control c) => new() { Background = Ink.Box, BorderBrush = Ink.Line, BorderThickness = new(1), CornerRadius = new(6), ClipToBounds = true, Child = c };
    public static ScrollViewer Scroll(Control c, bool bar = true) => new() { Content = c, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = bar ? ScrollBarVisibility.Auto : ScrollBarVisibility.Hidden };

    /// `main` is the one action a screen is for.
    public static Press Btn(string text, Action act, bool main = false, bool wide = false, string? icon = null, IBrush? color = null) {
        var c = main ? Ink.OnAccent : color ?? Ink.Text; var t = T(text, 13, main ? FontWeight.SemiBold : FontWeight.Medium, c);
        return new Press((icon == null ? (Control)t : H(7, new Icon(icon, 11, c, 1.6), t)).At(HorizontalAlignment.Center, VerticalAlignment.Center), act) { Fill = main ? Ink.Accent : Ink.Raised, Height = 30, Padding = new(14, 0), CornerRadius = new(5), Glow = true, HorizontalAlignment = wide ? HorizontalAlignment.Stretch : HorizontalAlignment.Left, Name = text };
    }
    public static Press IconBtn(string tip, string icon, Action act) {
        var i = new Icon(icon, 15, Ink.Dim); var b = new Press(i, act) { Width = 28, Height = 28, CornerRadius = new(5), Over = Ink.Raised, Name = tip };
        b.Hover = o => i.Color = o ? Ink.Text : Ink.Dim; return b.Tip(tip);
    }
    public static Press Link(string text, Action act, IBrush? color = null, double size = 12) => new(T(text, size, c: color ?? Ink.Accent), act) { Name = text };
    /// A plain message in place of a list.
    public static Control Note(string title, string text, params Control?[] actions) => V(8, T(title, 17, FontWeight.SemiBold).At(HorizontalAlignment.Center), Centered(text, 420), H(8, actions).At(HorizontalAlignment.Center).Pad(0, 10, 0, 0)).At(HorizontalAlignment.Center, VerticalAlignment.Center).Pad(32, 32);
    public static TextBlock Centered(string s, double most) { var t = T(s, c: Ink.Dim, wrap: true); t.TextAlignment = TextAlignment.Center; t.MaxWidth = most; return t; }

    public static TextBox Field(string text, string hint, Action<string> changed, bool lines = false) {
        var f = new TextBox { Text = text, PlaceholderText = hint, FontSize = 13, MinHeight = lines ? 48 : 28, Padding = new(8, lines ? 7 : 5), CornerRadius = new(5), AcceptsReturn = false, TextWrapping = lines ? TextWrapping.Wrap : TextWrapping.NoWrap, VerticalContentAlignment = lines ? VerticalAlignment.Top : VerticalAlignment.Center };
        f.TextChanged += (_, _) => changed(f.Text ?? ""); return f;
    }
    /// Shortens a long name in the middle, so the start and the ending both stay readable.
    public static string Shorten(string s, double room, Func<string, double> measure) {
        if (room <= 0) return ""; if (measure(s) <= room) return s;
        int lo = 0, hi = s.Length;
        while (lo < hi) { var n = (lo + hi + 1) / 2; if (measure(Cut(s, n)) <= room) lo = n; else hi = n - 1; }
        return lo == 0 ? "…" : Cut(s, lo);
    }
    static string Cut(string s, int n) => s[..((n + 1) / 2)] + "…" + s[(s.Length - n / 2)..];
}

/// Text that is shortened in the middle when there isn't room for all of it.
sealed class MiddleText : Control {
    readonly string text; readonly double size; readonly Typeface face; readonly IBrush color;
    public MiddleText(string text, double size = 13, FontWeight w = FontWeight.Normal, IBrush? c = null) { this.text = text; this.size = size; face = new(Ink.Font, weight: w); color = c ?? Ink.Text; VerticalAlignment = VerticalAlignment.Center; ToolTip.SetTip(this, text); }
    FormattedText F(string s) => new(s, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, face, size, color);
    protected override Size MeasureOverride(Size room) { var f = F(text); return new(Math.Min(room.Width, Math.Ceiling(f.WidthIncludingTrailingWhitespace) + 1), Math.Ceiling(f.Height)); }
    public override void Render(DrawingContext d) => d.DrawText(F(Ui.Shorten(text, Bounds.Width, s => F(s).WidthIncludingTrailingWhitespace)), default);
}

/// Anything that can be pressed, with the mouse or the keyboard.
sealed class Press : Border {
    readonly Action act; bool down, over; IBrush fill = Ink.Clear; public IBrush? Over; public Action<bool>? Hover; public bool Glow;
    public IBrush Fill { get => fill; set { fill = value; Look(); } }
    public Press(Control child, Action act) {
        this.act = act; Child = child; Background = fill; Focusable = true; Cursor = new Cursor(StandardCursorType.Arrow);
    }
    void Look() {
        var on = over && IsEffectivelyEnabled; Background = on && Over != null ? Over : on && Glow && !down ? Lighter(fill) : fill; Opacity = !IsEffectivelyEnabled && Glow ? 0.4 : down ? 0.8 : 1;
        BorderBrush = Ink.Text; BorderThickness = new(0); BoxShadow = IsKeyboardFocusWithin && FromKeys ? new(new BoxShadow { Spread = 2, Color = Ink.Of(Ink.Accent) }) : default;
    }
    bool FromKeys => Classes.Contains(":focus-visible");
    static IBrush Lighter(IBrush b) { var c = Ink.Of(b); byte M(byte v) => (byte)(v + (255 - v) * 0.1); return new ImmutableSolidColorBrush(Color.FromRgb(M(c.R), M(c.G), M(c.B))); }
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs e) { base.OnPropertyChanged(e); if (e.Property == IsEffectivelyEnabledProperty || e.Property == IsFocusedProperty) Look(); }
    protected override void OnPointerEntered(PointerEventArgs e) { over = true; Look(); Hover?.Invoke(true); }
    protected override void OnPointerExited(PointerEventArgs e) { over = down = false; Look(); Hover?.Invoke(false); }
    protected override void OnPointerPressed(PointerPressedEventArgs e) { base.OnPointerPressed(e); if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return; down = true; Look(); e.Handled = true; }
    protected override void OnPointerReleased(PointerReleasedEventArgs e) { base.OnPointerReleased(e); var was = down; down = false; Look(); if (was && e.InitialPressMouseButton == MouseButton.Left && new Rect(Bounds.Size).Contains(e.GetPosition(this))) { e.Handled = true; act(); } }
    protected override void OnKeyDown(KeyEventArgs e) { base.OnKeyDown(e); if (e.Source == this && e.KeyModifiers == KeyModifiers.None && e.Key is Key.Space or Key.Enter) { e.Handled = true; act(); } }
    public void Do() { if (IsEffectivelyEnabled) act(); }
}

/// A tick box. Half on when only some of what it stands for is ticked.
sealed class Tick : Control {
    bool? on; readonly Action<bool> set;
    public Tick(string about, bool? on, Action<bool> set) { this.on = on; this.set = set; Width = Height = 25; Focusable = true; Name = about; VerticalAlignment = VerticalAlignment.Center; }
    public void Flip() { on = on != true; InvalidateVisual(); set(on == true); }
    public override void Render(DrawingContext d) { d.FillRectangle(Ink.Clear, new(Bounds.Size)); Draw(d, new(5, 5), on, IsEffectivelyEnabled); if (IsFocused && Classes.Contains(":focus-visible")) d.DrawRectangle(new Pen(Ink.Accent, 1), new(2.5, 2.5, 20, 20), 5); }
    protected override void OnPointerPressed(PointerPressedEventArgs e) { base.OnPointerPressed(e); if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) { e.Handled = true; Flip(); } }
    protected override void OnKeyDown(KeyEventArgs e) { base.OnKeyDown(e); if (e.Key == Key.Space) { e.Handled = true; Flip(); } }
    public static void Draw(DrawingContext d, Point p, bool? on, bool enabled = true) {
        using var _ = d.PushOpacity(enabled ? 1 : 0.4); var r = new Rect(p.X, p.Y, 15, 15);
        if (on == false) { d.DrawRectangle(new Pen(Ink.Box2, 1), r.Deflate(0.5), 3); return; }
        d.DrawRectangle(Ink.Accent, null, new RoundedRect(r, 3)); Glyph.Draw(d, on == true ? "check" : "minus", new(p.X + 2.5, p.Y + 2.5), 10, Ink.OnAccent, 1.9);
    }
}

/// A line that can be dragged sideways. Double-click puts the normal width back.
sealed class Grip : Control {
    readonly Action start, end, reset; readonly Action<double> move; readonly double? tall; double? from; bool over;
    public Grip(Action start, Action<double> move, Action reset, double? tall = null) {
        this.start = start; this.move = move; this.reset = reset; this.tall = tall; end = Widths.Save; Width = 11; Cursor = new(StandardCursorType.SizeWestEast); this.Tip("Drag to change the width. Double-click for the normal width.");
    }
    public override void Render(DrawingContext d) {
        d.FillRectangle(Ink.Clear, new(Bounds.Size)); var on = over || from != null; if (!on && tall == null) return;
        var h = tall ?? Bounds.Height; d.FillRectangle(on ? Ink.Accent : Ink.Edge, new(on ? 5 : 5, (Bounds.Height - h) / 2, on ? 2 : 1, h));
    }
    double X(PointerEventArgs e) => e.GetPosition(TopLevel.GetTopLevel(this)).X;
    protected override void OnPointerEntered(PointerEventArgs e) { over = true; InvalidateVisual(); }
    protected override void OnPointerExited(PointerEventArgs e) { over = false; InvalidateVisual(); }
    protected override void OnPointerPressed(PointerPressedEventArgs e) {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return; e.Handled = true;
        if (e.ClickCount == 2) { from = null; reset(); end(); return; }
        from = X(e); e.Pointer.Capture(this); start(); InvalidateVisual();
    }
    protected override void OnPointerMoved(PointerEventArgs e) { if (from is { } f) move(X(e) - f); }
    protected override void OnPointerReleased(PointerReleasedEventArgs e) { if (from == null) return; from = null; e.Pointer.Capture(null); InvalidateVisual(); end(); }
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e) { if (from == null) return; from = null; InvalidateVisual(); end(); }
}

/// Widths the user dragged. The same in every project, and kept for next time.
static class Widths {
    sealed class Saved { public double Side { get; set; } = 212; public double Details { get; set; } = 300; public double History { get; set; } = 300; public double[] Columns { get; set; } = [.. Core.Columns.Normal]; public double Width { get; set; } = 1240; public double Height { get; set; } = 780; public bool Full { get; set; } }
    static Saved s = new(); static string file = "";
    public static event Action? Changed;
    public static void Load(string folder) { file = Path.Combine(folder, "window.json"); s = Json.Load<Saved>(file) ?? new(); if (s.Columns is not { Length: 4 } || s.Columns.Any(c => !(c > 0))) s.Columns = [.. Core.Columns.Normal]; }
    public static void Save() { if (file.Length > 0) try { Json.Save(file, s); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    public const double NormalSide = 212, NormalPane = 300;
    public static double Side { get => s.Side; set { s.Side = value; Changed?.Invoke(); } }
    public static double Details { get => s.Details; set { s.Details = value; Changed?.Invoke(); } }
    public static double History { get => s.History; set { s.History = value; Changed?.Invoke(); } }
    public static double[] Columns { get => s.Columns; set { s.Columns = value; Changed?.Invoke(); } }
    public static (double W, double H, bool Full) Window { get => (s.Width, s.Height, s.Full); set { (s.Width, s.Height, s.Full) = value; Save(); } }
}

/// Two parts side by side with a line between them to drag. `which` is the one with a set width; the other takes the rest.
sealed class Split : Panel {
    readonly Control left, right, line; readonly Grip grip; readonly bool fixedRight; readonly Func<double, double> width;
    public Split(Control left, Control right, bool fixedRight, Func<double, double> width, Action<double> set, double normal) {
        this.left = left; this.right = right; this.fixedRight = fixedRight; this.width = width; line = Ui.Upright(); double from = 0;
        grip = new(() => from = width(Bounds.Width), d => set(from + (fixedRight ? -d : d)), () => set(normal)); Children.AddRange([left, right, line, grip]);
    }
    void Again() => InvalidateMeasure();
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) { base.OnAttachedToVisualTree(e); Widths.Changed += Again; }
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) { base.OnDetachedFromVisualTree(e); Widths.Changed -= Again; }
    double At(double all) => fixedRight ? Math.Max(0, all - Math.Round(width(all))) : Math.Round(width(all));
    protected override Size MeasureOverride(Size s) { var x = At(s.Width); left.Measure(new(x, s.Height)); right.Measure(new(Math.Max(0, s.Width - x - 1), s.Height)); line.Measure(s); grip.Measure(s); return s; }
    protected override Size ArrangeOverride(Size s) { var x = At(s.Width); left.Arrange(new(0, 0, x, s.Height)); line.Arrange(new(x, 0, 1, s.Height)); right.Arrange(new(x + 1, 0, Math.Max(0, s.Width - x - 1), s.Height)); grip.Arrange(new(x - 5, 0, 11, s.Height)); return s; }
}
