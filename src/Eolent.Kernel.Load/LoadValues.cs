using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eolent.Kernel.Domain;

namespace Eolent.Kernel.Load;

// One old row, transformed: what is written, what it refers to and the hash of both.
internal sealed class PreparedRow
{
    public string? LegacyId { get; set; }

    public string? FullKey { get; set; }

    public string? LegacyKey { get; set; }

    public string Hash { get; set; } = string.Empty;

    public JsonObject Values { get; } = [];

    // The reference fields that were resolved through a tombstone, to what an erasure left behind.
    public HashSet<string> Erased { get; } = new(StringComparer.Ordinal);

    // The legacy identifier each reference field points to; the new id is looked up in the map.
    public List<(PlanField Field, string LegacyId)> References { get; } = [];

    public LoadRowException? Rejection { get; set; }

    // Marks that the values alone give: a value that was put in.
    public List<(string Code, string Field)> Marks { get; } = [];

    public List<(string Field, string Rule, decimal Difference)> Changes { get; } = [];

    // Old users of this row that have no user here.
    public List<string> UnmatchedUsers { get; } = [];

    public bool InexactTime { get; set; }

    // Fields of "later" wait for the second pass.
    public bool Pending { get; set; }
}

// The rules of section 3 and the values of section 12.1.
internal static class LoadValues
{
    public static bool IsSupported(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        return type.IsEnum || type == typeof(string) || type == typeof(bool) || type == typeof(Guid) || type == typeof(DateOnly) || type == typeof(DateTimeOffset) || type == typeof(DateTime)
            || type == typeof(byte[]) || type == typeof(JsonField) || IsWhole(type) || type == typeof(decimal) || type == typeof(double) || type == typeof(float);
    }

    private static bool IsWhole(Type type) => Type.GetTypeCode(type) is >= TypeCode.SByte and <= TypeCode.UInt64 && !type.IsEnum;

    public static bool Keeps(PlanEntry entry, object?[] row) => Holds(entry.Mapping.Where, column => row[entry.Columns[column]]);

    public static bool Holds(IEnumerable<MappingCondition> conditions, Func<string, object?> read)
    {
        foreach (var condition in conditions)
        {
            var value = read(condition.Column);
            if (condition.Empty is { } empty)
            {
                if (empty != (value is null || value is string { Length: 0 }))
                {
                    return false;
                }

                continue;
            }

            if (value is null)
            {
                return false;
            }

            var text = Text(value, null);
            var wanted = condition.In ?? [condition.EqualTo!.Value];
            if (!wanted.Any(w => Text(Scalar(w), null) == text))
            {
                return false;
            }
        }

        return true;
    }

    // The key of a row as text, or null when a value of it is empty.
    public static string[]? Key(IEnumerable<object?> values)
    {
        var texts = new List<string>();
        foreach (var value in values)
        {
            if (value is null || value is string { Length: 0 })
            {
                return null;
            }

            if (value is LoadBadValue)
            {
                throw new LoadRowException(LoadRowException.Invalid);
            }

            texts.Add(LegacyIds.Text(value) ?? throw new LoadRefusedException($"A key column holds a {value.GetType().Name}, which cannot be a key."));
            Checked(texts[^1], null);
        }

        return [.. texts];
    }

