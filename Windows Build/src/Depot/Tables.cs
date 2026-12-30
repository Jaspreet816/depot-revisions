using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Depot.Core;

namespace Depot.App;

static class Txt {
    static readonly Dictionary<FontWeight, Typeface> faces = [];
    static FormattedText Make(string s, double size, FontWeight w, IBrush c) { if (!faces.TryGetValue(w, out var f)) faces[w] = f = new(Ink.Font, weight: w); return new(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, f, size, c); }
    /// One line of text, centred on `mid`. Returns its width.
    public static double Draw(DrawingContext d, string s, double x, double mid, double room, double size, IBrush c, FontWeight w = FontWeight.Normal, bool right = false, bool middle = false, bool struck = false) {
        if (room <= 4 || s.Length == 0) return 0;
        var t = Make(s, size, w, c);
        if (t.WidthIncludingTrailingWhitespace > room) {
            if (middle) t = Make(Ui.Shorten(s, room, x => Make(x, size, w, c).WidthIncludingTrailingWhitespace), size, w, c); else { t.MaxTextWidth = room; t.MaxLineCount = 1; t.Trimming = TextTrimming.CharacterEllipsis; }
        }
        if (struck) t.SetTextDecorations(TextDecorations.Strikethrough);
        var used = Math.Min(room, t.WidthIncludingTrailingWhitespace); d.DrawText(t, new(right ? x + room - used : x, mid - t.Height / 2)); return used;
    }
}

/// How each state looks.
static class Mark {
    public static (string Icon, string Text, IBrush Color) Of(RowState s, string store, bool renamed = false) { var at = store == "Drive" ? "Drive" : "store"; return s switch {
        RowState.Added => Of(ChangeKind.Added), RowState.Updated => Of(ChangeKind.Updated), RowState.Behind => ("down", "Older version", Ink.Accent), RowState.Moved => ("to", renamed ? "Renamed" : "Moved", Ink.Moved), RowState.Moving => ("to", (renamed ? "Renamed" : "Moved") + $" in {at}", Ink.Moved), RowState.New => ("down", $"New in {at}", Ink.Accent), RowState.Gone => ("minus", $"Deleted in {at}", Ink.Deleted),
        RowState.Clash => ("bang", "Edited on both", Ink.Accent), RowState.Missing or RowState.Marked => ("trash", "Marked for delete", Ink.Deleted), RowState.Away => (store == "Drive" ? "cloud" : "store", $"In {at} only", Ink.Dim), _ => ("check", "Up to date", Ink.Dim) }; }
    public static (string Icon, string Text, IBrush Color) Of(ChangeKind k) => k switch { ChangeKind.Added => ("plus", "Added", Ink.Added), ChangeKind.Updated => ("pencil", "Updated", Ink.Updated), _ => ("trash", "Deleted", Ink.Deleted) };
    public static void Draw(DrawingContext d, (string Icon, string Text, IBrush Color) m, double x, double mid, double room, bool iconOnly = false) {
        Glyph.Draw(d, m.Icon, new(x, mid - 6), 12, m.Color, 1.6); if (!iconOnly) Txt.Draw(d, m.Text, x + 19, mid, room - 19, 12.5, m.Color);
    }
    public static Control View(FileRow r, string store) { var m = Of(r.State, store, r.Renamed); return Ui.H(7, new Icon(m.Icon, 12, m.Color, 1.6), Ui.T(m.Text, c: m.Color)); }
}

