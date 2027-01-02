using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Data;
using Eolent.Kernel.Monetary;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Load;

// What is compared of the values of an entity that no check names (spec/load.md section 12.2): each old row against its record, value by value, and what is kept in other tables by the number and the sums of its items.
// A value is read from the old row as a run reads it, so what is compared is what the mapping says the record should hold.
public static partial class LoadRunner
{
    private const string Differs = "value-differs";
    private const int ValueBatch = 500;

    // The count of the rows that differ is in the comparison; this many of them are named, per entity.
    private const int Named = 1000;

    private sealed record ValueSum(string Check, decimal Source, decimal Target);

    private sealed record Values(List<string> Fields, List<string> Uncompared, List<ValueSum> Sums, List<LoadReportListed> Differing)
    {
        public List<LoadReportSkipped> Skipped { get; init; } = [];
    }

    // How one field of the request is found in the record.
    private sealed record Comparison(PlanField Field, JsonPropertyInfo Property, Func<object, object?>? Stored, LoadValueRead? Read)
    {
        public int Compared { get; set; }

        public int Same { get; set; }

        // Rows with a value of which the writer could tell nothing.
        public int Untold { get; set; }
    }

    private sealed record PartComparison(PlanField Field, LoadPart Part)
    {
        public long OldItems { get; set; }

        public long NewItems { get; set; }

        public decimal[] Old { get; } = new decimal[Part.Numbers.Count];

        public decimal[] Now { get; } = new decimal[Part.Numbers.Count];
    }

    private static async Task<Values> CompareValuesAsync(
        IServiceProvider services, ILoadSnapshot snapshot, EolentDbContext db, EolentDbContext lookup, LoadPlan plan, LoadMapping mapping, string entity, List<PlanEntry> entries,
        List<LoadLineRow> lines, CancellationToken cancellationToken)
    {
        var writer = entries[0].Writer;
        var comparisons = new List<Comparison>();
        var parts = new List<PartComparison>();
        var uncompared = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var field in entries.SelectMany(static e => e.Fields).DistinctBy(static f => f.Name))
        {
            if (writer.Parts.FirstOrDefault(p => p.Field == field.Name) is { } part)
            {
                parts.Add(new PartComparison(field, part));
            }
            // A user is matched by a file of the load, which a check does not read.
            else if (field.Rule.User is null && writer.Reads.FirstOrDefault(r => r.Field == field.Name) is { } read)
            {
                comparisons.Add(new Comparison(field, field.Property, null, read));
            }
            else if (field.Rule.User is null && StoredOf(writer, field) is { } stored)
            {
                comparisons.Add(new Comparison(field, field.Property, stored, null));
            }
            else
            {
                uncompared.Add(field.Name);
            }
        }

        // Nothing to compare: the old rows are not read for it.
        if (comparisons.Count == 0 && parts.Count == 0)
        {
            return new Values([], [.. uncompared], [], []);
        }

        var apart = (await lookup.Set<LoadMapRow>().AsNoTracking().Where(r => r.Entity == entity && r.State == "merged").Select(static r => r.LegacyId)
            .ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);
        var listed = lines.Where(l => l.Entity == entity && (l.Kind is "rejected" or "conflict" || (l.Kind == "listed" && !WithRecord.Contains(l.Code))) && l.LegacyId.Length > 0)
            .Select(static l => l.LegacyId).ToHashSet(StringComparer.Ordinal);
        var differing = new List<LoadReportListed>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var batch = new List<PreparedRow>(ValueBatch);
            await foreach (var (row, _) in RowsOfAsync(snapshot, plan, mapping.Source, entry, null, null, cancellationToken).ConfigureAwait(false))
            {
                // A merged row has the values of the survivor, a row without a record is counted by the comparison of the rows, and a conflict is judged by its own line of the accepted differences.
                if (row.Rejection is not null || row.LegacyId is not { } id || listed.Contains(id) || apart.Contains(id) || !seen.Add(id))
                {
                    continue;
                }

                batch.Add(row);
                if (batch.Count == ValueBatch)
                {
                    await CompareBatchAsync(services, db, lookup, plan, writer, entity, batch, comparisons, parts, differing, cancellationToken).ConfigureAwait(false);
                    batch.Clear();
                }
            }

