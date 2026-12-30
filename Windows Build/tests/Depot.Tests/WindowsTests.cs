using System.Text;
using Depot.Core;
using static Depot.Tests.Check;

namespace Depot.Tests;

/// Things only a real Windows PC can show. Elsewhere they pass without doing anything.
sealed class WindowsTests : Folder {
    static bool Skip => !OperatingSystem.IsWindows();
    public void RecycleBinReallyKeepsTheFile() {
        if (Skip) return;
        var name = $"depot {Guid.NewGuid():N} é.txt"; var f = Path.Combine(Root, name); File.WriteAllText(f, "keep me " + name); Core.Windows.Recycle(f); Yes(!File.Exists(f));
        var bin = Path.Combine(Path.GetPathRoot(f)!, "$Recycle.Bin", System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value);
        Yes(Directory.EnumerateFiles(bin, "$R*").Any(x => new FileInfo(x).Length < 1000 && File.ReadAllText(x) == "keep me " + name), "it should be in the Recycle Bin");
    }
    public void FileInUseIsNotRecycled() {
        if (Skip) return;
        var f = Path.Combine(Root, "open.txt"); File.WriteAllText(f, "x"); using var hold = new FileStream(f, FileMode.Open, FileAccess.ReadWrite, FileShare.Read); Throws(() => Core.Windows.Recycle(f)); Yes(File.Exists(f));
    }
    public void ManyFilesToTheBin() { if (Skip) return; for (var i = 0; i < 60; i++) File.WriteAllText(Path.Combine(Root, $"f{i}"), "x"); Parallel.For(0, 60, i => Core.Windows.Recycle(Path.Combine(Root, $"f{i}"))); Eq(Directory.GetFiles(Root).Length, 0); }
    public void LongPaths() {
        if (Skip) return;
        var rel = string.Join('/', Enumerable.Repeat("a folder with quite a long name", 12)) + "/file.txt"; var f = Disk.At(Root, rel); Yes(f.Length > 300); Put(f, "x");
        var p = new Project { Name = "L", Source = Root, UseDrive = false }; var s = new Engine(p).Diff(new Manifest(), new()); Eq(s.Changes.Select(c => c.Path), [rel]); Eq(Disk.Hash(f).Length, 64);
    }
    public void SignInIsScrambledOnDisk() { if (Skip) return; var d = Encoding.UTF8.GetBytes("secret sign-in"); var x = Core.Windows.Protect(d); Yes(!Encoding.UTF8.GetString(x).Contains("secret")); Eq(Encoding.UTF8.GetString(Core.Windows.Unprotect(x)), "secret sign-in"); }
    public void ComputerIDStaysTheSame() { var a = Core.Windows.ComputerID(); Eq(a, Core.Windows.ComputerID()); Eq(a.Length, 16); }
    public void SamePathOnBothPCs() {
        var name = "Test " + Guid.NewGuid().ToString("N"); string one = Path.Combine(Root, "one"), two = Path.Combine(Root, "two é"); Put(Path.Combine(one, "a.txt"), "1"); Put(Path.Combine(two, "a.txt"), "2");
        try {
            var link = Core.Windows.Link(name, one); if (!Skip) Eq(link, $@"C:\Depot\{name}"); Eq(Get(Path.Combine(link, "a.txt")), "1"); Yes(Core.Windows.IsLinked(name, one)); Core.Windows.Link(name, one);
            Core.Windows.Link(name, two); Eq(Get(Path.Combine(link, "a.txt")), "2", "it follows the project folder");
            Eq(new Engine(new Project { Name = name, Source = Root, UseDrive = false }).Diff(new Manifest(), new()).Changes.Count, 2);
            Core.Windows.Unlink(name); Yes(!Directory.Exists(link)); Eq(Get(Path.Combine(two, "a.txt")), "2", "the files stay");
            Directory.CreateDirectory(link); Throws(() => Core.Windows.Link(name, one)); Core.Windows.Unlink(name); Yes(Directory.Exists(link), "a real folder is never touched"); Directory.Delete(link);
        } finally { Core.Windows.Unlink(name); }
    }
    public void LinkInsideAProjectIsSkipped() {
        if (Skip) return;
        Put(Path.Combine(Root, "p", "a.txt"), "1"); Put(Path.Combine(Root, "other", "b.txt"), "1"); var r = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd", $"/c mklink /J \"{Path.Combine(Root, "p", "j")}\" \"{Path.Combine(Root, "other")}\"") { RedirectStandardOutput = true })!; r.WaitForExit();
        Eq(new Engine(new Project { Name = "x", Source = Path.Combine(Root, "p"), UseDrive = false }).Diff(new Manifest(), new()).Changes.Select(c => c.Path), ["a.txt"]); Directory.Delete(Path.Combine(Root, "p", "j"));
    }
    public void Previews() {
        if (Skip) return;
        var i = Core.Windows.Icon("a.txt"); Yes(i is { Width: >= 16 } && i.Data.Any(b => b != 0));
        // A small red picture.
        var bmp = new byte[54 + 64 * 64 * 4]; using (var w = new BinaryWriter(new MemoryStream(bmp))) { w.Write((byte)'B'); w.Write((byte)'M'); w.Write(bmp.Length); w.Write(0); w.Write(54); w.Write(40); w.Write(64); w.Write(64); w.Write((short)1); w.Write((short)32); w.Write(new byte[24]); for (var k = 0; k < 4096; k++) w.Write(0xFFFF0000u); }
        var f = Path.Combine(Root, "red.bmp"); File.WriteAllBytes(f, bmp); var t = Core.Windows.Thumbnail(f, 64); Yes(t != null, "no preview"); var mid = (t!.Height / 2 * t.Width + t.Width / 2) * 4; Yes(t.Data[mid + 2] > 200 && t.Data[mid] < 60, "it should be red");
        File.WriteAllText(Path.Combine(Root, "x.unknownkind"), "x"); Eq(Core.Windows.Thumbnail(Path.Combine(Root, "x.unknownkind"), 64), null);
    }
    public void StaysAwake() { using var a = Core.Windows.StayAwake("test"); }
}
