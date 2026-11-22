using System;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization;

namespace Eolent.Kernel.Monetary;

/// <summary>How an amount is rounded to a number of decimals. The names say what happens at the midpoint (<c>Half...</c>) or for every value that is not exact (the directed modes).</summary>
public enum RoundingMode
{
    /// <summary>Commercial rounding: 2.5 becomes 3, -2.5 becomes -3. The rule of most tax and invoice calculations, and the default.</summary>
    HalfAwayFromZero,

    /// <summary>Banker's rounding: 2.5 becomes 2, 3.5 becomes 4.</summary>
    HalfToEven,

    /// <summary>Always toward zero (truncation).</summary>
    TowardZero,

    /// <summary>Always toward negative infinity.</summary>
    Floor,

    /// <summary>Always toward positive infinity.</summary>
    Ceiling,
}

/// <summary>A currency: its ISO 4217 code and the number of decimals of its smallest unit (2 for CZK and EUR, 0 for JPY, 3 for KWD).</summary>
[JsonConverter(typeof(CurrencyJsonConverter))]
public readonly record struct Currency
{
    // The ISO 4217 currencies whose minor unit is not 2 decimals; every other code has 2 unless given.
    private static readonly string[] ZeroDecimals = ["BIF", "CLP", "DJF", "GNF", "ISK", "JPY", "KMF", "KRW", "PYG", "RWF", "UGX", "UYI", "VND", "VUV", "XAF", "XOF", "XPF"];
    private static readonly string[] ThreeDecimals = ["BHD", "IQD", "JOD", "KWD", "LYD", "OMR", "TND"];
    private static readonly string[] FourDecimals = ["CLF", "UYW"];

    private Currency(string code, int decimals)
    {
        Code = code;
        Decimals = decimals;
    }

    /// <summary>The three upper-case letters of the code; null only for <c>default</c>, which is not a currency.</summary>
    public string Code { get; }

    /// <summary>The number of decimals of the smallest unit.</summary>
    public int Decimals { get; }

    /// <summary>Whether this is <c>default</c>, which is not a currency.</summary>
    public bool IsDefault => Code is null;

    /// <summary>Whether the decimals are the ones <see cref="Of(string)"/> gives for the code, so that the code alone carries the currency across JSON and the database.</summary>
    public bool HasStandardDecimals => !IsDefault && Of(Code).Decimals == Decimals;

    /// <summary>The code, for storing or sending; refuses a currency that the code alone cannot carry (a default, or custom decimals).</summary>
    public string CodeForTransport()
        => HasStandardDecimals ? Code : throw new InvalidOperationException(IsDefault ? "Money needs a currency." : $"The currency {Code} has custom decimals ({Decimals}); only the code is sent or stored, so a currency must have the decimals ISO gives its code.");

    /// <summary>The currency with the code, with the decimals ISO 4217 gives it.</summary>
    /// <exception cref="ArgumentException">The code is not three letters A to Z.</exception>
    public static Currency Of(string code)
    {
        Validate(code);
        return new Currency(code, ZeroDecimals.Contains(code, StringComparer.Ordinal) ? 0 : ThreeDecimals.Contains(code, StringComparer.Ordinal) ? 3 : FourDecimals.Contains(code, StringComparer.Ordinal) ? 4 : 2);
    }

    /// <summary>A currency with decimals of its own (a code that ISO does not list, a unit of account). **In-process only**: JSON and the database carry only the code, so they refuse a currency whose decimals differ from what <see cref="Of(string)"/> gives for the code (<see cref="HasStandardDecimals"/>).</summary>
    public static Currency Of(string code, int decimals)
    {
        Validate(code);
        ArgumentOutOfRangeException.ThrowIfNegative(decimals);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(decimals, 4);
        return new Currency(code, decimals);
    }

    private static void Validate(string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        if (code.Length != 3 || code.Any(static c => c is < 'A' or > 'Z'))
        {
            throw new ArgumentException($"'{code}' is not a currency code: three upper-case letters A to Z are required.", nameof(code));
        }
    }

    /// <inheritdoc />
    public override string ToString() => Code ?? "(no currency)";
}

