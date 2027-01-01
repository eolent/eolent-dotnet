using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Data;
using Eolent.Kernel.Numbering;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Load;

internal sealed record PlanSeriesField(PlanEntry Entry, PlanField Field, Func<int?, string> Key);

// One series of the mapping: the shape of its numbers and the fields of the entries that hold them.
internal sealed record PlanSeries(string Shape, Regex Pattern, IReadOnlyList<PlanSeriesField> Fields)
{
    public static string PropertyName(string field) => char.ToUpperInvariant(field[0]) + field[1..];

    public static IReadOnlyList<PlanSeries> Read(LoadMapping mapping, IReadOnlyList<PlanEntry> entries, IReadOnlyList<LoadSeriesKey> keys, List<string> problems)
    {
        var series = new List<PlanSeries>();
        foreach (var one in mapping.Series)
        {
            var where = $"series \"{one.Shape}\"";
            if (one.Shape.Split("{n}").Length != 2 || one.Shape.Split("{yyyy}").Length > 2)
            {
                problems.Add($"{where}: the shape holds {{n}} once and {{yyyy}} at most once");
                continue;
            }

            var pattern = "^" + Regex.Escape(one.Shape).Replace(@"\{yyyy}", "(?<yyyy>[0-9]{4})", StringComparison.Ordinal).Replace(@"\{n}", "(?<n>[0-9]+)", StringComparison.Ordinal) + "\\z";
            var fields = new List<PlanSeriesField>();
            foreach (var named in one.Fields)
            {
                var found = entries.Where(e => e.Entity == named.Entity).SelectMany(e => e.Fields.Where(f => f.Name == named.Field).Select(f => (Entry: e, Field: f))).ToList();
                var registered = keys.Where(k => k.Entity == named.Entity && k.Field == named.Field).ToList();
                if (found.Count == 0)
                {
                    problems.Add($"{where}: no entry writes {named.Entity} {named.Field}");
                }
                else if (registered is not [var key])
                {
                    problems.Add($"{where}: the load program names no series for {named.Entity} {named.Field}, or more than one");
                }
                else
                {
                    fields.AddRange(found.Select(f => new PlanSeriesField(f.Entry, f.Field, key.Key)));
                }
            }

            series.Add(new PlanSeries(one.Shape, new Regex(pattern, RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, TimeSpan.FromSeconds(1)), fields));
        }

        return series;
    }

