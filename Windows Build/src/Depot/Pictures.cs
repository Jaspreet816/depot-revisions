using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Depot.Core;
using SkiaSharp;

namespace Depot.App;

/// Previews of files, plus small saved copies so History can show what an old version looked like.
static class Pictures {
    static readonly HashSet<string> images = new(["jpg", "jpeg", "png", "gif", "bmp", "webp", "tif", "tiff", "heic", "heif", "avif", "psd", "exr", "hdr", "tga", "dds", "ico", "cr2", "cr3", "nef", "arw", "dng", "raf", "orf", "rw2", "pef", "srw", "3fr", "iiq"], StringComparer.OrdinalIgnoreCase),
        plain = new(["txt", "md", "py", "js", "ts", "json", "xml", "html", "css", "csv", "log", "ini", "cfg", "yml", "yaml", "sh", "bat", "ps1", "c", "h", "cpp", "cs", "swift", "xmp", "srt", "zip", "rar", "7z", "gz", "tar", "bz2", "xz", "lrcat", "db"], StringComparer.OrdinalIgnoreCase);
    static string Kind(string path) => Path.GetExtension(path).TrimStart('.');
    public static bool IsImage(string path) => images.Contains(Kind(path));
    public static bool IsVisual(string path) => !plain.Contains(Kind(path));