/// <summary>Thrown when an operation mixes two currencies: money of different currencies is never added, compared or divided without an explicit conversion.</summary>
public sealed class CurrencyMismatchException : InvalidOperationException
{
    /// <summary>Creates the exception.</summary>
    public CurrencyMismatchException(Currency left, Currency right)
        : base($"The currencies differ: {left} and {right}. Convert one of them first.")
    {
    }

    /// <summary>Creates the exception.</summary>
    public CurrencyMismatchException()
        : base("The currencies differ.")
    {
    }

    /// <summary>Creates the exception.</summary>
    public CurrencyMismatchException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception.</summary>
    public CurrencyMismatchException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// An amount of money in a currency, as an exact decimal. Arithmetic is exact and never rounds by itself: multiplying by a rate or a percentage can produce more decimals than the currency has, and rounding is an explicit step
/// (<see cref="Round(RoundingMode)"/>) with an explicit mode, done where the business rule says (per line, per rate group, at the total). Never use <c>double</c> or <c>float</c> for money.
/// </summary>
[JsonConverter(typeof(MoneyJsonConverter))]
public readonly record struct Money : IComparable<Money>
{
    /// <summary>Creates money. The amount keeps all its decimals; round it where the rule says.</summary>
    public Money(decimal amount, Currency currency)
    {
        if (currency.IsDefault)
        {
            throw new ArgumentException("Money needs a currency.", nameof(currency));
        }

        Amount = amount;
        Currency = currency;
    }

    /// <summary>The amount.</summary>
    public decimal Amount { get; }

    /// <summary>The currency.</summary>
    public Currency Currency { get; }

    /// <summary>Zero in the currency.</summary>
    public static Money Zero(Currency currency) => new(0m, currency);

    /// <summary>Whether the amount has no more decimals than the currency's smallest unit, so it can be stored and shown exactly.</summary>
    public bool IsRounded => Amount == decimal.Round(Amount, Currency.Decimals, MidpointRounding.ToZero);

    /// <summary>Adds money of the same currency.</summary>
    public static Money operator +(Money left, Money right) => new(left.Amount + right.Amount, Same(left, right));

    /// <summary>Subtracts money of the same currency.</summary>
    public static Money operator -(Money left, Money right) => new(left.Amount - right.Amount, Same(left, right));

    /// <summary>The negated amount.</summary>
    public static Money operator -(Money value) => new(-value.Amount, value.Currency);

    /// <summary>Multiplies by a factor, exactly (a quantity, a rate). Round the result where the rule says.</summary>
    public static Money operator *(Money value, decimal factor) => new(value.Amount * factor, value.Currency);

    /// <summary>Multiplies by a factor, exactly.</summary>
    public static Money operator *(decimal factor, Money value) => value * factor;

    /// <summary>Divides by a divisor, exactly as far as <c>decimal</c> goes. Round the result where the rule says.</summary>
    public static Money operator /(Money value, decimal divisor) => new(value.Amount / divisor, value.Currency);

    /// <summary>Adds money of the same currency.</summary>
    public static Money Add(Money left, Money right) => left + right;

    /// <summary>Subtracts money of the same currency.</summary>
    public static Money Subtract(Money left, Money right) => left - right;

    /// <summary>Multiplies by a factor, exactly.</summary>
    public Money Multiply(decimal factor) => this * factor;

    /// <summary>Divides by a divisor.</summary>
    public Money Divide(decimal divisor) => this / divisor;

    /// <summary>Whether the first amount is larger; the currencies must be the same.</summary>
    public static bool operator >(Money left, Money right) => left.CompareTo(right) > 0;

    /// <summary>Whether the first amount is smaller; the currencies must be the same.</summary>
    public static bool operator <(Money left, Money right) => left.CompareTo(right) < 0;

    /// <summary>Whether the first amount is larger or equal; the currencies must be the same.</summary>
    public static bool operator >=(Money left, Money right) => left.CompareTo(right) >= 0;

    /// <summary>Whether the first amount is smaller or equal; the currencies must be the same.</summary>
    public static bool operator <=(Money left, Money right) => left.CompareTo(right) <= 0;

    /// <inheritdoc />
    public int CompareTo(Money other) => Amount.CompareTo(new Money(other.Amount, Same(this, other)).Amount);

    /// <summary>Rounds to the decimals of the currency.</summary>
    public Money Round(RoundingMode mode = RoundingMode.HalfAwayFromZero) => Round(Currency.Decimals, mode);

    /// <summary>Rounds to a number of decimals (for example a unit price kept with more decimals than the currency).</summary>
    public Money Round(int decimals, RoundingMode mode = RoundingMode.HalfAwayFromZero)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(decimals);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(decimals, 28);
        return new Money(decimal.Round(Amount, decimals, Midpoint(mode)), Currency);
    }

