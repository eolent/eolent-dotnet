using System;
using System.Linq;
using System.Text.Json;
using Eolent.Kernel.Monetary;

namespace Eolent.Kernel.Tests.Monetary;

public sealed class MoneyTests
{
    private static readonly Currency Czk = Currency.Of("CZK");
    private static readonly Currency Eur = Currency.Of("EUR");

    [Theory]
    [InlineData("CZK", 2)]
    [InlineData("EUR", 2)]
    [InlineData("JPY", 0)]
    [InlineData("KWD", 3)]
    [InlineData("CLF", 4)]
    public void A_currency_knows_the_decimals_of_its_smallest_unit(string code, int decimals) => Assert.Equal(decimals, Currency.Of(code).Decimals);

    [Theory]
    [InlineData("cz")]
    [InlineData("czk")]
    [InlineData("CZKK")]
    [InlineData("C1K")]
    [InlineData("")]
    public void A_code_that_is_not_three_upper_case_letters_is_refused(string code) => Assert.Throws<ArgumentException>(() => Currency.Of(code));

    [Fact]
    public void Money_needs_a_currency()
    {
        Assert.Throws<ArgumentException>(() => new Money(1m, default));
        Assert.True(default(Currency).IsDefault);
    }

    [Fact]
    public void Arithmetic_is_exact_and_never_rounds_by_itself()
    {
        var net = new Money(100m, Czk);
        Assert.Equal(new Money(12.5m, Czk), net * 0.125m);
        Assert.Equal(new Money(33.3333333333m, Czk), (net / 3m).Round(10));
        Assert.False((net / 3m).IsRounded);
        Assert.Equal(new Money(150m, Czk), net + new Money(50m, Czk));
        Assert.Equal(new Money(-100m, Czk), -net);
        Assert.Equal(new Money(30m, Czk), 0.3m * net);
    }

    [Fact]
    public void A_currency_with_custom_decimals_is_not_the_same_currency_as_the_standard_one_for_arithmetic_either()
    {
        var custom = Currency.Of("CZK", 3);
        Assert.Throws<CurrencyMismatchException>(() => new Money(1m, Czk) + new Money(1m, custom));
        Assert.Throws<CurrencyMismatchException>(() => new Money(1m, Czk) < new Money(1m, custom));
        Assert.NotEqual(new Money(1m, Czk), new Money(1m, custom));
    }

    [Fact]
    public void Currencies_are_never_mixed()
    {
        var error = Assert.Throws<CurrencyMismatchException>(() => new Money(1m, Czk) + new Money(1m, Eur));
        Assert.Contains("CZK", error.Message, StringComparison.Ordinal);
        Assert.Throws<CurrencyMismatchException>(() => new Money(1m, Czk) < new Money(1m, Eur));
        Assert.True(new Money(1m, Czk) < new Money(2m, Czk));
    }