/// Files in their folders, joined with lines. Only the rows on screen are drawn, so long lists stay quick.
abstract class TreeList<T> : Control where T : class {
    public const double RowHeight = 30; protected List<TreeRow<T>> Rows = []; readonly HashSet<string> shut = []; readonly Func<T, string> path; readonly Func<string> root; protected IReadOnlyCollection<T> Files = []; string? picked; int over = -1;
    public readonly ScrollViewer Scroller; protected double Side = 15, TickRoom; public Action<string> PickedChanged = _ => { };
    protected TreeList(Func<T, string> path, Func<string> root) {
        this.path = path; this.root = root; Focusable = true; ClipToBounds = true; Scroller = Ui.Scroll(this); Scroller.ScrollChanged += (_, _) => InvalidateVisual();
        VerticalAlignment = VerticalAlignment.Top; RenderOptions.SetBitmapInterpolationMode(this, Avalonia.Media.Imaging.BitmapInterpolationMode.HighQuality);
        ContextRequested += (_, e) => {
            var i = e.TryGetPosition(this, out var p) ? At(p) : Rows.FindIndex(r => r.File is { } f && path(f) == picked); if (i < 0 || i >= Rows.Count) return;
            var m = MenuFor(Rows[i]); if (m == null) return; e.Handled = true; if (Rows[i].File is { } on) { Picked = path(on); PickedChanged(path(on)); } m.Open(this);
        };
    }
    public string? Picked { get => picked; set { if (picked == value) return; picked = value; InvalidateVisual(); } }
    protected virtual int Order(T a, T b) => Text.Natural.Compare(path(a), path(b));
    protected abstract void DrawFile(DrawingContext d, T f, double x, double mid);
    protected virtual void DrawFolder(DrawingContext d, TreeRow<T> r, double end, double mid) { }
    protected virtual bool? TickOf(IReadOnlyList<T> files, out bool can) { can = false; return false; }
    protected virtual void Flip(IReadOnlyList<T> files) { }
    protected virtual ContextMenu? MenuFor(TreeRow<T> r) => null;
    protected virtual string TipOf(T f) => path(f);
    protected virtual double NameEnd => Bounds.Width - Side;

    protected void Lay() { Rows = FileTree.Lay(Files, path, Order, root(), shut); Height = Rows.Count * RowHeight + 12; InvalidateVisual(); }
    int At(Point p) => p.Y < 0 ? -1 : (int)(p.Y / RowHeight) is var i && i < Rows.Count ? i : -1;
    static IReadOnlyList<T> Inside(TreeRow<T> r) => r.File is { } f ? [f] : r.Files;

    public override void Render(DrawingContext d) {
        d.FillRectangle(Ink.Clear, new(Bounds.Size)); var top = Scroller.Offset.Y; int from = Math.Max(0, (int)(top / RowHeight)), to = Math.Min(Rows.Count, (int)((top + Scroller.Viewport.Height) / RowHeight) + 1); var guide = new Pen(Ink.Guide, 1);
        for (var i = from; i < to; i++) {
            var r = Rows[i]; double y = i * RowHeight, mid = y + RowHeight / 2, x = Side;
            if (r.File is { } on && path(on) == picked) d.FillRectangle(Ink.Raised, new(0, y, Bounds.Width, RowHeight)); else if (i == over) d.FillRectangle(Ink.Panel, new(0, y, Bounds.Width, RowHeight));
            if (TickRoom > 0) { var t = TickOf(Inside(r), out var can); Tick.Draw(d, new(x + 5, y + 7.5), t, can); x += TickRoom; }
            foreach (var g in r.Guides) {
                if (g != TreeGuide.Gap) { d.DrawLine(guide, new(x + 6.5, y), new(x + 6.5, g == TreeGuide.End ? y + 15.5 : y + RowHeight)); if (g != TreeGuide.Pass) d.DrawLine(guide, new(x + 6.5, y + 15.5), new(x + 17, y + 15.5)); }
                x += 20;
            }
            if (r.File is { } f) { DrawFile(d, f, x, mid); continue; }
            Glyph.Draw(d, r.Open ? "open" : "right", new(x + 1, mid - 5.5), 11, Ink.Dim, 1.6); Glyph.Draw(d, "folder", new(x + 19, mid - 7), 14, Ink.Dim); var end = r.Files.Count > 1 ? NameEnd : Bounds.Width - Side; var count = r.Files.Count.ToString();
            var w = Txt.Draw(d, r.Name!, x + 40, mid, end - x - 48 - count.Length * 7, 12, Ink.Text, FontWeight.SemiBold, middle: true); Txt.Draw(d, count, x + 47 + w, mid, 60, 11, Ink.Dim); DrawFolder(d, r, end, mid);
        }
        if (IsFocused && Classes.Contains(":focus-visible") && picked == null) d.DrawRectangle(new Pen(Ink.Accent, 1), new Rect(0.5, top + 0.5, Bounds.Width - 1, Scroller.Viewport.Height - 1));
    }
    protected override void OnPointerMoved(PointerEventArgs e) { var i = At(e.GetPosition(this)); if (i == over) return; over = i; ToolTip.SetTip(this, i >= 0 && Rows[i].File is { } f ? TipOf(f) : null); InvalidateVisual(); }
    protected override void OnPointerExited(PointerEventArgs e) { over = -1; InvalidateVisual(); }
    protected override void OnPointerPressed(PointerPressedEventArgs e) {
        base.OnPointerPressed(e); if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        Focus(NavigationMethod.Pointer); var p = e.GetPosition(this); var i = At(p); if (i < 0) return; e.Handled = true; var r = Rows[i];
        if (TickRoom > 0 && p.X < Side + TickRoom) { TickOf(Inside(r), out var can); if (can) { Flip(Inside(r)); InvalidateVisual(); } }
        else if (r.File is { } f) { Picked = path(f); PickedChanged(path(f)); } else { if (!shut.Remove(r.Id)) shut.Add(r.Id); Lay(); }
    }
    protected override void OnKeyDown(KeyEventArgs e) {
        base.OnKeyDown(e); if (e.KeyModifiers != KeyModifiers.None) return;
        var at = Rows.FindIndex(r => r.File is { } f && path(f) == picked);
        if (e.Key is Key.Up or Key.Down) {
            e.Handled = true; var step = e.Key == Key.Down ? 1 : -1; var i = at < 0 ? step > 0 ? 0 : Rows.Count - 1 : at + step; while (i >= 0 && i < Rows.Count && Rows[i].File == null) i += step;
            if (i < 0 || i >= Rows.Count) return;
            Picked = path(Rows[i].File!); PickedChanged(Picked); double y = i * RowHeight, v = Scroller.Viewport.Height, o = Scroller.Offset.Y; if (y < o) Scroller.Offset = new(0, y); else if (y + RowHeight > o + v) Scroller.Offset = new(0, y + RowHeight - v);
        } else if (e.Key == Key.Space && at >= 0 && TickRoom > 0) { e.Handled = true; TickOf([Rows[at].File!], out var can); if (can) { Flip([Rows[at].File!]); InvalidateVisual(); } }
    }
}

