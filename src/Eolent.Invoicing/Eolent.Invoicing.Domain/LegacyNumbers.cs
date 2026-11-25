using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Eolent.Invoicing.Domain;

/// <summary>What the migration needs to know about numbers of the old system (PRD N4, G2): where a new series must start so that it cannot reissue one.</summary>
public static class LegacyNumbers
{
    /// <summary>
    /// The first counter a series with <paramref name="format"/> must start from in <paramref name="year"/> so that none of the <paramref name="legacyNumbers"/> can be produced again: one more than the highest counter
    /// among the numbers that have exactly the shape the format gives, or 1 when none has. A number of another shape is ignored: it cannot collide.
    /// </summary>
    public static long FirstFreeCounter(string format, int year, IEnumerable<string> legacyNumbers)
    {
        ArgumentNullException.ThrowIfNull(format);
        ArgumentNullException.ThrowIfNull(legacyNumbers);
        if (!NumberFormat.IsValid(format))
        {
            throw new ArgumentException("The number format is not valid.", nameof(format));
        }

        // The shape: the format with the year written out and the counter replaced by digits of at least the padded width.
        var counter = Regex.Match(format, @"\{counter:(0+)\}");
        var width = counter.Groups[1].Length.ToString(CultureInfo.InvariantCulture);
        var year4 = year.ToString("D4", CultureInfo.InvariantCulture);
        var before = Regex.Escape(format[..counter.Index].Replace("{yyyy}", year4, StringComparison.Ordinal));
        var after = Regex.Escape(format[(counter.Index + counter.Length)..].Replace("{yyyy}", year4, StringComparison.Ordinal));
        var shape = "^" + before + "(\\d{" + width + ",18})" + after + "$";
        var regex = new Regex(shape, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        long highest = 0;
        foreach (var number in legacyNumbers)
        {
            var match = regex.Match(number);
            if (match.Success && long.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > highest)
            {
                highest = value;
            }
        }

        return highest + 1;
    }
}
