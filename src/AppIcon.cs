using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Latch;

/// <summary>Finds a picture for an app: the one you chose, its program's icon, or an icon file in its folder.</summary>
static class AppIcon
{
    static readonly HashSet<string> Skip = new(StringComparer.OrdinalIgnoreCase) { "node_modules", "venv", "env", "site-packages", "__pycache__", "backups", "data", "logs", "bin", "obj", "target" };

    public static ImageSource? Find(AppEntry a)
    {
        if (a.Picture.Length > 0 && Load(a.Picture) is { } chosen) return chosen;
        if (a.Key.StartsWith("exe:")) return Load(a.Location);
        var folder = Directory.Exists(a.Path) ? a.Path : Path.GetDirectoryName(a.Path);
        return Directory.Exists(folder) ? Candidates(folder).Take(8).Select(Load).FirstOrDefault(i => i is not null) : null;
    }

    /// <summary>The folder itself first, then up to two levels down.</summary>
    static IEnumerable<string> Candidates(string folder)
    {
        List<string> level = [folder];
        for (int depth = 0; depth < 3 && level.Count > 0; depth++)
        {
            var files = level.SelectMany(d => List(d, false)).ToList();
            foreach (var f in files.Where(f => Ext(f) == ".ico")) yield return f;
            if (depth == 0) foreach (var f in files.Where(f => Ext(f) == ".exe")) yield return f;
            foreach (var f in files.Where(f => Ext(f) == ".png" && Name(f) is var n && (n.StartsWith("icon") || n.StartsWith("logo") || n.StartsWith("favicon") || n.StartsWith("apple-touch-icon")))
                                   .OrderByDescending(f => new FileInfo(f).Length)) yield return f;
            level = [.. level.SelectMany(d => List(d, true)).Where(d => !Skip.Contains(Path.GetFileName(d)) && !Path.GetFileName(d).StartsWith('.')).Take(200)];
        }
    }

    static string Ext(string f) => Path.GetExtension(f).ToLowerInvariant();
    static string Name(string f) => Path.GetFileName(f).ToLowerInvariant();
    static string[] List(string d, bool folders)
    {
        try { return folders ? Directory.GetDirectories(d) : Directory.GetFiles(d); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    static ImageSource? Load(string file)
    {
        try
        {
            if (!File.Exists(file)) return null;
            BitmapSource s;
            if (Ext(file) == ".exe")
            {
                using var i = System.Drawing.Icon.ExtractAssociatedIcon(file);
                if (i is null) return null;
                s = Imaging.CreateBitmapSourceFromHIcon(i.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            }
            else
            {
                using var stream = File.OpenRead(file);
                var frames = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames;
                s = frames.Where(f => f.PixelWidth >= 72).MinBy(f => f.PixelWidth) ?? frames.MaxBy(f => f.PixelWidth)!;    // icons hold several sizes
                double scale = 108.0 / Math.Min(s.PixelWidth, s.PixelHeight);
                if (scale < 1) s = new CachedBitmap(new TransformedBitmap(s, new ScaleTransform(scale, scale)), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            }
            s.Freeze();
            return s;
        }
        catch (Exception) { return null; }                      // a missing or odd picture is no reason to fail
    }

    public static bool IsPicture(string file) => Load(file) is not null;
}
