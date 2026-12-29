using System.IO;
using System.Net.Http;
using System.Windows.Media.Imaging;

namespace XboxArtSync.Gui.Infrastructure;

/// <summary>Decodes images off the UI thread into frozen bitmaps.</summary>
internal static class ImageLoader
{
    private const long MaximumBytes = 25 * 1024 * 1024;

    public static Task<BitmapSource> FromFileAsync(string path, int decodeWidth, CancellationToken ct) =>
        Task.Run<BitmapSource>(async () => Decode(await File.ReadAllBytesAsync(path, ct), decodeWidth), ct);

    public static async Task<BitmapSource> FromUrlAsync(HttpClient http, string url, int decodeWidth, CancellationToken ct)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaximumBytes)
            throw new InvalidDataException("Preview image is larger than 25 MiB.");

        await using var input = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await input.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > MaximumBytes)
                throw new InvalidDataException("Preview image is larger than 25 MiB.");
            buffer.Write(chunk, 0, read);
        }
        var bytes = buffer.ToArray();
        return await Task.Run(() => Decode(bytes, decodeWidth), ct);
    }

    private static BitmapImage Decode(byte[] bytes, int decodeWidth)
    {
        using var stream = new MemoryStream(bytes);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.DecodePixelWidth = decodeWidth;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }
}
