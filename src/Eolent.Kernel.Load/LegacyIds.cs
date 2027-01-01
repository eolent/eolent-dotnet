using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Eolent.Kernel.Load;

/// <summary>The legacy identifier <c>&lt;source&gt;:&lt;name&gt;:&lt;key&gt;</c> (spec/load.md section 8.1).</summary>
public static class LegacyIds
{
    /// <summary>The longest identifier (ADR 0009), in UTF-16 code units.</summary>
    public const int MaxLength = 100;

    /// <summary>The longest <c>&lt;source&gt;:&lt;name&gt;:</c>.</summary>
    public const int MaxPrefixLength = 35;

    /// <summary>
    /// The identifier of the row whose key columns hold <paramref name="values"/>, already written as text. When the whole would pass <see cref="MaxLength"/>, the key is replaced by its SHA-256 and
    /// <c>FullKey</c> holds the escaped key; otherwise <c>FullKey</c> is null.
    /// </summary>
    public static (string LegacyId, string? FullKey) Of(string source, string name, IReadOnlyList<string> values)
    {
        ArgumentException.ThrowIfNullOrEmpty(source);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(values);
        var key = string.Join('+', values.Select(static v => v.Replace("%", "%25", StringComparison.Ordinal).Replace(":", "%3A", StringComparison.Ordinal).Replace("+", "%2B", StringComparison.Ordinal)));
        var full = source + ":" + name + ":" + key;
        return full.Length <= MaxLength ? (full, null) : (source + ":" + name + ":" + Sha256(key), key);
    }

    // The column the map is keyed by.
    internal static string Sha256(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    // What a set of many rows keeps of a text in place of the text: half of its SHA-256, sixteen bytes a row.
    internal static UInt128 Short(string text) => ShortOfKey(Sha256(text));

    // The same of a text whose SHA-256 is at hand, the key of a map row.
    internal static UInt128 ShortOfKey(string legacyKey) => UInt128.Parse(legacyKey.AsSpan(0, 32), NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    // A value of the old database as text, as keys, maps and conditions compare it; null when the type has no such form.
    internal static string? Text(object value) => value switch
    {
        string text => text,
        bool flag => flag ? "true" : "false",
        sbyte or byte or short or ushort or int or uint or long or ulong => ((IFormattable)value).ToString(null, CultureInfo.InvariantCulture),
        decimal number => number.ToString("0.############################", CultureInfo.InvariantCulture),
        Guid id => id.ToString("D"),
        DateOnly date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        byte[] bytes => Convert.ToHexStringLower(bytes),
        _ => null,
    };
}
