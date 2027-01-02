using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Eolent.Kernel.Errors;

namespace Eolent.Kernel.Domain;

/// <summary>
/// The value of a JSON field (spec/api-conventions.md section 4, hub ADR 0050): a JSON object of a shape that the contract does not fix. Give an entity a property of this type and the data layer keeps it
/// (<c>jsonb</c> in PostgreSQL, <c>nvarchar(max)</c> that is checked to be JSON in SQL Server), the description shows an object with any properties, the audit log records it without its secret members.
/// The value does not change; a new one replaces it. <see cref="Check"/> says what is wrong with a value a caller sent: call it before the value is saved.
/// </summary>
/// <remarks>
/// <see cref="Text"/> is the value without insignificant white space, escaped only where JSON asks for it, a whole number written as one and another number as a double. A name that is twice in one
/// object keeps its last value. Two values are equal when they are equal as JSON, whatever the order of their members.
/// </remarks>
[JsonConverter(typeof(JsonFieldConverter))]
public sealed class JsonField : IEquatable<JsonField>
{
    /// <summary>The largest length of a field that names none.</summary>
    public const int DefaultMaxLength = 20_000;

    /// <summary>The largest length a field can have.</summary>
    public const int MaxLength = 40_000;

    /// <summary>How deep a value can be nested, the object itself being the first level.</summary>
    public const int MaxDepth = 32;

    private const long LargestWholeNumber = 9_007_199_254_740_992;

    private readonly JsonElement _value;

    private JsonField(string? text)
    {
        Text = text ?? string.Empty;
        IsAcceptable = text is not null;
        if (text is not null)
        {
            using var document = JsonDocument.Parse(text);
            _value = document.RootElement.Clone();
        }
    }

    /// <summary>The value as JSON text without insignificant white space; empty when <see cref="IsAcceptable"/> is false.</summary>
    public string Text { get; }

    /// <summary>The value as a JSON element.</summary>
    /// <exception cref="InvalidOperationException">The value is not acceptable.</exception>
    public JsonElement Value => IsAcceptable ? _value : throw NotAcceptable();

    /// <summary>
    /// False for what is no value of a JSON field: something that is not an object, nests deeper than <see cref="MaxDepth"/>, or has the character U+0000, half of a surrogate pair or a number that is no double.
    /// Only a value read from a request can be so; it is never saved.
    /// </summary>
    public bool IsAcceptable { get; }

