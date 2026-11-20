using System;
using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;

namespace Eolent.Kernel.Versioning;

/// <summary>A Semantic Versioning 2.0.0 version. Build metadata is kept but ignored when comparing.</summary>
internal sealed partial class SemanticVersion : IComparable<SemanticVersion>, IEquatable<SemanticVersion>
{
    private readonly string[] _preRelease;

    private SemanticVersion(BigInteger major, BigInteger minor, BigInteger patch, string[] preRelease, string? build)
    {
        Major = major;
        Minor = minor;
        Patch = patch;
        _preRelease = preRelease;
        Build = build;
    }

    public BigInteger Major { get; }

    public BigInteger Minor { get; }

    public BigInteger Patch { get; }

    public string? Build { get; }

    public bool IsPreRelease => _preRelease.Length > 0;

    [GeneratedRegex(@"^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-([0-9A-Za-z.-]+))?(?:\+([0-9A-Za-z.-]+))?$", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();

    public static bool TryParse(string? text, out SemanticVersion? version)
    {
        version = null;
        if (text is null)
        {
            return false;
        }

        var match = Pattern().Match(text);
        if (!match.Success
            || !BigInteger.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var major)
            || !BigInteger.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var minor)
            || !BigInteger.TryParse(match.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var patch))
        {
            return false;
        }

        var preRelease = match.Groups[4].Success ? match.Groups[4].Value.Split('.') : [];
        foreach (var identifier in preRelease)
        {
            // An identifier is non-empty; a numeric identifier has no leading zero (SemVer 2.0.0, item 9).
            if (identifier.Length == 0 || (IsNumeric(identifier) && identifier.Length > 1 && identifier[0] == '0'))
            {
                return false;
            }
        }

        var build = match.Groups[5].Success ? match.Groups[5].Value : null;
        if (build is not null && Array.Exists(build.Split('.'), static part => part.Length == 0))
        {
            return false;
        }

        version = new SemanticVersion(major, minor, patch, preRelease, build);
        return true;
    }

    public static SemanticVersion Parse(string text)
    {
        return TryParse(text, out var version)
            ? version!
            : throw new FormatException($"\"{text}\" is not a Semantic Versioning 2.0.0 version.");
    }

    /// <summary>Orders by SemVer precedence: pre-release versions come before the release they lead to.</summary>
    public int CompareTo(SemanticVersion? other)
    {
        if (other is null)
        {
            return 1;
        }

        var result = Major.CompareTo(other.Major);
        if (result != 0)
        {
            return result;
        }

        result = Minor.CompareTo(other.Minor);
        if (result != 0)
        {
            return result;
        }

        result = Patch.CompareTo(other.Patch);
        if (result != 0)
        {
            return result;
        }

        return ComparePreRelease(_preRelease, other._preRelease);
    }

    public bool Equals(SemanticVersion? other) => other is not null && CompareTo(other) == 0;

    public override bool Equals(object? obj) => obj is SemanticVersion other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Major);
        hash.Add(Minor);
        hash.Add(Patch);
        foreach (var identifier in _preRelease)
        {
            hash.Add(identifier, StringComparer.Ordinal);
        }

        return hash.ToHashCode();
    }

    public override string ToString()
    {
        var text = $"{Major}.{Minor}.{Patch}";
        if (_preRelease.Length > 0)
        {
            text += "-" + string.Join('.', _preRelease);
        }

        return Build is null ? text : text + "+" + Build;
    }

    public static bool operator ==(SemanticVersion? left, SemanticVersion? right) => left is null ? right is null : left.Equals(right);

    public static bool operator !=(SemanticVersion? left, SemanticVersion? right) => !(left == right);

    public static bool operator <(SemanticVersion? left, SemanticVersion? right) => left is null ? right is not null : left.CompareTo(right) < 0;

    public static bool operator >(SemanticVersion? left, SemanticVersion? right) => right < left;

    public static bool operator <=(SemanticVersion? left, SemanticVersion? right) => !(left > right);

    public static bool operator >=(SemanticVersion? left, SemanticVersion? right) => !(left < right);

    private static bool IsNumeric(string identifier)
    {
        foreach (var character in identifier)
        {
            if (character is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }

    private static int ComparePreRelease(string[] left, string[] right)
    {
        // A version without pre-release identifiers has higher precedence than one with them.
        if (left.Length == 0 || right.Length == 0)
        {
            return right.Length.CompareTo(left.Length);
        }

        var shared = Math.Min(left.Length, right.Length);
        for (var index = 0; index < shared; index++)
        {
            var a = left[index];
            var b = right[index];
            var aNumeric = IsNumeric(a);
            var bNumeric = IsNumeric(b);
            int result;
            if (aNumeric && bNumeric)
            {
                // Compare as numbers without parsing, so identifiers longer than a long still work.
                result = a.Length != b.Length ? a.Length.CompareTo(b.Length) : string.CompareOrdinal(a, b);
            }
            else if (aNumeric != bNumeric)
            {
                // Numeric identifiers have lower precedence than alphanumeric ones.
                result = aNumeric ? -1 : 1;
            }
            else
            {
                result = string.CompareOrdinal(a, b);
            }

            if (result != 0)
            {
                return Math.Sign(result);
            }
        }

        return left.Length.CompareTo(right.Length);
    }
}
