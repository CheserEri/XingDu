using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace XingDu.Shared;

public sealed record WallpaperSnapshot(string Hash, byte[] JpegBytes);

/// <summary>
/// Captures a compact thumbnail of the current Windows desktop wallpaper so it can be used
/// as the device cover shown on other signed-in devices.
/// </summary>
public static class DesktopWallpaperProvider
{
    private const uint SpiGetDesktopWallpaper = 0x0073;
    private static readonly object Gate = new();
    private static string _cachedKey = "";
    private static WallpaperSnapshot? _cached;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, StringBuilder pvParam, uint fWinIni);

    public static WallpaperSnapshot? GetCurrentSnapshot()
    {
        string? path = ResolveWallpaperPath();
        if (string.IsNullOrEmpty(path))
            return null;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= 0)
                return null;
            string key = $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
            lock (Gate)
            {
                if (key == _cachedKey && _cached != null)
                    return _cached;
                byte[]? jpeg = RenderThumbnail(info.FullName);
                if (jpeg == null || jpeg.Length == 0)
                    return null;
                string hash = Convert.ToHexString(SHA256.HashData(jpeg)).ToLowerInvariant()[..24];
                _cached = new WallpaperSnapshot(hash, jpeg);
                _cachedKey = key;
                return _cached;
            }
        }
        catch
        {
            return null;
        }
    }

    public static string? ResolveWallpaperPath()
    {
        var candidates = new List<string>();
        try
        {
            var sb = new StringBuilder(1024);
            if (SystemParametersInfo(SpiGetDesktopWallpaper, (uint)sb.Capacity, sb, 0) && sb.Length > 0)
                candidates.Add(sb.ToString());
        }
        catch
        {
        }
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop");
            if (key?.GetValue("WallPaper") is string regPath && !string.IsNullOrWhiteSpace(regPath))
                candidates.Add(regPath);
        }
        catch
        {
        }

        string themesDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            @"Microsoft\Windows\Themes");
        candidates.Add(Path.Combine(themesDir, "TranscodedWallpaper"));
        try
        {
            string cachedDir = Path.Combine(themesDir, "CachedFiles");
            if (Directory.Exists(cachedDir))
            {
                var newest = Directory.GetFiles(cachedDir)
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .FirstOrDefault();
                if (!string.IsNullOrEmpty(newest))
                    candidates.Add(newest);
            }
        }
        catch
        {
        }

        foreach (string raw in candidates)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string path = raw.Trim().Trim('"');
            if (File.Exists(path))
                return path;
        }
        return null;
    }

    private static byte[]? RenderThumbnail(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var decoder = BitmapDecoder.Create(
            fs,
            BitmapCreateOptions.IgnoreColorProfile | BitmapCreateOptions.PreservePixelFormat,
            BitmapCacheOption.OnLoad);
        if (decoder.Frames.Count == 0)
            return null;

        BitmapSource frame = decoder.Frames[0];
        int pixelWidth = frame.PixelWidth;
        int pixelHeight = frame.PixelHeight;
        if (pixelWidth <= 0 || pixelHeight <= 0)
            return null;

        const double maxWidth = 1920;
        const double maxHeight = 1080;
        const int maxJpegBytes = 1_200_000;
        double scale = Math.Min(1.0, Math.Min(maxWidth / pixelWidth, maxHeight / pixelHeight));
        byte[]? fallback = null;
        // 在服务端上限（1.3MB）内尽量保留高清画质：先按 1080p 输出，超出体积时逐级降低质量/分辨率
        for (int pass = 0; pass < 6; pass++)
        {
            BitmapSource source = frame;
            if (scale < 0.999)
            {
                var scaled = new TransformedBitmap(frame, new ScaleTransform(scale, scale));
                scaled.Freeze();
                source = scaled;
            }
            foreach (int quality in new[] { 90, 82, 74, 66, 58 })
            {
                var encoder = new JpegBitmapEncoder { QualityLevel = quality };
                encoder.Frames.Add(BitmapFrame.Create(source));
                using var ms = new MemoryStream();
                encoder.Save(ms);
                byte[] bytes = ms.ToArray();
                fallback = bytes;
                if (bytes.Length <= maxJpegBytes)
                    return bytes;
            }
            scale = scale < 0.999 ? scale * 0.85 : 0.85;
        }
        return fallback;
    }
}
