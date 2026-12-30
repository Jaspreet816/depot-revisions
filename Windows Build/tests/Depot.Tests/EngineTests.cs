using System.Diagnostics;
using Depot.Core;
using static Depot.Tests.Check;

namespace Depot.Tests;

sealed class EngineTests : Folder {
    Project p; Engine E => new(p); string W(string s) => Path.Combine(Root, "work", s); string D(string s) => Path.Combine(Root, "drive", "Shot", s);
    AwayList Away => new(Path.Combine(Root, "away.json"));
    public EngineTests() {
        Directory.CreateDirectory(W("")); Directory.CreateDirectory(Path.Combine(Root, "drive"));
        p = new() { Name = "Shot", Source = Path.Combine(Root, "work"), Destination = Path.Combine(Root, "drive"), KeepVersions = 2, UseDrive = false };
    }
    void Write(string path, string s) => Put(W(path), s);
    Dictionary<string, ChangeKind> Kinds() => E.Changes().Changes.ToDictionary(c => c.Path, c => c.Kind);
    SubmitOutcome Submit(string note = "") {
        var r = E.Submit([.. E.Changes().Changes.Select(c => c.Kind == ChangeKind.Deleted ? c with { Marked = true } : c)], note);
        if (r.Submit != null) p = p with { HasSubmitted = true }; return r;
    }
    static Dictionary<string, ChangeKind> K(params (string, ChangeKind)[] k) => k.ToDictionary(x => x.Item1, x => x.Item2);

