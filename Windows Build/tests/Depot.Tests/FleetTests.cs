using System.Text.Json.Nodes;
using Depot.Core;
using static Depot.Tests.Check;

namespace Depot.Tests;

/// Two computers on one Google account, each with its own project folder, on the pretend Drive.
sealed class PC {
    public readonly string Name, Work, State; public readonly DriveApi Api; public readonly Fleet Fleet; public readonly SeenList Seen; public readonly AwayList Away; public DriveEngine Engine; public Project P;
    public PC(string name, string root, string url, string project = "Shoot") {
        Name = name; Work = Path.Combine(root, name, "work"); State = Path.Combine(root, name, "state"); Directory.CreateDirectory(Work); Directory.CreateDirectory(State); var e = new GoogleEndpoints(url);
        Api = new(new TokenSource(new("i", ""), "r", e), e, 256 << 10, 0.02); Fleet = new(Api, "id-" + name, name, "in-" + name, Path.Combine(State, "computers.json")); Seen = new(Path.Combine(State, "seen.json")); Away = new(Path.Combine(State, "away.json"));
        P = new() { Name = project, Source = Work, KeepVersions = 2 }; Engine = new(P, Api, State, Fleet, Seen);
    }
    public void Write(string path, string s) { Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(Work, path))!); File.WriteAllText(Path.Combine(Work, path), s); }
    public string? Read(string path) { var f = Depot.Core.Engine.Where(Work, path); return File.Exists(f) ? File.ReadAllText(f) : null; }
    public void Delete(string path) => File.Delete(Path.Combine(Work, path));
    public Task<Scan> Scan() => Engine.Changes(away: Away.Paths);
    public async Task<Scan> Look() { await Engine.Sync(); return await Scan(); }
    public async Task<SubmitOutcome> Submit(string note = "", bool keepOut = false) => await Engine.Submit((await Scan()).Changes, note, keepOut);
    public Task<TransferOutcome> Get(params string[] paths) => Engine.Get(paths, Away);
    public async Task<Dictionary<string, string>> Holders() { await Fleet.Refresh(); return (await Fleet.Holders(P.Name)).ToDictionary(h => h.Key, h => h.Value.Mine ? "me" : h.Value.Name); }
}

sealed class FleetTests : Folder, IStart {
    readonly Server server = new(); PC home, office;
    public FleetTests() { home = new("Home Mac", Root, server.Url); office = new("Office PC", Root, server.Url); }
    public Task Start() => server.Fault(new { many = true });
    public override void Dispose() { server.Dispose(); base.Dispose(); }
    static Dictionary<string, string> D(params (string, string)[] k) => k.ToDictionary(x => x.Item1, x => x.Item2, SamePath.Is);

