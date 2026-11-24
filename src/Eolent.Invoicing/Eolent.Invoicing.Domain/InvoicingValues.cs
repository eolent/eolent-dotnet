using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Eolent.Invoicing.Domain;

/// <summary>The states of an invoice (PRD section 5).</summary>
public static class InvoiceStatuses
{
    /// <summary>Can be changed, has no number.</summary>
    public const string Draft = "draft";

    /// <summary>Final: has a number and its totals, and never changes.</summary>
    public const string Confirmed = "confirmed";
}

/// <summary>The document types. Only invoices are created in v1; a credit note is added later without a change of the schema.</summary>
public static class DocumentTypes
{
    /// <summary>A sales invoice.</summary>
    public const string Invoice = "invoice";

    /// <summary>A credit note (not created in v1).</summary>
    public const string CreditNote = "creditNote";
}

/// <summary>The states of a seller, a tax rate and the other master records.</summary>
public static class MasterStatuses
{
    /// <summary>In use.</summary>
    public const string Active = "active";

    /// <summary>Kept and still read, but not chosen for anything new.</summary>
    public const string Deactivated = "deactivated";
}

/// <summary>The states of a number series (PRD section 5).</summary>
public static class SeriesStatuses
{
    /// <summary>The one series a seller takes numbers from.</summary>
    public const string Active = "active";

    /// <summary>Replaced by a newer series; keeps its numbers.</summary>
    public const string Retired = "retired";
}

/// <summary>Where the snapshot of the parties came from (ERD, G4).</summary>
public static class SnapshotSources
{
    /// <summary>Taken when the invoice was confirmed.</summary>
    public const string Confirmation = "confirmation";

    /// <summary>Frozen from the current master data when the invoice was loaded from the old system.</summary>
    public const string Migration = "migration";
}

/// <summary>The rounding rule of the module (PRD design decision 1): half away from zero, on decimals, to the two decimals of the currency.</summary>
public static class Rounding
{
    /// <summary>The decimals of every currency in v1.</summary>
    public const int Decimals = 2;

    /// <summary>Rounds a monetary amount.</summary>
    public static decimal Money(decimal amount) => decimal.Round(amount, Decimals, MidpointRounding.AwayFromZero);
}

/// <summary>The format of a document number (PRD N1): fixed text, <c>{yyyy}</c> for the year of the issue date, and <c>{counter:0000}</c> for the counter padded with zeros to the width of the zeros.</summary>
public static partial class NumberFormat
{
    /// <summary>The longest format.</summary>
    public const int MaxLength = 100;

    [GeneratedRegex(@"\{counter:(0{1,12})\}")]
    private static partial Regex CounterToken();

    /// <summary>Whether a format is usable: it has exactly one counter token and no other braces.</summary>
    public static bool IsValid(string? format)
    {
        if (string.IsNullOrWhiteSpace(format) || format.Length > MaxLength || CounterToken().Count(format) != 1)
        {
            return false;
        }

        var rest = CounterToken().Replace(format, string.Empty).Replace("{yyyy}", string.Empty, StringComparison.Ordinal);
        return !rest.Contains('{', StringComparison.Ordinal) && !rest.Contains('}', StringComparison.Ordinal);
    }

    /// <summary>Whether the counter restarts every year: the format has <c>{yyyy}</c>.</summary>
    public static bool RestartsEveryYear(string format)
    {
        ArgumentNullException.ThrowIfNull(format);
        return format.Contains("{yyyy}", StringComparison.Ordinal);
    }

    /// <summary>The number text of a counter in a year.</summary>
    public static string Render(string format, int year, long counter)
    {
        ArgumentNullException.ThrowIfNull(format);
        if (!IsValid(format))
        {
            throw new ArgumentException("The number format is not valid.", nameof(format));
        }

        var padded = CounterToken().Replace(format, match => counter.ToString("D" + match.Groups[1].Value.Length.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture));
        return padded.Replace("{yyyy}", year.ToString("D4", CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    /// <summary>
    /// The key of the sequence that holds the counter of an invoice series (PRD N2): one sequence per series, and per year when the format has <c>{yyyy}</c> (year 0000 otherwise). The series id is in the key, so a
    /// series that replaces another with the same format starts its own counter and never meets the numbers of the retired one. A key is lower-case letters, digits and a few characters; a <see cref="Guid"/> is written in lower case.
    /// </summary>
    public static string SequenceKey(Guid sellerId, Guid seriesId, string format, int year)
        => "invoicing.invoice:" + sellerId.ToString("D") + ":" + seriesId.ToString("D") + ":" + (RestartsEveryYear(format) ? year.ToString("D4", CultureInfo.InvariantCulture) : "0000");
}

/// <summary>One row of the VAT summary an invoice has after confirmation.</summary>
/// <param name="RatePercent">The rate in percent.</param>
/// <param name="Base">The sum of the line totals of this rate.</param>
/// <param name="Vat">The VAT of the base.</param>
/// <param name="Total">Base plus VAT.</param>
/// <param name="BaseAccounting">The base in the accounting currency.</param>
/// <param name="VatAccounting">The VAT in the accounting currency.</param>
/// <param name="TotalAccounting">Base plus VAT in the accounting currency.</param>
public sealed record VatSummaryRow(decimal RatePercent, decimal Base, decimal Vat, decimal Total, decimal BaseAccounting, decimal VatAccounting, decimal TotalAccounting);

/// <summary>The totals of an invoice (PRD I3).</summary>
/// <param name="TotalLines">The sum of the line totals.</param>
/// <param name="Rows">The VAT rows, one per rate, by rate.</param>
/// <param name="GrandTotal">The total of the lines plus the sum of the VAT.</param>
/// <param name="TotalLinesAccounting">The total of the lines in the accounting currency.</param>
/// <param name="GrandTotalAccounting">The grand total in the accounting currency: the sum of its parts.</param>
public sealed record InvoiceTotals(decimal TotalLines, IReadOnlyList<VatSummaryRow> Rows, decimal GrandTotal, decimal TotalLinesAccounting, decimal GrandTotalAccounting);
