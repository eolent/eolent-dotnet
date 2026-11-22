using System;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Eolent.Kernel.Monetary;

/// <summary>
/// Money in JSON: <c>{ "amount": "1234.50", "currency": "CZK" }</c>. The amount is a string so that no client turns it into a floating-point number on the way; it always has at least the decimals of the currency.
/// Reading also accepts a JSON number for the amount. Reading is lenient about decimals: an amount with more decimals than the currency comes in as it is, and rounding it is the caller's job (<c>Round</c>); the data layer refuses to save money that is not rounded to four decimals. A money value with no currency, a currency that is not three letters, or an amount that is not a decimal is refused.
/// </summary>
public sealed class MoneyJsonConverter : JsonConverter<Money>
{
    /// <inheritdoc />
    public override Money Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("Money is an object with an amount and a currency.");
        }

        decimal? amount = null;
        string? code = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var name = reader.GetString();
            reader.Read();
            switch (name)
            {
                case "amount":
                    amount = reader.TokenType switch
                    {
                        JsonTokenType.String when decimal.TryParse(reader.GetString(), NumberStyles.Number & ~NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var parsed) => parsed,
                        // A number that decimal cannot hold (1e40) is a bad body, a 400, not a failure of the server.
                        JsonTokenType.Number when reader.TryGetDecimal(out var number) => number,
                        _ => throw new JsonException("The amount of money is a decimal number that fits, as a string or a number."),
                    };
                    break;
                case "currency":
                    code = reader.TokenType == JsonTokenType.String ? reader.GetString() : throw new JsonException("The currency of money is a three-letter code.");
                    break;
                default:
                    reader.Skip();
                    break;
            }
        }

        if (amount is null || code is null)
        {
            throw new JsonException("Money needs an amount and a currency.");
        }

        try
        {
            return new Money(amount.Value, Currency.Of(code));
        }
        catch (ArgumentException exception)
        {
            throw new JsonException(exception.Message, exception);
        }
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, Money value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        var code = Transport(value.Currency);
        writer.WriteStartObject();
        writer.WriteString("amount", value.Amount.ToString("F" + Math.Max(value.Currency.Decimals, Money.Scale(value.Amount)), CultureInfo.InvariantCulture));
        writer.WriteString("currency", code);
        writer.WriteEndObject();
    }

    internal static string Transport(Currency currency)
    {
        try
        {
            return currency.CodeForTransport();
        }
        catch (InvalidOperationException exception)
        {
            throw new JsonException(exception.Message, exception);
        }
    }
}

/// <summary>A currency in JSON: its three-letter code.</summary>
public sealed class CurrencyJsonConverter : JsonConverter<Currency>
{
    /// <inheritdoc />
    public override Currency Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        try
        {
            return Currency.Of(reader.TokenType == JsonTokenType.String ? reader.GetString()! : throw new JsonException("A currency is a three-letter code."));
        }
        catch (ArgumentException exception)
        {
            throw new JsonException(exception.Message, exception);
        }
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, Currency value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue(MoneyJsonConverter.Transport(value));
    }
}
