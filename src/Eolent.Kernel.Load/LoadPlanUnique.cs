using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Data;
using Eolent.Kernel.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Eolent.Kernel.Load;

/// <summary>
/// Fields of which only one record may hold a value, where the application's model has no unique index that says it: a rule that the module checks in its code. A plan reads it to say which rows a run will refuse.
/// </summary>
/// <param name="Fields">The fields, as a mapping names them; together they are one value.</param>
/// <param name="Code">The code the module refuses the second one with.</param>
public sealed record LoadUniqueRule(IReadOnlyList<string> Fields, string Code)
{
    /// <summary>The form in which the module compares a value, such as a number without its spaces; without it, the value as it is.</summary>
    public Func<string, string>? Compare { get; init; }
}

/// <summary>Old rows that hold one value of which only one record may.</summary>
/// <param name="Entity">The entity.</param>
/// <param name="Code">The rule.</param>
/// <param name="Fields">The fields of the rule.</param>
/// <param name="LegacyIds">The rows; unless <paramref name="AlreadyThere"/>, the first is the one that a run loads. The value itself is never named.</param>
/// <param name="AlreadyThere">Whether a record that is in the application, and that is none of these rows, holds the value: then none of the rows would be loaded.</param>
public sealed record LoadPlanRepeat(string Entity, string Code, IReadOnlyList<string> Fields, IReadOnlyList<string> LegacyIds, bool AlreadyThere);

// The unique values of one entry: of the application's unique indexes and of the writer's rules.
internal sealed class PlanUnique
{
    private const int Page = 10_000;

    private const string Column = @"(""[^""]+""|\[[^\]]+\]|`[^`]+`|\w+)";
    private const string Deleted = @"(""is_?deleted""|\[is_?deleted\]|`is_?deleted`|is_?deleted)";
    private static readonly TimeSpan FilterTimeout = TimeSpan.FromSeconds(1);
    private static readonly Regex NotNull = new(@"^\s*" + Column + @"\s+IS\s+NOT\s+NULL\s*$", RegexOptions.IgnoreCase, FilterTimeout);
    private static readonly Regex NotDeleted = new(@"^\s*(NOT\s+" + Deleted + "|" + Deleted + @"\s*(=|\bIS\b)\s*(FALSE|0))\s*$", RegexOptions.IgnoreCase, FilterTimeout);

    private static readonly Regex FixedWidth = new(@"^\s*(n?char|character|bpchar)\b(?!\s+varying)", RegexOptions.IgnoreCase, FilterTimeout);

    private sealed record Rule(LoadUniqueRule Declared, IReadOnlyList<PlanField> Fields, IReadOnlyList<IProperty?> Properties, IReadOnlyList<bool> IgnoreCase, IReadOnlyList<bool> IgnoreTrailing)
    {
        // The value, and the record that holds it: one that is there already (its id), or an old row of this plan.
        public Dictionary<string, List<(Guid? Record, string? LegacyId)>> Claimed { get; } = new(StringComparer.Ordinal);
    }

    private readonly List<Rule> _rules = [];

    // The record that a load made already, by the short form of the legacy identifier: it holds its own value.
    private Dictionary<UInt128, Guid> _mine = new Dictionary<UInt128, Guid>();

