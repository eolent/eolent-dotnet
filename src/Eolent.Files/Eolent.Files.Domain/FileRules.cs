using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Eolent.Files.Domain;

/// <summary>The cleaning of a file name given at upload (spec/files.md section 2).</summary>
public static class FileNames
{
    /// <summary>
    /// The last segment of <paramref name="given"/> (after <c>/</c> or <c>\</c>) without control characters, the marks that reverse the direction of text included (they make <c>exe.pdf</c> look like
    /// another type), and without spaces around it. Empty when nothing is left.
    /// </summary>
    public static string Clean(string? given)
    {
        if (string.IsNullOrEmpty(given))
        {
            return string.Empty;
        }

        var last = given[(given.LastIndexOfAny(['/', '\\']) + 1)..];
        var text = new StringBuilder(last.Length);

        // By runes, so half a surrogate pair becomes the replacement character instead of failing in the database.
        foreach (var rune in last.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) is not UnicodeCategory.Control && rune.Value is not ((>= 0x202A and <= 0x202E) or (>= 0x2066 and <= 0x2069) or 0x200E or 0x200F or 0x061C))
            {
                text.Append(rune.ToString());
            }
        }

        return text.ToString().Trim();
    }

    /// <summary>The extension of a cleaned name in lower case and without the dot; empty when it has none.</summary>
    public static string Extension(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var dot = name.LastIndexOf('.');
        return dot < 0 ? string.Empty : name[(dot + 1)..].ToLowerInvariant();
    }
}

/// <summary>The media types of the extensions, and the first bytes that some of them must have.</summary>
public static class FileTypes
{
    /// <summary>How many first bytes <see cref="Matches"/> needs.</summary>
    public const int HeaderLength = 12;

    private static readonly Dictionary<string, string> MediaTypes = new(StringComparer.Ordinal)
    {
        ["pdf"] = "application/pdf",
        ["png"] = "image/png",
        ["jpg"] = "image/jpeg",
        ["jpeg"] = "image/jpeg",
        ["gif"] = "image/gif",
        ["webp"] = "image/webp",
        ["docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ["xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ["pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        ["doc"] = "application/msword",
        ["xls"] = "application/vnd.ms-excel",
        ["ppt"] = "application/vnd.ms-powerpoint",
        ["odt"] = "application/vnd.oasis.opendocument.text",
        ["ods"] = "application/vnd.oasis.opendocument.spreadsheet",
        ["odp"] = "application/vnd.oasis.opendocument.presentation",
        ["txt"] = "text/plain",
        ["csv"] = "text/csv",
        ["eml"] = "message/rfc822",
        ["msg"] = "application/vnd.ms-outlook",
        ["zip"] = "application/zip",
    };

    /// <summary>The media type of <paramref name="extension"/>; <c>application/octet-stream</c> for one that an operator allowed and this list does not know.</summary>
    public static string MediaType(string extension) => MediaTypes.GetValueOrDefault(extension, "application/octet-stream");

    /// <summary>The extensions of the setting <c>Files.Upload.AllowedTypes</c>: lower case, without a leading dot, in the order given.</summary>
    public static IReadOnlyList<string> Parse(string? setting)
        => [.. (setting ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(static e => e.TrimStart('.').ToLowerInvariant()).Where(static e => e.Length > 0).Distinct()];

    /// <summary>Whether <paramref name="header"/>, the first bytes of the content, fits <paramref name="extension"/>. True for a type whose first bytes are not checked.</summary>
    public static bool Matches(string extension, ReadOnlySpan<byte> header) => extension switch
    {
        "pdf" => header.StartsWith("%PDF-"u8),
        "png" => header.StartsWith((ReadOnlySpan<byte>)[0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]),
        "jpg" or "jpeg" => header.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]),
        "gif" => header.StartsWith("GIF87a"u8) || header.StartsWith("GIF89a"u8),
        "webp" => header.Length >= 12 && header.StartsWith("RIFF"u8) && header[8..].StartsWith("WEBP"u8),
        _ => true,
    };
}