            if (batch.Count > 0)
            {
                await CompareBatchAsync(services, db, lookup, plan, writer, entity, batch, comparisons, parts, differing, cancellationToken).ConfigureAwait(false);
            }
        }

        var skipped = comparisons.Where(static c => c.Untold > 0).Select(static c => new LoadReportSkipped(c.Field.Name, c.Untold)).ToList();

        // A field of which the writer could tell nothing for any row was not compared: a sum of no rows would read as agreement.
        foreach (var untold in comparisons.Where(static c => c.Compared == 0 && c.Untold > 0).ToList())
        {
            comparisons.Remove(untold);
            uncompared.Add(untold.Field.Name);
        }

        var sums = comparisons.Select(c => new ValueSum($"values:{entity}.{c.Field.Name}", c.Compared, c.Same)).ToList();
        foreach (var part in parts)
        {
            sums.Add(new ValueSum($"rows:{entity}.{part.Field.Name}", part.OldItems, part.NewItems));
            sums.AddRange(part.Part.Numbers.Select((number, i) => new ValueSum($"sum:{entity}.{part.Field.Name}.{number}", part.Old[i], part.Now[i])));
        }

        return new Values([.. comparisons.Select(static c => c.Field.Name).Concat(parts.Select(static p => p.Field.Name))], [.. uncompared], sums, differing) { Skipped = skipped };
    }

    private static async Task CompareBatchAsync(
        IServiceProvider services, EolentDbContext db, EolentDbContext lookup, LoadPlan plan, LoadWriter writer, string entity, List<PreparedRow> rows,
        List<Comparison> comparisons, List<PartComparison> parts, List<LoadReportListed> differing, CancellationToken cancellationToken)
    {
        var keys = rows.Select(static r => r.LegacyKey!).ToList();
        var map = await lookup.Set<LoadMapRow>().AsNoTracking().Where(r => r.Entity == entity && keys.Contains(r.LegacyKey))
            .ToDictionaryAsync(static r => r.LegacyKey, static r => r.NewId, StringComparer.Ordinal, cancellationToken).ConfigureAwait(false);
        var records = await LoadRecords.ReadLiveAsync(db, writer.RecordType, [.. map.Values], cancellationToken).ConfigureAwait(false);

        // What each reference of the old rows points to in the application.
        var targets = new Dictionary<(string Entity, string LegacyId), Guid>();
        foreach (var target in rows.SelectMany(static r => r.References).GroupBy(static r => r.Field.Target!.Entity, static r => r.LegacyId))
        {
            var asked = target.Distinct(StringComparer.Ordinal).ToDictionary(static id => LegacyIds.Sha256(id), static id => id, StringComparer.Ordinal);
            var wanted = asked.Keys.ToList();
            foreach (var row in await lookup.Set<LoadMapRow>().AsNoTracking().Where(r => r.Entity == target.Key && wanted.Contains(r.LegacyKey))
                .Select(static r => new { r.LegacyKey, r.NewId }).ToListAsync(cancellationToken).ConfigureAwait(false))
            {
                targets[(target.Key, asked[row.LegacyKey])] = row.NewId;
            }
        }

        var found = rows.Where(r => map.TryGetValue(r.LegacyKey!, out var id) && records.ContainsKey(id)).ToList();
        var read = new Dictionary<LoadValueRead, IReadOnlyDictionary<Guid, object?>>();
        foreach (var comparison in comparisons.Where(static c => c.Read is not null))
        {
            // No record of this batch is loaded: nothing to ask the reader.
            if (found.Count == 0)
            {
                read[comparison.Read!] = new Dictionary<Guid, object?>();
                continue;
            }

            using var scope = services.CreateScope();
            read[comparison.Read!] = await comparison.Read!.Read(scope.ServiceProvider, [.. found.Select(r => map[r.LegacyKey!])], cancellationToken).ConfigureAwait(false);
        }

        foreach (var row in found)
        {
            var record = records[map[row.LegacyKey!]];
            var references = row.References.ToDictionary(static r => r.Field.Name, static r => (r.Field.Target!.Entity, r.LegacyId), StringComparer.Ordinal);
            foreach (var comparison in comparisons)
            {
                var name = comparison.Field.Name;
                object? old;
                object? now;
                if (comparison.Read is null)
                {
                    now = comparison.Stored!(record);
                }
                else if (!read[comparison.Read].TryGetValue(map[row.LegacyKey!], out now))
                {
                    comparison.Untold += row.Values[name] is not null || references.ContainsKey(name) ? 1 : 0;
                    continue;
                }

                if (references.TryGetValue(name, out var reference))
                {
                    // A reference without a target (the check marks it) leaves the record's reference empty.
                    old = targets.TryGetValue(reference, out var id) ? id : null;
                    now = now is Guid held && held == Guid.Empty ? null : now;
                }
                else if (row.Values[name] is { } node)
                {
                    try
                    {
                        old = node.Deserialize(comparison.Property.PropertyType, comparison.Property.Options);
                    }
                    catch (Exception e) when (e is JsonException or NotSupportedException or ArgumentException or FormatException)
                    {
                        old = node.ToJsonString();
                    }
                }
                else
                {
                    // Nothing in the old row: what the module puts there is its own.
                    continue;
                }

                if (old is string text && writer.AsStored.TryGetValue(name, out var stored))
                {
                    old = stored(text);
                }

                comparison.Compared++;
                if (SameValue(old, now))
                {
                    comparison.Same++;
                }
                else if (differing.Count < Named)
                {
                    differing.Add(new LoadReportListed(entity, row.LegacyId!, Differs, name));
                }
            }
        }

        foreach (var part in parts)
        {
            using var scope = services.CreateScope();
            var stored = await part.Part.Read(scope.ServiceProvider, [.. found.Select(r => map[r.LegacyKey!])], cancellationToken).ConfigureAwait(false);
            foreach (var row in found)
            {
                if (row.Values[part.Field.Name] is not { } raw)
                {
                    // Nothing in the old row: what the module keeps there is its own, as for a field.
                    continue;
                }

                var old = Items(raw);
                var now = stored.GetValueOrDefault(map[row.LegacyKey!]) ?? [];
                part.OldItems += old.Count;
                part.NewItems += now.Count;
                var same = old.Count == now.Count;
                for (var i = 0; i < part.Part.Numbers.Count; i++)
                {
                    var number = part.Part.Numbers[i];
                    // A member that no old item has (or that the old row leaves empty) is the module's own, as a field that the old row leaves empty.
                    if (!old.Any(item => item is JsonObject o && o[number] is not null))
                    {
                        continue;
                    }

                    var before = old.Sum(item => item is JsonObject o && o[number] is { } value ? Number(value) : 0);
                    var after = now.Sum(item => item.GetValueOrDefault(number) ?? 0);
                    part.Old[i] += before;
                    part.Now[i] += after;
                    same &= before == after;
                }

                if (!same && differing.Count < Named)
                {
                    differing.Add(new LoadReportListed(entity, row.LegacyId!, Differs, part.Field.Name));
                }
            }
        }
    }

    // The items of a list of the request: a JSON array, or its text as a query of the old database gives it.
    private static IReadOnlyList<JsonNode?> Items(JsonNode? node)
    {
        try
        {
            if (node is JsonValue value && value.TryGetValue<string>(out var text))
            {
                node = JsonNode.Parse(text);
            }
        }
        catch (JsonException)
        {
            return [];
        }

        return node is JsonArray array ? [.. array] : [];
    }

    private static decimal Number(JsonNode node)
        => decimal.TryParse(node.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : 0;

    // The way a value of the request is read from the record; null where there is none, or the two cannot be compared.
    private static Func<object, object?>? StoredOf(LoadWriter writer, PlanField field)
    {
        if (writer.Stored.TryGetValue(field.Name, out var declared))
        {
            return declared;
        }

        var property = writer.RecordType.GetProperty(PlanSeries.PropertyName(field.Name));
        if (property is null)
        {
            return null;
        }

        var asked = Kind(field.Property.PropertyType);
        var held = Kind(property.PropertyType);
        return asked is not null && (asked == held || (asked == "number" && held == "money")) ? property.GetValue : null;
    }

    private static string? Kind(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        return type == typeof(string) || type.IsEnum ? "text"
            : type == typeof(Money) ? "money"
            : type == typeof(bool) ? "bool"
            : type == typeof(Guid) ? "guid"
            : type == typeof(DateOnly) ? "date"
            : type == typeof(DateTimeOffset) || type == typeof(DateTime) ? "moment"
            : type == typeof(decimal) || type == typeof(int) || type == typeof(long) || type == typeof(short) || type == typeof(byte) || type == typeof(double) || type == typeof(float) ? "number"
            : null;
    }

    private static bool SameValue(object? old, object? now)
    {
        if (old is null || now is null)
        {
            return old is null && now is null;
        }

        return (old, now) switch
        {
            // Money carries its currency on both sides; an amount without one is compared with the amount.
            (Money a, Money b) => a.Amount == b.Amount && a.Currency.Code == b.Currency.Code,
            (_, Money money) => Amount(old) == money.Amount,
            (Enum, _) or (_, Enum) => string.Equals(old.ToString(), now.ToString(), StringComparison.OrdinalIgnoreCase),
            (string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.Ordinal),
            // The databases keep a moment to the microsecond.
            (DateTimeOffset a, DateTimeOffset b) => a.UtcTicks / 10 == b.UtcTicks / 10,
            (DateTime a, DateTime b) => a.Ticks / 10 == b.Ticks / 10,
            (Guid a, Guid b) => a == b,
            (bool a, bool b) => a == b,
            (DateOnly a, DateOnly b) => a == b,
            _ => Amount(old) is { } left && Amount(now) is { } right ? left == right : old.Equals(now),
        };
    }
}
