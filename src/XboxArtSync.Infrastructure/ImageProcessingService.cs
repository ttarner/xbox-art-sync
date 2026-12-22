using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Processing;
using XboxArtSync.Core;

namespace XboxArtSync.Infrastructure;

public sealed class ImageProcessingService(HttpClient http) : IImageProcessingService
{
    public async Task ProcessDownloadAsync(string url, string destination, ToolConfiguration configuration, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidDataException("Artwork URL must be an absolute HTTPS URL.");
        using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > configuration.MaximumDownloadBytes)
            throw new InvalidDataException("Artwork download exceeds the configured size limit.");
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (mediaType is not null && !mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Artwork response is not an image ({mediaType}).");
        await using var limited = new LimitedReadStream(await response.Content.ReadAsStreamAsync(cancellationToken), configuration.MaximumDownloadBytes);
        using var image = await Image.LoadAsync(limited, cancellationToken);
        if ((long)image.Width * image.Height > configuration.MaximumPixelCount) throw new InvalidDataException("Decoded artwork exceeds the pixel limit.");
        // Blur only needs the image to fit one side of the target; the backdrop covers the rest.
        var tooSmall = configuration.FitMode == FitMode.Blur
            ? image.Width < configuration.TargetWidth && image.Height < configuration.TargetHeight
            : image.Width < configuration.TargetWidth || image.Height < configuration.TargetHeight;
        if (!configuration.AllowUpscale && tooSmall)
            throw new InvalidDataException("Artwork is smaller than the target and upscaling is disabled.");
        image.Mutate(x => x.AutoOrient());
        if (configuration.FitMode == FitMode.Blur)
        {
            using var composed = ComposeWithBlurredBackdrop(image, configuration.TargetWidth, configuration.TargetHeight);
            await SaveAndValidateAsync(composed, destination, cancellationToken);
            return;
        }
        if (configuration.FitMode != FitMode.None)
        {
            var mode = configuration.FitMode switch
            {
                FitMode.Contain => ResizeMode.Pad,
                FitMode.Crop => ResizeMode.Crop,
                _ => ResizeMode.Crop
            };
            xResize(image, configuration.TargetWidth, configuration.TargetHeight, mode);
        }
        await SaveAndValidateAsync(image, destination, cancellationToken);
    }

    private static async Task SaveAndValidateAsync(Image image, string destination, CancellationToken cancellationToken)
    {
        await image.SaveAsPngAsync(destination, new PngEncoder { CompressionLevel = PngCompressionLevel.BestCompression }, cancellationToken);
        var check = await Image.IdentifyAsync(destination, cancellationToken) ?? throw new InvalidDataException("Processed PNG validation failed.");
        if (check.Metadata.DecodedImageFormat?.Name != "PNG") throw new InvalidDataException("Processed output is not PNG.");
    }

    /// <summary>
    /// Fits the whole image inside the target (nothing is cropped) and fills the remaining space with a darkened,
    /// blurred copy of the same image scaled to cover the target. An image that already has the target's aspect
    /// ratio simply fills the canvas.
    /// </summary>
    public static Image ComposeWithBlurredBackdrop(Image source, int width, int height)
    {
        var canvas = source.Clone(x => x
            .Resize(new ResizeOptions { Size = new(width, height), Mode = ResizeMode.Crop, Position = AnchorPositionMode.Center })
            .GaussianBlur(Math.Max(width, height) / 25f)
            .Brightness(0.6f));
        using var foreground = source.Clone(x => x
            .Resize(new ResizeOptions { Size = new(width, height), Mode = ResizeMode.Max }));
        var position = new Point((width - foreground.Width) / 2, (height - foreground.Height) / 2);
        canvas.Mutate(x => x.DrawImage(foreground, position, 1f));
        return canvas;
    }

    private static void xResize(Image image, int width, int height, ResizeMode mode) =>
        image.Mutate(x => x.Resize(new ResizeOptions { Size = new(width, height), Mode = mode, Position = AnchorPositionMode.Center }));

    public async Task<(int Width, int Height)> IdentifyAsync(string path, CancellationToken cancellationToken)
    {
        var info = await Image.IdentifyAsync(path, cancellationToken) ?? throw new InvalidDataException("File is not a supported image.");
        return (info.Width, info.Height);
    }

    private sealed class LimitedReadStream(Stream inner, long limit) : Stream
    {
        private long _read;
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException(); public override long Position { get => _read; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) { var n = inner.Read(buffer, offset, Clamp(count)); Count(n); return n; }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) { var n = await inner.ReadAsync(buffer[..Clamp(buffer.Length)], ct); Count(n); return n; }
        private int Clamp(int count) => (int)Math.Min(count, Math.Max(0, limit - _read + 1));
        private void Count(int n) { _read += n; if (_read > limit) throw new InvalidDataException("Artwork download exceeds the configured size limit."); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
        public override async ValueTask DisposeAsync() { await inner.DisposeAsync(); await base.DisposeAsync(); GC.SuppressFinalize(this); }
    }
}