    public void AddedUpdatedDeletedThenClean() {
        Write("a.blend", "one"); Write("tex/wood é.png", "w"); Write("gone.txt", "g");
        Eq(Kinds(), K(("a.blend", ChangeKind.Added), ("tex/wood é.png", ChangeKind.Added), ("gone.txt", ChangeKind.Added)));
        Eq(Submit("first").Failures.Count, 0); Eq(Kinds(), K());
        Write("a.blend", "two"); File.Delete(W("gone.txt")); Write("new.txt", "n");
        Eq(Kinds(), K(("a.blend", ChangeKind.Updated), ("gone.txt", ChangeKind.Deleted), ("new.txt", ChangeKind.Added)));
        Eq(Get(D("Current/a.blend")), "one", "nothing is copied before Submit");
        Submit("second");
        Eq(Get(D("Current/a.blend")), "two"); Eq(Get(D("Old versions/a (v1).blend")), "one"); Eq(Get(D("Current/gone.txt")), null); Eq(Get(D("Deleted/Current/gone.txt")), "g");
        Eq(E.LoadManifest().Submits.Select(s => s.Note), ["first", "second"]);
    }
    public void OnlyChosenFilesAreSubmitted() {
        Write("a", "1"); Write("b", "2"); E.Submit([.. E.Changes().Changes.Where(c => c.Path == "a")], ""); Eq(Kinds(), K(("b", ChangeKind.Added)));
    }
    public void ResavedWithoutEditsIsNotAChange() { Write("a", "same"); Submit(); File.SetLastWriteTime(W("a"), DateTime.Now.AddSeconds(500)); Eq(Kinds(), K()); }
    public void VersionLimitKeepsNewest() {
        for (var i = 1; i <= 5; i++) { Write("a.txt", $"version number {i}"); Submit(); }
        var r = E.LoadManifest().Files["a.txt"]; Eq(r.Rev, 5); Eq(r.Older.Select(o => o.Rev), [3, 4]);
        Eq(Get(D("Old versions/a (v2).txt")), null); Eq(Get(D("Old versions/a (v3).txt")), "version number 3");
    }
    public void RestoreNeverOverwrites() {
        Write("a.txt", "old"); Submit(); Write("a.txt", "newer"); Submit();
        Eq(Path.GetFileName(E.Restore("a.txt", 1)), "a (restored v1).txt"); Eq(Get(W("a.txt")), "newer"); Eq(Get(W("a (restored v1).txt")), "old");
    }
    public void DeletedFileCanBeAddedAgain() {
        Write("d/a.txt", "x"); Submit(); Directory.Delete(W("d"), true); Submit();
        Throws(() => E.Restore("d/a.txt", 1)); Write("d/a.txt", "x"); Eq(Kinds(), K(("d/a.txt", ChangeKind.Added)));
        Submit(); Eq(E.LoadManifest().Files["d/a.txt"].Rev, 2); Eq(Get(D("Current/d/a.txt")), "x"); Eq(Get(D("Deleted/Current/d/a.txt")), null, "the old copy isn't left behind");
    }
    public async Task UnpluggedDriveIsNeverAMassDelete() {
        Write("a", "1"); Submit(); Directory.Move(p.Source, p.Source + "-off"); await Fails(DepotError.SourceMissing(p.Source), () => { E.Changes(); });
    }
    public void UnreadableFolderFailsInsteadOfDeleting() {
        Write("d/a", "1"); Submit();
        if (OperatingSystem.IsWindows()) {
            void Acl(string how) => Process.Start(new ProcessStartInfo("icacls", [W("d"), how, Environment.UserName + (how == "/deny" ? ":(RD)" : "")]) { RedirectStandardOutput = true })!.WaitForExit();
            Acl("/deny"); try { Throws(() => E.Changes()); } finally { Acl("/remove:d"); }
        } else {
            File.SetUnixFileMode(W("d"), UnixFileMode.None); try { Throws(() => E.Changes()); } finally { File.SetUnixFileMode(W("d"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
        }
    }
    public async Task MissingOrBrokenHistoryStops() {
        Write("a", "1"); Submit(); var h = D(".depot/history.json");
        File.WriteAllText(h, "junk"); await Fails(DepotError.HistoryUnreadable, () => { Submit(); });
        File.WriteAllText(h, "{\"format\":1,\"files\":{\"a\":{\"rev\":1}},\"submits\":[]}"); await Fails(DepotError.HistoryUnreadable, () => { Submit(); });
        File.Delete(h); await Fails(DepotError.HistoryMissing, () => { Submit(); }); Eq(Get(D("Current/a")), "1");
    }
    public void IgnoredFiles() {
        foreach (var n in new[] { "a.blend1", ".DS_Store", "Thumbs.db", "cache/sim.vdb", "a.blend", "$RECYCLE.BIN/x" }) Write(n, "x");
        Submit(); p = p with { Ignore = [.. p.Ignore, "cache"] };
        Eq(Kinds(), K(), "a newly ignored file is not a delete"); Eq(Get(D("Current/a.blend1")), null); Eq(E.LoadManifest().Files.Count, 2);
    }
    public void Patterns() {
        foreach (var (a, b, y) in new[] { ("*.mov", "Clip.MOV", true), ("*.mov", "a.mov2", false), ("a?c", "abc", true), ("*.blend[0-9]", "x.blend1", true), ("*.blend[0-9]", "x.blend", false), ("[!a]x", "bx", true), ("[!a]x", "ax", false),
            ("raw/*", "raw/a/b", true), ("*a*b*", "xxaxxbxx", true), ("*a*b", "ab ", false), ("[", "[", true), ("~$*", "~$doc.docx", true), ("._*", "._a", true), ("", "", true) }) Eq(Disk.Fits(a, b), y, $"{a} {b}");
    }
    public void CancelKeepsFinishedFilesOnly() {
        for (var i = 0; i < 5; i++) Write("f" + i, "data" + i);
        var n = 0; var r = E.Submit(E.Changes().Changes, "", progress: _ => n++, cancelled: () => n >= 2);
        Yes(r.Cancelled); Eq(E.Changes().Changes.Count, 5 - (r.Submit?.Files.Length ?? 0)); Eq(Directory.GetFiles(D(".depot/incoming")).Length, 0);
    }
    public void OneBadFileDoesNotStopTheRest() {
        Write("bad", "1"); Write("good", "2");
        using var hold = OperatingSystem.IsWindows() ? new FileStream(W("bad"), FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null;
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(W("bad"), UnixFileMode.None);
        var r = Submit(); Eq(r.Failures.Select(f => f.Path), ["bad"]); Eq(Kinds(), K(("bad", ChangeKind.Added)));
        if (OperatingSystem.IsWindows()) Eq(r.Failures[0].Message, "Another app is using this file. Close it there, then try again.");
    }
    public void InterruptedSubmitRecovers() {
        Write("a", "one"); Submit(); File.Delete(D("Current/a"));   // a crash after the old copy moved away, before the new one arrived
        Write("a", "two!"); Submit(); Eq(Get(D("Current/a")), "two!"); Eq(Kinds(), K());
    }
    public async Task OverlappingFoldersRefused() { p = p with { Destination = p.Source }; await Fails(DepotError.Overlapping, () => { E.Changes(); }); }
    public void LargeProject() {
        for (var i = 0; i < 2000; i++) Write($"folder{i % 40}/file{i}.txt", $"content {i}");
        Eq(Submit().Submit!.Files.Length, 2000); var t = Stopwatch.StartNew(); Eq(Kinds(), K()); Yes(t.Elapsed.TotalSeconds < 3, "checking an unchanged project should feel instant");
    }
    public void FileThatComesBackDuringSubmitIsNotDeleted() {
        Write("a", "1"); Submit(); File.Delete(W("a")); var c = E.Changes().Changes; Write("a", "back");
        Eq(E.Submit(c, "", remove: _ => throw new Wrong("removed")).Submit, null); Eq(Get(W("a")), "back"); Eq(Get(D("Current/a")), "1");
    }
    public async Task RevertBringsBackSubmittedVersion() {
        Write("edit", "good"); Write("gone", "g"); Submit(); Write("edit", "messed up"); File.Delete(W("gone")); var binned = new List<string?>();
        var r = await E.Get(["edit", "gone"], Away, true, f => { binned.Add(Get(f)); File.Delete(f); });
        Eq(r.Done, ["edit", "gone"]); Eq(binned, ["messed up"]); Eq(Get(W("edit")), "good"); Eq(Get(W("gone")), "g"); Eq(Kinds(), K());
    }
    public void MarkForDeleteThenGoneAfter30Days() {
        foreach (var s in new[] { "one", "two!" }) { Write("a.txt", s); Submit(); }
        Write("keep", "k"); Submit(); var c = E.Changes(marked: new HashSet<string> { "a.txt" }).Changes;
        Eq(c.Select(x => x.Kind), [ChangeKind.Deleted]); Yes(c[0].Marked && c[0].Here); Eq(Get(W("a.txt")), "two!", "nothing happens before Submit");
        var gone = new List<string>(); void Bin(string f) { gone.Add(Path.GetFileName(f)); File.Delete(f); }
        Eq(E.Submit(c, "", remove: Bin).Failures.Count, 0); Eq(gone, ["a.txt"]);
        foreach (var f in new[] { W("a.txt"), D("Current/a.txt"), D("Old versions/a (v1).txt") }) Eq(Get(f), null);
        Eq(Get(D("Deleted/Old versions/a (v1).txt")), "one"); Eq(Get(D("Deleted/Current/a.txt")), "two!"); Eq(Get(W("keep")), "k"); Eq(Kinds(), K());
        foreach (var (days, left) in new[] { (29, 2), (31, 0) }) {   // submits made later
            Write("keep", $"day {days}"); gone.Clear(); E.Submit(E.Changes().Changes, "", at: Clock.Now + days * 86400, remove: Bin);
            Eq(gone.Count, 2 - left); Eq(Get(D("Deleted/Current/a.txt")) != null, left > 0); Eq(Get(D("Deleted/Old versions/a (v1).txt")) != null, left > 0);
        }
        Yes(!E.LoadManifest().Files["a.txt"].CanBringBack);
    }
    public async Task BringBackAfterDelete() {
        foreach (var s in new[] { "one", "two!" }) { Write("d/a.txt", s); Submit(); }
        for (var i = 0; i < 2; i++) {   // deleting, bringing back and deleting again all work
            Directory.Delete(W("d"), true); Submit(); Eq(Get(D("Current/d/a.txt")), null);
            var r = await E.BringBack(["d/a.txt"], Away); Eq(r.Failures.Count, 0); Eq(r.Done, ["d/a.txt"]);
            Eq(Get(W("d/a.txt")), "two!"); Eq(Get(D("Current/d/a.txt")), "two!"); Eq(Get(D("Old versions/d/a (v1).txt")), "one"); Eq(Kinds(), K());
        }
        var again = await E.BringBack(["d/a.txt"], Away); Eq(again.Done.Count, 0); Eq(again.Failures.Count, 1);
    }
    public async Task GetLatestReplacesOnlySubmittedVersions() {
        foreach (var s in new[] { "one", "two!" }) { Write("a", s); Write("b", s); Submit(); }
        Write("a", "one"); Write("b", "own"); Eq(E.Changes().Changes.Select(c => c.Behind), [true, false]); var gone = 0;
        var r = await E.Get(["a", "b"], Away, remove: f => { gone++; File.Delete(f); });
        Eq(r.Done, ["a"]); Eq(r.Failures.Select(f => f.Path), ["b"]); Eq(gone, 1); Eq(Get(W("a")), "two!"); Eq(Get(W("b")), "own");
    }
    public async Task KeepOnlyStoredAndGetWithFolder() {
        Write("a", "one"); Write("b", "two"); Submit(); Write("b", "TWO"); var away = Away;
        var r = E.KeepOnlyStored(["a", "b"], away); Eq(r.Done, ["a"]); Eq(r.Failures.Select(f => f.Path), ["b"]); Eq(Get(W("b")), "TWO");
        Eq(E.Changes(away: away.Paths).Changes.Select(c => c.Path), ["b"]); Eq(Away.Paths, ["a"], "remembered after reopening");
        var g = await E.Get(["a", "b"], away); Eq(g.Done, ["a"]); Eq(Get(W("a")), "one"); Eq(Get(W("b")), "TWO"); Throws(() => Disk.CheckSpace(p.Source, long.MaxValue / 2));
    }
    public void NamesWindowsCannotUse() {
        foreach (var n in new[] { "a:b.txt", "con.txt", "dir/NUL", "end.", "end ", "what?.png", "a\\b", "tab\t.txt" }) Yes(!Disk.CanStore(n, true), n);
        foreach (var n in new[] { "../up", "/top", "a//b", "." }) { Yes(!Disk.CanStore(n, true), n); Yes(!Disk.CanStore(n, false), n); }
        foreach (var n in new[] { "a.txt", "console.txt", "ünï/日本 (v1).png", ".hidden" }) Yes(Disk.CanStore(n, true), n);
    }
    public void CapitalsFollowTheHistory() {
        Write("Raw/A.txt", "1"); if (!File.Exists(W("raw/a.TXT"))) return;   // only where capitals don't matter
        Submit(); Directory.Move(W("Raw"), W("x")); Directory.Move(W("x"), W("raw")); Eq(Kinds(), K()); Write("raw/A.txt", "22"); Eq(Kinds(), K(("Raw/A.txt", ChangeKind.Updated)));
    }
    public void LinksAreNotFollowed() {
        if (OperatingSystem.IsWindows()) return;   // making them needs special rights there; junctions are tried in WindowsTests
        Write("a", "1"); Directory.CreateSymbolicLink(W("loop"), p.Source); File.CreateSymbolicLink(W("b"), W("a")); Eq(Kinds(), K(("a", ChangeKind.Added)));
    }
    public void Sizes() {
        foreach (var (n, s) in new[] { (0L, "Zero KB"), (1, "1 byte"), (15, "15 bytes"), (2_800_000, "2.8 MB"), (525_200, "525 KB"), (999_999, "1 MB"), (3_760_000_000_000, "3.76 TB"), (1_234_000_000, "1.23 GB"), (2_000_000_000, "2 GB") }) Eq(Text.Bytes(n), s);
    }
}

sealed class LayoutTests {
    static readonly Comparison<string> plain = string.CompareOrdinal;
    static List<string> Draw(string[] f, string? root = null, string[]? shut = null, Comparison<string>? by = null) =>
        [.. FileTree.Lay(f, x => x, by ?? plain, root, shut?.ToHashSet()).Select(r => string.Concat(r.Guides.Select(g => "│├└ "[(int)g])) + (r.Name != null ? $"{r.Name}/ {r.Files.Count}" : r.File!.Split('/')[^1]))];
    public void NestedFoldersAndLines() => Eq(Draw(["b/two.txt", "a/deep/er/x", "a/deep/y", "a/z", "root.txt", "b/act 10/q", "b/act 2/p"]),
        ["root.txt", "a/ 3", "├z", "└deep/ 2", " ├y", " └er/ 1", "  └x", "b/ 3", "├two.txt", "├act 2/ 1", "│└p", "└act 10/ 1", " └q"]);
    public void ProjectFolderOnTop() {
        string[] f = ["b/x", "z.txt", "a/y", "c.txt"]; Eq(Draw(f, "Shot"), ["Shot/ 4", "├c.txt", "├z.txt", "├a/ 1", "│└y", "└b/ 1", " └x"]);
        Eq(Draw(f, "Shot", ["/"]), ["Shot/ 4"], "closing it hides everything"); Eq(Draw(["c.txt"], "Shot"), ["Shot/ 1", "└c.txt"]);
    }
    public void ClosedFolderHidesOnlyItsOwn() {
        Eq(Draw(["a/b/x", "a/c/y", "ab/z"], shut: ["a/b/"]), ["a/ 2", "├b/ 1", "└c/ 1", " └y", "ab/ 1", "└z"]); Eq(Draw(["a/b/x", "ab/z"], shut: ["a/"]), ["a/ 1", "ab/ 1", "└z"]);
        Eq(Draw(["a/1", "a/2"], by: (a, b) => plain(b, a)), ["a/ 2", "├2", "└1"]);
    }
    public void ManyFiles() {
        var f = Enumerable.Range(0, 20_000).Select(i => $"s{i % 40}/t{i % 400}/f{i}").ToArray(); var t = Stopwatch.StartNew(); Eq(FileTree.Lay(f, x => x, plain).Count, 20_440); Yes(t.Elapsed.TotalSeconds < 2);
    }
    public void FitAlwaysFillsTheWidth() {
        for (var t = 260.0; t < 2000; t += 37) foreach (var l in new[] { true, false }) foreach (var want in new[] { Columns.Normal, Columns.Least, [400, 300, 300, 400] }) {
            var w = Columns.Fit(want, t, l); Yes(Math.Abs(w.Sum() - t) < 0.01); Yes(w[0] > 139.9 && w[2] > 0 && w[4] > 0); if (!l) Eq(w[3], 0);
        }
        Eq(Columns.Fit(Columns.Normal, 700, true), [240, 114, 82, 116, 148]);
    }
    public void DragPushesOneAfterAnother() {
        var s = Columns.Fit(Columns.Normal, 700, true);
        Eq(Columns.Drag(s, Column.Date, 30), [270, 84, 82, 116, 148]); Eq(Columns.Drag(s, Column.Date, 9999), [496, 60, 56, 44, 44]);
        Eq(Columns.Drag(s, Column.Status, -20), [240, 114, 82, 96, 168]); Eq(Columns.Drag(s, Column.Status, -9999), [140, 60, 56, 44, 400]); Eq(Columns.Drag([300, 0, 82, 0, 148], Column.Status, -40), [286, 0, 56, 0, 188]);
        foreach (var c in Enum.GetValues<Column>()) foreach (var d in new[] { -500.0, -7, 0, 7, 500 }) Yes(Math.Abs(Columns.Drag(s, c, d).Sum() - 700) < 0.01);
    }
    public void FindSubmits() {
        var s = new Submit(11, 0, "Two more shots", [new("raw/IMG_1.CR3", ChangeKind.Added, 1, 1)]);
        foreach (var (t, y) in new[] { ("#11", true), ("1", true), ("2", false), ("SHOTS", true), ("img_1", true), ("", true), ("#", false) }) Eq(s.Matches(t), y, t);
    }
}

sealed class AccentTests : Folder {
    public async Task OneNameHoweverItIsStored() {
        string c = "caf\u00e9.txt", d = "cafe\u0301.txt", work = Path.Combine(Root, "work"); Directory.CreateDirectory(Path.Combine(Root, "drive")); Put(Path.Combine(work, c), "1");
        var p = new Project { Name = "A", Source = work, Destination = Path.Combine(Root, "drive"), UseDrive = false }; var seen = new SeenList(Path.Combine(Root, "seen.json")); var e = new Engine(p, seen);
        e.Submit(e.Changes().Changes, ""); var h = Path.Combine(p.Store, ".depot", "history.json"); File.WriteAllText(h, File.ReadAllText(h).Replace(c, d));   // as the Mac app may write it
        var s = e.Changes(); Eq(s.Changes, []); Eq(s.Fresh, []); Yes(s.Manifest.IsLive(c) && s.Manifest.IsLive(d)); Eq(new Submit(1, 0, "", [new(d, ChangeKind.Added, 1, 1)], "Mac").By, new Manifest { Submits = [new(1, 0, "", [new(d, ChangeKind.Added, 1, 1)], "Mac")] }.LastBy(c));
        Put(Path.Combine(work, c), "22"); s = e.Changes(); Eq(s.Changes.Select(x => x.Kind), [ChangeKind.Updated]); e.Submit(s.Changes, ""); Eq(e.LoadManifest().Files.Count, 1); Eq(e.Changes().Changes, []);
        var away = new AwayList(Path.Combine(Root, "away.json")); Eq(e.KeepOnlyStored([d], away).Done.Count, 1); Eq(Directory.GetFiles(work).Length, 0); Eq((await e.Get([d], away)).Done.Count, 1); Eq(away.Paths, []); Eq(File.ReadAllText(Engine.Where(work, c)), "22");
    }
}