    public static async Task<PlanUnique> ReadAsync(
        EolentDbContext db, PlanEntry entry, IReadOnlyDictionary<string, Dictionary<UInt128, Guid>> records, CancellationToken cancellationToken)
    {
        var unique = new PlanUnique { _mine = records.GetValueOrDefault(entry.Entity) ?? [] };
        // Filters and collations of columns are in the model that migrations read only.
        var type = db.GetService<IDesignTimeModel>().Model.FindEntityType(entry.Writer.RecordType);
        var sqlServer = db.Database.ProviderName?.Contains("SqlServer", StringComparison.Ordinal) == true;
        var fields = entry.Fields.ToDictionary(static f => f.Name, StringComparer.OrdinalIgnoreCase);

        var declared = new List<LoadUniqueRule>(entry.Writer.Unique);
        var indexes = new List<(IReadOnlyList<string> Fields, bool DeletedLeftOut)>();
        foreach (var index in type?.GetIndexes().Where(static i => i.IsUnique) ?? [])
        {
            // A filtered index holds for some of the rows only; which, is read here only for "is not null" and "is not deleted".
            var names = index.Properties.Select(static p => p.Name).Where(static n => n is not ("TenantId" or "LegacyId")).ToList();
            if (names.Count == 0 || index.Properties.Any(static p => p.Name == "LegacyId") || !names.All(fields.ContainsKey)
                || ReadFilter(index.GetFilter()) is not { } deletedLeftOut)
            {
                continue;
            }

            indexes.Add((names.Select(n => fields[n].Name).ToList(), deletedLeftOut));
        }

        var liveOnly = Add(declared, indexes);
        foreach (var rule in declared)
        {
            if (rule.Fields.Count == 0 || !rule.Fields.All(fields.ContainsKey))
            {
                continue;
            }

            var mapped = rule.Fields.Select(n => fields[n]).ToList();
            var properties = mapped.Select(f => type?.GetProperties().FirstOrDefault(p => string.Equals(p.Name, f.Name, StringComparison.OrdinalIgnoreCase))).ToList();
            var ignoreCase = properties.Select(p => sqlServer && p is { } text && text.ClrType == typeof(string) && IgnoresCase(text.GetCollation())).ToList();
            var ignoreTrailing = properties.Select(p => p is { ClrType: var clr } && clr == typeof(string) && IgnoresTrailing(sqlServer, p.IsFixedLength(), p.GetColumnType() ?? string.Empty)).ToList();
            var read = new Rule(rule, mapped, properties, ignoreCase, ignoreTrailing);
            if (type is not null && properties.All(static p => p is not null))
            {
                var there = typeof(ISoftDeletable).IsAssignableFrom(type.ClrType) && !liveOnly.Contains(rule) ? nameof(ThereWithDeletedAsync) : nameof(ThereAsync);
                await (Task)typeof(PlanUnique).GetMethod(there, BindingFlags.NonPublic | BindingFlags.Static)!
                    .MakeGenericMethod(type.ClrType)
                    .Invoke(null, [db, read, type, cancellationToken])!;
            }

            unique._rules.Add(read);
        }

        return unique;
    }

    // Adds the rules of the indexes to those of the writer, and says which rules leave deleted records out: a deleted record does not hold their values. An index that counts deleted records decides over one that leaves them out.
    internal static HashSet<LoadUniqueRule> Add(List<LoadUniqueRule> rules, IEnumerable<(IReadOnlyList<string> Fields, bool DeletedLeftOut)> indexes)
    {
        var liveOnly = new HashSet<LoadUniqueRule>(ReferenceEqualityComparer.Instance);
        var withDeleted = new HashSet<LoadUniqueRule>(ReferenceEqualityComparer.Instance);
        foreach (var (named, deletedLeftOut) in indexes)
        {
            var same = rules.Find(d => d.Fields.Order(StringComparer.OrdinalIgnoreCase).SequenceEqual(named.Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase));
            if (same is null)
            {
                rules.Add(same = new LoadUniqueRule(named, LoadRowException.Duplicate));
            }

            (deletedLeftOut ? liveOnly : withDeleted).Add(same);
        }

        liveOnly.ExceptWith(withDeleted);
        return liveOnly;
    }

    // Whether a filter of an index leaves deleted records out; null when it has a condition that is not understood, so the index is not read.
    internal static bool? ReadFilter(string? filter)
    {
        var deletedLeftOut = false;
        foreach (var term in filter is null ? [] : Regex.Split(filter.Replace("(", " ", StringComparison.Ordinal).Replace(")", " ", StringComparison.Ordinal), @"\bAND\b", RegexOptions.IgnoreCase, FilterTimeout))
        {
            if (NotDeleted.IsMatch(term))
            {
                deletedLeftOut = true;
            }
            else if (!NotNull.IsMatch(term))
            {
                return null;
            }
        }

        return deletedLeftOut;
    }

    // What the row would hold, per rule; null where a part is empty, which no unique rule counts. Read before the row is bound, which changes its references.
    public IReadOnlyList<string?> Values(PreparedRow row, Func<PlanField, string, (UInt128 Row, Guid? Record)> referred)
    {
        var values = new string?[_rules.Count];
        for (var i = 0; i < _rules.Count; i++)
        {
            var rule = _rules[i];
            var parts = new List<string>(rule.Fields.Count);
            for (var j = 0; j < rule.Fields.Count; j++)
            {
                var field = rule.Fields[j];
                string? part = null;
                if (row.References.FirstOrDefault(r => r.Field.Name == field.Name) is { Field: not null } reference)
                {
                    var (old, record) = referred(reference.Field, reference.LegacyId);
                    part = record?.ToString("D") ?? "row " + old.ToString(CultureInfo.InvariantCulture);
                }
                else if (row.Values[field.Name] is JsonValue value)
                {
                    part = Canonical(value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : value.ToJsonString(), rule.Properties[j]?.ClrType ?? typeof(string));
                }

                if (string.IsNullOrEmpty(part))
                {
                    break;
                }

                parts.Add(part);
            }

            values[i] = parts.Count == rule.Fields.Count ? Key(parts, rule.Declared.Compare, rule.IgnoreCase, rule.IgnoreTrailing) : null;
        }

        return values;
    }

