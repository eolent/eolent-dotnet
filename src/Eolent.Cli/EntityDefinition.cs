using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Eolent.Cli;

/// <summary>The types a generated field can have.</summary>
internal enum FieldType
{
    String,
    Int,
    Long,
    Decimal,
    Bool,
    Date,
    DateTime,
    Guid,
}

/// <summary>One field of a generated entity, as <c>--field name:type[:option]...</c> describes it.</summary>
/// <param name="Name">The name in code (PascalCase).</param>
/// <param name="Type">The type.</param>
/// <param name="Required">Whether a value is required.</param>
/// <param name="Length">The longest text (a string field).</param>
/// <param name="Precision">The number of digits of a decimal.</param>
/// <param name="Scale">The number of digits after the decimal point.</param>
/// <param name="Reference">The entity of the same module whose id this guid field holds (<c>ref=Ticket</c>), or null: the screens then offer a picker of that entity instead of a text box.</param>
internal sealed record EntityField(string Name, FieldType Type, bool Required, int Length, int Precision, int Scale, string? Reference = null)
{
    /// <summary>The name on the wire (camelCase).</summary>
    public string Wire => char.ToLowerInvariant(Name[0]) + Name[1..];

    /// <summary>The C# type without a question mark.</summary>
    public string Clr => Type switch
    {
        FieldType.String => "string",
        FieldType.Int => "int",
        FieldType.Long => "long",
        FieldType.Decimal => "decimal",
        FieldType.Bool => "bool",
        FieldType.Date => "DateOnly",
        FieldType.DateTime => "DateTimeOffset",
        _ => "Guid",
    };

    /// <summary>Whether the type is a value type (so that "no value" needs a nullable type).</summary>
    public bool IsValue => Type != FieldType.String;

    /// <summary>The type of the property of the entity and of the response: required text and value types are not nullable.</summary>
    public string PropertyType => Required ? Clr : Clr + "?";

    /// <summary>The type of the parameter of the create record: a value that is required is still nullable, so that a missing one is told apart from zero.</summary>
    public string CreateType => Type == FieldType.String ? PropertyType : Clr + "?";

    /// <summary>The type of the property of the change: every one is nullable (an absent property leaves the field alone).</summary>
    public string ChangeType => Clr + "?";

    /// <summary>A literal of a valid value, for the generated tests.</summary>
    public string Sample => Type switch
    {
        FieldType.String => "\"Sample\"",
        FieldType.Int => "1",
        FieldType.Long => "1L",
        FieldType.Decimal => "1.5m",
        FieldType.Bool => "true",
        FieldType.Date => "new DateOnly(2026, 1, 31)",
        FieldType.DateTime => "new DateTimeOffset(2026, 1, 31, 12, 0, 0, TimeSpan.Zero)",
        _ => "Guid.Parse(\"11111111-1111-4111-8111-111111111111\")",
    };

    /// <summary>A literal of another valid value.</summary>
    public string OtherSample => Type switch
    {
        FieldType.String => "\"Other\"",
        FieldType.Int => "2",
        FieldType.Long => "2L",
        FieldType.Decimal => "2.5m",
        FieldType.Bool => "false",
        FieldType.Date => "new DateOnly(2026, 2, 28)",
        FieldType.DateTime => "new DateTimeOffset(2026, 2, 28, 12, 0, 0, TimeSpan.Zero)",
        _ => "Guid.Parse(\"22222222-2222-4222-8222-222222222222\")",
    };
}