    /// <summary>The value of <paramref name="json"/>.</summary>
    /// <exception cref="FormatException">The text is not JSON, or not a value of a JSON field.</exception>
    public static JsonField Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = MaxDepth + 1 });
            var field = From(document.RootElement);
            return field.IsAcceptable ? field : throw new FormatException("The text is not a value of a JSON field: an object, nested at most 32 deep, without the character U+0000.");
        }
        catch (JsonException exception)
        {
            throw new FormatException("The text is not a value of a JSON field: it is not JSON, or it is nested more than 32 deep.", exception);
        }
    }

    /// <summary>The value of <paramref name="element"/>, which may not be acceptable (<see cref="IsAcceptable"/>).</summary>
    public static JsonField From(JsonElement element)
    {
        var text = new StringBuilder();
        return new JsonField(element.ValueKind == JsonValueKind.Object && Write(text, element, 1) ? text.ToString() : null);
    }

    /// <summary>What is wrong with the value for a field of this length, or null: <c>Invalid</c> or <c>TooLong</c> at <paramref name="bodyPointer"/>.</summary>
    public ValidationItem? Check(string bodyPointer, int maxLength = DefaultMaxLength)
    {
        if (!IsAcceptable)
        {
            return ValidationItem.Invalid(bodyPointer);
        }

        return Text.Length > maxLength
            ? new ValidationItem("Eolent.Validation.TooLong", bodyPointer, Arguments: new Dictionary<string, object?>(StringComparer.Ordinal) { ["maxLength"] = maxLength })
            : null;
    }

    /// <inheritdoc />
    public bool Equals(JsonField? other)
        // DeepEquals matches the members of an object by name, whatever their order (jsonb returns its own); the text comparison only saves the work when the order is the same.
        => other is not null && (ReferenceEquals(this, other) || (IsAcceptable && other.IsAcceptable && (Text == other.Text || JsonElement.DeepEquals(_value, other._value))));

    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as JsonField);

    /// <inheritdoc />
    public override int GetHashCode() => IsAcceptable ? _value.GetPropertyCount() : -1;

    /// <inheritdoc />
    public override string ToString() => Text;

    private static InvalidOperationException NotAcceptable() => new("The value is not a value of a JSON field; check it (JsonField.Check) before it is used.");

    private static bool Write(StringBuilder text, JsonElement element, int depth)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                return depth <= MaxDepth && WriteObject(text, element, depth);
            case JsonValueKind.Array:
                if (depth > MaxDepth)
                {
                    return false;
                }

                text.Append('[');
                var first = true;
                foreach (var item in element.EnumerateArray())
                {
                    if (!first)
                    {
                        text.Append(',');
                    }

                    first = false;
                    if (!Write(text, item, depth + 1))
                    {
                        return false;
                    }
                }

                text.Append(']');
                return true;
            case JsonValueKind.String:
                try
                {
                    return WriteString(text, element.GetString()!);
                }
                catch (InvalidOperationException)
                {
                    // Half of a surrogate pair.
                    return false;
                }

            case JsonValueKind.Number:
                return WriteNumber(text, element);
            default:
                text.Append(element.GetRawText());
                return true;
        }
    }

    private static bool WriteObject(StringBuilder text, JsonElement element, int depth)
    {
        var members = new OrderedDictionary<string, JsonElement>(StringComparer.Ordinal);
        try
        {
            foreach (var member in element.EnumerateObject())
            {
                members[member.Name] = member.Value;
            }
        }
        catch (InvalidOperationException)
        {
            return false;
        }

        text.Append('{');
        foreach (var (name, value) in members)
        {
            if (text[^1] != '{')
            {
                text.Append(',');
            }

            if (!WriteString(text, name))
            {
                return false;
            }

            text.Append(':');
            if (!Write(text, value, depth + 1))
            {
                return false;
            }
        }

        text.Append('}');
        return true;
    }

    // Escaped as little as JSON allows, so that the length is the one of the value and not of a choice of escapes.
    private static bool WriteString(StringBuilder text, string value)
    {
        text.Append('"');
        for (var i = 0; i < value.Length; i++)
        {
            var character = value[i];
            if (char.IsSurrogate(character))
            {
                if (!char.IsHighSurrogate(character) || i + 1 == value.Length || !char.IsLowSurrogate(value[i + 1]))
                {
                    return false;
                }

                text.Append(character).Append(value[++i]);
                continue;
            }

            switch (character)
            {
                case '\0':
                    return false;
                case '"':
                    text.Append("\\\"");
                    break;
                case '\\':
                    text.Append(@"\\");
                    break;
                case '\b':
                    text.Append("\\b");
                    break;
                case '\t':
                    text.Append("\\t");
                    break;
                case '\n':
                    text.Append("\\n");
                    break;
                case '\f':
                    text.Append("\\f");
                    break;
                case '\r':
                    text.Append("\\r");
                    break;
                case < ' ':
                    text.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
                    break;
                default:
                    text.Append(character);
                    break;
            }
        }

        text.Append('"');
        return true;
    }

    private static bool WriteNumber(StringBuilder text, JsonElement element)
    {
        if (element.TryGetInt64(out var whole) && whole is >= -LargestWholeNumber and <= LargestWholeNumber)
        {
            text.Append(whole.ToString(CultureInfo.InvariantCulture));
            return true;
        }

        if (!element.TryGetDouble(out var number) || !double.IsFinite(number))
        {
            return false;
        }

        text.Append(number is >= -LargestWholeNumber and <= LargestWholeNumber && number == Math.Truncate(number)
            ? ((long)number).ToString(CultureInfo.InvariantCulture)
            : number.ToString("R", CultureInfo.InvariantCulture));
        return true;
    }
}

/// <summary>Reads any JSON value, so that a value that is no object is refused by <see cref="JsonField.Check"/> at its pointer, and writes the value as it is.</summary>
public sealed class JsonFieldConverter : JsonConverter<JsonField>
{
    /// <inheritdoc />
    public override JsonField? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        return JsonField.From(document.RootElement);
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, JsonField value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(value);
        if (!value.IsAcceptable)
        {
            writer.WriteNullValue();
            return;
        }

        value.Value.WriteTo(writer);
    }
}
