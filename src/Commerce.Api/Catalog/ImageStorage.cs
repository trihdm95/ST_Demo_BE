using SkiaSharp;

namespace Commerce.Api.Catalog;

internal sealed class ImageStorage(IConfiguration configuration)
{
    private readonly string directory = configuration["Images:LocalPath"] ?? Path.Combine(Path.GetTempPath(), "commerce-demo-images");
    public long MaxBytes { get; } = Math.Clamp(configuration.GetValue<long>("Images:MaxBytes", 10 * 1024 * 1024), 1024, 25 * 1024 * 1024);
    private readonly long maxPixels = Math.Clamp(configuration.GetValue<long>("Images:MaxInputPixels", 20_000_000), 10_000, 40_000_000);
    private readonly int maxDimension = Math.Clamp(configuration.GetValue("Images:MaxOutputDimension", 1200), 64, 2400);
    private readonly int quality = Math.Clamp(configuration.GetValue("Images:Quality", 82), 20, 100);

    public string PathFor(Guid id) => Path.GetFullPath(Path.Combine(directory, $"{id:N}.webp"));

    public (int Width, int Height)? Write(Guid id, Stream stream)
    {
        using var input = new SKManagedStream(stream, disposeManagedStream: false);
        using var codec = SKCodec.Create(input);
        if (codec is null || codec.EncodedFormat is not (SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Png or SKEncodedImageFormat.Webp)
            || codec.FrameCount > 1) return null;
        var info = codec.Info;
        if (info.Width <= 0 || info.Height <= 0 || (long)info.Width * info.Height > maxPixels) return null;
        using var bitmap = new SKBitmap(new SKImageInfo(info.Width, info.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        if (bitmap.GetPixels() == IntPtr.Zero || codec.GetPixels(bitmap.Info, bitmap.GetPixels()) != SKCodecResult.Success) return null;

        var factor = Math.Min(1d, (double)maxDimension / Math.Max(info.Width, info.Height));
        var width = Math.Max(1, (int)Math.Round(info.Width * factor));
        var height = Math.Max(1, (int)Math.Round(info.Height * factor));
        using var resized = factor < 1 ? bitmap.Resize(new SKImageInfo(width, height, bitmap.ColorType, bitmap.AlphaType),
            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear)) : null;
        if (factor < 1 && resized is null) return null;
        using var image = SKImage.FromBitmap(resized ?? bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Webp, quality);
        if (encoded is null) return null;

        Directory.CreateDirectory(directory);
        var target = PathFor(id);
        var temporary = target + $".{Guid.NewGuid():N}.tmp";
        try
        {
            using (var file = File.Create(temporary)) encoded.SaveTo(file);
            File.Move(temporary, target);
        }
        finally
        {
            File.Delete(temporary);
        }

        return (width, height);
    }
}
