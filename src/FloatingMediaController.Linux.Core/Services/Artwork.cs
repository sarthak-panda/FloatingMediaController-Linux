using FloatingMediaController.Infrastructure;

namespace FloatingMediaController.Services;

/// <summary>
/// Loads the artwork an MPRIS player points to (mpris:artUrl) as image bytes, like GSMTC's thumbnail on Windows.
/// <para>
/// file:// is allowed here, and only here: players such as Spotify, Rhythmbox and VLC cache cover art in local
/// files. Artwork URLs from the browser extension keep the shared code's rule that rejects file: URLs. Whatever
/// the source, only real images (by their first bytes) of at most <see cref="MaxBytes"/> are returned.
/// </para>
/// </summary>
internal static class Artwork
{
    public const int MaxBytes = 8 * 1024 * 1024;

    private static readonly HttpClient Http = new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
    {
        Timeout = TimeSpan.FromSeconds(10),
    };

    private static readonly object Gate = new();
    private static readonly Dictionary<string, byte[]?> Cache = new(StringComparer.Ordinal);
    private static readonly Queue<string> CacheOrder = new();

    static Artwork()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("FloatingMediaController/1 (Linux)");
    }

    public static async Task<byte[]?> LoadAsync(string? url, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        lock (Gate)
        {
            if (Cache.TryGetValue(url, out var cached))
                return cached;
        }

        byte[]? bytes = null;
        try
        {
            bytes = await FetchAsync(url, ct).ConfigureAwait(false);
            if (bytes is not null && !IsImage(bytes))
                bytes = null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Log.Info($"Artwork not loaded ({Describe(url)}): {ex.GetType().Name}: {ex.Message}");
        }

        lock (Gate)
        {
            if (!Cache.ContainsKey(url))
            {
                Cache[url] = bytes;
                CacheOrder.Enqueue(url);
                while (CacheOrder.Count > 32)
                    Cache.Remove(CacheOrder.Dequeue());
            }
        }

        return bytes;
    }

    private static async Task<byte[]?> FetchAsync(string url, CancellationToken ct)
    {
        if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = url.IndexOf(',');
            if (comma < 0 || !url.AsSpan(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase) ||
                (url.Length - comma) / 4 * 3 > MaxBytes)
                return null;
            return Convert.FromBase64String(url[(comma + 1)..]);
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return null;

        if (uri.IsFile)
        {
            var path = uri.LocalPath;
            if (!Interop.LibC.IsRegularFile(path, out var size) || size > MaxBytes)
                return null; // not devices or FIFOs: reading those could block or never end
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, useAsync: true);
            return await ReadBoundedAsync(file, ct).ConfigureAwait(false);
        }

        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            return null;

        using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxBytes)
            return null;
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await ReadBoundedAsync(stream, ct).ConfigureAwait(false);
    }

    /// <summary>The whole stream, or null past <see cref="MaxBytes"/> (whatever its declared length).</summary>
    private static async Task<byte[]?> ReadBoundedAsync(Stream stream, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxBytes)
                return null;
            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    /// <summary>PNG, JPEG, GIF, WebP or BMP, by their signatures.</summary>
    internal static bool IsImage(ReadOnlySpan<byte> b) =>
        b.Length > 12 && (
            b[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }) ||
            b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF ||
            b[..4].SequenceEqual("GIF8"u8) ||
            b[..4].SequenceEqual("RIFF"u8) && b[8..12].SequenceEqual("WEBP"u8) ||
            b[..2].SequenceEqual("BM"u8));

    /// <summary>For the log: the scheme and host only, never a path or a query.</summary>
    private static string Describe(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) ? (u.IsFile ? "file" : $"{u.Scheme}://{u.Host}") : "invalid URL";
}