    static SKBitmap? Read(string file, int size) {
        if (!IsVisual(file) || !File.Exists(file)) return null;
        try {
            if (Core.Windows.Thumbnail(file, size) is { } p) { var b = new SKBitmap(new(p.Width, p.Height, SKColorType.Bgra8888, SKAlphaType.Premul)); System.Runtime.InteropServices.Marshal.Copy(p.Data, 0, b.GetPixels(), p.Data.Length); return b; }
            if (Kind(file).ToLowerInvariant() is not ("jpg" or "jpeg" or "png" or "gif" or "bmp" or "webp" or "ico")) return null;
            using var s = Disk.Open(file); using var c = SKCodec.Create(s); if (c == null) return null;
            var k = Math.Min(1f, size / (float)Math.Max(c.Info.Width, c.Info.Height)); var near = c.GetScaledDimensions(k); using var big = new SKBitmap(new(near.Width, near.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
            if (c.GetPixels(big.Info, big.GetPixels()) is not (SKCodecResult.Success or SKCodecResult.IncompleteInput)) return null;
            using var right = Turned(big, c.EncodedOrigin);
            return right.Resize(new SKImageInfo(Math.Max(1, (int)(c.Info.Width * k) is var w && right.Width == near.Width ? w : (int)(c.Info.Height * k)), Math.Max(1, right.Width == near.Width ? (int)(c.Info.Height * k) : (int)(c.Info.Width * k)), SKColorType.Bgra8888, SKAlphaType.Premul), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or ArgumentException) { return null; }
    }
    /// Phones and cameras save the picture sideways, with a note about which way is up.
    static SKBitmap Turned(SKBitmap b, SKEncodedOrigin o) {
        var turn = o switch { SKEncodedOrigin.RightTop => 90, SKEncodedOrigin.BottomRight => 180, SKEncodedOrigin.LeftBottom => 270, _ => 0 }; if (turn == 0) return b.Copy();
        var r = new SKBitmap(turn == 180 ? b.Width : b.Height, turn == 180 ? b.Height : b.Width); using var c = new SKCanvas(r); c.Translate(r.Width / 2f, r.Height / 2f); c.RotateDegrees(turn); c.DrawBitmap(b, -b.Width / 2f, -b.Height / 2f); return r;
    }
    static SKBitmap? Decode(string file) { using var c = SKCodec.Create(file); return c == null ? null : SKBitmap.Decode(c, new SKImageInfo(c.Info.Width, c.Info.Height, SKColorType.Bgra8888, SKAlphaType.Premul)); }
    static Bitmap Show(SKBitmap b) => new(PixelFormat.Bgra8888, AlphaFormat.Premul, b.GetPixels(), new(b.Width, b.Height), new(96, 96), b.RowBytes);

    // MARK: Pictures on screen

    static readonly Dictionary<string, (Bitmap? Picture, long Used)> kept = []; static readonly HashSet<string> coming = []; static readonly ConcurrentStack<(string Key, Func<Bitmap?> Make, Action Done)> queue = new(); static int busy; static long clock;
    /// The picture if it is ready. Otherwise nothing, and `ready` is called once it is. The newest request goes first, so what is on screen wins.
    public static Bitmap? Get(string? file, string? saved, string stamp, int size, Action ready) {
        var key = $"{file}|{saved}|{stamp}|{size}";
        if (kept.TryGetValue(key, out var k)) { kept[key] = (k.Picture, ++clock); return k.Picture; }
        if (!coming.Add(key)) return null;
        queue.Push((key, () => {
            using var b = (file == null ? null : Read(file, size)) ?? (saved != null && File.Exists(saved) ? Decode(saved) : null); return b == null ? null : Show(b);
        }, ready));
        if (busy < 3) { busy++; Task.Run(Work); }
        return null;
    }
    static void Work() {
        while (queue.TryPop(out var j)) {
            Bitmap? b = null; try { b = j.Make(); } catch (Exception) { }
            Dispatcher.UIThread.Post(() => {
                coming.Remove(j.Key); kept[j.Key] = (b, ++clock);
                if (kept.Count > 900) foreach (var old in kept.OrderBy(k => k.Value.Used).Take(300).Select(k => k.Key).ToList()) kept.Remove(old);
                j.Done();
            });
        }
        Dispatcher.UIThread.Post(() => { busy--; if (!queue.IsEmpty && busy < 3) { busy++; Task.Run(Work); } });
    }
    static readonly Dictionary<string, Bitmap?> icons = [];
    /// Windows' own icon for a kind of file.
    public static Bitmap? Icon(string name) {
        var k = Kind(name).ToLowerInvariant(); if (icons.TryGetValue(k, out var b)) return b;
        try { if (Core.Windows.Icon(name) is { } p) unsafe { fixed (byte* d = p.Data) b = new(PixelFormat.Bgra8888, AlphaFormat.Unpremul, (nint)d, new(p.Width, p.Height), new(96, 96), p.Width * 4); } } catch (Exception) { }
        return icons[k] = b;
    }

    // MARK: Saved copies

    public static string Saved(string folder, string path, int rev) => Path.Combine(folder, $"{Disk.Hex(SHA256.HashData(Encoding.UTF8.GetBytes(path)).AsSpan(0, 12))}-{rev}.jpg");
    public static void Save(IReadOnlyList<(string Path, int Rev)> files, string source, string folder) {
        Directory.CreateDirectory(folder);
        foreach (var (p, rev) in files) {
            using var b = Read(Engine.Where(source, p), 640); if (b == null) continue;
            using var solid = new SKBitmap(b.Width, b.Height, SKColorType.Bgra8888, SKAlphaType.Opaque); using (var c = new SKCanvas(solid)) { c.Clear(new SKColor(0x0E, 0x0E, 0x0E)); c.DrawBitmap(b, 0, 0); }
            using var d = solid.Encode(SKEncodedImageFormat.Jpeg, 80); try { File.WriteAllBytes(Saved(folder, p, rev), d.ToArray()); } catch (IOException) { return; }
        }
    }

    /// Fills the space with the picture, or with the icon for its kind.
    public static void Draw(DrawingContext d, Rect r, Bitmap? b, string name, bool whole) {
        if (b != null) {
            double w = b.Size.Width, h = b.Size.Height, k = whole ? Math.Min(r.Width / w, r.Height / h) : Math.Max(r.Width / w, r.Height / h);
            if (whole) d.DrawImage(b, new(0, 0, w, h), new Rect(r.X + (r.Width - w * k) / 2, r.Y + (r.Height - h * k) / 2, w * k, h * k));
            else using (d.PushClip(new RoundedRect(r, 2))) d.DrawImage(b, new Rect((w - r.Width / k) / 2, (h - r.Height / k) / 2, r.Width / k, r.Height / k), r);
            return;
        }
        var s = whole ? 64 : r.Height; var at = new Rect(r.X + (r.Width - s) / 2, r.Y + (r.Height - s) / 2, s, s);
        if (Icon(name) is { } i) d.DrawImage(i, new(i.Size), at); else Glyph.Draw(d, "page", at.TopLeft, s, Ink.Dim, whole ? 1.6 : 1.1);
    }
}

/// A big picture of one file.
sealed class Preview : Control {
    readonly string name, stamp; readonly string? file, saved;
    public Preview(string name, string? file, string? saved, string stamp = "") { this.name = name; this.file = file; this.saved = saved; this.stamp = stamp; ClipToBounds = true; RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.HighQuality); }
    public override void Render(DrawingContext d) { d.FillRectangle(Ink.Side, new(Bounds.Size)); Pictures.Draw(d, new(Bounds.Size), Pictures.Get(file, saved, stamp, 640, InvalidateVisual), name, true); }
}
