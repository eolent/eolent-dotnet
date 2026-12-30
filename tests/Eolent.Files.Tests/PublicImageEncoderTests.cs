using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Files.Contracts;
using Eolent.Files.PublicImages;
using SkiaSharp;

namespace Eolent.Files.Tests;

public sealed class PublicImageEncoderTests
{
    private const string Secret = "secret-place-50.0755N";

    private static async Task<PublicImageCopy> EncodeAsync(byte[] bytes, int maxSide = 1600)
    {
        using var encoder = new SkiaPublicImageEncoder();
        return await encoder.EncodeAsync(new MemoryStream(bytes), maxSide, CancellationToken.None);
    }

    // Red on the left half, blue on the right.
    private static byte[] TwoColours(SKEncodedImageFormat format, int width = 40, int height = 20)
    {
        using var bitmap = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bitmap))
        {
            using var red = new SKPaint { Color = SKColors.Red };
            canvas.Clear(SKColors.Blue);
            canvas.DrawRect(0, 0, width / 2f, height, red);
        }

        using var data = bitmap.Encode(format, 95);
        return data.ToArray();
    }

    // An APP1 segment with EXIF: the orientation and a text where a camera keeps the place.
    private static byte[] WithExif(byte[] jpeg, ushort orientation)
    {
        var text = Encoding.ASCII.GetBytes(Secret + "\0");
        using var tiff = new MemoryStream();
        using (var writer = new BinaryWriter(tiff, Encoding.ASCII, leaveOpen: true))
        {
            writer.Write("II"u8);
            writer.Write((ushort)42);
            writer.Write(8u);
            writer.Write((ushort)2);

            // Orientation, SHORT.
            writer.Write((ushort)0x0112);
            writer.Write((ushort)3);
            writer.Write(1u);
            writer.Write((uint)orientation);

            // ImageDescription, ASCII, after the directory: 8 + 2 + 2 * 12 + 4.
            writer.Write((ushort)0x010E);
            writer.Write((ushort)2);
            writer.Write((uint)text.Length);
            writer.Write(38u);
            writer.Write(0u);
            writer.Write(text);
        }

        var body = tiff.ToArray();
        var length = 2 + 6 + body.Length;
        return [.. jpeg[..2], 0xFF, 0xE1, (byte)(length >> 8), (byte)length, .. "Exif\0\0"u8, .. body, .. jpeg[2..]];
    }

    [Theory]
    [InlineData(1, 40, 20)]
    [InlineData(3, 40, 20)]
    [InlineData(6, 20, 40)]
    [InlineData(8, 20, 40)]
    public async Task The_orientation_is_applied_and_no_metadata_stays(ushort orientation, int width, int height)
    {
        var copy = await EncodeAsync(WithExif(TwoColours(SKEncodedImageFormat.Jpeg), orientation));

        Assert.Equal("image/jpeg", copy.ContentType);
        var text = Encoding.Latin1.GetString(copy.Content.Span);
        Assert.DoesNotContain(Secret, text, StringComparison.Ordinal);
        Assert.DoesNotContain("Exif", text, StringComparison.Ordinal);
        using var picture = SKBitmap.Decode(copy.Content.ToArray());
        Assert.Equal((width, height), (picture.Width, picture.Height));

        // Where the red half is after the turn: left as stored, right when upside down, top at 6, bottom at 8.
        var (x, y) = orientation switch { 1 => (2, height / 2), 3 => (width - 3, height / 2), 6 => (width / 2, 2), _ => (width / 2, height - 3) };
        var red = picture.GetPixel(x, y);
        Assert.True(red.Red > 200 && red.Blue < 60, red.ToString());
    }

    [Fact]
    public async Task A_picture_is_scaled_down_and_never_up()
    {
        var large = await EncodeAsync(TwoColours(SKEncodedImageFormat.Png, 400, 200), 100);
        var small = await EncodeAsync(TwoColours(SKEncodedImageFormat.Png), 100);

        using var first = SKBitmap.Decode(large.Content.ToArray());
        using var second = SKBitmap.Decode(small.Content.ToArray());
        Assert.Equal((100, 50, 40, 20), (first.Width, first.Height, second.Width, second.Height));
        Assert.Equal("image/png", large.ContentType);
    }

    [Fact]
    public async Task A_text_chunk_of_a_png_stays_behind_and_transparency_stays()
    {
        using var bitmap = new SKBitmap(8, 8);
        bitmap.Erase(SKColors.Transparent);
        using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        var png = encoded.ToArray();

        // A tEXt chunk after the header chunk (8 + 25 bytes); decoders skip a wrong checksum of an ancillary chunk or check it, so it is right.
        var body = Encoding.ASCII.GetBytes("tEXtComment\0" + Secret);
        var chunk = new byte[body.Length + 8];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(chunk, (uint)(body.Length - 4));
        body.CopyTo(chunk, 4);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(body.Length + 4), Crc32(body));
        var copy = await EncodeAsync([.. png[..33], .. chunk, .. png[33..]]);

        Assert.DoesNotContain(Secret, Encoding.Latin1.GetString(copy.Content.Span), StringComparison.Ordinal);
        using var picture = SKBitmap.Decode(copy.Content.ToArray());
        Assert.Equal(0, picture.GetPixel(3, 3).Alpha);
    }

    [Theory]
    [InlineData("<svg xmlns='http://www.w3.org/2000/svg'><script>alert(1)</script></svg>")]
    [InlineData("GIF89a\u0001\0\u0001\0\0\0\0;")]
    [InlineData("hello")]
    [InlineData("")]
    public async Task What_is_not_a_jpeg_or_a_png_is_refused(string content)
    {
        Assert.Equal(PublicImageRefusal.NotAnImage, (await EncodeAsync(Encoding.Latin1.GetBytes(content))).Refusal);
    }

    [Fact]
    public async Task A_file_cut_short_and_a_header_of_extreme_size_are_refused()
    {
        var png = TwoColours(SKEncodedImageFormat.Png, 200, 200);
        Assert.Equal(PublicImageRefusal.NotAnImage, (await EncodeAsync(png[..(png.Length / 2)])).Refusal);

        // 100000 by 100000 in the header chunk.
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(16), 100_000);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(20), 100_000);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(29), Crc32(png.AsSpan(12, 17)));
        Assert.Equal(PublicImageRefusal.TooLarge, (await EncodeAsync(png)).Refusal);
    }

    private static uint Crc32(ReadOnlySpan<byte> bytes)
    {
        var crc = uint.MaxValue;
        foreach (var b in bytes)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }

        return ~crc;
    }
}
