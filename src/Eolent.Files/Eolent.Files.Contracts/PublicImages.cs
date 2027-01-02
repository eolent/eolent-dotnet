using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Files.Contracts;

/// <summary>
/// Makes the published copy of a picture (spec/files.md section 8.3). The package <c>Eolent.Files.PublicImages</c> has one; give it to <c>new FilesModule(...)</c> to turn public pictures on.
/// </summary>
public interface IPublicImageEncoder
{
    /// <summary>
    /// Decodes <paramref name="content"/> and encodes a new JPEG or PNG of the same type: turned as the camera meant, in sRGB, its longer side at most <paramref name="maxSide"/> pixels, with no metadata of the original.
    /// </summary>
    /// <param name="content">The uploaded file.</param>
    /// <param name="maxSide">The longest side of the copy.</param>
    /// <param name="cancellationToken">Cancels the work.</param>
    Task<PublicImageCopy> EncodeAsync(Stream content, int maxSide, CancellationToken cancellationToken);
}

/// <summary>Why a picture cannot be published.</summary>
public enum PublicImageRefusal
{
    /// <summary>The content is not a whole JPEG or PNG picture.</summary>
    NotAnImage,

    /// <summary>The picture has more than <see cref="PublicImageCopy.MaxPixels"/> pixels; it is not decoded.</summary>
    TooLarge,
}

/// <summary>A published copy, or the reason there is none.</summary>
public sealed class PublicImageCopy
{
    /// <summary>A picture with more pixels is refused before it is decoded.</summary>
    public const long MaxPixels = 50_000_000;

    private PublicImageCopy(ReadOnlyMemory<byte> content, string contentType, PublicImageRefusal? refusal)
    {
        Content = content;
        ContentType = contentType;
        Refusal = refusal;
    }

    /// <summary>The encoded picture; empty when refused.</summary>
    public ReadOnlyMemory<byte> Content { get; }

    /// <summary><c>image/jpeg</c> or <c>image/png</c>.</summary>
    public string ContentType { get; }

    /// <summary>Why there is no copy, or null.</summary>
    public PublicImageRefusal? Refusal { get; }

    /// <summary>A copy.</summary>
    public static PublicImageCopy Of(ReadOnlyMemory<byte> content, string contentType) => new(content, contentType, null);

    /// <summary>No copy.</summary>
    public static PublicImageCopy Refused(PublicImageRefusal refusal) => new(default, string.Empty, refusal);
}
