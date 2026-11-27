using System.Collections.Concurrent;
using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media.Imaging;

namespace LuaToolsGui.Converters;

/// <summary>
/// Turns an http(s) image URL into a bitmap for <c>Image.Source</c>.
/// </summary>
/// <remarks>
/// WPF's <c>ImagePathToSourceConverter</c> relies on <c>BitmapImage(Uri)</c> fetching URLs itself, which
/// Avalonia does not do — binding a string to <c>Source</c> here just logs a type-conversion error and
/// renders nothing. This is the Avalonia equivalent: fetch, decode, cache per URL (including failures,
/// so a dead CDN is not retried on every layout pass).
///
/// <para>Deliberately synchronous: a converter cannot await, and returning null and updating later would
/// never re-run the binding. Only small shop capsules go through this (search hits, featured strips), so
/// the cost is one short request per unique URL, then a dictionary hit.</para>
/// </remarks>
public sealed class UrlImageConverter : IValueConverter
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };
    private static readonly ConcurrentDictionary<string, Bitmap?> Cache = new(StringComparer.Ordinal);

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string url || url.Length == 0) return null;
        if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return null;

        if (Cache.TryGetValue(url, out var cached)) return cached;
        Bitmap? bitmap = null;
        try
        {
            byte[] bytes = Http.GetByteArrayAsync(url).GetAwaiter().GetResult();
            using var ms = new MemoryStream(bytes);
            bitmap = new Bitmap(ms);
        }
        catch { /* offline / 404 / not an image: the tile just shows no picture */ }
        Cache[url] = bitmap;
        return bitmap;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// Turns a cover reference into a bitmap. View models hand out either a cached local file path or an
/// http(s) URL; Avalonia cannot convert either string to <c>IImage</c> itself, so both cases are handled
/// here (decoded once per distinct source and cached, failures included).
/// </summary>
public sealed class CoverImageConverter : IValueConverter
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };
    private static readonly ConcurrentDictionary<string, Bitmap?> Cache = new(StringComparer.Ordinal);

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        // Manage/Home/Builds tiles carry an already-decoded bitmap (LuaTileViewModel.Cover is object),
        // while Fixes carries a path. Pass bitmaps straight through instead of dropping them.
        if (value is Avalonia.Media.IImage image) return image;
        if (value is not string source || source.Length == 0) return null;
        if (Cache.TryGetValue(source, out var cached)) return cached;

        Bitmap? bitmap = null;
        try
        {
            if (source.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                byte[] bytes = Http.GetByteArrayAsync(source).GetAwaiter().GetResult();
                using var ms = new MemoryStream(bytes);
                bitmap = new Bitmap(ms);
            }
            else if (File.Exists(source))
            {
                bitmap = new Bitmap(source);
            }
        }
        catch { /* offline / missing / not an image: the tile just shows no picture */ }

        Cache[source] = bitmap;
        return bitmap;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

