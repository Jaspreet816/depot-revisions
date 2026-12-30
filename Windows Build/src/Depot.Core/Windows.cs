using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Depot.Core;

/// A picture as rows of blue, green, red, alpha.
public sealed record Pixels(int Width, int Height, byte[] Data);

/// Everything that is particular to Windows. On a Mac, where Depot is written and tried out, simple stand-ins are used.
public static class Windows {
    // MARK: Recycle Bin

    static readonly Lazy<Sta> binner = new(() => new("Recycle Bin", 1)), painter = new(() => new("Previews", 3));

    /// Moves a file to the Recycle Bin. If the bin can't hold it, nothing happens to the file and this fails.
    public static void Recycle(string file) {
        if (!File.Exists(file)) return;
        if (!OperatingSystem.IsWindows()) { MacTrash(file); return; }
        if (!BinHolds(file)) throw DepotError.NoBin;
        binner.Value.Run(() => { RecycleNow(Path.GetFullPath(file)); return 0; });
        if (File.Exists(file)) throw DepotError.NoBin;
    }
    static void MacTrash(string file) {
        var bin = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".Trash");
        File.Move(file, Disk.Free(Path.Combine(bin, Path.GetFileName(file))));
    }
    /// Windows deletes a file for good when it is bigger than the bin, or when the bin is switched off. This finds that out first.
    static bool BinHolds(string file) {
        try {
            var root = Path.GetPathRoot(Path.GetFullPath(file))!;
            if (root.StartsWith(@"\\") || new DriveInfo(root).DriveType != DriveType.Fixed) return false;
            using var top = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket");
            using var policy = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer");
            if (policy?.GetValue("NoRecycleFiles") is int and not 0) return false;
            var name = new StringBuilder(64); if (!GetVolumeNameForVolumeMountPoint(root, name, name.Capacity)) return true;
            var id = name.ToString(); var a = id.IndexOf('{'); var b = id.IndexOf('}'); if (a < 0 || b < a) return true;
            using var volume = top?.OpenSubKey(@"Volume\" + id[a..(b + 1)]);
            if (volume?.GetValue("NukeOnDelete") is int and not 0) return false;
            return volume?.GetValue("MaxCapacity") is not int mb || new FileInfo(file).Length < (uint)mb * 1048576L;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException) { return true; }
    }
    static void RecycleNow(string file) {
        var op = (IFileOperation)new FileOperation(); var watch = new BinWatch(); object? item = null;
        try {
            // Quiet, undoable, recycle or fail, and ask before anything is deleted for good.
            op.SetOperationFlags(0x4 | 0x10 | 0x40 | 0x200 | 0x400 | 0x4000 | 0x80000 | 0x100000);
            var id = typeof(IShellItem).GUID; Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(file, 0, ref id, out item));
            op.DeleteItem((IShellItem)item!, watch);
            var hr = op.PerformOperations();
            if (watch.Refused) throw DepotError.NoBin;
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);
            if (watch.Result < 0) Marshal.ThrowExceptionForHR(watch.Result);
            op.GetAnyOperationsAborted(out var aborted); if (aborted) throw DepotError.NoBin;
        } catch (COMException e) when ((e.HResult & 0xFFFF) is 32 or 33) { throw new IOException(e.Message, e.HResult); }
        finally { if (item != null) Marshal.FinalReleaseComObject(item); Marshal.FinalReleaseComObject(op); }
    }

    // MARK: Previews

    /// The picture Explorer shows for a file, or nothing when it only has an icon.
    public static Pixels? Thumbnail(string file, int size, bool icon = false) {
        if (!OperatingSystem.IsWindows()) return null;
        return painter.Value.Run(() => {
            var id = typeof(IShellItemImageFactory).GUID;
            if (SHCreateItemFromParsingName(Path.GetFullPath(file), 0, ref id, out var o) < 0) return null;
            nint bmp = 0;
            try { return ((IShellItemImageFactory)o!).GetImage(new SIZE { cx = size, cy = size }, icon ? 0x4 : 0x8, out bmp) < 0 ? null : Pixels(bmp); }
            finally { if (bmp != 0) DeleteObject(bmp); Marshal.FinalReleaseComObject(o!); }
        });
    }
    /// The icon Windows uses for a kind of file. The file itself doesn't have to exist.
    public static Pixels? Icon(string name) {
        if (!OperatingSystem.IsWindows()) return null;
        return painter.Value.Run(() => {
            var info = new SHFILEINFO();
            if (SHGetFileInfo("x" + Path.GetExtension(name), 0x80, ref info, Marshal.SizeOf<SHFILEINFO>(), 0x100 | 0x10) == 0 || info.hIcon == 0) return null;
            try {
                if (!GetIconInfo(info.hIcon, out var i)) return null;
                try { return i.hbmColor == 0 ? null : Pixels(i.hbmColor); } finally { DeleteObject(i.hbmColor); DeleteObject(i.hbmMask); }
            } finally { DestroyIcon(info.hIcon); }
        });
    }
    static Pixels? Pixels(nint bmp) {
        if (GetObject(bmp, Marshal.SizeOf<BITMAP>(), out var b) == 0 || b.bmWidth <= 0) return null;
        int w = b.bmWidth, h = Math.Abs(b.bmHeight); var d = new byte[w * h * 4];
        var head = new BITMAPINFOHEADER { biSize = 40, biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
        var dc = GetDC(0); try { if (GetDIBits(dc, bmp, 0, (uint)h, d, ref head, 0) == 0) return null; } finally { ReleaseDC(0, dc); }
        var clear = true; for (var i = 3; i < d.Length && clear; i += 4) clear = d[i] == 0;
        if (clear) for (var i = 3; i < d.Length; i += 4) d[i] = 255;   // pictures without transparency leave this empty
        return new(w, h, d);
    }

    // MARK: Keeping the sign-in safe

    /// Only this Windows user on this PC can open it again.
    public static byte[] Protect(byte[] d) => OperatingSystem.IsWindows() ? Crypt(d, true) : d;
    public static byte[] Unprotect(byte[] d) => OperatingSystem.IsWindows() ? Crypt(d, false) : d;
    static byte[] Crypt(byte[] d, bool lockIt) {
        var a = new BLOB { size = d.Length, data = Marshal.AllocHGlobal(Math.Max(1, d.Length)) }; BLOB b = default;
        try {
            Marshal.Copy(d, 0, a.data, d.Length);
            if (!(lockIt ? CryptProtectData(ref a, "Depot", 0, 0, 0, 1, out b) : CryptUnprotectData(ref a, 0, 0, 0, 0, 1, out b))) throw new CryptographicException(Marshal.GetLastWin32Error());
            var r = new byte[b.size]; Marshal.Copy(b.data, r, 0, b.size); return r;
        } finally { Marshal.FreeHGlobal(a.data); if (b.data != 0) LocalFree(b.data); }
    }

    // MARK: This PC

    /// The same for this computer and user every time, and different on a copy of its files.
    public static string ComputerID() {
        var s = Environment.MachineName;
        if (OperatingSystem.IsWindows()) {
            var guid = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Cryptography", "MachineGuid", null) as string;
            // Disks copied from one PC to another share the first number, but not this one.
            var board = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\HardwareConfig", "LastConfig", null) as string;
            if (guid != null) s = guid + "|" + board;
        }
        return Disk.Hex(SHA256.HashData(Encoding.UTF8.GetBytes($"depot|{s}|{Environment.UserName}")).AsSpan(0, 8));
    }

    /// Keeps the PC from going to sleep until disposed. The screen may still turn off.
    public static IDisposable StayAwake(string why) {
        if (!OperatingSystem.IsWindows()) return new Done(() => { });
        var c = new REASON_CONTEXT { Version = 0, Flags = 1, Reason = why }; var h = PowerCreateRequest(ref c);
        if (h is 0 or -1) return new Done(() => { });
        PowerSetRequest(h, 1);
        return new Done(() => { PowerClearRequest(h, 1); CloseHandle(h); });
    }
    sealed class Done(Action f) : IDisposable { Action? f = f; public void Dispose() => Interlocked.Exchange(ref f, null)?.Invoke(); }

    public static void OpenFile(string file) => Launch(OperatingSystem.IsWindows() ? new(file) { UseShellExecute = true } : new("open", [file]));
    public static void Show(string file) => Launch(OperatingSystem.IsWindows() ? new("explorer.exe") { Arguments = $"/select,\"{file.Replace('/', '\\')}\"" } : new("open", ["-R", file]));
    static void Launch(ProcessStartInfo i) { using var p = Process.Start(i); }

    // MARK: The same path on every PC

    /// Usually C:\Depot, which exists on every PC whatever other drives it has.
    public static string LinkRoot = OperatingSystem.IsWindows() ? Path.Combine(Path.GetPathRoot(Environment.SystemDirectory)!, "Depot") : Path.Combine(Path.GetTempPath(), "Depot-links");
    public static string LinkFor(string project) => Path.Combine(LinkRoot, project);
    static string? Target(string link) => new DirectoryInfo(link) is { Exists: true } d ? d.LinkTarget : null;
    static bool Same(string a, string b) => string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);
    public static bool IsLinked(string project, string folder) => Target(LinkFor(project)) is { } t && Same(t, folder);
    /// Makes C:\Depot\<project> lead to the project folder. Files aren't copied or moved.
    public static string Link(string project, string folder) {
        var link = LinkFor(project);
        if (IsLinked(project, folder) || Same(link, folder)) return link;
        if (!Disk.CanStore(project)) throw DepotError.BadName;
        if (Target(link) == null && (File.Exists(link) || Directory.Exists(link))) throw new DepotError("linkTaken", $"“{link}” already exists and isn’t a Depot link. Rename or move it first.");
        if (Path.GetFullPath(folder).StartsWith(@"\\")) throw new DepotError("linkNetwork", "This only works for folders on a drive in or plugged into this PC, not on the network.");
        Unlink(project);
        Directory.CreateDirectory(LinkRoot);
        if (!OperatingSystem.IsWindows()) Directory.CreateSymbolicLink(link, folder);
        else { Directory.CreateDirectory(link); try { Junction(link, Path.GetFullPath(folder)); } catch { Directory.Delete(link, false); throw; } }
        return link;
    }
    /// Takes away only the link, never what it leads to.
    public static void Unlink(string project) { var l = LinkFor(project); if (Target(l) != null) Directory.Delete(l, false); }
    static void Junction(string link, string folder) {
        folder = Path.TrimEndingDirectorySeparator(folder); if (folder.EndsWith(':')) folder += "\\";
        byte[] real = Encoding.Unicode.GetBytes(@"\??\" + folder), show = Encoding.Unicode.GetBytes(folder);
        using var m = new MemoryStream(); using var w = new BinaryWriter(m);
        w.Write(0xA0000003u); w.Write((ushort)(8 + real.Length + 2 + show.Length + 2)); w.Write((ushort)0);
        w.Write((ushort)0); w.Write((ushort)real.Length); w.Write((ushort)(real.Length + 2)); w.Write((ushort)show.Length);
        w.Write(real); w.Write((ushort)0); w.Write(show); w.Write((ushort)0); w.Flush();
        using var h = CreateFile(link, 0x40000000, 7, 0, 3, 0x02000000 | 0x00200000, 0);
        if (h.IsInvalid) throw new Win32Exception();
        var d = m.ToArray(); if (!DeviceIoControl(h, 0x900A4, d, d.Length, 0, 0, out _, 0)) throw new Win32Exception();
    }

    // MARK: Windows' own functions

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool GetVolumeNameForVolumeMountPoint(string mount, StringBuilder name, int size);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] static extern SafeFileHandle CreateFile(string name, uint access, uint share, nint security, uint how, uint flags, nint template);
    [DllImport("kernel32", SetLastError = true)] static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] input, int size, nint output, int outSize, out int got, nint overlapped);
    [DllImport("kernel32")] static extern bool CloseHandle(nint h);
    [DllImport("kernel32")] static extern nint LocalFree(nint p);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct REASON_CONTEXT { public uint Version, Flags; [MarshalAs(UnmanagedType.LPWStr)] public string Reason; nint pad1, pad2; }
    [DllImport("kernel32", SetLastError = true)] static extern nint PowerCreateRequest(ref REASON_CONTEXT c);
    [DllImport("kernel32")] static extern bool PowerSetRequest(nint h, int type);
    [DllImport("kernel32")] static extern bool PowerClearRequest(nint h, int type);
    [StructLayout(LayoutKind.Sequential)] struct BLOB { public int size; public nint data; }
    [DllImport("crypt32", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CryptProtectData(ref BLOB i, string? about, nint a, nint b, nint c, int flags, out BLOB o);
    [DllImport("crypt32", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CryptUnprotectData(ref BLOB i, nint about, nint a, nint b, nint c, int flags, out BLOB o);
    [DllImport("shell32", CharSet = CharSet.Unicode)] static extern int SHCreateItemFromParsingName(string path, nint ctx, ref Guid id, [MarshalAs(UnmanagedType.IUnknown)] out object? item);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct SHFILEINFO { public nint hIcon; public int iIcon; public uint attributes; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string display; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string type; }
    [DllImport("shell32", CharSet = CharSet.Unicode)] static extern nint SHGetFileInfo(string path, uint attributes, ref SHFILEINFO info, int size, uint flags);
    [StructLayout(LayoutKind.Sequential)] struct ICONINFO { public bool fIcon; public int x, y; public nint hbmMask, hbmColor; }
    [DllImport("user32")] static extern bool GetIconInfo(nint icon, out ICONINFO i);
    [DllImport("user32")] static extern bool DestroyIcon(nint icon);
    [DllImport("user32")] static extern nint GetDC(nint w);
    [DllImport("user32")] static extern int ReleaseDC(nint w, nint dc);
    [DllImport("gdi32")] static extern bool DeleteObject(nint o);
    [StructLayout(LayoutKind.Sequential)] struct BITMAP { public int bmType, bmWidth, bmHeight, bmWidthBytes; public ushort bmPlanes, bmBitsPixel; public nint bmBits; }
    [DllImport("gdi32", EntryPoint = "GetObjectW")] static extern int GetObject(nint o, int size, out BITMAP b);
    [StructLayout(LayoutKind.Sequential)] struct BITMAPINFOHEADER { public int biSize, biWidth, biHeight; public ushort biPlanes, biBitCount; public int biCompression, biSizeImage, biX, biY, biUsed, biImportant; int color; }
    [DllImport("gdi32")] static extern int GetDIBits(nint dc, nint bmp, uint start, uint lines, byte[] bits, ref BITMAPINFOHEADER info, uint usage);
    [StructLayout(LayoutKind.Sequential)] struct SIZE { public int cx, cy; }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] interface IShellItem { }
    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] interface IShellItemImageFactory { [PreserveSig] int GetImage(SIZE size, int flags, out nint bmp); }
    [ComImport, Guid("3ad05575-8857-4850-9277-11b85bdb8e09")] class FileOperation { }
    [ComImport, Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IFileOperation {
        void Advise(IWatch w, out uint cookie); void Unadvise(uint cookie); void SetOperationFlags(uint flags); void SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string m);
        void SetProgressDialog(nint d); void SetProperties(nint p); void SetOwnerWindow(nint w); void ApplyPropertiesToItem(IShellItem i); void ApplyPropertiesToItems(nint i);
        void RenameItem(IShellItem i, [MarshalAs(UnmanagedType.LPWStr)] string n, IWatch? w); void RenameItems(nint i, [MarshalAs(UnmanagedType.LPWStr)] string n);
        void MoveItem(IShellItem i, IShellItem to, [MarshalAs(UnmanagedType.LPWStr)] string? n, IWatch? w); void MoveItems(nint i, IShellItem to);
        void CopyItem(IShellItem i, IShellItem to, [MarshalAs(UnmanagedType.LPWStr)] string? n, IWatch? w); void CopyItems(nint i, IShellItem to);
        void DeleteItem(IShellItem i, IWatch? w); void DeleteItems(nint i);
        void NewItem(IShellItem to, uint attributes, [MarshalAs(UnmanagedType.LPWStr)] string n, [MarshalAs(UnmanagedType.LPWStr)] string? t, IWatch? w);
        [PreserveSig] int PerformOperations(); void GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }
    [ComImport, Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IWatch {
        [PreserveSig] int StartOperations(); [PreserveSig] int FinishOperations(int hr);
        [PreserveSig] int PreRenameItem(uint f, nint i, nint n); [PreserveSig] int PostRenameItem(uint f, nint i, nint n, int hr, nint made);
        [PreserveSig] int PreMoveItem(uint f, nint i, nint to, nint n); [PreserveSig] int PostMoveItem(uint f, nint i, nint to, nint n, int hr, nint made);
        [PreserveSig] int PreCopyItem(uint f, nint i, nint to, nint n); [PreserveSig] int PostCopyItem(uint f, nint i, nint to, nint n, int hr, nint made);
        [PreserveSig] int PreDeleteItem(uint f, nint i); [PreserveSig] int PostDeleteItem(uint f, nint i, int hr, nint made);
        [PreserveSig] int PreNewItem(uint f, nint to, nint n); [PreserveSig] int PostNewItem(uint f, nint to, nint n, nint t, uint a, int hr, nint made);
        [PreserveSig] int UpdateProgress(uint total, uint done); [PreserveSig] int ResetTimer(); [PreserveSig] int PauseTimer(); [PreserveSig] int ResumeTimer();
    }
    sealed class BinWatch : IWatch {
        public bool Refused; public int Result;
        public int PreDeleteItem(uint f, nint i) { if ((f & 0x80) != 0) return 0; Refused = true; return unchecked((int)0x80004004); }   // not going to the bin: stop
        public int PostDeleteItem(uint f, nint i, int hr, nint made) { Result = hr; return 0; }
        public int StartOperations() => 0; public int FinishOperations(int hr) => 0;
        public int PreRenameItem(uint f, nint i, nint n) => 0; public int PostRenameItem(uint f, nint i, nint n, int hr, nint made) => 0;
        public int PreMoveItem(uint f, nint i, nint to, nint n) => 0; public int PostMoveItem(uint f, nint i, nint to, nint n, int hr, nint made) => 0;
        public int PreCopyItem(uint f, nint i, nint to, nint n) => 0; public int PostCopyItem(uint f, nint i, nint to, nint n, int hr, nint made) => 0;
        public int PreNewItem(uint f, nint to, nint n) => 0; public int PostNewItem(uint f, nint to, nint n, nint t, uint a, int hr, nint made) => 0;
        public int UpdateProgress(uint total, uint done) => 0; public int ResetTimer() => 0; public int PauseTimer() => 0; public int ResumeTimer() => 0;
    }

    /// Explorer's functions only work on threads set up in a certain way. These are kept for them.
    sealed class Sta {
        readonly BlockingCollection<Action> jobs = [];
        public Sta(string name, int count) {
            for (var i = 0; i < count; i++) {
                var t = new Thread(() => { foreach (var j in jobs.GetConsumingEnumerable()) j(); }) { IsBackground = true, Name = name };
                if (OperatingSystem.IsWindows()) t.SetApartmentState(ApartmentState.STA);
                t.Start();
            }
        }
        public T Run<T>(Func<T> f) {
            var r = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            jobs.Add(() => { try { r.SetResult(f()); } catch (Exception e) { r.SetException(e); } });
            return r.Task.GetAwaiter().GetResult();
        }
    }
}
