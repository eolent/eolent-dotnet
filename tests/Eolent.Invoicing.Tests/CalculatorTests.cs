using System;
using System.Linq;
using Eolent.Invoicing.Domain;

namespace Eolent.Invoicing.Tests;

/// <summary>
/// The arithmetic of an invoice: the worked examples of the old system's data dictionary, with the one rounding rule of the new module (half away from zero). Where the old figure differs, the test says by how much and why:
/// the old system rounded VAT and totals half to even and converted the grand total on its own.
/// </summary>
public sealed class CalculatorTests
{
    private static InvoiceTotals Calculate(decimal rate, params (string Total, string Percent)[] lines)
        => InvoiceCalculator.Calculate(lines.Select(static l => (decimal.Parse(l.Total, System.Globalization.CultureInfo.InvariantCulture), decimal.Parse(l.Percent, System.Globalization.CultureInfo.InvariantCulture))), rate);

    [Fact]
    [Trait("requirement", "I3")]
    public void Two_lines_at_one_rate_give_one_VAT_row()
    {
        var totals = Calculate(1m, ("500", "20"), ("500", "20"));
        var row = Assert.Single(totals.Rows);
        Assert.Equal((1000m, 200m, 1200m), (row.Base, row.Vat, row.Total));
        Assert.Equal((1000m, 1200m), (totals.TotalLines, totals.GrandTotal));
    }

    [Fact]
    [Trait("requirement", "I3")]
    public void Two_rates_give_two_rows_ordered_by_rate()
    {
        var totals = Calculate(1m, ("100.00", "21"), ("50.00", "12"));
        Assert.Equal([12m, 21m], totals.Rows.Select(static r => r.RatePercent));
        Assert.Equal([6m, 21m], totals.Rows.Select(static r => r.Vat));
        Assert.Equal((150m, 177m), (totals.TotalLines, totals.GrandTotal));
    }

    [Fact]
    [Trait("requirement", "I3")]
    public void Lines_of_one_rate_are_summed_before_the_VAT_is_taken_never_per_line()
    {
        // Three lines of 0.50 at 21 %: per group 1.50 x 21 % = 0.315 -> 0.32. Per line it would be 3 x 0.11 = 0.33.
        var totals = Calculate(1m, ("0.50", "21"), ("0.50", "21"), ("0.50", "21"));
        Assert.Equal(0.32m, Assert.Single(totals.Rows).Vat);
        Assert.Equal(1.82m, totals.GrandTotal);
    }

    [Fact]
    [Trait("requirement", "I3")]
    public void A_midpoint_of_VAT_goes_away_from_zero_where_the_old_system_went_to_the_even_neighbour()
    {
        // 0.50 at 21 % = 0.105. The old system stored 0.10 (ties to even) and a grand total of 0.60; the new rule gives 0.11 and 0.61.
        var totals = Calculate(1m, ("0.50", "21"));
        Assert.Equal(0.11m, totals.Rows[0].Vat);
        Assert.Equal(0.61m, totals.GrandTotal);
    }

    [Fact]
    [Trait("requirement", "I3")]
    public void Foreign_currency_converts_part_by_part_and_the_parts_add_up()
    {
        // Old example 5: the accounting VAT 511.035 goes to 511.04 in both; the old accounting grand total 2944.54 is the same here.
        var totals = Calculate(24.335m, ("100.00", "21"));
        var row = Assert.Single(totals.Rows);
        Assert.Equal((2433.50m, 511.04m, 2944.54m), (row.BaseAccounting, row.VatAccounting, row.TotalAccounting));
        Assert.Equal((2433.50m, 2944.54m), (totals.TotalLinesAccounting, totals.GrandTotalAccounting));
    }

    [Fact]
    [Trait("requirement", "I3")]
    public void The_accounting_grand_total_is_the_sum_of_its_parts_where_the_old_system_was_a_cent_off()
    {
        // Old example 8: base 5253.96 + VAT 788.04 = 6042.00; the old system stored 6041.99 because it converted the grand total on its own.
        var totals = Calculate(22.343m, ("235.15", "15"));
        Assert.Equal(35.27m, totals.Rows[0].Vat);
        Assert.Equal(270.42m, totals.GrandTotal);
        Assert.Equal((5253.96m, 6042.00m), (totals.TotalLinesAccounting, totals.GrandTotalAccounting));
        Assert.Equal(totals.TotalLinesAccounting + totals.Rows.Sum(static r => r.VatAccounting), totals.GrandTotalAccounting);
    }