    // Whether another holds one of the values of the row: what Claim would refuse, without taking anything.
    public bool Taken(IReadOnlyList<string?> values, string legacyId)
    {
        var mine = Mine(legacyId);
        return Enumerable.Range(0, _rules.Count).Any(i => values[i] is { } value && _rules[i].Claimed.TryGetValue(value, out var holders) && holders.Any(h => h.Record is null || h.Record != mine));
    }

    private Guid? Mine(string legacyId) => _mine.TryGetValue(LegacyIds.Short(legacyId), out var record) ? record : null;

    // Takes the values of the row for it, or says which rule has given one of them away. A refused row is noted under every rule that has given its value away, and takes no other value.
    public (string Code, string Field)? Claim(IReadOnlyList<string?> values, string legacyId)
    {
        var mine = Mine(legacyId);
        (string Code, string Field)? refused = null;
        for (var i = 0; i < _rules.Count; i++)
        {
            if (values[i] is { } value && _rules[i].Claimed.TryGetValue(value, out var holders) && holders.Any(h => h.Record is null || h.Record != mine))
            {
                holders.Add((mine, legacyId));
                refused ??= (_rules[i].Declared.Code, string.Join('+', _rules[i].Fields.Select(static f => f.Name)));
            }
        }

        if (refused is not null)
        {
            return refused;
        }

        for (var i = 0; i < _rules.Count; i++)
        {
            if (values[i] is { } value)
            {
                if (!_rules[i].Claimed.TryGetValue(value, out var holders))
                {
                    _rules[i].Claimed[value] = holders = [];
                }

                holders.Add((mine, legacyId));
            }
        }

        return null;
    }

    public IEnumerable<LoadPlanRepeat> Repeats(string entity)
    {
        // A record stands for more than one old row where rows were merged into it.
        var mine = _mine.ToLookup(static m => m.Value, static m => m.Key);
        foreach (var rule in _rules)
        {
            foreach (var holders in rule.Claimed.Values)
            {
                // The row whose record holds it comes first, as it is the one that stays.
                var rows = holders.Where(static h => h.LegacyId is not null).OrderBy(static h => h.Record is null).Select(static h => h.LegacyId!).ToList();
                // A record that the application holds and that is not one of these rows.
                var already = holders.Any(h => h.LegacyId is null && !rows.Any(r => mine[h.Record!.Value].Contains(LegacyIds.Short(r))));
                if (rows.Count > 1 || (rows.Count == 1 && already))
                {
                    yield return new LoadPlanRepeat(entity, rule.Declared.Code, [.. rule.Fields.Select(static f => f.Name)], rows, already);
                }
            }
        }
    }

    // Null when the form in which the module compares leaves nothing of a part: the field is empty then. A part of a column that compares without case is written in one case, and one of a column that ignores spaces at the end is written without them.
    internal static string? Key(IEnumerable<string> parts, Func<string, string>? compare, IReadOnlyList<bool> ignoreCase, IReadOnlyList<bool> ignoreTrailing)
    {
        var compared = parts.Select((part, i) =>
        {
            var form = compare is null ? part : compare(part);
            return (Form: ignoreTrailing[i] ? form.TrimEnd(' ') : form, Ignore: ignoreCase[i]);
        }).ToList();
        return compared.Exists(static p => string.IsNullOrEmpty(p.Form)) ? null : string.Join('\u001f', compared.Select(static p => p.Ignore ? p.Form.ToUpperInvariant() : p.Form));
    }

    // SQL Server compares texts without case, unless the column says that it compares them exactly.
    internal static bool IgnoresCase(string? collation) => collation is null || collation.Contains("_CI", StringComparison.OrdinalIgnoreCase);

    // SQL Server ignores spaces at the end of a text in every comparison; a column of a fixed width pads its values with them.
    internal static bool IgnoresTrailing(bool sqlServer, bool? fixedLength, string columnType)
        => sqlServer || fixedLength == true || FixedWidth.IsMatch(columnType);

