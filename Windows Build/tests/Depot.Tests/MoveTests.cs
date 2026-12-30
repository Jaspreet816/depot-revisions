using System.Text.Json.Nodes;
using Depot.Core;
using static Depot.Tests.Check;

namespace Depot.Tests;

/// Files moved or renamed, on two computers with the pretend Drive, and with a plain submit folder. The same checks as in the Mac app.
sealed class MoveTests : Folder, IStart {
    readonly Server server = new(); PC home, office;
    public MoveTests() { home = new("Home PC", Root, server.Url); office = new("Office PC", Root, server.Url); }
    public Task Start() => server.Fault(new { many = true });
    public override void Dispose() { server.Dispose(); base.Dispose(); }
    static void Shift(string work, string a, string b) { var to = Path.Combine(work, b); Directory.CreateDirectory(Path.GetDirectoryName(to)!); File.Move(Path.Combine(work, a), to); }
    static void Shift(PC pc, string a, string b) => Shift(pc.Work, a, b);
    static IEnumerable<string> Say(IEnumerable<Change> c) => c.Select(x => $"{x.Kind} {x.Path}".ToLowerInvariant() + (x.From == null ? "" : $" < {x.From}"));
    static HashSet<string> Set(IEnumerable<string> s) => [.. s];
    static SubmittedFile Went(string to, int rev, long size, string from) => new(to, ChangeKind.Updated, rev, size, from);
    static readonly string[] None = [];
    static void Later(PC pc, string p, int s) => File.SetLastWriteTimeUtc(Path.Combine(pc.Work, p), DateTime.UtcNow.AddSeconds(s));
    async Task<string[]> Current() => [.. (await server.Tree()).Live.Where(f => f.StartsWith("Depot/Shoot/Current/")).Select(f => f[20..]).Order(StringComparer.Ordinal)];
    static async Task<SubmitOutcome> Send(PC pc, bool keepOut = false) { var r = await pc.Submit("", keepOut); Eq(r.Failures.Select(f => f.Path + ": " + f.Message), None); return r; }