/// The list of project files with its columns.
sealed class FileTable : Grid {
    enum Sort { Name, Date, Size, Status }
    readonly ProjectState state; readonly bool ticks, sending; readonly Body body; readonly Head head; Sort sort = Sort.Name; bool up = true, locked; List<FileRow> rows = [];
    public HashSet<string> Ticked = new(SamePath.Is); public Action TicksChanged = () => { }; public Action<string> PickedChanged { set => body.PickedChanged = value; } public Func<TreeRow<FileRow>, ContextMenu?>? Menu;
    /// `sending`: the submit menu. Files another computer has can't be ticked, and there is no column for them.
    public FileTable(ProjectState state, bool ticks = true, bool sending = false) {
        this.state = state; this.ticks = ticks; this.sending = sending; body = new(this); head = new(this); RowDefinitions = new("28,1,*"); var line = Ui.Rule(); SetRow(line, 1); SetRow(body.Scroller, 2); Children.AddRange([head, line, body.Scroller]);
        body.SizeChanged += (_, _) => head.InvalidateMeasure();
    }
    public string? Picked { get => body.Picked; set => body.Picked = value; }
    public bool Locked { get => locked; set { if (locked == value) return; locked = value; Redraw(); } }
    public void Set(List<FileRow> r) { if (ReferenceEquals(r, rows)) return; rows = r; body.Set(r); head.InvalidateMeasure(); head.Again(); }
    public void Redraw() { body.InvalidateVisual(); head.Again(); }
    void Again() { head.InvalidateMeasure(); body.InvalidateVisual(); }
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) { base.OnAttachedToVisualTree(e); Widths.Changed += Again; }
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) { base.OnDetachedFromVisualTree(e); Widths.Changed -= Again; }
    double Lead => ticks ? 45 : 15;
    double Room => body.Bounds.Width > 0 ? body.Bounds.Width : Bounds.Width;
    /// In a narrow window names matter more than dates, which the side panel shows too.
    double[] Fitted => Columns.Fit(Widths.Columns, Math.Max(0, Room - Lead - 15), state.Project.UseDrive && !sending);
    bool CanTick(FileRow r) => !sending || !r.IsTaken;
    bool? TickOf(IReadOnlyList<FileRow> r, out bool can) { int all = 0, on = 0; foreach (var f in r) if (CanTick(f)) { all++; if (Ticked.Contains(f.Path)) on++; } can = all > 0 && !locked; return on == 0 ? false : on == all ? true : null; }
    void Flip(IReadOnlyList<FileRow> r) { var p = r.Where(CanTick).Select(f => f.Path).ToList(); if (p.All(Ticked.Contains)) Ticked.ExceptWith(p); else Ticked.UnionWith(p); Redraw(); TicksChanged(); }
    void SortBy(Sort s) { if (sort == s) up = !up; else { sort = s; up = s is Sort.Name or Sort.Status; } body.Relay(); head.Again(); }
    int Compare(FileRow a, FileRow b) {
        var name = Text.Natural.Compare(a.Name, b.Name); var by = sort switch { Sort.Date => (a.Date ?? 0).CompareTo(b.Date ?? 0), Sort.Size => a.Size.CompareTo(b.Size), Sort.Status => a.State.CompareTo(b.State), _ => name }; if (by == 0) by = name; return up ? by : -by;
    }

    sealed class Body : TreeList<FileRow> {
        readonly FileTable t; public Body(FileTable t) : base(r => r.Path, () => t.state.Project.Name) { this.t = t; TickRoom = t.ticks ? 30 : 0; }
        public void Set(List<FileRow> r) { Files = r; Lay(); }
        public void Relay() => Lay();
        protected override int Order(FileRow a, FileRow b) => t.Compare(a, b);
        protected override bool? TickOf(IReadOnlyList<FileRow> f, out bool can) => t.TickOf(f, out can);
        protected override void Flip(IReadOnlyList<FileRow> f) => t.Flip(f);
        protected override ContextMenu? MenuFor(TreeRow<FileRow> r) => t.Menu?.Invoke(r);
        protected override string TipOf(FileRow r) => r.From == null ? r.Path : $"{r.Path}\n{(r.Renamed ? "was" : "from")} {r.From}";
        protected override double NameEnd => t.Lead + t.Fitted[0];
        static void Lock(DrawingContext d, Holder h, double x, double mid, double room) { var c = h.Mine ? Ink.Text : Ink.Accent; Glyph.Draw(d, "lock", new(x, mid - 6), 12, c); Txt.Draw(d, h.Name, x + 18, mid, room - 18, 12.5, c); }
        protected override void DrawFolder(DrawingContext d, TreeRow<FileRow> r, double end, double mid) {
            var w = t.Fitted; if (w[3] > 0 && r.Files.Count > 1 && r.Files[0].Holder is { } h && r.Files.All(f => f.Holder is { } o && o.Name == h.Name && o.Mine == h.Mine)) Lock(d, h, t.Lead + w[0] + w[1] + w[2] + 12, mid, w[3] - 12);
        }
        protected override void DrawFile(DrawingContext d, FileRow r, double x, double mid) {
            var w = t.Fitted; var can = t.CanTick(r); var at = t.Lead + w[0]; var thumb = new Rect(x, mid - 10, 32, 20);
            using (d.PushOpacity(r.Here ? 1 : 0.5)) Pictures.Draw(d, thumb, Pictures.Get(r.Here && Pictures.IsVisual(r.Path) ? t.state.FileAt(r.Local) : null, t.state.Picture(r.Known), r.Stamp, 96, InvalidateVisual), r.Name, false);
            var small = w[3] == 0 && !t.sending && r.Holder != null; var used = Txt.Draw(d, r.Name, x + 42, mid, at - x - 42 - (small ? 20 : 0), 12.5, r.Here && can ? Ink.Text : Ink.Dim, middle: true, struck: r.IsDelete);
            if (Say.Trail(r.From, r.Path, t.state.Project.Name, t.sending) is { } trail && at - x - 50 - used - (small ? 20 : 0) >= 36) used += 8 + Txt.Draw(d, trail, x + 50 + used, mid, at - x - 50 - used - (small ? 20 : 0), 11, Ink.Dim);
            if (small) Glyph.Draw(d, "lock", new(x + 48 + used, mid - 6), 12, r.IsMine ? Ink.Text : Ink.Accent);
            if (w[1] > 0 && r.Date is { } day) Txt.Draw(d, Say.Day(day), at + 12, mid, w[1] - 12, 12.5, Ink.Dim); at += w[1];
            Txt.Draw(d, Text.Bytes(r.Size), at + 12, mid, w[2] - 18, 12.5, Ink.Dim, right: true); at += w[2];
            if (w[3] > 0 && r.Holder is { } h) Lock(d, h, at + 12, mid, w[3] - 12); at += w[3];
            if (can) Mark.Draw(d, Mark.Of(r.State, t.state.Store, r.Renamed), at + 12, mid, w[4] - 12, r.State == RowState.Same); else Txt.Draw(d, $"{r.Holder?.Name} has it", at + 31, mid, w[4] - 31, 12.5, Ink.Accent);
        }
    }
    /// Column names, with a line to drag at the left edge of each.
    sealed class Head : Panel {
        readonly FileTable t; readonly Press[] names; readonly Control locked; readonly Grip[] grips; Tick? tick; double[] from = [];
        public Head(FileTable t) {
            this.t = t; Background = Ink.Panel; ClipToBounds = true; names = [.. Enum.GetValues<Sort>().Select(s => { var p = new Press(new Panel(), () => t.SortBy(s)) { Name = "Sort by " + s }; return p.Tip("Sort by " + (s == Sort.Date ? "modified" : s.ToString().ToLowerInvariant())); })]; locked = Ui.T("Checked out", 11, FontWeight.Medium, Ink.Dim);
            grips = [.. Enum.GetValues<Column>().Select(c => new Grip(() => from = t.Fitted, by => { var w = Columns.Drag(from, c, by); var k = (double[])Widths.Columns.Clone(); for (var i = 0; i < k.Length; i++) if (w[i + 1] > 0) k[i] = w[i + 1]; Widths.Columns = k; }, () => Widths.Columns = [.. Columns.Normal], 14))];
            Children.AddRange([.. names, locked, .. grips]); Again();
        }
        public void Again() {
            for (var i = 0; i < names.Length; i++) { var on = (int)t.sort == i; var c = on ? Ink.Text : Ink.Dim; names[i].Child = Ui.H(5, Ui.T(new[] { "Name", "Modified", "Size", "Status" }[i], 11, FontWeight.Medium, c), on ? new Icon(t.up ? "up" : "open", 9, c, 1.6) : null).At(i == 2 ? HorizontalAlignment.Right : HorizontalAlignment.Left, VerticalAlignment.Center); }
            if (tick != null) Children.Remove(tick); if (!t.ticks) return;
            var on2 = t.TickOf(t.rows, out var can); tick = new Tick("Tick every file shown", on2, _ => t.Flip(t.rows)).Off(!can).Tip("Tick every file shown"); Children.Add(tick);
        }
        protected override Size MeasureOverride(Size s) { foreach (var c in Children) c.Measure(s); return new(s.Width, 28); }
        protected override Size ArrangeOverride(Size s) {
            var w = t.Fitted; tick?.Arrange(new(15, 1.5, 25, 25)); double x = t.Lead, a = x + w[0], b = a + w[1], c = b + w[2], d = c + w[3];
            void Put(Control k, double at, double width, bool shown = true) => k.Arrange(shown && width > 0 ? new(at, 0, width, 28) : new(-9999, 0, 1, 1));
            Put(names[0], x, w[0]); Put(names[1], a + 12, w[1] - 12, w[1] > 0); Put(names[2], b + 12, w[2] - 18); Put(locked, c + 12, w[3] - 12, w[3] > 0); Put(names[3], d + 12, w[4] - 12);
            Put(grips[0], a - 5, 11, w[1] > 0); Put(grips[1], b - 5, 11); Put(grips[2], c - 5, 11, w[3] > 0); Put(grips[3], d - 5, 11); return s;
        }
    }
}

