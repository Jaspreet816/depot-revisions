namespace Depot.Core;

/// The connecting line in one level of indent. Tee: more follows below. End: the last one in its folder.
public enum TreeGuide { Pass, Tee, End, Gap }

/// One line of a folder tree: a folder (Name and Files set), or a file inside it.
public sealed record TreeRow<T>(string Id, TreeGuide[] Guides, string? Name, IReadOnlyList<T> Files, bool Open, T? File) where T : class;

public static class FileTree {
    /// Files first, then subfolders. `root` puts everything inside one top folder with that name, whose id is "/".
    /// `shut` holds the ids of closed folders.
    public static List<TreeRow<T>> Lay<T>(IReadOnlyCollection<T> files, Func<T, string> path, Comparison<T> order, string? root = null, IReadOnlySet<string>? shut = null) where T : class {
        shut ??= new HashSet<string>(); var rows = new List<TreeRow<T>>();
        void Walk(List<(string[] Parts, T File)> inside, string at, int depth, TreeGuide[]? lead) {
            var own = inside.Where(f => f.Parts.Length == depth + 1).Select(f => f.File).ToList(); own.Sort(order);
            var dirs = inside.Where(f => f.Parts.Length > depth + 1).GroupBy(f => f.Parts[depth]).OrderBy(g => g.Key, Text.Natural).ToList();
            var last = dirs.Count + own.Count - 1;
            for (var i = 0; i < own.Count; i++) rows.Add(new(path(own[i]), lead == null ? [] : [.. lead, i == last ? TreeGuide.End : TreeGuide.Tee], null, [], false, own[i]));
            for (var i = 0; i < dirs.Count; i++) {
                string id = at + dirs[i].Key + "/"; bool open = !shut.Contains(id), end = own.Count + i == last;
                rows.Add(new(id, lead == null ? [] : [.. lead, end ? TreeGuide.End : TreeGuide.Tee], dirs[i].Key, dirs[i].Select(f => f.File).ToList(), open, null));
                if (open) Walk([.. dirs[i]], id, depth + 1, lead == null ? [] : [.. lead, end ? TreeGuide.Gap : TreeGuide.Pass]);
            }
        }
        var all = !shut.Contains("/");
        if (root != null) rows.Add(new("/", [], root, files.ToList(), all, null));
        if (root == null || all) Walk(files.Select(f => (path(f).Split('/', StringSplitOptions.RemoveEmptyEntries), f)).ToList(), "", 0, root == null ? null : []);
        return rows;
    }
}

public enum Column { Date, Size, Lock, Status }

/// Widths of a file list's columns. Name takes whatever the others leave.
public static class Columns {
    public static readonly double[] Normal = [114, 82, 116, 148], Least = [60, 56, 44, 44];
    public const double Name = 140;

    /// The name's width, then the others. 0 means there is no room for that column.
    public static double[] Fit(double[] want, double total, bool hasLock) {
        var w = (double[])want.Clone();
        if (!hasLock) w[(int)Column.Lock] = 0;
        double Over() => Math.Max(0, w.Sum() + Name - total);
        for (var i = 3; i >= 0; i--) if (w[i] > Normal[i]) w[i] -= Math.Min(Over(), w[i] - Normal[i]);
        if (Over() > 0) w[(int)Column.Date] = 0;
        if (Over() > 0) w[(int)Column.Lock] = 0;
        for (var i = 3; i >= 0; i--) if (w[i] > Least[i]) w[i] -= Math.Min(Over(), w[i] - Least[i]);
        return [Math.Max(0, total - w.Sum()), .. w];
    }
    /// Moves the line at the left edge of `column`. The columns it pushes against shrink one after another, and none disappears.
    public static double[] Drag(double[] start, Column column, double by) {
        var w = (double[])start.Clone(); var small = new[] { Math.Min(Name, start[0]) }.Concat(Least.Zip(start.Skip(1), Math.Min)).ToArray();
        var at = (int)column + 1; var shown = Enumerable.Range(0, w.Length).Where(i => w[i] > 0).ToList();
        var left = shown.FindLastIndex(i => i < at);
        if (w[at] <= 0 || left < 0) return w;
        double need = Math.Abs(by), got = 0;
        foreach (var i in by > 0 ? shown.Where(i => i >= at) : shown.Where(i => i < at).Reverse()) { var d = Math.Min(need, w[i] - small[i]); w[i] -= d; need -= d; got += d; }
        w[by > 0 ? shown[left] : at] += got;
        return w;
    }
}