/// <summary>The entity <c>eolent entity add</c> generates: its names and its fields.</summary>
internal sealed partial record EntityDefinition(string Name, string Plural, IReadOnlyList<EntityField> Fields, bool Delete = false, string DeletePermission = "Delete", bool Create = true, bool Update = true)
{
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase) { "Id", "TenantId", "CreatedAt", "UpdatedAt", "Version", "Cleared" };

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9]*$")]
    private static partial Regex Identifier();

    /// <summary>The field that names a row in lookups, searches and tests: the first required text field, or the first text field.</summary>
    public EntityField Display => Fields.FirstOrDefault(static f => f.Type == FieldType.String && f.Required) ?? Fields.First(static f => f.Type == FieldType.String);

    /// <summary>Reads the <c>--field</c> texts; the problem is the message for a command line that is wrong, or null.</summary>
    public static (IReadOnlyList<EntityField> Fields, string? Problem) ParseFields(IReadOnlyList<string> texts)
    {
        ArgumentNullException.ThrowIfNull(texts);
        if (texts.Count == 0)
        {
            return ([new EntityField("Name", FieldType.String, true, 100, 0, 0)], null);
        }

        var fields = new List<EntityField>();
        foreach (var text in texts)
        {
            var (field, problem) = ParseField(text);
            if (field is null)
            {
                return ([], problem);
            }

            if (fields.Any(f => string.Equals(f.Name, field.Name, StringComparison.OrdinalIgnoreCase)))
            {
                return ([], $"the field \"{field.Name}\" is given twice");
            }

            fields.Add(field);
        }

        return fields.Any(static f => f.Type == FieldType.String) ? (fields, null) : ([], "give at least one text field (string): the first one names a row in lookups and searches");
    }

    private static (EntityField? Field, string? Problem) ParseField(string text)
    {
        var parts = text.Split(':');
        if (parts.Length < 2 || !Identifier().IsMatch(parts[0]))
        {
            return (null, $"the field \"{text}\" is not name:type[:option]... (name: letters and digits)");
        }

        var name = char.ToUpperInvariant(parts[0][0]) + parts[0][1..];
        if (Reserved.Contains(name))
        {
            return (null, $"\"{name}\" is a field of every entity or of a change; choose another name");
        }

        FieldType? type = parts[1].ToUpperInvariant() switch
        {
            "STRING" => FieldType.String,
            "INT" => FieldType.Int,
            "LONG" => FieldType.Long,
            "DECIMAL" => FieldType.Decimal,
            "BOOL" => FieldType.Bool,
            "DATE" => FieldType.Date,
            "DATETIME" => FieldType.DateTime,
            "GUID" => FieldType.Guid,
            _ => null,
        };
        if (type is null)
        {
            return (null, $"the type \"{parts[1]}\" of \"{name}\" is not one of string, int, long, decimal, bool, date, datetime, guid");
        }

        var required = false;
        int? length = null;
        (int, int)? precision = null;
        string? reference = null;
        foreach (var option in parts.Skip(2))
        {
            if (option.Equals("required", StringComparison.OrdinalIgnoreCase) && !required)
            {
                required = true;
            }
            else if (length is null && type == FieldType.String && LooksLikeLength(option) && !TryLength(option, out _))
            {
                return (null, $"the length of \"{name}\" must be a whole number from 1 to {MaxLength} (\"{option}\"); there is no unbounded text type yet: give {MaxLength} and widen it in the validators and the model by hand if the text can be longer");
            }
            else if (length is null && TryLength(option, out var parsed))
            {
                if (type != FieldType.String)
                {
                    return (null, $"a length is for a string field; \"{name}\" is {parts[1]}");
                }

                length = parsed;
            }
            else if (precision is null && option.StartsWith("precision=", StringComparison.OrdinalIgnoreCase))
            {
                var numbers = option["precision=".Length..].Split(',');
                if (type != FieldType.Decimal || numbers.Length != 2 || !int.TryParse(numbers[0], NumberStyles.None, CultureInfo.InvariantCulture, out var p) || !int.TryParse(numbers[1], NumberStyles.None, CultureInfo.InvariantCulture, out var s) || p is < 1 or > 38 || s > p)
                {
                    return (null, $"precision=P,S is for a decimal field (1 <= P <= 38, S <= P); \"{name}\" has \"{option}\"");
                }

                precision = (p, s);
            }
            else if (reference is null && option.StartsWith("ref=", StringComparison.OrdinalIgnoreCase))
            {
                var target = option["ref=".Length..];
                if (type != FieldType.Guid || !Identifier().IsMatch(target) || !char.IsAsciiLetterUpper(target[0]))
                {
                    return (null, $"ref=Entity is for a guid field and names an entity of the module (one word starting with a capital letter); \"{name}\" has \"{option}\"");
                }

                reference = target;
            }
            else
            {
                return (null, $"the option \"{option}\" of \"{name}\" is not required, a length, precision=P,S or ref=Entity (each once)");
            }
        }

        return (new EntityField(name, type.Value, required, length ?? 100, precision?.Item1 ?? 18, precision?.Item2 ?? 4, reference), null);
    }

    private const int MaxLength = 4000;

    private static bool LooksLikeLength(string option)
        => option.StartsWith("len=", StringComparison.OrdinalIgnoreCase) || (option.Length > 0 && option.All(char.IsAsciiDigit));

    private static bool TryLength(string option, out int length)
    {
        var text = option.StartsWith("len=", StringComparison.OrdinalIgnoreCase) ? option[4..] : option;
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out length) && length is >= 1 and <= MaxLength;
    }
}