    public static PreparedRow Prepare(LoadPlan plan, string source, PlanEntry entry, object?[] row, IReadOnlyDictionary<string, Guid?>? users = null)
    {
        var prepared = new PreparedRow();
        try
        {
            var key = Key(row.Take(entry.Read.KeyLength)) ?? throw new LoadRowException(LoadRowException.Required);
            (prepared.LegacyId, prepared.FullKey) = LegacyIds.Of(source, entry.Mapping.Name, key);
            prepared.LegacyKey = LegacyIds.Sha256(prepared.LegacyId);
            var hashed = new StringBuilder("1\n");
            foreach (var field in entry.Fields)
            {
                string? canonical;
                if (field.Target is { } target)
                {
                    canonical = Reference(source, entry, target, field, row);
                    if (canonical is not null)
                    {
                        prepared.References.Add((field, canonical));
                    }
                    else
                    {
                        prepared.Values[field.Name] = null;
                    }
                }
                else
                {
                    var (node, text) = Convert(plan, entry, field, row, prepared, users);
                    prepared.Values[field.Name] = node;
                    canonical = text;
                }

                // Empty fields are left out, so a field added to the mapping that is empty changes no hash.
                if (canonical is not null)
                {
                    hashed.Append(CultureInfo.InvariantCulture, $"{field.Name.Length}:{field.Name}{canonical.Length}:{canonical}");
                }
            }

            foreach (var name in entry.Empty)
            {
                prepared.Values[name] = null;
            }

            prepared.Hash = LegacyIds.Sha256(hashed.ToString());
        }
        catch (LoadRowException rejection)
        {
            prepared.Rejection = rejection;
        }

        return prepared;
    }

    private static string? Reference(string source, PlanEntry entry, PlanEntry target, PlanField field, object?[] row)
    {
        var values = field.Columns.Select(c => row[entry.Columns[c]]).ToList();
        if (values.All(static v => v is null || v is string { Length: 0 }))
        {
            return null;
        }

        var key = Key(values) ?? throw new LoadRowException(LoadRowException.Invalid, field.Name);
        return LegacyIds.Of(source, target.Mapping.Name, key).LegacyId;
    }

    // The value of a field as the request reads it, and its canonical text for the hash.
    public static (JsonNode? Node, string? Canonical) Convert(LoadPlan plan, PlanEntry entry, PlanField field, object?[] row, PreparedRow prepared, IReadOnlyDictionary<string, Guid?>? users)
    {
        var rule = field.Rule;
        object? Old(string column) => row[entry.Columns[column]] is var value && value is LoadBadValue ? throw new LoadRowException(LoadRowException.Invalid, field.Name) : value;
        object? Present(string column) => Old(column) is var value && value is string text && text.Trim().Length == 0 ? null : value;

        object? value;
        if (rule.User is { } column)
        {
            if (Old(column) is not { } old || old is string { Length: 0 })
            {
                return (null, null);
            }

            var key = Text(old, field.Name);
            if (users is not null && users.TryGetValue(key, out var user) && user is { } found)
            {
                return Typed(plan, field, Nullable.GetUnderlyingType(field.Property.PropertyType) ?? field.Property.PropertyType, found, prepared);
            }

            prepared.UnmatchedUsers.Add(key);
            return (null, null);
        }

        if (rule.Value is { } fixedValue)
        {
            value = Scalar(fixedValue);
        }
        else if (rule.Sum is not null)
        {
            var parts = rule.Sum.Select(Present).Where(static v => v is not null).ToList();
            try
            {
                value = parts.Count == 0 ? null : parts.Aggregate(0m, (sum, part) => sum + Number(part!, field.Name));
            }
            catch (OverflowException)
            {
                throw new LoadRowException(LoadRowException.Invalid, field.Name);
            }
        }
        else if (rule.Join is not null)
        {
            var parts = rule.Join.Select(Present).Where(static v => v is not null).Select(v => Text(v!, field.Name).Trim()).ToList();
            value = parts.Count == 0 ? null : string.Join(rule.Separator ?? " ", parts);
        }
        else if (rule.First is not null)
        {
            value = rule.First.Select(Present).FirstOrDefault(static v => v is not null);
        }
        else
        {
            value = Old(rule.Column!);
            if (field.Transform is { } transform)
            {
                // A module's transform gets an object as its JSON text, as it gets every value of a JSON column.
                value = transform.Apply(value is LoadJsonObject nested ? nested.Json : value);
            }

            if (rule.Map is { } map && value is not null && value is not string { Length: 0 })
            {
                value = map.TryGetValue(Text(value, field.Name), out var mapped) ? Scalar(mapped)
                    : rule.Else is { } otherwise ? Scalar(otherwise)
                    : throw new LoadRowException(LoadRowException.UnknownValue, field.Name);
            }
        }

        if (value is string s)
        {
            Checked(s, field.Name);
            var trimmed = s.Trim();
            value = trimmed.Length == 0 && !rule.KeepEmpty ? null : trimmed;
            if (trimmed.Length != s.Length)
            {
                prepared.Changes.Add((field.Name, value is null ? "blank" : "trimmed", 0));
            }
        }

        if (value is null && rule.Default is { } otherwiseGiven)
        {
            value = Scalar(otherwiseGiven);
            prepared.Marks.Add(("defaulted", field.Name));
        }

        return value is null ? (null, null) : Typed(plan, field, Nullable.GetUnderlyingType(field.Property.PropertyType) ?? field.Property.PropertyType, value, prepared);
    }

