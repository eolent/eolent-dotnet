using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Data;
using Eolent.Kernel.Monetary;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Kernel.Load;

// What is compared of an entity that no check names (spec/load.md section 12.2): that every old row has its record, and the numbers that a plain column fills.
public static partial class LoadRunner
{
    // The codes of the listed rows that have a record, which their being missing does not explain.
    private static readonly HashSet<string> WithRecord = new(StringComparer.Ordinal)
    {
        "kept", "not-updatable", "merge-difference", "merge-refused", "inexact-time", "outside-series", "unmatched-user",
    };

    // The old side is added up while the rows are read; of the rows only their short keys are kept, to tell which records stand for them.
    private sealed class Unchecked(List<string> fields)
    {
        public List<string> Fields { get; } = fields;

        // The old rows that the entries read and keep, without those the last run lists as having no record.
        public HashSet<UInt128> Rows { get; } = [];

        public decimal[] Old { get; } = new decimal[fields.Count];

        // The part of Old that rows merged into another hold.
        public decimal[] Merged { get; } = new decimal[fields.Count];

        public decimal[] Now { get; } = new decimal[fields.Count];

        public int Present { get; set; }

        public int OldUnreadable { get; set; }

        public int NewUnreadable { get; set; }
    }

    private static async Task<(List<LoadReportSum> Sums, List<LoadReportNotCompared> NotCompared, List<LoadReportListed> Differing)> CompareUncheckedAsync(
        IServiceProvider services, ILoadSnapshot snapshot, EolentDbContext db, EolentDbContext lookup, LoadPlan plan, LoadMapping mapping, IEnumerable<LoadSpecialCheck> specials,
        List<LoadLineRow> lines, LoadAccepted accepted, CancellationToken cancellationToken)
    {
        var differing = new List<LoadReportListed>();
        var compared = mapping.Checks.Select(static c => c.Target.Entity).Concat(specials.SelectMany(static s => s.Compares)).ToHashSet(StringComparer.Ordinal);
        var sums = new List<LoadReportSum>();
        var notCompared = new List<LoadReportNotCompared>();
        foreach (var group in plan.Entries.GroupBy(static e => e.Entity).Where(g => !compared.Contains(g.Key)))
        {
            var entity = group.Key;
            var entries = group.ToList();
            var found = await ReadUncheckedAsync(snapshot, lookup, mapping, entity, entries, lines, cancellationToken).ConfigureAwait(false);
            await FindUncheckedAsync(db, lookup, mapping.Source, entity, entries, found, cancellationToken).ConfigureAwait(false);
            var values = await CompareValuesAsync(services, snapshot, db, lookup, plan, mapping, entity, entries, lines, cancellationToken).ConfigureAwait(false);
            notCompared.Add(new LoadReportNotCompared(entity, found.Fields, values.Fields, values.Uncompared) { Skipped = values.Skipped });
            differing.AddRange(values.Differing);

            sums.Add(accepted.Judge("rows:" + entity, null, found.Rows.Count, found.Present, null));
            sums.AddRange(found.Fields.Select((name, i) => accepted.Judge($"sum:{entity}.{name}", null, found.Old[i], found.Now[i], null, -found.Merged[i])));
            if (found.OldUnreadable > 0 || found.NewUnreadable > 0)
            {
                sums.Add(accepted.Judge("rows:" + entity, Unreadable, found.OldUnreadable, found.NewUnreadable, null));
            }

            sums.AddRange(values.Sums.Select(s => accepted.Judge(s.Check, null, s.Source, s.Target, null)));
        }

        return (sums, notCompared, differing);
    }