    /// <summary>A percentage of the amount, rounded to the currency's decimals: <c>amount * percent / 100</c>.</summary>
    public Money Percent(decimal percent, RoundingMode mode = RoundingMode.HalfAwayFromZero) => (this * percent / 100m).Round(mode);

    /// <summary>
    /// The amount in another currency: <paramref name="rate"/> is how many units of <paramref name="to"/> one unit of this currency is worth. The result is rounded to the decimals of <paramref name="to"/>.
    /// </summary>
    public Money Convert(Currency to, decimal rate, RoundingMode mode = RoundingMode.HalfAwayFromZero)
    {
        if (rate <= 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(rate), "A conversion rate is positive.");
        }

        return new Money(Amount * rate, to).Round(mode);
    }

    /// <summary>
    /// Splits the amount in proportion to <paramref name="ratios"/> without losing or inventing a smallest unit: every part is a whole number of smallest units and the parts add up to the amount exactly
    /// (the leftover units go to the parts with the largest remainders, the earlier part first on a tie). The amount must be rounded to the currency's decimals.
    /// </summary>
    public Money[] Allocate(params decimal[] ratios)
    {
        ArgumentNullException.ThrowIfNull(ratios);
        if (ratios.Length == 0 || ratios.Any(static r => r < 0m) || ratios.Sum() <= 0m)
        {
            throw new ArgumentException("Ratios are at least one, none is negative, and their sum is positive.", nameof(ratios));
        }

        if (!IsRounded)
        {
            throw new InvalidOperationException("Round the amount to the currency's decimals before allocating it.");
        }

        var currency = Currency;
        var unit = new decimal(1, 0, 0, false, (byte)currency.Decimals);
        var units = decimal.Round(Amount / unit, 0, MidpointRounding.ToZero);
        var total = ratios.Sum();
        var exact = ratios.Select(r => units * r / total).ToArray();
        var parts = exact.Select(static e => decimal.Round(e, 0, MidpointRounding.ToZero)).ToArray();
        var leftover = (int)(units - parts.Sum());
        var step = units >= 0m ? 1m : -1m;
        foreach (var index in Enumerable.Range(0, parts.Length).OrderByDescending(i => Math.Abs(exact[i] - parts[i])).ThenBy(static i => i).Take(Math.Abs(leftover)))
        {
            parts[index] += step;
        }

        return [.. parts.Select(p => new Money(p * unit, currency))];
    }

    /// <summary>The sum of money of one currency; an empty sequence needs <paramref name="currency"/> for its zero.</summary>
    public static Money Sum(Currency currency, System.Collections.Generic.IEnumerable<Money> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        return values.Aggregate(Zero(currency), static (sum, value) => sum + value);
    }

    /// <summary>The amount and the code, for example <c>1234.50 CZK</c>, in the invariant culture.</summary>
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Amount.ToString("F" + Math.Max(Currency.Decimals, Scale(Amount)), CultureInfo.InvariantCulture)} {Currency}");

    internal static int Scale(decimal value) => (decimal.GetBits(value)[3] >> 16) & 0xFF;

    private static Currency Same(Money left, Money right)
        => left.Currency.Code == right.Currency.Code ? left.Currency : throw new CurrencyMismatchException(left.Currency, right.Currency);

    private static MidpointRounding Midpoint(RoundingMode mode) => mode switch
    {
        RoundingMode.HalfAwayFromZero => MidpointRounding.AwayFromZero,
        RoundingMode.HalfToEven => MidpointRounding.ToEven,
        RoundingMode.TowardZero => MidpointRounding.ToZero,
        RoundingMode.Floor => MidpointRounding.ToNegativeInfinity,
        RoundingMode.Ceiling => MidpointRounding.ToPositiveInfinity,
        _ => throw new ArgumentOutOfRangeException(nameof(mode)),
    };
}
