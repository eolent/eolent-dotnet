using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Files.Contracts;
using SkiaSharp;

namespace Eolent.Files.PublicImages;

/// <summary>
/// The published copy of a picture with SkiaSharp: the picture is decoded into pixels, turned as its orientation says, converted to sRGB, scaled down and encoded anew, so that nothing of the original but its pixels is
/// in the copy. Give it to <c>new FilesModule(configuration) { PublicImageEncoder = new SkiaPublicImageEncoder() }</c>.
/// </summary>
public sealed class SkiaPublicImageEncoder : IPublicImageEncoder, IDisposable
{
    private const int JpegQuality = 85;

    // A picture of the largest size needs about 400 MB while it is turned: not many at once.
    private readonly SemaphoreSlim _slots = new(2);

    /// <inheritdoc />
    public async Task<PublicImageCopy> EncodeAsync(Stream content, int maxSide, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSide, 1);
        await _slots.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
            return Encode(buffer.ToArray(), maxSide);
        }
        finally
        {
            _slots.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose() => _slots.Dispose();

    private static PublicImageCopy Encode(byte[] bytes, int maxSide)
    {
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        if (codec is null || codec.EncodedFormat is not (SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Png))
        {
            return PublicImageCopy.Refused(PublicImageRefusal.NotAnImage);
        }

        var (width, height) = (codec.Info.Width, codec.Info.Height);
        if (width < 1 || height < 1)
        {
            return PublicImageCopy.Refused(PublicImageRefusal.NotAnImage);
        }

        // From the header, before a pixel is decoded.
        if ((long)width * height > PublicImageCopy.MaxPixels)
        {
            return PublicImageCopy.Refused(PublicImageRefusal.TooLarge);
        }

        var jpeg = codec.EncodedFormat == SKEncodedImageFormat.Jpeg;
        using var srgb = SKColorSpace.CreateSrgb();
        using var decoded = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, jpeg ? SKAlphaType.Opaque : SKAlphaType.Premul, srgb));

        // A file cut short is not published: the missing part would be whatever the decoder leaves there.
        if (codec.GetPixels(decoded.Info, decoded.GetPixels()) != SKCodecResult.Success)
        {
            return PublicImageCopy.Refused(PublicImageRefusal.NotAnImage);
        }

        using var turned = Turn(decoded, codec.EncodedOrigin);
        using var scaled = Scale(turned ?? decoded, maxSide);
        var copy = scaled ?? turned ?? decoded;
        using var pixels = copy.PeekPixels() ?? throw new InvalidOperationException("The pixels of a decoded picture are not available.");
        using var encoded = jpeg
            ? pixels.Encode(new SKJpegEncoderOptions(JpegQuality, SKJpegEncoderDownsample.Downsample420, SKJpegEncoderAlphaOption.Ignore))
            : pixels.Encode(SKEncodedImageFormat.Png, 100);
        return encoded is null
            ? throw new InvalidOperationException("A decoded picture could not be encoded.")
            : PublicImageCopy.Of(encoded.ToArray(), jpeg ? "image/jpeg" : "image/png");
    }

    // Null when the pixels stand as they are.
    private static SKBitmap? Turn(SKBitmap source, SKEncodedOrigin origin)
    {
        if (origin == SKEncodedOrigin.TopLeft)
        {
            return null;
        }

        var sideways = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var target = new SKBitmap(source.Info.WithSize(sideways ? source.Height : source.Width, sideways ? source.Width : source.Height));
        using var canvas = new SKCanvas(target);
        float w = target.Width, h = target.Height;

        // The eight orientations of EXIF, as the matrix (scaleX, skewX, transX, skewY, scaleY, transY) that puts the stored pixels upright.
        var matrix = origin switch
        {
            SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, w, 0, 1, 0, 0, 0, 1),
            SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, w, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightTop => new SKMatrix(0, -1, w, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, w, -1, 0, h, 0, 0, 1),
            _ => new SKMatrix(0, 1, 0, -1, 0, h, 0, 0, 1),
        };
        canvas.SetMatrix(matrix);
        canvas.DrawBitmap(source, 0, 0, new SKSamplingOptions(SKFilterMode.Nearest));
        canvas.Flush();
        return target;
    }

    // Null when the picture is not larger than the limit: it is never scaled up.
    private static SKBitmap? Scale(SKBitmap source, int maxSide)
    {
        var longer = Math.Max(source.Width, source.Height);
        if (longer <= maxSide)
        {
            return null;
        }

        var width = Math.Max(1, (int)Math.Round((double)source.Width * maxSide / longer, MidpointRounding.AwayFromZero));
        var height = Math.Max(1, (int)Math.Round((double)source.Height * maxSide / longer, MidpointRounding.AwayFromZero));
        return source.Resize(source.Info.WithSize(width, height), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear))
            ?? throw new InvalidOperationException("A picture could not be scaled.");
    }
}