    private static async Task<Unchecked> ReadUncheckedAsync(
        ILoadSnapshot snapshot, EolentDbContext lookup, LoadMapping mapping, string entity, List<PlanEntry> entries, List<LoadLineRow> lines, CancellationToken cancellationToken)
    {
        // A number that the record holds and that every entry takes from a column as it is.
        var fields = entries[0].Fields.Select(static f => f.Name)
            .Where(name => IsNumber(entries[0].Writer.RecordType, name) && entries.All(e => e.Fields.Any(f => f.Name == name && IsPlain(f.Rule))))
            .ToList();
        var found = new Unchecked(fields);
        var listed = lines.Where(l => l.Entity == entity && (l.Kind == "rejected" || (l.Kind == "listed" && !WithRecord.Contains(l.Code))) && l.LegacyId.Length > 0)
            .Select(static l => LegacyIds.Short(l.LegacyId)).ToHashSet();
        var apart = (await lookup.Set<LoadMapRow>().AsNoTracking().Where(r => r.Entity == entity && r.State == "merged").Select(static r => r.LegacyId)
            .ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var columns = fields.ConvertAll(name => entry.Columns[entry.Fields.First(f => f.Name == name).Columns.Single()]);
            await foreach (var row in snapshot.ReadAsync(entry.Read, cancellationToken).ConfigureAwait(false))
            {
                // A row without a usable key was rejected by the run.
                if (!LoadValues.Keeps(entry, row) || LegacyIdOf(mapping, entry, row) is not { } id)
                {
                    continue;
                }

                var key = LegacyIds.Short(id);
                if (listed.Contains(key) || !found.Rows.Add(key))
                {
                    continue;
                }

                for (var i = 0; i < columns.Count; i++)
                {
                    if (Amount(row[columns[i]]) is { } part)
                    {
                        found.Old[i] += part;
                        found.Merged[i] += apart.Contains(id) ? part : 0;
                    }
                    else
                    {
                        found.OldUnreadable++;
                    }
                }
            }
        }

        return found;
    }

    // A record of old rows that are still read: its values count once, however many rows were merged into it.
    private static async Task FindUncheckedAsync(
        EolentDbContext db, EolentDbContext lookup, string source, string entity, List<PlanEntry> entries, Unchecked found, CancellationToken cancellationToken)
    {
        var prefixes = entries.Select(e => source + ":" + e.Mapping.Name + ":").ToList();
        var properties = found.Fields.ConvertAll(name => entries[0].Writer.RecordType.GetProperty(PlanSeries.PropertyName(name))!);
        await foreach (var page in PagesAsync(LoadRecords.ReadAllAsync(db, entries[0].Writer.RecordType), cancellationToken).ConfigureAwait(false))
        {
            var ids = page.ConvertAll(static r => r.Id);
            var stands = (await lookup.Set<LoadMapRow>().AsNoTracking().Where(r => r.Entity == entity && ids.Contains(r.NewId))
                    .Select(static r => new { r.LegacyId, r.NewId }).ToListAsync(cancellationToken).ConfigureAwait(false))
                .Where(r => prefixes.Any(p => r.LegacyId.StartsWith(p, StringComparison.Ordinal)) && found.Rows.Contains(LegacyIds.Short(r.LegacyId)))
                .GroupBy(static r => r.NewId).ToDictionary(static g => g.Key, static g => g.Count());
            foreach (var (id, record) in page)
            {
                if (!stands.TryGetValue(id, out var rows))
                {
                    continue;
                }

                found.Present += rows;
                for (var i = 0; i < properties.Count; i++)
                {
                    if (Amount(properties[i].GetValue(record)) is { } part)
                    {
                        found.Now[i] += part;
                    }
                    else
                    {
                        found.NewUnreadable++;
                    }
                }
            }
        }
    }

    private static bool IsNumber(Type record, string field)
    {
        var type = record.GetProperty(PlanSeries.PropertyName(field))?.PropertyType;
        type = type is null ? null : Nullable.GetUnderlyingType(type) ?? type;
        return type == typeof(decimal) || type == typeof(Money);
    }

    private static bool IsPlain(MappingRule rule)
        => rule is { Column: not null, Ref: null, User: null, Map: null, Transform: null, Default: null } && rule.Round != true;
}
