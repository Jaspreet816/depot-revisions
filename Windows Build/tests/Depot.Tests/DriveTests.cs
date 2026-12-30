using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Depot.Core;
using static Depot.Tests.Check;

namespace Depot.Tests;

sealed class DriveTests : Folder, IStart {
    Project p; Server server = new(); DriveApi api = null!; DriveEngine engine = null!;
    static readonly ClientKey key = ClientKey.From("""{"installed":{"client_id":"i","client_secret":"s"}}"""u8.ToArray());
    string W(string s) => Path.Combine(Root, "work", s); string S(string s) => Path.Combine(Root, s); string StateFile => Path.Combine(Root, "state", $"drive-{p.Id.ToString().ToUpperInvariant()}.json");
    public DriveTests() { foreach (var d in new[] { "work", "state", "state2" }) Directory.CreateDirectory(S(d)); p = new() { Name = "Bob's Shot", Source = S("work"), KeepVersions = 2 }; }
    public Task Start() { Open(); return Task.CompletedTask; }
    public override void Dispose() { server.Dispose(); base.Dispose(); }
    /// Like quitting and reopening the app.
    void Open(string state = "state") { var e = new GoogleEndpoints(server.Url); api = new(new TokenSource(key, "r", e), e, 256 << 10, 0.01); engine = new(p, api, S(state)); }
    async Task<string[]> Live() { const string pre = "Depot/Bob's Shot/"; return [.. (await server.Tree()).Live.Select(f => f.StartsWith(pre) ? f[pre.Length..] : "OUTSIDE " + f).Where(f => f != "Depot history.json")]; }
    void Write(string path, string s) => Put(W(path), s);
    void Write(string path, byte[] d) { Disk.MakeParent(W(path)); File.WriteAllBytes(W(path), d); }
    static byte[] Big(int n) => [.. Enumerable.Range(0, n).Select(i => (byte)((i * 31 ^ i >> 9) + 1))];
    async Task<Dictionary<string, ChangeKind>> Kinds() => (await engine.Changes()).Changes.ToDictionary(c => c.Path, c => c.Kind);
    static Dictionary<string, ChangeKind> K(params (string, ChangeKind)[] k) => k.ToDictionary(x => x.Item1, x => x.Item2);
    async Task<SubmitOutcome> Submit(string note = "", bool clean = true) {
        var r = await engine.Submit([.. (await engine.Changes()).Changes.Select(c => c.Kind == ChangeKind.Deleted ? c with { Marked = true } : c)], note);
        if (clean) Eq(r.Failures.Select(f => f.Path + ": " + f.Message), []); return r;
    }
    AwayList Away => new(S("state/away.json"));
    async Task<Manifest> History() => (await engine.Changes()).Manifest;