/// What one submit did.
sealed class SubmitTree : TreeList<SubmittedFile> {
    readonly ProjectState state;
    public SubmitTree(ProjectState state) : base(f => f.Path, () => state.Project.Name) { this.state = state; Side = 20; }
    public void Set(IReadOnlyCollection<SubmittedFile> f) { if (ReferenceEquals(f, Files)) { InvalidateVisual(); return; } Files = f; Lay(); }
    protected override void DrawFile(DrawingContext d, SubmittedFile f, double x, double mid) {
        var end = Bounds.Width - Side; var file = state.LocalOf(f); var name = f.Path[(f.Path.LastIndexOf('/') + 1)..];
        Pictures.Draw(d, new(x, mid - 10, 32, 20), Pictures.Get(file, Pictures.Saved(state.PictureFolder, f.Path, f.Rev), $"{f.Rev}", 96, InvalidateVisual), name, false);
        var used = Txt.Draw(d, name, x + 42, mid, end - 236 - x - 42, 12.5, Ink.Text, middle: true); if (Say.Trail(f.From, f.Path, state.Project.Name) is { } trail && end - 236 - x - 50 - used >= 36) Txt.Draw(d, trail, x + 50 + used, mid, end - 236 - x - 50 - used, 11, Ink.Dim); Txt.Draw(d, $"v{f.Rev}", end - 230, mid, 46, 12.5, Ink.Dim, right: true); Txt.Draw(d, Text.Bytes(f.Size), end - 174, mid, 76, 12.5, Ink.Dim, right: true); Mark.Draw(d, f.From != null ? Mark.Of(RowState.Moved, "", f.Renamed) : Mark.Of(f.Kind), end - 84, mid, 84);
    }
}
