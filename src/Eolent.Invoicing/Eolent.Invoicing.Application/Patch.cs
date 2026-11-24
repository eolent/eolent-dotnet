using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Eolent.Kernel.Errors;

namespace Eolent.Invoicing.Application;

/// <summary>
/// A JSON Merge Patch (RFC 7396) of text, number, date and boolean properties: a property that is absent is left alone, <c>null</c> clears it. Values are read as the text they came as; a value of the wrong
/// JSON type is a validation error naming the property. Numbers and dates are parsed on demand and a value that does not parse is a validation error too.
/// </summary>
public sealed class Patch
{
    private readonly Dictionary<string, string?> _values = new(StringComparer.Ordinal);
    private readonly List<ValidationItem> _problems = [];

    private Patch()
    {
    }

    /// <summary>Reads the properties in <paramref name="names"/> from a JSON object; <paramref name="booleans"/> are true or false, <paramref name="numbers"/> are numbers, the rest are text.</summary>
    public static Patch Read(JsonElement body, IReadOnlyCollection<string> names, IReadOnlyCollection<string>? booleans = null, IReadOnlyCollection<string>? numbers = null)
    {
        ArgumentNullException.ThrowIfNull(names);
        if (body.ValueKind != JsonValueKind.Object)
        {
            throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        }

        var patch = new Patch();
        foreach (var name in names)
        {
            if (!body.TryGetProperty(name, out var value))
            {
                continue;
            }

            var isBoolean = booleans?.Contains(name) == true;
            var isNumber = numbers?.Contains(name) == true;
            switch (value.ValueKind)
            {
                case JsonValueKind.Null when !isBoolean:
                    patch._values[name] = null;
                    break;
                case JsonValueKind.String when !isBoolean && !isNumber:
                    patch._values[name] = value.GetString();
                    break;
                case JsonValueKind.True or JsonValueKind.False when isBoolean:
                    patch._values[name] = value.GetBoolean() ? "true" : "false";
                    break;
                case JsonValueKind.Number when isNumber:
                    patch._values[name] = value.GetRawText();
                    break;
                default:
                    patch._problems.Add(ValidationItem.Invalid(name));
                    break;
            }
        }

        return patch;
    }

    /// <summary>Whether the patch names the property.</summary>
    public bool Has(string name) => _values.ContainsKey(name);

    /// <summary>The new text of a property (null clears it).</summary>
    public string? Get(string name) => _values.GetValueOrDefault(name);

    /// <summary>The text of a property after the patch.</summary>
    public string? Apply(string name, string? current) => _values.TryGetValue(name, out var value) ? value : current;

    /// <summary>The new value of a number property, null when cleared; a validation error when it is not a number.</summary>
    public decimal? Number(string name)
    {
        var text = Get(name);
        if (text is null)
        {
            return null;
        }

        return decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : throw Invalid(name);
    }

    /// <summary>The new value of a whole-number property, null when cleared; a validation error when it is not a whole number that fits.</summary>
    public int? WholeNumber(string name)
    {
        var value = Number(name);
        if (value is null)
        {
            return null;
        }

        return value == decimal.Truncate(value.Value) && value >= int.MinValue && value <= int.MaxValue ? (int)value : throw Invalid(name);
    }

    /// <summary>The new value of a date property (yyyy-MM-dd), null when cleared; a validation error when it is not a date.</summary>
    public DateOnly? Date(string name)
    {
        var text = Get(name);
        if (text is null)
        {
            return null;
        }

        return DateOnly.TryParseExact(text, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var value) ? value : throw Invalid(name);
    }

    /// <summary>The new value of an identifier property, null when cleared; a validation error when it is not an identifier.</summary>
    public Guid? Id(string name)
    {
        var text = Get(name);
        if (text is null)
        {
            return null;
        }

        return Guid.TryParse(text, out var value) ? value : throw Invalid(name);
    }

    /// <summary>Throws when a value had the wrong type.</summary>
    public void ThrowIfInvalid()
    {
        if (_problems.Count > 0)
        {
            throw new EolentValidationException(_problems);
        }
    }

    private static EolentValidationException Invalid(string name) => new([ValidationItem.Invalid(name)]);
}
