using System;
using System.Collections.Generic;
using System.Linq;

namespace Eolent.Invoicing.Domain;

/// <summary>
/// The arithmetic of an invoice (PRD I2, I3): one rounding rule (half away from zero), VAT per rate group and never per line, and the accounting amounts converted part by part so that they add up.
/// Pure: the same lines give the same totals whether the invoice is previewed or confirmed.
/// </summary>
public static class InvoiceCalculator
{
    /// <summary>The total of a line: quantity times the unit price, rounded to the decimals of the currency.</summary>
    public static decimal LineTotal(decimal quantity, decimal unitPrice) => Rounding.Money(quantity * unitPrice);

    /// <summary>Computes the totals of lines given as (line total, rate in percent), with the rate that converts to the accounting currency.</summary>
    public static InvoiceTotals Calculate(IEnumerable<(decimal LineTotal, decimal RatePercent)> lines, decimal conversionRate)
    {
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(conversionRate);
        var rows = lines
            .GroupBy(static l => l.RatePercent)
            .OrderBy(static g => g.Key)
            .Select(g =>
            {
                var rate = g.Key;
                var baseAmount = Rounding.Money(g.Sum(static l => l.LineTotal));
                var vat = Rounding.Money(baseAmount * rate / 100m);
                var baseAccounting = Rounding.Money(baseAmount * conversionRate);
                var vatAccounting = Rounding.Money(vat * conversionRate);
                return new VatSummaryRow(rate, baseAmount, vat, baseAmount + vat, baseAccounting, vatAccounting, baseAccounting + vatAccounting);
            })
            .ToList();
        var totalLines = rows.Sum(static r => r.Base);
        return new InvoiceTotals(totalLines, rows, totalLines + rows.Sum(static r => r.Vat), rows.Sum(static r => r.BaseAccounting), rows.Sum(static r => r.TotalAccounting));
    }
}