    // The year, when the shape has one, and the number; null for a text that does not have the shape.
    public (int? Year, long Number)? Parse(string text)
    {
        var match = Pattern.Match(text);
        if (!match.Success || !long.TryParse(match.Groups["n"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number == long.MaxValue)
        {
            return null;
        }

        return (match.Groups["yyyy"] is { Success: true } year ? int.Parse(year.Value, CultureInfo.InvariantCulture) : null, number);
    }
}

// The numbers of the old records: that none would be held twice, and what each series must be raised to (spec/load.md section 9.5).
internal static class LoadSeriesNumbers
{
    // Reads before anything is written. Answers the highest number of each series key; lists the numbers that do not have the shape.
    public static async Task<Dictionary<string, long>> CheckAsync(
        ILoadSnapshot snapshot, LoadPlan plan, LoadRequest request, IServiceProvider services, IReadOnlyDictionary<string, Guid?>? users, IReadOnlyDictionary<(string Entity, string LegacyId), string> merged, List<LoadListed> listed,
        CancellationToken cancellationToken)
    {
        var highest = new Dictionary<string, long>(StringComparer.Ordinal);
        var twice = new List<Guid>();
        foreach (var series in plan.Series)
        {
            // Which old row holds each number, by the short form of its entity and legacy identifier.
            var old = new Dictionary<(int?, long), UInt128>();
            foreach (var group in series.Fields.GroupBy(static f => f.Entry))
            {
                var entry = group.Key;
                string? previous = null;
                await foreach (var row in snapshot.ReadAsync(entry.Read, cancellationToken).ConfigureAwait(false))
                {
                    if (LegacyId(request, entry, row) is not { } legacyId || legacyId == previous)
                    {
                        continue;
                    }

                    previous = legacyId;
                    var kept = LoadValues.Keeps(entry, row);
                    foreach (var field in group)
                    {
                        if (Text(plan, entry, field.Field, row, users) is not { } text)
                        {
                            continue;
                        }

                        if (series.Parse(text) is not var (year, number))
                        {
                            if (kept)
                            {
                                listed.Add(new LoadListed(entry.Entity, legacyId, "outside-series"));
                            }

                            continue;
                        }

                        var key = KeyOf(series, year);
                        highest[key] = Math.Max(number, highest.GetValueOrDefault(key));
                        // A merged row writes no record, so it holds no number; one old row may hold its number in two fields of the series.
                        if (kept && !merged.ContainsKey((entry.Entity, legacyId)) && Holder(entry.Entity, legacyId) is var holder && !old.TryAdd((year, number), holder) && old[(year, number)] != holder)
                        {
                            twice.Add(request.Key.IdOf(request.TenantId, entry.Entity, legacyId));
                        }
                    }
                }
            }

            await CheckRecordsAsync(series, old, services, twice, cancellationToken).ConfigureAwait(false);
        }

        return twice.Count == 0
            ? highest
            : throw new LoadRefusedException($"The load would make {twice.Count} old numbers of a series twice. The records concerned include {string.Join(", ", twice.Distinct().Take(10))}.");
    }

    private static UInt128 Holder(string entity, string legacyId) => LegacyIds.Short(entity + "\n" + legacyId);

    // A record that is here already, typed by a person or loaded from another old row, holds its number.
    private static async Task CheckRecordsAsync(
        PlanSeries series, Dictionary<(int?, long), UInt128> old, IServiceProvider services, List<Guid> twice, CancellationToken cancellationToken)
    {
        foreach (var field in series.Fields.DistinctBy(static f => (f.Entry.Entity, f.Field.Name)))
        {
            var scope = services.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var db = scope.ServiceProvider.GetRequiredService<EolentDbContext>();
                var entity = field.Entry.Entity;
                var same = new List<(Guid Id, UInt128 Holder)>(Looked);
                async Task LookAsync()
                {
                    // Whose old row a record with the number of an old row is: it holds that number rightly when it is the same row.
                    var ids = same.ConvertAll(static s => s.Id);
                    var loaded = (await db.Set<LoadMapRow>().AsNoTracking().Where(r => r.Entity == entity && r.State != "merged" && ids.Contains(r.NewId)).Select(static r => new { r.NewId, r.LegacyId })
                        .ToListAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(static r => r.NewId, static r => r.LegacyId);
                    twice.AddRange(same.Where(s => !loaded.TryGetValue(s.Id, out var from) || Holder(entity, from) != s.Holder).Select(static s => s.Id));
                    same.Clear();
                }

                var records = LoadRecords.ReadValuesAsync(db, field.Entry.Writer.RecordType, PlanSeries.PropertyName(field.Field.Name));
                await foreach (var (id, value) in records.WithCancellation(cancellationToken).ConfigureAwait(false))
                {
                    if (value is not null && LegacyIds.Text(value) is { } text && series.Parse(text) is var (year, number) && old.TryGetValue((year, number), out var holder))
                    {
                        same.Add((id, holder));
                        if (same.Count == Looked)
                        {
                            await LookAsync().ConfigureAwait(false);
                        }
                    }
                }

                if (same.Count > 0)
                {
                    await LookAsync().ConfigureAwait(false);
                }
            }
        }
    }

    private const int Looked = 500;

    private const string CannotRaise = "The store of the number series of this application cannot raise a series (ISequenceAdmin.RaiseAsync).";

    // Why a run would be refused when it raises, found without writing: the store leaves RaiseAsync as the interface has it, which only throws. Null when there is no such reason.
    public static async Task<string?> WhyNotRaisedAsync(IServiceProvider services, IReadOnlyDictionary<string, long> highest)
    {
        if (highest.Count == 0)
        {
            return null;
        }

        var scope = services.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var map = scope.ServiceProvider.GetRequiredService<ISequenceAdmin>().GetType().GetInterfaceMap(typeof(ISequenceAdmin));
            var raise = Array.FindIndex(map.InterfaceMethods, static m => m.Name == nameof(ISequenceAdmin.RaiseAsync));
            return map.TargetMethods[raise].DeclaringType == typeof(ISequenceAdmin) ? CannotRaise : null;
        }
    }

    public static async Task RaiseAsync(IServiceProvider services, IReadOnlyDictionary<string, long> highest, CancellationToken cancellationToken)
    {
        foreach (var (key, number) in highest)
        {
            var scope = services.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                try
                {
                    await scope.ServiceProvider.GetRequiredService<ISequenceAdmin>().RaiseAsync(key, number, cancellationToken).ConfigureAwait(false);
                }
                catch (NotSupportedException)
                {
                    throw new LoadRefusedException(CannotRaise);
                }
            }
        }
    }

    private static string KeyOf(PlanSeries series, int? year)
    {
        var keys = series.Fields.Select(f => f.Key(year)).Distinct(StringComparer.Ordinal).ToList();
        return keys is [var one] ? one : throw new LoadRefusedException($"The load program gives the fields of the series \"{series.Shape}\" different keys.");
    }

    private static string? LegacyId(LoadRequest request, PlanEntry entry, object?[] row)
    {
        try
        {
            return LoadValues.Key(row.Take(entry.Read.KeyLength)) is { } key ? LegacyIds.Of(request.Mapping.Source, entry.Mapping.Name, key).LegacyId : null;
        }
        catch (LoadRowException)
        {
            return null;
        }
    }

    private static string? Text(LoadPlan plan, PlanEntry entry, PlanField field, object?[] row, IReadOnlyDictionary<string, Guid?>? users)
    {
        try
        {
            return LoadValues.Convert(plan, entry, field, row, new PreparedRow(), users).Canonical;
        }
        catch (LoadRowException)
        {
            return null;
        }
    }
}