    public async Task MoveRenameAndHistory() {
        home.Write("raw/a é.txt", "one"); await Send(home); home.Write("raw/a é.txt", "two"); home.Write("b.txt", "b"); home.Write("keep", "k"); await Send(home);
        Shift(home, "raw/a é.txt", "days/1/a é.txt"); Shift(home, "b.txt", "bee.txt");
        var s = await home.Scan(); Eq(Say(s.Changes), ["updated bee.txt < b.txt", "updated days/1/a é.txt < raw/a é.txt"]); Eq(s.Changes.Select(c => c.Renamed), [true, false]);
        await server.Fault(new { full = true });   // every upload would now fail
        var r = await Send(home); Eq(r.Submit!.Files, [Went("bee.txt", 1, 1, "b.txt"), Went("days/1/a é.txt", 2, 3, "raw/a é.txt")]);
        Eq(await Current(), ["bee.txt", "days/1/a é.txt", "keep"]); Eq((await server.Tree()).Trashed, None);
        var after = await home.Look(); Eq(Say(after.Changes), None); Eq(after.Fresh, []); Eq(after.Gone, []); var m = after.Manifest;
        Yes(DriveEngine.DriveID("raw/a é.txt", 1, m) != null && DriveEngine.DriveID("days/1/a é.txt", 1, m) != null && DriveEngine.DriveID("raw/a é.txt", 3, m) == null);
        var f = await home.Engine.Restore("raw/a é.txt", 1); Eq(Path.GetFileName(f), "a é (restored v1).txt"); Eq(Get(f), "one"); File.Delete(f); await server.Fault(new { full = false });
        home.Write("days/1/a é.txt", "three"); var n = await Send(home); Eq(n.Submit!.Files.Select(x => x.Rev), [3]); Eq(n.Submit.Files[0].From, null); Yes(m.Submits[^1].Matches("raw/")); Eq(m.LastBy("b.txt"), "Home PC");
        // Another Depot has to see the same words in the history.
        var j = JsonNode.Parse(Json.Write(m))!; Eq(j["files"]!["b.txt"]!["moved"]!.ToJsonString(), """{"to":"bee.txt","rev":1,"add":0}"""); Eq((string?)j["submits"]![2]!["files"]![0]!["from"], "b.txt"); Eq((int)j["format"]!, 1); Yes(!j.ToJsonString().Contains("renamed"));
    }
    public async Task OtherComputerFollows() {
        for (var i = 1; i <= 5; i++) home.Write($"shoot/day/{i}.raw", $"photo {i}"); home.Write("edit", "first"); await Send(home); Eq((await office.Get([.. (await office.Look()).Fresh])).Done.Count, 6);
        for (var i = 1; i <= 5; i++) Shift(home, $"shoot/day/{i}.raw", $"2026/shoot/{i}.raw"); Shift(home, "edit", "cut"); await Send(home); office.Write("edit", "office edits"); Later(office, "shoot/day/2.raw", 90);
        var s = await office.Look(); Eq(Say(s.Changes), None); Eq(s.Fresh, []); Eq(s.Gone, []); Eq(s.Moving.Select(c => c.Path), [.. Enumerable.Range(1, 5).Select(i => $"2026/shoot/{i}.raw"), "cut"]); Eq(s.Moving[^1].From, "edit");
        var r = await office.Get([.. s.Moving.Select(c => c.Path)]); Eq(r.Done.Count, 6); Eq(r.Failures.Count, 0); Eq(office.Read("2026/shoot/3.raw"), "photo 3"); Eq(office.Read("cut"), "office edits"); Yes(!Directory.Exists(Path.Combine(office.Work, "shoot")), "no empty folders left");
        s = await office.Scan(); Eq(Say(s.Changes), ["updated cut"]); Eq(s.Changes[0].Clash, false); Eq(s.Moving, []); Eq(s.Fresh, []); Eq((await Send(office)).Submit!.Files.Select(f => f.Rev), [2]);
    }
    public async Task MovedThenChangedElsewhere() {
        home.Write("a", "one"); home.Write("b", "b"); await Send(home); await office.Look(); await office.Get("a", "b");
        Shift(home, "a", "x/a"); await Send(home); Shift(home, "x/a", "y/a2"); await Send(home); home.Write("y/a2", "two!"); await Send(home);
        var s = await office.Look(); Eq(Say(s.Moving), ["updated y/a2 < a"]); Eq((await office.Get("y/a2")).Done, ["y/a2"]); Eq(office.Read("y/a2"), "two!"); Eq(office.Read("a"), null); s = await office.Scan(); Eq(Say(s.Changes), None); Eq(s.Moving, []);
        Shift(home, "b", "c"); await Send(home); home.Delete("c"); await Send(home); s = await office.Look(); Eq(s.Gone.Select(c => c.Path), ["b"]); Eq(s.Moving, []); Eq(Say(s.Changes), None);
    }
    public async Task FilesKeptOnlyInDriveStaySo() {
        home.Write("a", "one"); await Send(home); await office.Look(); await office.Get("a"); Eq((await office.Engine.KeepOnlyInDrive(["a"], office.Away)).Done, ["a"]); Shift(home, "a", "z"); await Send(home);
        var s = await office.Look(); Eq(s.Fresh, []); Eq(Say(s.Changes), None); Eq(s.Manifest.Follow(office.Away.Paths), ["z"]);
    }
    public async Task EditedAndMovedIsANewFile() {
        home.Write("a", "one"); await Send(home); Shift(home, "a", "b"); home.Write("b", "two"); Later(home, "b", 5); Eq(Say((await home.Scan()).Changes), ["deleted a", "added b"]);
        home.Write("b", "one"); var list = (await home.Scan()).Changes; Eq(list.Select(c => c.From), ["a"]);
        home.Write("b", "two"); var r = await home.Engine.Submit(list, ""); Eq(r.Failures.Count, 0); Eq(r.Submit!.Files, [new("b", ChangeKind.Added, 1, 3)]); Eq(Say((await home.Scan()).Changes), ["deleted a"]);
    }
    public async Task CopiesTwinsAndEmptyFiles() {
        var i = 0; foreach (var (p, t) in new[] { ("one/x", "same"), ("two/x", "same"), ("p1", "twin"), ("p2", "twin"), ("e1", ""), ("e2", ""), ("stay", "stay") }) { home.Write(p, t); Later(home, p, -100 + i++); } await Send(home);
        Shift(home, "one/x", "new/one x"); Shift(home, "two/x", "new/x"); Shift(home, "p1", "q/p2"); Shift(home, "p2", "q/p1"); Shift(home, "e1", "q/e1"); Shift(home, "e2", "f"); home.Write("copy", "stay");
        Eq(Set(Say((await home.Scan()).Changes)).SetEquals(["updated new/one x < one/x", "updated new/x < two/x", "updated q/p2 < p1", "updated q/p1 < p2", "updated q/e1 < e1", "added f", "deleted e2", "added copy"]), true, "the dates tell twins apart");
        foreach (var p in new[] { "new/one x", "new/x", "q/p1", "q/p2" }) Later(home, p, 60);
        Eq((await home.Scan()).Changes.Where(c => c.From != null).Select(c => $"{c.Path} < {c.From}").Order(StringComparer.Ordinal).ToArray(), ["new/one x < two/x", "new/x < one/x", "q/e1 < e1", "q/p1 < p1", "q/p2 < p2"]);
        await Send(home); Eq(Say((await home.Scan()).Changes), None); Eq(await Current(), ["copy", "f", "new/one x", "new/x", "q/e1", "q/p1", "q/p2", "stay"]);
    }
    public async Task SwapChainAndCapitals() {
        home.Write("a", "aaa"); home.Write("b", "bbb"); home.Write("c1", "c"); home.Write("Pics/Shot.png", "s"); await Send(home); await office.Look(); await office.Get("a", "b", "c1", "Pics/Shot.png");
        Shift(home, "a", "t"); Shift(home, "b", "a"); Shift(home, "t", "b"); Later(home, "a", 30); Later(home, "b", 31); Shift(home, "c1", "c2"); File.Move(Path.Combine(home.Work, "Pics/Shot.png"), Path.Combine(home.Work, "Pics/shot.png"));
        Eq(Say((await home.Scan()).Changes), ["updated a", "updated b", "updated c2 < c1"], "capitals don't count on Windows"); await Send(home); Eq(await Current(), ["Pics/Shot.png", "a", "b", "c2"]); Eq(Say((await home.Scan()).Changes), None);
        var s = await office.Look(); Eq(s.Moving.Select(c => c.Path), ["c2"]); Eq((await office.Get("c2")).Done, ["c2"]); Eq((await office.Scan()).Changes.Select(c => c.Behind), [true, true]);
    }
    public async Task BackAndForthAndReusedNames() {
        home.Write("a", "a1"); await Send(home); home.Write("a", "a2"); await Send(home);
        foreach (var (x, y) in new[] { ("a", "b"), ("b", "a"), ("a", "b"), ("b", "c"), ("c", "a") }) { Shift(home, x, y); Eq((await Send(home)).Submit!.Files, [Went(y, 2, 2, x)]); }
        home.Write("b", "new b"); Eq((await Send(home)).Submit!.Files.Select(f => f.Rev), [3]); var m = (await home.Scan()).Manifest; Eq(m.Trace("b", 1)?.Path, "a"); Eq(m.Trace("b", 3)?.Path, "b"); Eq(m.Trace("b", 4), null);
        home.Delete("b"); await Send(home); Shift(home, "a", "b"); Eq((await Send(home)).Submit!.Files.Select(f => f.Rev), [5], "goes on after the numbers used there");
        m = (await home.Scan()).Manifest; Eq(m.Trace("a", 1)?.Rev, 4); Eq(m.Trace("b", 3), null, "that file was deleted"); Eq(m.Trace("a", 2)?.Path, "b"); Eq(Get(await home.Engine.Restore("a", 1)), "a1");
    }
    public async Task CheckOutsAndConflicts() {
        home.Write("a", "1"); home.Write("b", "2"); await Send(home); await office.Look(); await office.Get("a", "b"); await office.Fleet.Refresh(); Eq((await office.Fleet.CheckOut(["a"], "Shoot")).Count, 0); Eq((await home.Fleet.CheckOut(["b"], "Shoot")).Count, 0);
        Shift(home, "a", "x/a"); Shift(home, "b", "x/b"); var r = await home.Submit("", true); Eq(r.Failures.Select(f => f.Message), [DepotError.CheckedOut("Office PC").Message]); Eq(r.Submit!.Files.Select(f => f.Path), ["x/b"]);
        var h = await office.Holders(); Eq(h.Count, 2); Eq(h["a"], "me"); Eq(h["x/b"], "Home PC"); Eq(await Current(), ["a", "x/b"]);
        var list = (await home.Scan()).Changes; office.Write("a", "newer"); await Send(office); var late = await home.Engine.Submit(list, ""); Eq(late.Submit, null); Eq(late.Failures.Select(f => f.Message), [DepotError.NewerInDrive("Office PC").Message]);
    }
    public async Task MoveBack() {
        home.Write("d/a", "1"); await Send(home); Shift(home, "d/a", "e/b"); var c = (await home.Scan()).Changes; var e = new Engine(home.P, home.Seen);
        home.Write("d/a", "in the way"); Eq(e.MoveBack(c).Failures.Select(f => f.Message), [DepotError.PlaceTaken.Message]); Eq(home.Read("e/b"), "1"); home.Delete("d/a"); Eq(e.MoveBack(c).Done, ["e/b"]); Eq(Say((await home.Scan()).Changes), None); Eq(home.Read("d/a"), "1");
    }
    public async Task UploadsWhenTheFileInDriveIsGone() {
        home.Write("a", "1"); await Send(home); await home.Api.Trash((await home.Scan()).Manifest.Files["a"].DriveID!); Shift(home, "a", "b"); Eq((await Send(home)).Submit!.Files.Select(f => f.Kind), [ChangeKind.Added]); Eq(await Current(), ["b"]);
    }
    public async Task ServerTrouble() {
        for (var i = 0; i < 12; i++) home.Write($"in/{i}", $"file {i}"); await Send(home); for (var i = 0; i < 12; i++) Shift(home, $"in/{i}", $"out/{i}");
        await server.Fault(new { err503 = 3, rate = 2 }); Eq((await Send(home)).Submit!.Files.Length, 12); Eq((await Current()).Length, 12); Yes((await Current()).All(f => f.StartsWith("out/")));
    }
    /// Closed halfway: the journal has the move but the history file doesn't yet.
    public async Task ReopenedFromTheJournal() {
        home.Write("a", "1"); home.Write("b", "2"); await Send(home); Shift(home, "a", "x/a"); await Send(home); var e = new DriveEngine(home.P, home.Api, home.State, home.Fleet, home.Seen); var s = await e.Changes(away: home.Away.Paths); Eq(Say(s.Changes), None); Eq(s.Manifest.Now("a"), "x/a");
        await e.Sync(); Eq(Say((await e.Changes(away: home.Away.Paths)).Changes), None);
    }
    public async Task HistoryReplacedAfterAMove() {
        home.Write("a", "1"); await Send(home); Shift(home, "a", "b"); var s = await home.Scan(); var list = s.Changes; var u = Directory.GetFiles(home.State, "drive-*.json")[0]; var j = JsonNode.Parse(File.ReadAllText(u))!;
        await office.Look(); office.Write("o", "o"); await Send(office);
        // As if the move was recorded here, but its history lost the race.
        var m = s.Manifest; var (now, left) = m.Moving("a", "b", Clock.Now); m.Files["b"] = now; m.Files["a"] = left; m.Submits.Add(new(2, Clock.Now, "lost", [Went("b", 1, 1, "a")])); new Engine(home.P, home.Seen).NoteMoved("a", "b", now.Hash);
        j["manifest"] = JsonNode.Parse(Json.Write(m)); j["dirty"] = true; File.WriteAllText(u, j.ToJsonString()); foreach (var f in Directory.GetFiles(home.State).Where(f => f.Contains("journal") || f.EndsWith(".log"))) File.Delete(f); home.Engine = new(home.P, home.Api, home.State, home.Fleet, home.Seen);
        var after = await home.Look(); Eq(Say(after.Changes), ["updated b < a"]); Eq(after.Changes, list); Eq(after.Fresh, ["o"]); Eq((await Send(home)).Submit!.Number, 3);
    }
    /// A name Windows can't store stays where it was, and says why.
    public async Task NamesWindowsCantStore() {
        if (!OperatingSystem.IsWindows()) return;
        home.Write("a", "1"); await Send(home); await office.Look(); await office.Get("a"); var m = (await office.Scan()).Manifest; Yes(!Disk.CanStore("x/what?.txt"));
        var e = new Engine(office.P, office.Seen); Throws(() => e.Follow("a", "x/what?.txt", m.Files["a"])); Eq(office.Read("a"), "1");
    }
    public async Task WithASubmitFolder() {
        string work = Path.Combine(Root, "w"), store = Path.Combine(Root, "s", "P"); Directory.CreateDirectory(work); Directory.CreateDirectory(Path.Combine(Root, "s")); var p = new Project { Name = "P", Source = work, Destination = Path.Combine(Root, "s"), KeepVersions = 2, UseDrive = false }; var e = new Engine(p, new(Path.Combine(Root, "seen")));
        void Write(string n, string s) => Put(Path.Combine(work, n), s); string? Stored(string n) => Get(Path.Combine(store, n)); SubmitOutcome Go() { var r = e.Submit(e.Changes().Changes, ""); Eq(r.Failures.Select(f => f.Message), None); return r; }
        Write("a/x", "one"); Go(); Write("a/x", "two"); Go(); Shift(work, "a/x", "b/y"); Eq(Say(e.Changes().Changes), ["updated b/y < a/x"]); Put(Path.Combine(store, "Current/b/y"), "stray");
        Eq(Go().Submit!.Files, [Went("b/y", 2, 3, "a/x")]); Eq(Stored("Current/b/y"), "two"); Eq(Stored("Current/a/x"), null); Eq(Stored("Old versions/b/y (unrecorded)"), "stray"); Eq(Say(e.Changes().Changes), None);
        var f = e.Restore("a/x", 1); Eq(Get(f), "one"); Eq(Path.GetFileName(f), "y (restored v1)"); File.Delete(f);
        Shift(work, "b/y", "z"); File.Move(Path.Combine(store, "Current/b/y"), Path.Combine(store, "Current/z")); Eq(Go().Submit!.Files, [Went("z", 2, 3, "b/y")], "stopped after the move there"); Eq(e.LoadManifest().Files["z"].Older.Length, 1);
        Write("old", "old"); Go(); File.Delete(Path.Combine(work, "old")); Go(); Shift(work, "z", "old"); Eq(Go().Submit!.Files.Select(x => x.Rev), [3]); Eq(Stored("Current/old"), "two"); Eq(Stored("Deleted/Current/old"), null); await Task.CompletedTask;
    }
    /// A big shoot moved to another folder is recognised without reading it all again.
    public async Task ManyFiles() {
        for (var i = 0; i < 3000; i++) home.Write($"card/{i / 300}/{i}.arw", $"photo {i}"); var e = new Engine(home.P, home.Seen); var m = new Manifest();
        foreach (var c in e.Diff(m, new()).Changes) { var f = Path.Combine(home.Work, c.Path); m.Files[c.Path] = new(1, c.Size, Disk.Stat(f).Mtime, Disk.Hash(f), 1, false, []); }
        home.Seen.Change(l => { foreach (var (p, r) in m.Files) l[p] = new(r.Hash, r.Size, r.Mtime); }); Directory.CreateDirectory(Path.Combine(home.Work, "2026")); Directory.Move(Path.Combine(home.Work, "card"), Path.Combine(home.Work, "2026/raw"));
        var t = Clock.Now; var s = e.Diff(m, new()); Eq(s.Changes.Count, 3000); Yes(s.Changes.All(c => c.From != null && Moves.Leaf(c.From) == Moves.Leaf(c.Path))); Yes(Clock.Now - t < 10); await Task.CompletedTask;
    }
}