    // The one form of a value of a column, for a value of the old data as it is bound and for one of a record.
    // A text is not trimmed: what a run writes is trimmed already, and to an index " x" and "x" are two values.
    internal static string Canonical(string text, Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        var invariant = CultureInfo.InvariantCulture;
        if (type.IsEnum)
        {
            // An enum is compared by its name. Spaces cannot keep two apart here: a record holds the enum itself, and a run trims an old value before it reads it.
            return Enum.TryParse(type, text, ignoreCase: true, out var named) ? named.ToString()! : text;
        }

        if (type == typeof(bool) && bool.TryParse(text, out var flag))
        {
            return flag ? "true" : "false";
        }

        if (Type.GetTypeCode(type) is >= TypeCode.SByte and <= TypeCode.Decimal && decimal.TryParse(text, NumberStyles.Float, invariant, out var number))
        {
            return number.ToString("G29", invariant);
        }

        if (type == typeof(Guid) && Guid.TryParse(text, out var id))
        {
            return id.ToString("D");
        }

        if (type == typeof(DateOnly) && DateOnly.TryParse(text, invariant, out var day))
        {
            return day.ToString("yyyy-MM-dd", invariant);
        }

        if ((type == typeof(DateTimeOffset) || type == typeof(DateTime)) && DateTimeOffset.TryParse(text, invariant, DateTimeStyles.AssumeUniversal, out var moment))
        {
            return moment.UtcDateTime.ToString("O", invariant);
        }

        return text;
    }

    internal static string Canonical(object? value)
    {
        var invariant = CultureInfo.InvariantCulture;
        var text = value switch
        {
            null => string.Empty,
            byte[] bytes => Convert.ToBase64String(bytes),
            DateOnly day => day.ToString("yyyy-MM-dd", invariant),
            // A moment kept without its kind is the universal time that was written.
            DateTime moment => (moment.Kind == DateTimeKind.Local ? moment.ToUniversalTime() : DateTime.SpecifyKind(moment, DateTimeKind.Utc)).ToString("O", invariant),
            DateTimeOffset moment => moment.ToString("O", invariant),
            _ => Convert.ToString(value, invariant)!,
        };
        return value is null ? text : Canonical(text, value.GetType());
    }

    private static Task ThereAsync<T>(EolentDbContext db, Rule rule, IEntityType type, CancellationToken cancellationToken)
        where T : class
        => ReadThereAsync(db.Set<T>(), rule, type, cancellationToken);

    // A deleted record still holds its value.
    private static Task ThereWithDeletedAsync<T>(EolentDbContext db, Rule rule, IEntityType type, CancellationToken cancellationToken)
        where T : class, ISoftDeletable
        => ReadThereAsync(db.IncludingDeleted<T>(), rule, type, cancellationToken);

    private static async Task ReadThereAsync<T>(IQueryable<T> set, Rule rule, IEntityType type, CancellationToken cancellationToken)
        where T : class
    {
        // The tenant's filter stays: another tenant holds its own values.
        var rows = set.AsNoTracking();
        var names = rule.Properties.Select(static p => p!.Name).ToArray();
        foreach (var name in names)
        {
            rows = rows.Where(e => EF.Property<object>(e, name) != null);
        }

        // One column at a time would lose which values go together, so whole records are read, without tracking them.
        var id = type.FindPrimaryKey()!.Properties[0].PropertyInfo!;
        var properties = rule.Properties.Select(static p => p!.PropertyInfo!).ToArray();
        // Page by page: a context that retries holds a whole answer in memory.
        var key = id.Name;
        var after = Guid.Empty;
        while (true)
        {
            var from = after;
            var page = await rows.Where(e => EF.Property<Guid>(e, key).CompareTo(from) > 0).OrderBy(e => EF.Property<Guid>(e, key)).Take(Page).ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var record in page)
            {
                Hold(rule, (Guid)id.GetValue(record)!, properties.Select(p => p.GetValue(record)));
            }

            if (page.Count < Page)
            {
                return;
            }

            after = (Guid)id.GetValue(page[^1])!;
        }
    }

    private static void Hold(Rule rule, Guid record, IEnumerable<object?> values)
    {
        var parts = values.Select(Canonical).ToList();
        if (Key(parts, rule.Declared.Compare, rule.IgnoreCase, rule.IgnoreTrailing) is not { } key)
        {
            return;
        }

        if (!rule.Claimed.TryGetValue(key, out var holders))
        {
            rule.Claimed[key] = holders = [];
        }

        holders.Add((record, null));
    }
}
