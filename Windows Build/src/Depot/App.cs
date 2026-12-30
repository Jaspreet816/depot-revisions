using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Depot.Core;

namespace Depot.App;

static class Program {
    static readonly Dictionary<string, MainWindow> windows = []; static Mutex? only; static EventWaitHandle? call; static string home = "";
    [STAThread] public static int Main(string[] args) {
        home = Environment.GetEnvironmentVariable("DEPOT_HOME") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Depot");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log(e.ExceptionObject as Exception); TaskScheduler.UnobservedTaskException += (_, e) => { Log(e.Exception); e.SetObserved(); };
        if (OperatingSystem.IsWindows() && !First()) return 0;
        return AppBuilder.Configure<DepotApp>().UsePlatformDetect().WithInterFont().StartWithClassicDesktopLifetime(args);
    }
    /// Opening Depot a second time brings the open one forward instead, as two would write to the same lists.
    [System.Runtime.Versioning.SupportedOSPlatform("windows")] static bool First() {
        var id = @"Local\Depot-" + Disk.Hex(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(home.ToLowerInvariant())).AsSpan(0, 8)); only = new(true, id, out var first); call = new(false, EventResetMode.AutoReset, id + "-show");
        if (!first) { AllowSetForegroundWindow(-1); call.Set(); return false; }
        ThreadPool.RegisterWaitForSingleObject(call, (_, _) => Dispatcher.UIThread.Post(() => { var w = windows.Values.FirstOrDefault(w => w.IsActive) ?? windows.Values.FirstOrDefault(); w?.Front(); }), null, -1, false); return true;
    }
    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int id);
    /// Problems are written next to the project lists. Nothing is sent anywhere.
    public static void Log(Exception? e) { try { var f = Path.Combine(home, "errors.txt"); Directory.CreateDirectory(home); if (new FileInfo(f) is { Exists: true, Length: > 1 << 20 }) File.WriteAllText(f, ""); File.AppendAllText(f, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {e}\n\n"); } catch (Exception) { } }
    public static void Start(IClassicDesktopStyleApplicationLifetime d) {
        Widths.Load(home); var hub = new Hub(home, Environment.GetEnvironmentVariable("DEPOT_TEST_DRIVE"), Environment.GetEnvironmentVariable("DEPOT_COMPUTER"));
        d.ShutdownMode = ShutdownMode.OnLastWindowClose; var open = hub.Entries.Where(e => e.Open || e.Id == Hub.First).Select(e => e.Id).ToList(); if (hub.Entries.Any(e => e.Open) && !hub.Entries.First(e => e.Id == Hub.First).Open) open.Remove(Hub.First);
        foreach (var id in open) Open(hub, id); d.MainWindow = windows.Values.First();
    }
    public static bool Quitting; public static int Count => windows.Count;
    public static void Open(Hub hub, string id) {
        if (windows.TryGetValue(id, out var w)) { w.Front(); return; }
        w = windows[id] = new(hub, hub.Model(id)); hub.Change(id, e => e with { Open = true });
        w.Closed += (_, _) => { windows.Remove(id); if (!Quitting && windows.Count > 0) hub.Change(id, e => e with { Open = false }); }; w.Show();
    }
}

sealed class DepotApp : Application {
    public override void Initialize() {
        RequestedThemeVariant = ThemeVariant.Dark; var c = Ink.Of(Ink.Accent);
        Styles.Add(new FluentTheme { Palettes = { [ThemeVariant.Dark] = new() { Accent = c, RegionColor = Ink.Of(Ink.Bg) } } }); Style.Add(this);
    }
    public override void OnFrameworkInitializationCompleted() {
        Dispatcher.UIThread.UnhandledException += (_, e) => { Program.Log(e.Exception); e.Handled = true; };
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime d) Program.Start(d); base.OnFrameworkInitializationCompleted();
    }
    /// Flat fields and menus, in the same greys as everything else.
    static class Style {
        public static void Add(Application a) {
            void R(IBrush b, params string[] keys) { foreach (var k in keys) a.Resources[k] = b; }
            R(Ink.Field, "TextControlBackground", "TextControlBackgroundPointerOver", "TextControlBackgroundFocused", "TextControlBackgroundDisabled"); R(Ink.Edge, "TextControlBorderBrush", "TextControlBorderBrushPointerOver"); R(Ink.Line, "TextControlBorderBrushDisabled"); R(Ink.Accent, "TextControlBorderBrushFocused");
            R(Ink.Text, "TextControlForeground", "TextControlForegroundPointerOver", "TextControlForegroundFocused"); R(Ink.Dim, "TextControlForegroundDisabled", "TextControlPlaceholderForeground", "TextControlPlaceholderForegroundPointerOver", "TextControlPlaceholderForegroundFocused");
            R(Ink.Raised, "MenuFlyoutPresenterBackground", "ToolTipBackground"); R(Ink.Edge, "MenuFlyoutPresenterBorderBrush", "ToolTipBorderBrush"); R(Ink.Text, "ToolTipForeground"); R(Ink.Edge, "MenuFlyoutItemBackgroundPointerOver", "MenuFlyoutItemBackgroundPressed", "SystemControlForegroundBaseMediumLowBrush");
            a.Resources["TextControlBorderThemeThickness"] = new Thickness(1); a.Resources["TextControlBorderThemeThicknessFocused"] = new Thickness(1); a.Resources["ToolTipContentThemeFontSize"] = 12.0; a.Resources["MenuFlyoutItemThemePadding"] = new Thickness(12, 6);
            a.Styles.Add(new Avalonia.Styling.Style(x => x.OfType<MenuItem>()) { Setters = { new Setter(MenuItem.FontSizeProperty, 13.0), new Setter(Layoutable.MinHeightProperty, 28.0) } });
            a.Styles.Add(new Avalonia.Styling.Style(x => x.OfType<ToolTip>()) { Setters = { new Setter(Layoutable.MaxWidthProperty, 420.0) } });
        }
    }
}

/// One Google account's window.
sealed class MainWindow : Window {
    public readonly Hub Hub; public readonly AppModel Model; readonly Slot projects = new(), account = new(), main = new(); readonly Grid under; readonly Panel top = new(); readonly List<(Sheet Sheet, Control View, IInputElement? Back)> sheets = []; ProjectScreen? screen; bool waiting, sure; readonly DispatcherTimer minute;
    public ProjectScreen? Screen => screen; public Sheet? TopSheet => sheets.Count > 0 ? sheets[^1].Sheet : null;

    public MainWindow(Hub hub, AppModel model) {
        Hub = hub; Model = model; Title = "Depot"; MinWidth = 980; MinHeight = 600; (Width, Height, var full) = Widths.Window; if (full) WindowState = WindowState.Maximized; WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Ink.Bg; Foreground = Ink.Text; FontFamily = Ink.Font; FontSize = 13; try { Icon = new(Avalonia.Platform.AssetLoader.Open(new("avares://Depot/Assets/depot.ico"))); } catch (Exception) { }
        var bar = Ui.Column(Ui.Line(0, Ui.T("Projects", 12, FontWeight.Medium, Ink.Dim).Grow(), Ui.IconBtn("Add project (Ctrl+N)", "plus", () => Edit(new()))).Pad(16, 12, 8, 4), Ui.Scroll(projects.Pad(8, 0)).Grow(), Ui.Rule(), account).On(Ink.Side);
        static double Side(double all) => Math.Min(Math.Max(160, Widths.Side), Math.Max(160, Math.Min(460, all * 0.36)));
        under = new() { Children = { new Split(bar, main, false, Side, w => Widths.Side = Math.Clamp(w, 160, Math.Max(160, Math.Min(460, Bounds.Width * 0.36))), Widths.NormalSide) } }; Content = new Panel { Children = { under, top } };
        Model.Changed += Later; Hub.Changed += Later; Model.Account.Changed += Later; Model.Account.Show = () => { Front(); ShowAccount(); }; Model.Account.Front = Front; Activated += (_, _) => Model.RefreshAll();
        // So what other computers do shows up without pressing anything.
        minute = new(TimeSpan.FromMinutes(1), DispatcherPriority.Background, (_, _) => { if (IsActive) Model.Selected?.Refresh(); }); minute.Start();
        AddHandler(KeyDownEvent, Keys, RoutingStrategies.Bubble, true); top.SizeChanged += (_, _) => Fit(); Render(); Opened += (_, _) => { Dark(); FitScreen(); if (Model.LoadError is { } e) Open(Sheets.Ask("Project list problem", e, "Quit", Close, "Continue")); };
    }
    /// Small or enlarged screens have less room than the window asks for.
    void FitScreen() {
        if (WindowState != WindowState.Normal || Screens.ScreenFromWindow(this) is not { } s) return;
        var k = s.Scaling; double edgeX = FrameSize is { } f ? Math.Max(0, f.Width - ClientSize.Width) : 0, edgeY = FrameSize is { } g ? Math.Max(0, g.Height - ClientSize.Height) : 0, w = s.WorkingArea.Width / k - edgeX, h = s.WorkingArea.Height / k - edgeY; if (w < 300 || h < 300) return;
        MinWidth = Math.Min(MinWidth, w); MinHeight = Math.Min(MinHeight, h); if (Width <= w && Height <= h) return;
        Width = Math.Min(Width, w); Height = Math.Min(Height, h); Position = new(s.WorkingArea.X + (int)((w - Width) * k / 2), s.WorkingArea.Y + (int)((h - Height) * k / 2));
    }
    /// The title bar in the same dark grey, on Windows 11.
    void Dark() { if (OperatingSystem.IsWindows() && TryGetPlatformHandle() is { } h) try { var c = 0x0E0E0E; _ = DwmSetWindowAttribute(h.Handle, 35, ref c, 4); } catch (Exception) { } }
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(nint window, int what, ref int value, int size);
    public void Front() { if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal; Activate(); }
    void Later() { if (waiting) return; waiting = true; Dispatcher.UIThread.Post(() => { waiting = false; Render(); }, DispatcherPriority.Default); }

    public void Render() {
        projects.Show(string.Join('|', Model.Projects.Select(p => $"{p.Project.Id}{p.Project.Name}{p.Problem}{p.Submitting}{p.Changes.Count}")) + Model.Selection, () => Ui.V(1, [.. Model.Projects.Select(Row)])); var a = Model.Account; account.Show((a.Status, a.Info, a.Email), AccountRow);
        if (Model.Selected is { } s) {
            if (main.Child is not ProjectScreen || screen == null || !ReferenceEquals(screen.Tag, s)) {
                screen = new(s, this) { Tag = s }; main.Show(new Ref(s), () => screen);
                s.AskSubmit = () => Open(Sheets.Submit(s)); s.AskRevert = p => Open(Sheets.Revert(s, p, Open)); s.AskTakeOver = p => Open(TakeOver(s, p));
                s.AskRemove = p => Open(Sheets.Ask($"Remove {Text.Files(p.Count)} from your workspace?", $"The files stay in {s.Store}. Depot checks each copy there first, then moves your PC’s copy to the Recycle Bin.", "Remove from This PC", () => s.KeepOnlyStored(p)));
            }
            screen.Render();
        } else { screen = null; main.Show("welcome", () => Ui.Note("Add your first project", "Choose the folder you work in. Depot lists what changed, and nothing is copied until you press Submit.", Ui.Btn("Add Project", () => Edit(new()), true))); }
        foreach (var x in sheets.ToList()) x.Sheet.Refresh?.Invoke(); Fit();
    }
    static Sheet TakeOver(ProjectState s, IReadOnlyCollection<string> p) {
        var one = p.Count == 1; var names = p.Select(x => s.Holders.GetValueOrDefault(x)?.Name).OfType<string>().Distinct().ToList(); var who = names.Count == 1 ? names[0] : "Another computer";
        return Sheets.Ask(one ? $"Take over “{p.First().Split('/')[^1]}”?" : $"Take over {Text.Files(p.Count)}?", $"{who} may still be working on {(one ? "it" : "them")}. After this, only this PC can submit the {(one ? "file" : "files")}. Any edits on {(names.Count == 1 ? who : "the other computer")} stay there, but can’t be submitted until you’re done.", "Take Over", () => s.CheckOut(p, true));
    }
    Control Row(ProjectState s) {
        var on = Model.Selection == s.Project.Id; Control? end = s.Problem != null ? new Icon("warning", 13, Ink.Accent) : s.Submitting ? new Spinner(12) : s.Changes.Count > 0 ? Ui.T($"{s.Changes.Count}", c: Ink.Dim) : null;
        var b = new Press(Ui.Line(8, new Border { Width = 3, Height = 14, Background = on ? Ink.Accent : Ink.Clear, VerticalAlignment = VerticalAlignment.Center }, Ui.T(s.Project.Name, w: on ? FontWeight.SemiBold : FontWeight.Normal).Grow(), end), () => Model.Select(s)) { Height = 30, Padding = new(0, 0, 8, 0), CornerRadius = new(5), Fill = on ? Ink.Raised : Ink.Clear, Over = on ? Ink.Raised : Ink.Panel, Name = "project " + s.Project.Name }.Tip(s.Problem ?? $"{s.Project.Name}\n{s.Project.Source}");
        b.ContextRequested += (_, e) => { e.Handled = true; Menus.Make([("Show in Explorer", () => Core.Windows.OpenFile(s.Root), true), ("Project Settings…", () => Edit(s.Project), !s.Submitting), null, ("Remove from Depot…", () => Open(Sheets.Ask($"Remove “{s.Project.Name}” from Depot?", $"Your files stay where they are, on your PC and in {s.Store}. To bring it back, add a project with the same name.", "Remove from List", () => Model.Forget(s))), !s.Submitting)]).Open(b); }; return b;
    }
    Control AccountRow() {
        var a = Model.Account; var expired = a.Status == SignIn.Expired; var i = a.Info; var title = a.Status switch { SignIn.Connected => a.Email ?? "Google Drive", SignIn.Expired => "Sign in again", SignIn.Waiting => "Waiting for sign-in", _ => "Connect Google Drive" }; Press b = null!;
        void Menu() { var m = Menus.Make([("Account and Computers…", ShowAccount, true), ("Google Accounts…", ShowAccounts, true)]); m.Placement = PlacementMode.Top; m.Open(b); }
        b = new(Ui.Line(9, new Icon(expired ? "warning" : "cloud", 16, expired ? Ink.Accent : Ink.Dim), Ui.V(1, new MiddleText(title), i != null && a.Status == SignIn.Connected ? Ui.T(i.Limit is { } l ? $"{Text.Bytes(Math.Max(0, l - i.Used))} free" : $"{Text.Bytes(i.Used)} used", 11, c: Ink.Dim) : null).Grow()), () => { if (a.Status == SignIn.Connected) Menu(); else ShowAccount(); }) { Padding = new(16, 12), Name = "account", Over = Ink.Panel };
        b.ContextRequested += (_, e) => { e.Handled = true; Menu(); }; return b.Tip("Google Drive account");
    }

    // MARK: Sheets

    public void Edit(Project p) => Open(Sheets.Project(this, p));
    public void ShowAccount() { if (!sheets.Any(s => Equals(s.View.Tag, "account"))) { Open(Sheets.Account(this)); sheets[^1].View.Tag = "account"; } }
    public void ShowAccounts() => Open(Sheets.Accounts(this));
    public void Open(Sheet s) {
        var box = new Border { Background = s.Back, BorderBrush = Ink.Edge, BorderThickness = new(1), CornerRadius = new(8), ClipToBounds = true, Child = s.Body, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Focusable = true, Width = s.Width }; if (s.Height > 0) box.Height = s.Height;
        var view = new Panel { Background = new SolidColorBrush(Color.FromArgb(150, 0, 0, 0)), Children = { box } }; KeyboardNavigation.SetTabNavigation(box, KeyboardNavigationMode.Cycle);
        s.Close = () => { var i = sheets.FindIndex(x => x.Sheet == s); if (i < 0) return; var back = sheets[i].Back; top.Children.Remove(view); sheets.RemoveAt(i); Lock(); s.Closed?.Invoke(); (back as Control)?.Focus(); };
        sheets.Add((s, view, FocusManager?.GetFocusedElement())); top.Children.Add(view); Lock(); Fit(); box.Focus();
    }
    void Lock() { under.IsHitTestVisible = sheets.Count == 0; KeyboardNavigation.SetTabNavigation(under, sheets.Count == 0 ? KeyboardNavigationMode.Continue : KeyboardNavigationMode.None); for (var i = 0; i < sheets.Count; i++) { sheets[i].View.IsHitTestVisible = i == sheets.Count - 1; KeyboardNavigation.SetTabNavigation(sheets[i].View, i == sheets.Count - 1 ? KeyboardNavigationMode.Cycle : KeyboardNavigationMode.None); } }
    /// Sheets shrink when the window is small.
    void Fit() { foreach (var (s, v, _) in sheets) { var b = (Border)((Panel)v).Children[0]; b.Width = s.Width; var most = Math.Max(200, top.Bounds.Height - 32); if (s.Height > 0) b.Height = top.Bounds.Height > 0 ? Math.Min(s.Height, most) : s.Height; } }
    void Keys(object? _, KeyEventArgs e) {
        var ctrl = e.KeyModifiers == KeyModifiers.Control; var plain = e.KeyModifiers == KeyModifiers.None;
        if (TopSheet is { } s) {
            if (e.Key == Key.Escape && plain) { e.Handled = true; s.Close(); } else if (e.Key == Key.Enter && ctrl) { e.Handled = true; (s.Main ?? s.Enter)?.Invoke(); } else if (e.Key == Key.Enter && plain && !e.Handled) { e.Handled = true; s.Enter?.Invoke(); } return;
        }
        if (e.Handled) return;
        if (ctrl && e.Key == Key.Enter) screen?.Submit(); else if (ctrl && e.Key == Key.N) Edit(new()); else if ((ctrl && e.Key == Key.R) || (plain && e.Key == Key.F5)) foreach (var p in Model.Projects) p.CheckNow(); else return; e.Handled = true;
    }
    protected override void OnClosing(WindowClosingEventArgs e) {
        base.OnClosing(e); if (WindowState != WindowState.Minimized) Widths.Window = WindowState == WindowState.Maximized ? (Widths.Window.W, Widths.Window.H, true) : (Width, Height, false); if (Program.Count > 1) return;
        if (!sure && e.CloseReason != WindowCloseReason.OSShutdown && Hub.Models.Values.Any(m => m.Projects.Any(p => p.Submitting))) { e.Cancel = true; Open(Sheets.Ask("Depot is still working", "Files already copied are safe. The rest will still be listed next time.", "Keep Working", () => { }, "Quit Anyway", other: () => { sure = true; Close(); })); return; }
        Program.Quitting = true;
    }
    protected override void OnClosed(EventArgs e) { base.OnClosed(e); minute.Stop(); Model.Changed -= Later; Hub.Changed -= Later; Model.Account.Changed -= Later; }
}