    [Theory]
    [InlineData("2.345", RoundingMode.HalfAwayFromZero, "2.35")]
    [InlineData("-2.345", RoundingMode.HalfAwayFromZero, "-2.35")]
    [InlineData("2.345", RoundingMode.HalfToEven, "2.34")]
    [InlineData("2.355", RoundingMode.HalfToEven, "2.36")]
    [InlineData("2.349", RoundingMode.TowardZero, "2.34")]
    [InlineData("-2.341", RoundingMode.TowardZero, "-2.34")]
    [InlineData("2.341", RoundingMode.Ceiling, "2.35")]
    [InlineData("-2.349", RoundingMode.Ceiling, "-2.34")]
    [InlineData("2.349", RoundingMode.Floor, "2.34")]
    [InlineData("-2.341", RoundingMode.Floor, "-2.35")]
    public void Rounding_follows_the_mode(string amount, RoundingMode mode, string expected)
        => Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), new Money(decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture), Czk).Round(mode).Amount);

    [Fact]
    public void Rounding_uses_the_decimals_of_the_currency_or_the_ones_given()
    {
        Assert.Equal(101m, new Money(100.5m, Currency.Of("JPY")).Round().Amount);
        Assert.Equal(0.123m, new Money(0.12345m, Czk).Round(3).Amount);
        Assert.False(new Money(0.123m, Czk).IsRounded);
        Assert.True(new Money(0.12m, Czk).IsRounded);
        Assert.True(new Money(5m, Czk).IsRounded);
    }

    [Fact]
    public void A_vat_style_calculation_rounds_where_the_rule_says_and_the_total_is_exact()
    {
        // Lines of 100.00 at 21 % and 50.00 at 12 %: the VAT of each rate group is rounded to two decimals (half away from zero), the grand total is the sum.
        var vat21 = new Money(100m, Czk).Percent(21m);
        var vat12 = new Money(50m, Czk).Percent(12m);
        Assert.Equal(new Money(21m, Czk), vat21);
        Assert.Equal(new Money(6m, Czk), vat12);
        Assert.Equal(new Money(177m, Czk), new Money(150m, Czk) + vat21 + vat12);
        Assert.Equal(new Money(0.07m, Czk), new Money(0.33m, Czk).Percent(21m));
    }

    [Fact]
    public void Conversion_multiplies_by_the_rate_and_rounds_to_the_target_currency()
    {
        Assert.Equal(new Money(2433.75m, Czk), new Money(100m, Eur).Convert(Czk, 24.3375m));
        Assert.Equal(new Money(2434m, Currency.Of("JPY")), new Money(100m, Eur).Convert(Currency.Of("JPY"), 24.335m));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Money(1m, Eur).Convert(Czk, 0m));
    }

    [Fact]
    public void Allocation_gives_whole_smallest_units_that_add_up_exactly()
    {
        var parts = new Money(100m, Czk).Allocate(1m, 1m, 1m);
        Assert.Equal([33.34m, 33.33m, 33.33m], parts.Select(static p => p.Amount));
        Assert.Equal(new Money(100m, Czk), Money.Sum(Czk, parts));

        var weighted = new Money(0.05m, Czk).Allocate(3m, 7m);
        Assert.Equal([0.02m, 0.03m], weighted.Select(static p => p.Amount));

        var negative = new Money(-0.05m, Czk).Allocate(1m, 1m, 1m);
        Assert.Equal(new Money(-0.05m, Czk), Money.Sum(Czk, negative));

        var whole = new Money(10m, Currency.Of("JPY")).Allocate(1m, 2m);
        Assert.Equal([3m, 7m], whole.Select(static p => p.Amount));
    }

    [Fact]
    public void Allocation_refuses_bad_ratios_and_an_amount_that_is_not_rounded()
    {
        Assert.Throws<ArgumentException>(() => new Money(1m, Czk).Allocate());
        Assert.Throws<ArgumentException>(() => new Money(1m, Czk).Allocate(0m, 0m));
        Assert.Throws<ArgumentException>(() => new Money(1m, Czk).Allocate(1m, -1m));
        Assert.Throws<InvalidOperationException>(() => new Money(1.005m, Czk).Allocate(1m, 1m));
    }

    [Fact]
    public void Money_prints_with_at_least_the_decimals_of_the_currency()
    {
        Assert.Equal("1234.50 CZK", new Money(1234.5m, Czk).ToString());
        Assert.Equal("100 JPY", new Money(100m, Currency.Of("JPY")).ToString());
        Assert.Equal("1.2345 EUR", new Money(1.2345m, Eur).ToString());
    }

    [Fact]
    public void Money_is_written_as_a_string_amount_and_a_code_and_read_back_exactly()
    {
        Assert.Equal("{\"amount\":\"1234.50\",\"currency\":\"CZK\"}", JsonSerializer.Serialize(new Money(1234.5m, Czk)));
        Assert.Equal("{\"amount\":\"100\",\"currency\":\"JPY\"}", JsonSerializer.Serialize(new Money(100m, Currency.Of("JPY"))));
        Assert.Equal(new Money(0.1m, Czk), JsonSerializer.Deserialize<Money>("{\"currency\":\"CZK\",\"amount\":\"0.10\"}"));
        Assert.Equal(new Money(12.5m, Eur), JsonSerializer.Deserialize<Money>("{\"amount\":12.5,\"currency\":\"EUR\"}"));
        Assert.Equal(Czk, JsonSerializer.Deserialize<Currency>("\"CZK\""));
        Assert.Equal("\"CZK\"", JsonSerializer.Serialize(Czk));
    }

    [Fact]
    public void A_currency_with_decimals_of_its_own_is_in_process_only_and_the_wire_refuses_it()
    {
        var unit = Currency.Of("XAU", 0);
        Assert.False(unit.HasStandardDecimals);
        Assert.True(Czk.HasStandardDecimals);
        Assert.False(default(Currency).HasStandardDecimals);
        Assert.Throws<JsonException>(() => JsonSerializer.Serialize(new Money(1m, unit)));
        Assert.Throws<JsonException>(() => JsonSerializer.Serialize(unit));
        Assert.Throws<InvalidOperationException>(() => unit.CodeForTransport());
        // A code whose ISO decimals are given explicitly the same is still standard.
        Assert.True(Currency.Of("CZK", 2).HasStandardDecimals);
    }

    [Fact]
    public void Money_with_no_currency_cannot_be_written()
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Serialize(default(Money)));
        Assert.Throws<InvalidOperationException>(() => default(Currency).CodeForTransport());
    }

    [Theory]
    [InlineData("{\"amount\":\"1\"}")]
    [InlineData("{\"amount\":1e40,\"currency\":\"CZK\"}")]
    [InlineData("{\"amount\":\"79228162514264337593543950336\",\"currency\":\"CZK\"}")]
    [InlineData("{\"currency\":\"CZK\"}")]
    [InlineData("{\"amount\":\"abc\",\"currency\":\"CZK\"}")]
    [InlineData("{\"amount\":\"1,5\",\"currency\":\"CZK\"}")]
    [InlineData("{\"amount\":\"1\",\"currency\":\"czk\"}")]
    [InlineData("{\"amount\":\"1\",\"currency\":5}")]
    [InlineData("\"1 CZK\"")]
    [InlineData("12")]
    public void Money_that_is_not_an_amount_and_a_currency_is_refused(string json) => Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Money>(json));
}