    [Fact]
    [Trait("requirement", "I3")]
    public void Mixed_rates_in_a_foreign_currency()
    {
        // Old example 9.
        var totals = Calculate(25.123m, ("33.33", "21"), ("66.67", "21"), ("10.10", "12"));
        Assert.Equal((110.10m, 132.31m), (totals.TotalLines, totals.GrandTotal));
        Assert.Equal([1.21m, 21.00m], totals.Rows.Select(static r => r.Vat));
        Assert.Equal([30.40m, 527.58m], totals.Rows.Select(static r => r.VatAccounting));
        Assert.Equal((2766.04m, 3324.02m), (totals.TotalLinesAccounting, totals.GrandTotalAccounting));
    }

    [Fact]
    [Trait("requirement", "I3")]
    public void A_zero_rate_still_has_a_row_with_no_VAT()
    {
        var totals = Calculate(1m, ("100", "0"));
        Assert.Equal((100m, 0m, 100m), (totals.Rows[0].Base, totals.Rows[0].Vat, totals.GrandTotal));
    }

    [Theory]
    [Trait("requirement", "I2")]
    [InlineData("19.99", "2.5", "49.98")]
    [InlineData("0.33", "0.5", "0.17")]
    [InlineData("12.5", "3", "37.50")]
    [InlineData("10", "-1", "-10.00")]
    public void A_line_total_is_quantity_times_price_rounded_half_away_from_zero(string price, string quantity, string expected)
        => Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), InvoiceCalculator.LineTotal(decimal.Parse(quantity, System.Globalization.CultureInfo.InvariantCulture), decimal.Parse(price, System.Globalization.CultureInfo.InvariantCulture)));

    [Fact]
    [Trait("requirement", "I3")]
    public void A_rate_that_is_not_positive_is_refused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => InvoiceCalculator.Calculate([(1m, 21m)], 0m));
    }

    [Theory]
    [Trait("requirement", "N1")]
    [InlineData("{yyyy}{counter:0000}", 2026, 7, "20260007")]
    [InlineData("INV-{yyyy}-{counter:000000}", 2026, 12, "INV-2026-000012")]
    [InlineData("{counter:0}", 2026, 4711, "4711")]
    public void A_number_is_rendered_from_the_format_the_year_and_the_counter(string format, int year, long counter, string expected)
        => Assert.Equal(expected, NumberFormat.Render(format, year, counter));

    [Theory]
    [Trait("requirement", "N1")]
    [InlineData("{yyyy}{counter:0000}", true)]
    [InlineData("{counter:0}", true)]
    [InlineData("", false)]
    [InlineData("no counter", false)]
    [InlineData("{counter:00}{counter:00}", false)]
    [InlineData("{counter:4}", false)]
    [InlineData("{counter:00}{month}", false)]
    [InlineData("{counter:00}}", false)]
    public void A_format_needs_exactly_one_counter_and_no_other_braces(string format, bool valid) => Assert.Equal(valid, NumberFormat.IsValid(format));

    [Fact]
    [Trait("requirement", "N1")]
    public void A_series_with_a_year_has_one_counter_per_year_and_one_without_has_one_in_all_and_each_series_has_its_own()
    {
        var seller = Guid.Parse("11111111-2222-4333-8444-555555555555");
        var series = Guid.Parse("66666666-7777-4888-8999-aaaaaaaaaaaa");
        var other = Guid.Parse("bbbbbbbb-cccc-4ddd-8eee-ffffffffffff");
        Assert.Equal("invoicing.invoice:11111111-2222-4333-8444-555555555555:66666666-7777-4888-8999-aaaaaaaaaaaa:2026", NumberFormat.SequenceKey(seller, series, "{yyyy}{counter:0000}", 2026));
        Assert.NotEqual(NumberFormat.SequenceKey(seller, series, "{yyyy}{counter:0000}", 2026), NumberFormat.SequenceKey(seller, series, "{yyyy}{counter:0000}", 2027));
        Assert.Equal(NumberFormat.SequenceKey(seller, series, "{counter:0000}", 2026), NumberFormat.SequenceKey(seller, series, "{counter:0000}", 2027));
        Assert.NotEqual(NumberFormat.SequenceKey(seller, series, "{counter:0000}", 2026), NumberFormat.SequenceKey(seller, other, "{counter:0000}", 2026));
        Assert.True(Eolent.Kernel.Numbering.SequenceLimits.IsValidKey(NumberFormat.SequenceKey(seller, series, "{yyyy}{counter:0000}", 2026)));
    }
}