    public async Task NewFilesAreNotDeletes() {
        home.Write("a", "1"); await home.Submit(); Eq((await office.Look()).Fresh, ["a"]); await office.Get("a"); Eq((await office.Scan()).Fresh, []);
        office.Write("raw/b", "2"); await office.Submit("shoot"); var s = await home.Look(); Eq(s.Changes, []); Eq(s.Fresh, ["raw/b"]); Eq(s.Manifest.LastBy("raw/b"), "Office PC");
        // Submitting something else must leave the new file alone.
        home.Write("c", "3"); await home.Submit(); Eq((await office.Look()).Fresh, ["c"]); Eq((await office.Scan()).Manifest.Files["raw/b"].Deleted, false); await home.Get("raw/b"); Eq(home.Read("raw/b"), "2");
        // Once it has been here, removing it is a real delete.
        home.Delete("raw/b"); s = await home.Scan(); Eq(s.Changes.Select(c => c.Kind), [ChangeKind.Deleted]); Eq(s.Fresh, []);
    }
    public async Task MarkedNewFileIsADelete() {
        home.Write("a", "1"); await home.Submit(); await office.Engine.Sync(); var s = await office.Engine.Changes(marked: new HashSet<string> { "a" }); Eq(s.Fresh, []); Eq(s.Changes.Select(c => c.Marked), [true]);
    }
    public async Task DeletedElsewhere() {
        home.Write("a", "1"); home.Write("b", "2"); await home.Submit(); await office.Get([.. (await office.Look()).Fresh]); office.Delete("a"); office.Delete("b"); await office.Submit();
        var s = await home.Look(); Eq(s.Changes, []); Eq(s.Gone.Select(c => c.Path), ["a", "b"]); Eq(home.Read("a"), "1");
        home.Seen.Forget(["a"]); home.Delete("b"); s = await home.Scan(); Eq(s.Changes.Select(c => c.Kind), [ChangeKind.Added]); Eq(s.Gone, []); await home.Submit(); Eq((await office.Look()).Fresh, ["a"]);   // Keep and Add Again, and Move to Recycle Bin
        home.Delete("a"); await home.Submit(); home.Write("a", "x"); Eq((await home.Scan()).Changes.Select(c => c.Kind), [ChangeKind.Added]);   // a new file with the name of one deleted here is just new
    }
    public async Task OlderCopyAndBothEdited() {
        home.Write("a", "one"); home.Write("b", "one"); await home.Submit(); await office.Engine.Sync(); await office.Get("a", "b");
        // More versions than are kept, so the first one is no longer in the history.
        for (var i = 0; i < 5; i++) { home.Write("a", $"version {i}"); home.Write("b", $"version {i}"); await home.Submit(); }
        office.Write("b", "office edit"); var c = (await office.Look()).Changes; Eq(c.Select(x => x.Path), ["a", "b"]); Eq(c.Select(x => x.Behind), [true, false]); Eq(c.Select(x => x.Clash), [false, true]);
        home.Write("a", "again"); await home.Submit(); home.Write("a", "and again"); Eq((await home.Scan()).Changes.Select(x => x.Clash || x.Behind), [false]);   // an ordinary edit
    }
    public async Task SubmitStopsForANewerVersion() {
        home.Write("a", "one"); await home.Submit(); await office.Engine.Sync(); await office.Get("a"); office.Write("a", "office"); var old = (await office.Scan()).Changes; home.Write("a", "home"); await home.Submit();
        var r = await office.Engine.Submit(old, ""); Eq(r.Submit, null); Eq(r.Failures.Select(f => f.Message), [DepotError.NewerInDrive("Home Mac").Message]); Eq(office.Read("a"), "office"); Eq((await home.Look()).Manifest.Files["a"].Rev, 2);
        await office.Submit(); var s = await home.Look(); Eq(s.Manifest.Files["a"].Rev, 3); Eq(s.Changes.Select(c => c.Behind), [true]);   // seen and chosen again, it goes through
    }
    public async Task CheckOut() {
        home.Write("a", "1"); home.Write("b", "1"); await home.Submit(); await office.Engine.Sync(); await office.Get("a", "b"); Eq(await home.Fleet.CheckOut(["a"], "Shoot"), D()); Eq(await office.Holders(), D(("a", "Home Mac"))); Eq(await home.Holders(), D(("a", "me")));
        Eq(await office.Fleet.CheckOut(["a", "b"], "Shoot"), D(("a", "Home Mac"))); Eq(await home.Holders(), D(("a", "me"), ("b", "Office PC"))); Eq((await home.Fleet.Holders("Another project")).Count, 0);
        office.Write("a", "22"); office.Write("b", "22"); var r = await office.Submit(); Eq(r.Submit!.Files.Select(f => f.Path), ["b"]); Eq(r.Failures.Select(f => f.Message), [DepotError.CheckedOut("Home Mac").Message]);
        Eq(await home.Holders(), D(("a", "me")), "b was handed back by the submit"); home.Write("a", "333"); await home.Submit(keepOut: true); Eq(await office.Holders(), D(("a", "Home Mac"))); await home.Fleet.UndoCheckOut(["a"], "Shoot"); Eq(await office.Holders(), D());
    }
    public async Task TakeOver() {
        home.Write("a", "1"); await home.Submit(); await home.Fleet.CheckOut(["a"], "Shoot"); Eq(await office.Fleet.CheckOut(["a"], "Shoot", true), D()); Eq(await home.Holders(), D(("a", "Office PC"))); Eq(await office.Holders(), D(("a", "me")));
        await office.Fleet.UndoCheckOut(["a"], "Shoot"); Eq(await home.Holders(), D(), "the old one doesn't come back"); Eq(await home.Fleet.CheckOut(["a"], "Shoot"), D()); Eq(await office.Holders(), D(("a", "Home Mac")));
    }
    public async Task BothCheckOutAtOnce() {
        home.Write("a", "1"); await home.Submit(); await office.Fleet.Refresh();
        for (var i = 0; i < 8; i++) {
            var f = "file " + i; Task<Dictionary<string, string>> x = home.Fleet.CheckOut([f], "Shoot"), y = office.Fleet.CheckOut([f], "Shoot"); bool a = (await x).Count == 0, b = (await y).Count == 0; Yes(!(a && b), "both think they have it");
            Eq((await home.Holders()).GetValueOrDefault(f), a ? "me" : b ? "Office PC" : null); Eq((await office.Holders()).GetValueOrDefault(f), b ? "me" : a ? "Home Mac" : null);
        }
    }
    public async Task OnlyOneSubmitsAtATime() {
        home.Write("x", "1"); await home.Submit(); await office.Engine.Sync(); for (var i = 0; i < 30; i++) { home.Write("h" + i, "h" + i); office.Write("o" + i, "o" + i); }
        async Task<bool> Try(PC p, string n) { try { return (await p.Submit(n)).Submit != null; } catch (DepotError) { return false; } }
        var both = await Task.WhenAll(Try(home, "home"), Try(office, "office")); Yes(both.Any(b => b));
        foreach (var p in new[] { home, office }) for (var i = 0; i < 5; i++) { if ((await p.Look()).Changes.Count == 0) break; await Try(p, "again"); }
        var m = (await home.Look()).Manifest; Eq(m.Files.Count, 61); Eq(m.Submits.Select(s => s.Number), Enumerable.Range(1, m.Submits.Count)); Eq(m.Submits.Sum(s => s.Files.Length), 61, "nothing lost and nothing sent twice"); Eq(m.Submits[0].By, "Home Mac");
    }
    public async Task BusyThenAbandonedSubmit() {
        home.Write("a", "1"); await home.Submit(); await office.Engine.Sync(); office.Write("b", "2"); await home.Fleet.Lock("Shoot"); await Fails(DepotError.SubmittingElsewhere("Home Mac"), () => office.Submit()); Eq((await office.Scan()).Changes.Select(c => c.Path), ["b"]);
        await office.Fleet.Lock("Another project"); await office.Fleet.Unlock("Another project", []); await server.Post("_age", new { seconds = 400 });   // the other computer went quiet, as after a crash
        Eq((await office.Submit()).Submit!.Number, 2); home = new("Home Mac", Root, server.Url); await home.Fleet.Refresh(); office.Write("c", "3"); await office.Submit(); Eq((await home.Look()).Manifest.Submits.Count, 3);   // it opens again: its old turn is forgotten
    }
    public async Task HistoryChangedUnderneathIsNeverOverwritten() {
        home.Write("a", "1"); await home.Submit(); await office.Engine.Sync(); await office.Get("a"); for (var i = 0; i < 3; i++) home.Write("n" + i, "new"); home.Write("a", "home edit");
        var list = (await home.Scan()).Changes; var reached = new TaskCompletionSource(); var go = new ManualResetEventSlim(); var once = 0;
        var t = home.Engine.Submit(list, "slow", parallel: 1, progress: x => { if (x.Path == "n2" && Interlocked.Exchange(ref once, 1) == 0) { reached.SetResult(); go.Wait(); } }); await reached.Task;
        var old = new DriveEngine(office.P, office.Api, Root); office.Write("a", "office edit"); await old.Sync(); await old.Submit([.. (await old.Changes()).Changes.Where(c => c.Path == "a")], "old Depot"); go.Set();   // an older Depot, which knows nothing about turns
        try { Eq((await t).Submit, null); } catch (DepotError e) { Eq(e.Kind, "historyMoved"); }
        var s = await home.Look(); Eq(s.Manifest.Submits.Select(x => x.Note), ["", "old Depot"]); Eq(s.Changes.Select(c => c.Path), ["a", "n0", "n1", "n2"], "all still waiting here"); Yes(s.Changes[0].Clash && !s.Changes[0].Behind);
        await home.Submit("again"); Eq((await server.Tree()).Live.Where(f => f.Contains("Current/")), new[] { "a", "n0", "n1", "n2" }.Select(f => "Depot/Shoot/Current/" + f), "no leftovers");
    }
    public async Task LostReplyToHistoryIsNotAConflict() {
        home.Write("a", "1"); await home.Submit(); var u = Directory.GetFiles(home.State, "drive-*.json")[0]; var s = JsonNode.Parse(File.ReadAllText(u))!; s["stamp"] = "older"; s["dirty"] = true; File.WriteAllText(u, s.ToJsonString());
        var e = new DriveEngine(home.P, home.Api, home.State, home.Fleet, home.Seen); home.Write("b", "2"); await e.Sync(); var r = await e.Submit((await e.Changes()).Changes, ""); Eq(r.Failures.Count, 0); Eq(r.Submit!.Number, 2);
    }
    public async Task ComputersAndNames() {
        await home.Fleet.Refresh(); Eq((await home.Fleet.Computers()).Count, 0, "nothing is made in Drive before the first submit"); home.Write("a", "1"); await home.Submit(); await office.Fleet.Refresh(); await office.Fleet.Rename("Editing PC"); await home.Fleet.Refresh();
        var c = await home.Fleet.Computers(); Eq(c.Select(x => x.Name), ["Home Mac", "Editing PC"]); Eq(c.Select(x => x.Mine), [true, false]); Yes(Math.Abs(c[1].Used - Clock.Now) < 5); Eq(await home.Api.ProjectNames(), ["Shoot"], "the small files are not taken for projects");
        server.Stop(); home = new("Home Mac", Root, server.Url); Eq((await home.Fleet.Computers()).Select(x => x.Name), ["Home Mac", "Editing PC"]);   // known without a connection, after reopening
    }
    public async Task LogOutAll() {
        home.Write("a", "1"); await home.Submit(); await office.Fleet.Refresh(); await home.Fleet.LogOutAll(); await server.Fault(new { revoked = false });   // even if Google had left the other sign-in alone
        await office.Fleet.Refresh(); Yes(await office.Fleet.IsLoggedOut()); Eq((await office.Fleet.Computers()).Select(c => c.LoggedOut), [true, true]);
        var again = new Fleet(office.Api, "id-Office PC", "Office PC", "new", Path.Combine(Root, "c.json")); await again.Refresh(); Yes(!await again.IsLoggedOut());
        await server.Fault(new { revoked = true }); var fresh = new PC("Third", Root, server.Url); await Fails(DriveError.SignInExpired, () => fresh.Api.Account());
    }
    /// Times from a Mac are finer than Windows can store. That must not make every file look edited, or be read again each time.
    public async Task FilesFromAMacStaySettled() {
        home.Write("a", "1"); await home.Submit(); var f = Directory.GetFiles(home.State, "drive-*.json")[0]; await office.Engine.Sync(); var o = Directory.GetFiles(office.State, "drive-*.json")[0];
        var s = JsonNode.Parse(File.ReadAllText(o))!; s["manifest"]!["files"]!["a"]!["mtime"] = 1798492868123456789; File.WriteAllText(o, s.ToJsonString()); office = new("Office PC", Root, server.Url) { }; File.Move(o, Path.Combine(office.State, $"drive-{office.P.Id.ToString().ToUpperInvariant()}.json"));
        office.Engine = new(office.P, office.Api, office.State, office.Fleet, office.Seen); await office.Get("a"); Eq((await office.Scan()).Changes, []); var had = new SeenList(Path.Combine(office.State, "seen.json")).All()["a"]; Eq(had.Mtime, 1798492868123456700);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Path.Combine(office.Work, "a"), UnixFileMode.None);   // reading it again would now fail
        Eq((await office.Scan()).Changes, []);
    }

    /// Run by scripts/with-mac.sh: the Windows half of a project shared with the Mac app.
    public async Task WithMac() {
        if (Environment.GetEnvironmentVariable("DEPOT_STEP") is not { } step) return;
        var pc = new PC("Windows PC", Environment.GetEnvironmentVariable("DEPOT_FOLDER")!, Environment.GetEnvironmentVariable("DEPOT_URL")!); await pc.Fleet.Refresh(); var s = await pc.Look();
        switch (step) {
            case "1":
                Eq(s.Fresh.Select(f => f.Normalize()), ["a é.txt", "Caps/Shot", "card/1.raw", "card/2.raw", "raw/x", "same"]); Eq(await pc.Holders(), D(("a é.txt", "Mac"))); Eq((await pc.Get([.. s.Fresh])).Done.Count, 6); Eq((await pc.Scan()).Changes, []); Eq(pc.Read("a é.txt"), "one");
                pc.Write("raw/x", "two from Windows"); pc.Write("win.txt", "w"); var r = await pc.Submit("from Windows"); Eq(r.Failures.Count, 0); Eq(r.Submit!.Number, 2); Eq(await pc.Fleet.CheckOut(["raw/x", "a é.txt"], "Shoot"), D(("a é.txt", "Mac")));
                Directory.CreateDirectory(Path.Combine(pc.Work, "2026")); File.Move(Path.Combine(pc.Work, "card/1.raw"), Path.Combine(pc.Work, "2026/one.raw")); r = await pc.Submit("moved on Windows", true); Eq(r.Failures.Count, 0); Eq(r.Submit!.Files, [new("2026/one.raw", ChangeKind.Updated, 1, 7, "card/1.raw")]); break;
            case "2":
                Eq(s.Gone.Select(c => c.Path.Normalize()), ["a é.txt"]); Eq(s.Manifest.LastBy("a é.txt"), "Mac"); Eq(await pc.Holders(), D(("raw/x", "me")));
                Eq(s.Changes, []); Eq(s.Moving.Select(c => $"{c.Path} < {c.From}"), ["2026/two.raw < card/2.raw"]); Eq((await pc.Get("2026/two.raw")).Failures.Count, 0); Eq(pc.Read("2026/two.raw"), "photo 2"); Eq(pc.Read("card/2.raw"), null); Yes(!Directory.Exists(Path.Combine(pc.Work, "card"))); Eq((await pc.Scan()).Moving, []);
                var b = await pc.Engine.BringBack(["a é.txt"], pc.Away); Eq(b.Failures.Count, 0); Eq((await pc.Scan()).Changes, []); Eq((await pc.Scan()).Gone, []); break;
            default: Yes(await pc.Fleet.IsLoggedOut()); break;
        }
    }
}
