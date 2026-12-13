using ServerChat.Core;
using ServerChat.Protocol;
using SkiaSharp;

namespace ServerChat.Server;

internal static class ImageProcessor
{
    internal static (ImageMetadata Metadata, ImageData Data) Prepare(UploadImageRequest request)
    {
        var name = Path.GetFileName(request.FileName.Replace('\\', '/'));
        if (name.Length is 0 or > 180 || name.Any(char.IsControl) ||
            request.ContentBase64.Length > 4 * ((ProtocolLimits.MaxImageBytes + 2) / 3))
            throw new InvalidDataException();

        byte[] bytes = Convert.FromBase64String(request.ContentBase64);
        if (bytes.Length is 0 or > ProtocolLimits.MaxImageBytes) throw new InvalidDataException();
        using var buffer = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(buffer) ?? throw new InvalidDataException();
        string mime = (Path.GetExtension(name).ToLowerInvariant(), codec.EncodedFormat) switch
        {
            (".png", SKEncodedImageFormat.Png) => "image/png",
            (".jpg" or ".jpeg", SKEncodedImageFormat.Jpeg) => "image/jpeg",
            _ => throw new InvalidDataException()
        };
        var info = codec.Info;
        if (info.Width <= 0 || info.Height <= 0 || (long)info.Width * info.Height > 40_000_000 ||
            Math.Max(info.Width, info.Height) > 16384) throw new InvalidDataException();
        using var bitmap = new SKBitmap(info.Width, info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        if (codec.GetPixels(bitmap.Info, bitmap.GetPixels()) != SKCodecResult.Success)
            throw new InvalidDataException();

        double scale = Math.Min(1, Math.Min(560d / info.Width, 400d / info.Height));
        int width = Math.Max(1, (int)Math.Round(info.Width * scale));
        int height = Math.Max(1, (int)Math.Round(info.Height * scale));
        using var preview = bitmap.Resize(new SKImageInfo(width, height), new SKSamplingOptions(SKFilterMode.Linear))
            ?? throw new InvalidDataException();
        using var png = preview.Encode(SKEncodedImageFormat.Png, 100) ?? throw new InvalidDataException();
        return (new ImageMetadata(Guid.NewGuid(), name, mime, bytes.Length), new ImageData(bytes, png.ToArray()));
    }
}