    public async Task FullRoundTrip() {
        Write("a.blend", "one"); Write("tex/wood é's.png", "w"); Write("gone.txt", "g"); Write("empty.txt", "");
        Eq((await Kinds()).Count, 4); Eq((await server.Tree()).Live, [], "nothing reaches Drive before Submit");
        await Submit("first"); Eq(await Live(), ["Current/a.blend", "Current/empty.txt", "Current/gone.txt", "Current/tex/wood é's.png"]); Eq(await Kinds(), K());
        Write("a.blend", "two"); File.Delete(W("gone.txt")); Eq(await Kinds(), K(("a.blend", ChangeKind.Updated), ("gone.txt", ChangeKind.Deleted)));
        await Submit("second"); Eq(await Live(), ["Current/a.blend", "Current/empty.txt", "Current/tex/wood é's.png", "Old versions/a (v1).blend"]);
        Eq(Path.GetFileName(await engine.Restore("a.blend", 1)), "a (restored v1).blend"); Eq(Get(W("a (restored v1).blend")), "one"); Eq(Get(W("a.blend")), "two");
        Eq((await History()).Submits.Select(s => s.Note), ["first", "second"]);
    }
    public async Task VersionLimitUsesDriveBin() {
        for (var i = 1; i <= 5; i++) { Write("a.txt", $"version number {i}"); await Submit(); }
        Eq(await Live(), ["Current/a.txt", "Old versions/a (v3).txt", "Old versions/a (v4).txt"]); Eq((await server.Tree()).Trashed, ["a (v1).txt", "a (v2).txt"]);
    }
    public async Task DroppedLinesAndServerErrors() {
        var d = Big(1_500_000); Write("big.bin", d); Write("small", "s"); await server.Fault(new { drop = 3, err503 = 3, rate = 2 }); await Submit();
        File.Delete(W("big.bin")); await engine.Restore("big.bin", 1); Eq(File.ReadAllBytes(W("big.bin")).AsSpan().SequenceEqual(d), true);
    }
    public async Task DownloadCarriesOnWhereItStopped() {
        var d = Big(3_000_000); Write("big.bin", d); await Submit(); File.Delete(W("big.bin")); await server.Fault(new { cut = 3, err503 = 1 });
        var r = await engine.Get(["big.bin"], Away); Eq(r.Done, ["big.bin"]); Eq(File.ReadAllBytes(W("big.bin")).AsSpan().SequenceEqual(d), true);
        var at = (await server.Tree()).Served; Yes(at[^1] > 1_000_000, "started over instead of carrying on: " + string.Join(' ', at));
    }
    public async Task LostFinalReplyMakesNoDuplicate() { Write("a", "x"); await server.Fault(new { lose_reply = 1 }); await Submit(); Eq(await Live(), ["Current/a"]); }
    public async Task ExpiredAccessTokenRenews() {
        Write("a", "1"); await Submit(); await new TokenSource(key, "r", new(server.Url)).Token();   // someone else renewing makes ours stale
        Write("a", "22"); await Submit(); Eq(await Kinds(), K());
    }
    public async Task SignOutKeepsEverything() {
        Write("a", "1"); await Submit(); Write("a", "22"); Write("b", "3"); Open(); await server.Fault(new { revoked = true });
        Eq(await Kinds(), K(("a", ChangeKind.Updated), ("b", ChangeKind.Added)), "changes still show while signed out");
        await Fails(DriveError.SignInExpired, () => Submit()); await server.Fault(new { revoked = false }); Open(); await Submit(); Eq(await Live(), ["Current/a", "Current/b", "Old versions/a (v1)"]);
    }
    public async Task CorruptUploadIsRejected() {
        Write("a", "good"); await Submit(); Write("a", "better"); await server.Fault(new { corrupt = 1 });
        var r = await Submit(clean: false); Eq(r.Submit, null); Eq(r.Failures.Count, 1); Eq(await Live(), ["Current/a"]); Eq(await Kinds(), K(("a", ChangeKind.Updated)));
        await Submit(); Eq(await Live(), ["Current/a", "Old versions/a (v1)"]);
    }
    public async Task FullDriveStops() {
        for (var i = 0; i < 12; i++) Write("f" + i, "x" + i);
        await server.Fault(new { full = true }); var r = await Submit(clean: false); Eq(r.Submit, null); Eq(r.Failures.Select(f => f.Message), [DriveError.StorageFull.Message]); Eq((await Kinds()).Count, 12);
    }
    public async Task StopThenReopenResumes() {
        Write("big.bin", Big(4_000_000)); Write("a", "1"); await server.Fault(new { slow = 0.03 }); using var stop = new CancellationTokenSource();
        var r = await engine.Submit((await engine.Changes()).Changes, "", progress: x => { if (x.DoneBytes >= 1_000_000) stop.Cancel(); }, stop: stop.Token);
        Yes(r.Cancelled); Eq(r.Failures.Count, 0); Eq(r.Submit?.Files.Select(f => f.Path) ?? [], ["a"], "finished files are recorded even after Stop");
        await server.Fault(new { slow = 0 }); Open(); long? first = null; var left = (await engine.Changes()).Changes; Eq(left.Select(c => c.Path), ["big.bin"]);
        r = await engine.Submit(left, "", progress: x => first ??= x.DoneBytes); Eq(r.Failures.Count, 0); Yes(first > 500_000, "carried on instead of starting over"); Eq((await Live()).Where(f => f.Contains("big")), ["Current/big.bin"]);
    }
    public async Task CrashInTheMiddleOfASubmit() {
        for (var i = 0; i < 20; i++) Write("f" + i, "content " + i);
        await server.Fault(new { slow = 0.02 }); var n = 0; var copy = S("crash"); var gate = new Lock();
        // The state folder as it is partway through, as if the power went off then.
        await engine.Submit((await engine.Changes()).Changes, "x", parallel: 4, progress: x => { lock (gate) if (++n == 25) { Directory.CreateDirectory(copy); foreach (var f in Directory.GetFiles(S("state"))) using (var i = Disk.Open(f)) using (var o = File.Create(Path.Combine(copy, Path.GetFileName(f)))) i.CopyTo(o); } });
        Yes(Directory.GetFiles(copy).Any(f => f.EndsWith(".steps"))); Eq(Directory.GetFiles(S("state")).Where(f => f.EndsWith(".steps") || f.EndsWith(".new")), [], "nothing left behind");
        // Same crash on a Drive that never got the final history.
        await server.Fault(new { slow = 0 }); Open("crash"); var got = (await History()).Files.Count; Yes(got is > 0 and < 20, $"{got} files were remembered");
        Eq((await History()).Submits.Sum(s => s.Files.Length), got); Write("late", "1"); await engine.Sync(); await Submit("after"); Eq((await Live()).Where(f => f.StartsWith("Current")).Count(), 21); Eq((await Live()).Distinct().Count(), (await Live()).Length);
    }
    public async Task OldUploadSessionStartsAgain() { Write("a.bin", Big(900_000)); await server.Fault(new { gone = 1 }); await Submit(); Eq(await Live(), ["Current/a.bin"]); }
    public async Task OfflineMidwayThenRetry() {
        Write("a", "1"); await Submit(); Write("a", "22"); server.Stop(); Eq(await Kinds(), K(("a", ChangeKind.Updated))); await Fails(DriveError.Offline, () => Submit()); Eq(await Kinds(), K(("a", ChangeKind.Updated)));
    }
    public async Task SecondComputerAndMissingHistory() {
        Write("a", "1"); await Submit("pc 1"); p = p with { HasSubmitted = true }; Open("state2"); Eq(await Kinds(), K(), "a new PC reads the history from Drive");
        Write("a", "22"); await Submit("pc 2"); Open(); await engine.Sync(); Eq((await History()).Submits.Select(s => s.Note), ["pc 1", "pc 2"]);
        server.Dispose(); server = new(); Open(); await Fails(DepotError.HistoryMissing, () => engine.Sync());   // same project, but a Drive with nothing in it
    }
    public async Task WrongAccountRefused() {
        Write("a", "1"); p = p with { DriveAccount = "big@example.com" }; Open(); await server.Fault(new { email = "youtube@example.com" });
        await Fails(DriveError.WrongAccount("big@example.com", "youtube@example.com"), () => Submit()); Eq((await server.Tree()).Live, []);
    }
    public async Task ManyFilesInSharedFolders() {
        for (var i = 0; i < 120; i++) Write($"f{i % 5}/deep/file{i}.txt", "c" + i);
        await Submit(); Eq((await Live()).Length, 120); var f = (await server.Tree()).Folders; Eq(f.Length, f.Distinct().Count(), "no folder was made twice");
    }
    public async Task SmallFilesGoInOneRequest() {
        for (var i = 0; i < 40; i++) Write($"s{i % 4}/f{i}", "c" + i);
        Write("empty", ""); Write("edge", Big(256 << 10)); Write("over", Big((256 << 10) + 1)); await Submit();
        Eq((await Live()).Length, 43); Eq((await server.Tree()).Small, 42, "only the big one went in pieces"); Eq(await Kinds(), K());
        File.Delete(W("edge")); await engine.Restore("edge", 1); Yes(File.ReadAllBytes(W("edge")).AsSpan().SequenceEqual(Big(256 << 10)));
    }
    public async Task ManySmallFilesThroughTrouble() {
        for (var i = 0; i < 150; i++) Write("f" + i, "c" + i);
        await server.Fault(new { crowd = 10, err503 = 3, drop = 5, lose_reply = 6 }); var r = await Submit(); Eq(r.Submit?.Files.Length, 150); Yes(api.Limited, "noticed that Google asked to slow down");
        var l = await Live(); Eq(l.Length, 150); Eq(l.Distinct().Count(), 150); Eq(await Kinds(), K()); Eq((await server.Tree()).Trashed, []);
    }
    public async Task CrashWhileSmallFilesFinish() {
        for (var i = 0; i < 150; i++) Write("f" + i, "content " + i);
        await server.Fault(new { slow = 0.1 }); var n = 0; var copy = S("crash");
        // The state folder as it is partway through, as if the power went off then. Nothing after that reaches Drive's history.
        try {
            await engine.Submit((await engine.Changes()).Changes, "x", progress: x => {
                if (Interlocked.Increment(ref n) != 200) return;
                Directory.CreateDirectory(copy); foreach (var f in Directory.GetFiles(S("state"))) using (var i = Disk.Open(f)) using (var o = File.Create(Path.Combine(copy, Path.GetFileName(f)))) i.CopyTo(o);
                _ = server.Fault(new { err503 = 1000000 });
            });
        } catch (DepotError) { }
        await server.Fault(new { slow = 0, err503 = 0 }); Open("crash"); var had = (await History()).Files.Count; Yes(had is > 0 and < 150, $"{had} files were remembered"); Yes((await Live()).Length > had, "some reached Drive but weren't remembered");
        await Submit("after"); var l = await Live(); Eq(l.Length, 150); Eq(l.Distinct().Count(), 150, "no strays or doubles"); Eq(await Kinds(), K()); Eq((await History()).Submits.Sum(s => s.Files.Length), 150);
        Open("crash"); Eq(await Kinds(), K());
    }
    public async Task ManyUpdatesKeepTheRightOldVersions() {
        for (var v = 1; v <= 4; v++) { for (var i = 0; i < 40; i++) Write($"d{i % 3}/f{i}", string.Concat(Enumerable.Repeat("v" + v, v))); await Submit(); }
        var l = await Live(); Eq(l.Count(f => f.StartsWith("Current")), 40); Eq(l.Count(f => f.EndsWith("(v2)")), 40); Eq(l.Count(f => f.EndsWith("(v3)")), 40); Eq(l.Length, 120); Eq((await server.Tree()).Trashed.Length, 40);
    }
    public async Task RemoveFromWorkspaceThenGetBack() {
        var d = Big(700_000); Write("big.bin", d); Write("tex/a.txt", "a"); await Submit(); var before = File.GetLastWriteTimeUtc(W("big.bin"));
        var r = await engine.KeepOnlyInDrive(["big.bin", "tex/a.txt"], Away); Eq(r.Done, ["big.bin", "tex/a.txt"]); Eq(Get(W("tex/a.txt")), null);
        Eq((await engine.Changes(away: Away.Paths)).Changes, [], "not shown as deleted"); Eq(await Live(), ["Current/big.bin", "Current/tex/a.txt"]); Directory.Delete(W("tex")); long last = 0;
        var g = await engine.Get(["big.bin", "tex/a.txt"], Away, progress: x => last = x.DoneBytes); Eq(g.Done.ToHashSet().Count, 2); Eq(last, 700_001);
        Yes(File.ReadAllBytes(W("big.bin")).AsSpan().SequenceEqual(d)); Eq(File.GetLastWriteTimeUtc(W("big.bin")), before); Eq(Away.Paths, []); Eq(await Kinds(), K());
    }
    public async Task RemoveFromWorkspaceRefusesUnsafeFiles() {
        foreach (var n in new[] { "edited", "trashed", "damaged" }) Write(n, n);
        await Submit(); Write("edited", "EDITED"); Write("new", "new"); var m = await History();   // same length as before, and never submitted
        await api.Trash(m.Files["trashed"].DriveID!); await api.Replace(m.Files["damaged"].DriveID!, "other"u8.ToArray());
        var r = await engine.KeepOnlyInDrive(["edited", "trashed", "damaged", "new"], Away); Eq(r.Done.Count, 0); Eq(r.Failures.Count, 4);
        foreach (var (n, s) in new[] { ("edited", "EDITED"), ("trashed", "trashed"), ("damaged", "damaged"), ("new", "new") }) Eq(Get(W(n)), s);
        Eq(Away.Paths, []);
    }
    public async Task FailedRemovalIsNotAway() {
        Write("a", "1"); await Submit(); var r = await engine.KeepOnlyInDrive(["a"], Away, _ => throw DepotError.NoBin); Eq(r.Done.Count, 0); Eq(Away.Paths, []); Eq(Get(W("a")), "1");
    }
    public async Task GetWholeProjectIntoEmptyFolderNeverReplaces() {
        for (var i = 0; i < 30; i++) Write($"d{i % 3}/f{i}", "content " + i);
        await Submit(); Directory.Delete(p.Source, true); Directory.CreateDirectory(p.Source); Write("d0/f0", "mine, keep it"); Open("state2"); Eq(await api.ProjectNames(), ["Bob's Shot"]);
        var all = (await History()).Files.Keys.ToList(); await server.Fault(new { err503 = 3 }); var g = await engine.Get(all, Away); Eq(g.Done.Count, 29); Eq(g.Failures.Select(f => f.Path), ["d0/f0"]);
        Eq(Get(W("d0/f0")), "mine, keep it"); Eq(Get(W("d1/f1")), "content 1"); Eq(await Kinds(), K(("d0/f0", ChangeKind.Updated))); Eq(Directory.GetFiles(W("d1")).Where(f => f.EndsWith(".tmp")), []);
    }
    public async Task RevertReplacesEditsAndDeletes() {
        var d = Big(600_000); Write("edit", d); Write("gone", "g"); Write("offline", "o"); await Submit(); Write("edit", "messed up"); File.Delete(W("gone")); var bin = 0;
        var r = await engine.Get(["edit", "gone"], Away, replace: true, remove: f => { bin++; File.Delete(f); }); Eq(r.Done.Count, 2); Eq(bin, 1); Yes(File.ReadAllBytes(W("edit")).AsSpan().SequenceEqual(d)); Eq(await Kinds(), K());
        Write("offline", "my edit"); server.Stop(); var bad = await engine.Get(["offline"], Away, replace: true); Eq(bad.Done.Count, 0); Eq(Get(W("offline")), "my edit", "with no connection the edited file stays exactly as it was");
    }
    public async Task MarkForDeleteUsesDriveBin() {
        foreach (var s in new[] { "one", "two!" }) { Write("a.txt", s); await Submit(); }
        Write("cloud", "c"); Write("keep", "k"); await Submit(); await engine.KeepOnlyInDrive(["cloud"], Away); var c = (await engine.Changes(away: Away.Paths, marked: new HashSet<string> { "a.txt", "cloud" })).Changes;
        Eq(c.Select(x => x.Path), ["a.txt", "cloud"]); Eq(c.Select(x => x.Here), [true, false]); Eq(Get(W("a.txt")), "two!"); Eq((await Live()).Length, 4, "nothing happens before Submit");
        var r = await engine.Submit(c, ""); Eq(r.Failures.Count, 0); Eq(Get(W("a.txt")), null); Eq(Get(W("keep")), "k"); Eq(await Live(), ["Current/keep"]); Eq((await server.Tree()).Trashed, ["a (v1).txt", "a.txt", "cloud"]);
        Eq(await Kinds(), K()); Open(); Eq(await Kinds(), K(), "still settled after reopening"); Write("a.txt", "again"); await Submit(); Eq((await Live()).Where(f => f.StartsWith("Current")), ["Current/a.txt", "Current/keep"]); Eq((await History()).Files["a.txt"].Rev, 3);
    }
    public async Task BringBackAfterDelete() {
        foreach (var s in new[] { "one", "two!" }) { Write("d/a.txt", s); await Submit(); }
        var full = await Live();
        for (var i = 0; i < 2; i++) {
            await engine.Submit((await engine.Changes(marked: new HashSet<string> { "d/a.txt" })).Changes, ""); Eq(await Live(), []); Eq(Get(W("d/a.txt")), null); Open();
            var r = await engine.BringBack(["d/a.txt"], Away); Eq(r.Failures.Count, 0); Eq(r.Done, ["d/a.txt"]); Eq(await Live(), full); Eq(Get(W("d/a.txt")), "two!"); Eq(await Kinds(), K());
        }
        await engine.Restore("d/a.txt", 1); Eq(Get(W("d/a (restored v1).txt")), "one", "older versions come back too"); Open(); await engine.Sync(); Eq((await History()).Files["d/a.txt"].Deleted, false);
    }
    public async Task BringBackAfterBinWasEmptied() {
        Write("a", "1"); await Submit(); File.Delete(W("a")); await Submit(); Yes((await History()).Files["a"].CanBringBack); await server.Post("_empty", new { });
        var r = await engine.BringBack(["a"], Away); Eq(r.Done.Count, 0); Eq(r.Failures.Select(f => f.Message), [DepotError.BinEmptied.Message]); Eq(await Kinds(), K()); Yes(!(await History()).Files["a"].CanBringBack, "no longer offered");
        Write("a", "new"); await Submit(); Eq(await Live(), ["Current/a"]);
    }
    public async Task DeleteLimitIs30Days() {
        Write("a", "1"); await Submit(); await engine.Submit((await engine.Changes(marked: new HashSet<string> { "a" })).Changes, "", now: Clock.Now - 29.5 * 86400);
        var r = (await History()).Files["a"]; Yes(r.CanBringBack); Eq(r.DaysLeft(), 1); Eq(r.DaysLeft(Clock.Now + 86400), 0);
    }
    public async Task LocalCopyThatCannotBeRemovedIsReported() {
        Write("a", "1"); await Submit(); var r = await engine.Submit((await engine.Changes(marked: new HashSet<string> { "a" })).Changes, "", remove: _ => throw DepotError.NoBin); Eq(r.Failures.Select(f => f.Path), ["a"]); Eq(Get(W("a")), "1"); Eq(await Kinds(), K(("a", ChangeKind.Added)));
    }
    public async Task LeftoverCleanupNeverTrashesFilesInUse() {
        Write("a", "1"); Write("b", "2"); await Submit(); var id = (await History()).Files["a"].DriveID!; var s = JsonNode.Parse(File.ReadAllText(StateFile))!;
        s["jobs"] = new JsonArray(new JsonObject { ["id"] = id, ["trash"] = true, ["name"] = "", ["from"] = "", ["folder"] = "" }); File.WriteAllText(StateFile, s.ToJsonString()); Open(); Write("b", "22"); await Submit(); Yes((await Live()).Contains("Current/a"));
    }
    public async Task GetLatestFromAnotherComputer() {
        Write("a", "one"); Write("b", "one"); await Submit(); Open("state2"); Write("a", "two!"); Write("b", "two!"); await Submit("other"); Open(); await engine.Sync(); Write("a", "one"); Write("b", "my own edit");
        Eq((await engine.Changes()).Changes.Select(c => c.Behind), [true, false]); var g = await engine.Get(["a", "b"], Away); Eq(g.Done, ["a"]); Eq(g.Failures.Select(f => f.Path), ["b"]); Eq(Get(W("a")), "two!"); Eq(Get(W("b")), "my own edit");
    }
    public async Task AwayFileThatComesBackEdited() { Write("a", "1"); await Submit(); await engine.KeepOnlyInDrive(["a"], Away); Write("a", "22"); Eq((await engine.Changes(away: Away.Paths)).Changes.Select(c => c.Kind), [ChangeKind.Updated]); }
    public async Task ProjectNamesPages() {
        var d = await api.Create("Depot", "root", true); foreach (var n in new[] { "C", "A", "E", "B", "D" }) await api.Create(n, d, true); Eq(await api.ProjectNames(), ["A", "B", "C", "D", "E"]);
    }
    public async Task BadNamesAreLeftInDrive() {
        // As if another computer had submitted a name that leads outside the folder.
        Write("ok", "1"); await Submit(); var text = File.ReadAllText(StateFile).Replace("\"ok\"", "\"../evil\""); File.WriteAllText(StateFile, text); Open();
        var r = await engine.Get(["../evil"], Away); Eq(r.Failures.Select(f => f.Message), [DepotError.BadName.Message]); Eq(Get(S("evil")), null);
    }
    /// Only when asked for, with a real sign-in: DEPOT_REAL is a folder with the key file and the sign-in.
    public async Task RealDrive() {
        if (Environment.GetEnvironmentVariable("DEPOT_REAL") is not { } real) return;
        api = new(new TokenSource(ClientKey.From(File.ReadAllBytes(Path.Combine(real, "key.json"))), File.ReadAllText(Path.Combine(real, "signin")).Trim()));
        p = p with { Name = $"Depot speed test (Windows, {DateTime.Now:HHmmss})" }; engine = new(p, api, S("state"));
        for (var i = 0; i < 400; i++) { var d = new byte[2000 + Random.Shared.Next(180_000)]; Random.Shared.NextBytes(d); Write($"folder {i % 40}/file {i}.bin", d); }
        Write("empty.txt", ""); Write("wood é's.txt", "w"); var edge = Big(5_000_000); Write("edge.bin", edge); Write("over.bin", Big(5_000_001));
        var t = System.Diagnostics.Stopwatch.StartNew(); await Submit("speed"); Console.WriteLine($"Windows engine: 404 files in {t.Elapsed.TotalSeconds:0} s, asked to slow down: {api.Limited}"); Eq(await Kinds(), K());
        for (var i = 0; i < 40; i++) Write($"folder {i % 40}/file {i}.bin", "changed " + i);
        t.Restart(); await Submit("updates"); Console.WriteLine($"Windows engine: 40 updates in {t.Elapsed.TotalSeconds:0} s"); File.Delete(W("edge.bin")); await engine.Restore("edge.bin", 1); Yes(File.ReadAllBytes(W("edge.bin")).AsSpan().SequenceEqual(edge));
    }
    public async Task SignIn() {
        using var web = new HttpClient(); void Browser(string u) => _ = Task.Run(async () => { try { await web.GetStringAsync(u); } catch { } });
        Eq(await GoogleSignIn.SignIn(key, new(server.Url), Browser), "r"); Eq(await api.Account(), new("big@example.com", 1_200_000_000_000, 5_000_000_000_000));
        await server.Fault(new { scope = false }); await Fails(DriveError.MissingPermission, () => GoogleSignIn.SignIn(key, new(server.Url), Browser));
        using var stop = new CancellationTokenSource(200); await Fails(DriveError.SignInCancelled, () => GoogleSignIn.SignIn(key, new(server.Url), _ => { }, stop.Token));
        Throws(() => ClientKey.From("""{"web":{"client_id":"i"}}"""u8.ToArray())); Throws(() => ClientKey.From("junk"u8.ToArray())); Throws(() => ClientKey.From("{}"u8.ToArray()));
    }
}
