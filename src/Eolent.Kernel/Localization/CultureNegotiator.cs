using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Eolent.Kernel.Localization;

/// <summary>Chooses the culture of a request from <c>Accept-Language</c> (spec/localization.md section 5).</summary>
public static class CultureNegotiator
{
    /// <summary>
    /// The first listed culture, by quality, for which one of <paramref name="available"/> matches: the same tag, or the tag with its last
    /// subtags removed. Matching is case-insensitive; the result keeps the spelling of the available culture. Returns null when none matches.
    /// Cultures that are not chosen are not used for per-key fallback.
    /// </summary>
    public static string? Choose(string? acceptLanguage, IReadOnlyCollection<string> available)
    {
        ArgumentNullException.ThrowIfNull(available);
        foreach (var tag in Parse(acceptLanguage))
        {
            var match = MatchTag(tag, available);
            if (match is not null)
            {
                return match;
            }
        }

        return null;
    }

    /// <summary>The available culture that equals <paramref name="tag"/> or its closest parent, or null.</summary>
    public static string? MatchTag(string tag, IReadOnlyCollection<string> available)
    {
        ArgumentException.ThrowIfNullOrEmpty(tag);
        ArgumentNullException.ThrowIfNull(available);
        foreach (var candidate in WithParents(tag))
        {
            var found = available.FirstOrDefault(a => string.Equals(a, candidate, StringComparison.OrdinalIgnoreCase));
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>The tag, then the tag with the last subtag removed, down to the language: <c>zh-Hant-TW</c>, <c>zh-Hant</c>, <c>zh</c>.</summary>
    public static IEnumerable<string> WithParents(string tag)
    {
        ArgumentException.ThrowIfNullOrEmpty(tag);
        var current = tag;
        while (true)
        {
            yield return current;
            var dash = current.LastIndexOf('-');
            if (dash <= 0)
            {
                yield break;
            }

            current = current[..dash];
        }
    }

    /// <summary>Whether <paramref name="tag"/> is a well-formed BCP 47 language tag (language and subtags of letters and digits).</summary>
    public static bool IsValidTag(string? tag)
    {
        if (string.IsNullOrEmpty(tag) || tag.Length > 35)
        {
            return false;
        }

        var parts = tag.Split('-');
        return parts[0].Length is >= 2 and <= 3 && parts[0].All(static c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z')
            && parts.Skip(1).All(static p => p.Length is >= 1 and <= 8 && p.All(char.IsAsciiLetterOrDigit));
    }

    /// <summary>The tags of an <c>Accept-Language</c> header in the order of their quality (stable for equal quality); tags with quality 0 and <c>*</c> are left out.</summary>
    internal static IReadOnlyList<string> Parse(string? header)
    {
        if (string.IsNullOrWhiteSpace(header))
        {
            return [];
        }

        var entries = new List<(string Tag, double Quality, int Order)>();
        var order = 0;
        foreach (var part in header.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var pieces = part.Split(';', StringSplitOptions.TrimEntries);
            var tag = pieces[0];
            var quality = 1.0;
            foreach (var parameter in pieces.Skip(1))
            {
                if (parameter.StartsWith("q=", StringComparison.OrdinalIgnoreCase)
                    && double.TryParse(parameter[2..], NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                {
                    quality = parsed;
                }
            }

            if (tag != "*" && quality > 0 && IsValidTag(tag))
            {
                entries.Add((tag, quality, order++));
            }
        }

        return [.. entries.OrderByDescending(static e => e.Quality).ThenBy(static e => e.Order).Select(static e => e.Tag)];
    }
}