    // An old value of the history as the field would hold it; false when it cannot be read as the field's type.
    public static bool TryCarry(LoadPlan plan, PlanField field, object? value, out JsonNode? node)
    {
        node = null;
        try
        {
            if (value is LoadBadValue)
            {
                return false;
            }

            if (value is not null && field.Transform is { } transform)
            {
                value = transform.Apply(value);
            }

            if (value is string blank && blank.Trim().Length == 0)
            {
                value = null;
            }

            if (value is null)
            {
                return true;
            }

            if (field.Rule.Map is { } map)
            {
                value = map.TryGetValue(Text(value, field.Name), out var mapped) ? Scalar(mapped)
                    : field.Rule.Else is { } otherwise ? Scalar(otherwise)
                    : throw new LoadRowException(LoadRowException.UnknownValue, field.Name);
            }

            if (value is string s)
            {
                Checked(s, field.Name);
                value = s.Trim();
            }

            var type = Nullable.GetUnderlyingType(field.Property.PropertyType) ?? field.Property.PropertyType;
            if (type.IsEnum)
            {
                // Only a name of the enum: any other text is not carried.
                var name = Text(value, field.Name);
                var known = Enum.GetNames(type).FirstOrDefault(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
                node = known is null ? null : JsonValue.Create(known);
                return known is not null;
            }

            node = Typed(plan, field, type, value, new PreparedRow()).Node;
            return true;
        }
        catch (LoadRowException)
        {
            return false;
        }
    }

    private static (JsonNode Node, string Canonical) Typed(LoadPlan plan, PlanField planned, Type type, object value, PreparedRow prepared)
    {
        var field = planned.Name;
        static (JsonNode, string) Of(string text) => (JsonValue.Create(text), text);
        var wrong = new LoadRowException(LoadRowException.Invalid, field);
        if (type == typeof(string) || type.IsEnum)
        {
            return Of(Text(value, field));
        }

        // JSON text, a column of a JSON type, which a source reads as text, or an object in a folder of JSON files (spec/load.md section 3). The length is the target's to check.
        if (type == typeof(JsonField))
        {
            try
            {
                var parsed = JsonField.Parse(value is LoadJsonObject nested ? nested.Json : value as string ?? throw wrong);
                return (JsonNode.Parse(parsed.Text)!, parsed.Text);
            }
            catch (FormatException)
            {
                throw wrong;
            }
        }

        if (type == typeof(bool))
        {
            var flag = value as bool? ?? (value is string text && bool.TryParse(text, out var parsed) ? parsed : throw wrong);
            return (JsonValue.Create(flag), flag ? "true" : "false");
        }

        if (IsWhole(type) || type == typeof(decimal) || type == typeof(double) || type == typeof(float))
        {
            var number = Number(value, field);
            if (planned.Scale is { } scale && decimal.Round(number, scale, MidpointRounding.AwayFromZero) is var rounded && rounded != number)
            {
                prepared.Changes.Add((field, "rounded", rounded - number));
                number = rounded;
            }

            var canonical = LegacyIds.Text(number)!;
            // Written without trailing zeros, so a whole number held as 5.00 is read as 5.
            return IsWhole(type) && number != decimal.Truncate(number) ? throw wrong : (JsonNode.Parse(canonical)!, canonical);
        }

        if (type == typeof(Guid))
        {
            return value is Guid id ? Of(id.ToString("D")) : value is string text && Guid.TryParse(text, out var parsed) ? Of(parsed.ToString("D")) : throw wrong;
        }

        if (type == typeof(DateOnly))
        {
            var date = value switch
            {
                DateOnly d => d,
                DateTime d when d.TimeOfDay == TimeSpan.Zero => DateOnly.FromDateTime(d),
                string text when DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) => d,
                _ => throw wrong,
            };
            return Of(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }

        if (type == typeof(byte[]))
        {
            return value is byte[] bytes ? Of(System.Convert.ToBase64String(bytes)) : throw wrong;
        }

        var moment = Moment(plan.TimeZone, value, out var inexact) ?? throw wrong;
        prepared.InexactTime |= inexact;
        var written = moment.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture);
        return Of(written);
    }

