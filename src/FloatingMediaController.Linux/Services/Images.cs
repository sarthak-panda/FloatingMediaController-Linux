using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Svg.Skia;
using FloatingMediaController.Infrastructure;
using FloatingMediaController.Platform;

namespace FloatingMediaController.Services;

/// <summary>
/// Linux counterpart of the main repository's IconService: artwork and favicons from bytes or URLs, and app
/// icons from the icon theme (.desktop Icon=, PNG or SVG). Everything is decoded small, once, and cached.
/// </summary>
internal static class Images
{
    private const int MaxCached = 64;
    private static readonly object Gate = new();
    private static readonly Dictionary<string, IImage?> Cache = new(StringComparer.Ordinal);
    private static readonly Queue<string> Order = new();

    /// <summary>Decodes image bytes (PNG, JPEG, WebP, GIF, BMP, ICO) to at most <paramref name="width"/> pixels wide.</summary>
    public static IImage? FromBytes(byte[]? bytes, int width = 96)
    {
        if (bytes is not { Length: > 0 })
            return null;

        try
        {
            if (LooksLikeSvg(bytes))
            {
                using var svg = new MemoryStream(bytes, writable: false);
                return new SvgImage { Source = SvgSource.LoadFromStream(svg) };
            }

            using var stream = new MemoryStream(bytes, writable: false);
            return Bitmap.DecodeToWidth(stream, width, BitmapInterpolationMode.HighQuality);
        }
        catch (Exception ex)
        {
            Log.Info($"Image not decoded ({bytes.Length} bytes): {ex.GetType().Name}");
            return null;
        }
    }

    /// <summary>An image from a data:, file:// or http(s) URL (artwork, favicons), loaded off the UI thread.</summary>
    public static async Task<IImage?> FromUrlAsync(string? url, int width = 96)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        var key = $"url:{width}:{url}";
        if (TryCached(key, out var cached))
            return cached;

        var bytes = await Artwork.LoadAsync(url).ConfigureAwait(false);
        var image = FromBytes(bytes, width);
        Remember(key, image);
        return image;
    }

    /// <summary>An app's icon: a theme icon name ("vlc", "org.gnome.Rhythmbox3") or an absolute path.</summary>
    public static IImage? FromIconName(string? icon, int size = 32)
    {
        if (string.IsNullOrWhiteSpace(icon))
            return null;

        var key = $"icon:{size}:{icon}";
        if (TryCached(key, out var cached))
            return cached;

        IImage? image = null;
        try
        {
            var path = Path.IsPathRooted(icon) ? icon : IconTheme.Shared.Find(icon, size);
            if (path is not null && (path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".svg", StringComparison.OrdinalIgnoreCase)) &&
                Interop.LibC.IsRegularFile(path, out var length))
            {
                if (length is > 0 and < 4 * 1024 * 1024)
                    image = FromBytes(File.ReadAllBytes(path), size * 2);
            }
        }
        catch (Exception ex)
        {
            Log.Info($"Icon '{icon}' not loaded: {ex.GetType().Name}");
        }

        Remember(key, image);
        return image;
    }

    private static bool LooksLikeSvg(byte[] bytes)
    {
        var head = System.Text.Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, 512)).TrimStart('﻿', ' ', '\t', '\r', '\n');
        return head.StartsWith("<svg", StringComparison.OrdinalIgnoreCase) ||
               (head.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase) && head.Contains("<svg", StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryCached(string key, out IImage? image)
    {
        lock (Gate)
            return Cache.TryGetValue(key, out image);
    }

    private static void Remember(string key, IImage? image)
    {
        lock (Gate)
        {
            if (Cache.ContainsKey(key))
                return;

            Cache[key] = image;
            Order.Enqueue(key);
            while (Order.Count > MaxCached)
                Cache.Remove(Order.Dequeue());
        }
    }
}
