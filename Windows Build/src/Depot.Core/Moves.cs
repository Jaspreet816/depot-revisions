namespace Depot.Core;

/// Where a file went from this path, so its older versions can still be found under the old name.
/// Versions up to `Rev` are now at `To`, numbered `Add` higher.
public sealed record Moved(string To, int Rev, int Add);

/// Files that are the same as at the last submit, but in another place. The rules are the same as in the Mac app.
public static class Moves {
    public static string Folder(string path) => path.LastIndexOf('/') is var i and > 0 ? path[..i] : "";
    public static string Leaf(string path) => path[(path.LastIndexOf('/') + 1)..];
    /// Same folder, new name.
    public static bool IsRename(string? from, string path) => from != null && SamePath.Is.Equals(Folder(from), Folder(path));

    /// Where a file that was here is now. Null when it was not moved, or is gone.
    public static string? Now(this Manifest m, string path) {
        var p = path;
        for (var i = 0; i < 100; i++) {
            if (!m.Files.TryGetValue(p, out var r)) return null;
            if (!r.Deleted) return i == 0 ? null : p;
            if (r.Trashed != null || r.Moved is not { } to || r.Rev != to.Rev) return null;
            p = to.To;
        }
        return null;
    }
    /// Where a version that was submitted as `path` is kept now.
    public static (string Path, int Rev)? Trace(this Manifest m, string path, int rev) {
        for (var i = 0; i < 100; i++) {
            if (!m.Files.TryGetValue(path, out var r)) return null;
            if (r.Trashed == null && ((r.Rev == rev && !r.Deleted) || r.Older.Any(o => o.Rev == rev))) return (path, rev);
            if (r.Moved is not { } to || rev > to.Rev) return null;
            path = to.To; rev += to.Add;
        }
        return null;
    }
    /// The two records a move leaves. The version number stays, unless other files had this path before: then it goes on from theirs, so no number ever means two things.
    public static (FileRecord New, FileRecord Old) Moving(this Manifest m, string a, string b, double now) {
        var was = m.Files[a]; var there = m.Files.GetValueOrDefault(b); var add = there?.Rev ?? 0; var p = b;
        if (was.Moved == null && there?.Moved?.Rev == there?.Rev) for (var i = 0; i < 100 && m.Files.GetValueOrDefault(p)?.Moved is { Add: 0 } to; i++) { p = to.To; if (SamePath.Is.Equals(p, a)) { add = 0; break; } }
        return (was with { Rev = was.Rev + add, Older = add == 0 ? was.Older : [.. was.Older.Select(o => o with { Rev = o.Rev + add })], Moved = add == 0 ? null : there?.Moved },
            new(was.Rev, was.Size, was.Mtime, was.Hash, now, true, [], Moved: new(b, was.Rev, add)));
    }
    /// Files kept only in Drive stay so when another computer moves them.
    public static List<string> Follow(this Manifest m, IEnumerable<string> away) => [.. away.Where(p => !m.IsLive(p)).Select(p => m.Now(p)).OfType<string>()];

    /// Finds files that are gone from one place and in another with the same contents.
    /// The same size and date is enough for the list, when only one file fits. Everything is read and compared before it is submitted.
    internal static List<Change> Pair(List<Change> list, Manifest m, Dictionary<string, SeenList.Base> had, Dictionary<string, FileStat> files, Func<string, FileStat, string> hash) {
        var bySize = list.Where(c => c is { Kind: ChangeKind.Deleted, Marked: false, Here: false }).GroupBy(c => c.Size).ToDictionary(g => g.Key, g => g.Select(c => c.Path).ToList());
        var fresh = list.Where(c => c.Kind == ChangeKind.Added && bySize.ContainsKey(c.Size)).ToList();
        if (fresh.Count == 0) return list;
        var left = bySize.Values.SelectMany(p => p).ToHashSet(SamePath.Is); var pairs = new Dictionary<string, string>(SamePath.Is);
        var olds = new Dictionary<FileStat, List<string>>(); var news = fresh.GroupBy(c => files[c.Path]).ToDictionary(g => g.Key, g => g.Count());
        void Old(string p, long t) { var k = new FileStat(m.Files[p].Size, t); if (olds.TryGetValue(k, out var l)) l.Add(p); else olds[k] = [p]; }
        foreach (var p in left) { var r = m.Files[p]; Old(p, r.Mtime); if (had.TryGetValue(p, out var b) && b.Hash == r.Hash && b.Mtime != r.Mtime) Old(p, b.Mtime); }
        void Take(string b, string a) { pairs[b] = a; left.Remove(a); }

        var read = new List<Change>();
        foreach (var c in fresh) {
            var k = files[c.Path];
            if (c.Size > 0 && olds.TryGetValue(k, out var a) && a.Count == 1 && news[k] == 1 && left.Contains(a[0])) Take(c.Path, a[0]); else read.Add(c);
        }
        var waiting = new Dictionary<string, List<string>>();
        foreach (var c in read) {
            if (!bySize[c.Size].Any(left.Contains)) continue;
            // A file that can't be read now is simply a new one.
            string h; try { h = hash(c.Path, files[c.Path]); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            if (waiting.TryGetValue(h, out var l)) l.Add(c.Path); else waiting[h] = [c.Path];
        }
        var byHash = left.GroupBy(p => m.Files[p].Hash).ToDictionary(g => g.Key, g => g.Order(StringComparer.Ordinal).ToList());
        foreach (var (h, bs) in waiting) {
            if (!byHash.TryGetValue(h, out var same)) continue;
            bs.Sort(StringComparer.Ordinal);
            // Several files with the same contents: the same name wins, then the same folder, then alphabetical order.
            void Match(Func<string, string, bool> fits) { foreach (var b in bs.ToList()) if (same.FindIndex(a => fits(a, b)) is var i and >= 0) { Take(b, same[i]); same.RemoveAt(i); bs.Remove(b); } }
            var empty = m.Files[same[0]].Size == 0;   // empty files are all the same
            Match((a, b) => SamePath.Is.Equals(Leaf(a), Leaf(b)));
            if (!empty) { Match((a, b) => SamePath.Is.Equals(Folder(a), Folder(b))); Match((_, _) => true); }
        }
        if (pairs.Count == 0) return list;
        var used = pairs.Values.ToHashSet(SamePath.Is);
        return [.. list.Where(c => !(c.Kind == ChangeKind.Deleted && used.Contains(c.Path))).Select(c => pairs.TryGetValue(c.Path, out var a) ? c with { Kind = ChangeKind.Updated, From = a, Rev = m.Files[a].Rev } : c)];
    }
}