    // A moment without a zone is read in the zone of the mapping: a time that does not exist is moved forward by the gap, a time that exists twice is the earlier one (section 12.1).
    internal static DateTimeOffset? Moment(TimeZoneInfo zone, object value) => Moment(zone, value, out _);

    internal static DateTimeOffset? Moment(TimeZoneInfo zone, object value, out bool inexact)
    {
        inexact = false;
        DateTime local;
        switch (value)
        {
            case DateTimeOffset offset:
                return offset;
            case DateTime { Kind: DateTimeKind.Utc } utc:
                return new DateTimeOffset(utc);
            case DateTime unzoned:
                local = DateTime.SpecifyKind(unzoned, DateTimeKind.Unspecified);
                break;
            case string text when DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed) && HasZone(text):
                return parsed;
            case string text when DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) && text.Contains('T', StringComparison.Ordinal):
                local = parsed;
                break;
            default:
                return null;
        }

        try
        {
            inexact = zone.IsInvalidTime(local) || zone.IsAmbiguousTime(local);
            if (zone.IsInvalidTime(local))
            {
                // Read with the offset from before the gap, which is the time moved forward by the gap.
                return new DateTimeOffset(local, zone.GetUtcOffset(local.AddDays(-1)));
            }

            var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
            return new DateTimeOffset(local, offset);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }

        static bool HasZone(string text) => text.IndexOf('T', StringComparison.Ordinal) is var t and >= 0 && text.AsSpan(t).IndexOfAny("Zz+-") >= 0;
    }

    private static decimal Number(object value, string? field)
    {
        var wrong = new LoadRowException(LoadRowException.Invalid, field);
        try
        {
            return value switch
            {
                sbyte or byte or short or ushort or int or uint or long or ulong or decimal => System.Convert.ToDecimal(value, CultureInfo.InvariantCulture),
                // The shortest text that gives the same binary number is what the old application showed.
                double d => decimal.Parse(d.ToString("R", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture),
                float f => decimal.Parse(f.ToString("R", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture),
                string text => decimal.Parse(text.Trim(), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture),
                _ => throw wrong,
            };
        }
        catch (Exception exception) when (exception is FormatException or OverflowException)
        {
            throw wrong;
        }
    }

    private static string Text(object value, string? field) => value switch
    {
        double or float => LegacyIds.Text(Number(value, field))!,
        _ => LegacyIds.Text(value) ?? throw new LoadRowException(LoadRowException.Invalid, field),
    };

    internal static object Scalar(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString()!,
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => value.GetDecimal(),
    };

    // A text that the database could not keep as it is.
    private static void Checked(string text, string? field)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\0' || (char.IsSurrogate(text[i]) && !(i + 1 < text.Length && char.IsSurrogatePair(text[i], text[++i]))))
            {
                throw new LoadRowException(LoadRowException.Invalid, field);
            }
        }
    }
}
