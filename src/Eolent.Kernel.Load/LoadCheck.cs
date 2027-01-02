using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Data;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Monetary;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Eolent.Kernel.Load;

/// <summary>What one check compares.</summary>
public sealed class LoadCheckRequest
{
    /// <summary>The mapping; its <c>checks</c> say what is compared.</summary>
    public required LoadMapping Mapping { get; init; }

    /// <summary>The old system.</summary>
    public required ILoadSource Source { get; init; }

    /// <summary>The tenant that was loaded into.</summary>
    public required Guid TenantId { get; init; }

    /// <summary>The text of <c>load/accepted.json</c>: the differences a person has accepted, each with its reason. Null when there is no such file.</summary>
    public string? Accepted { get; init; }

    /// <summary>The folder that gets <c>report.html</c> and <c>report.json</c>; null writes no file, and then a pass is not recorded, so it does not count for a close. The files hold personal data.</summary>
    public string? ReportFolder { get; init; }

    /// <summary>The version of the application, for the report; the version of the load program when not given.</summary>
    public string? ApplicationVersion { get; init; }

    /// <summary>False records no pass: the check does not count for a close. One that fails still takes an earlier pass away.</summary>
    public bool Record { get; init; } = true;
}

/// <summary>One group of a check in code: the old value and the new one. A difference is judged like that of any check.</summary>
public sealed record LoadCheckSum(string? Group, decimal Source, decimal Target);

internal sealed record LoadSpecialCheck(string Id, Func<IServiceProvider, ILoadSnapshot, CancellationToken, Task<IReadOnlyList<LoadCheckSum>>> Run, IReadOnlyList<string> Compares);

/// <summary>Registers checks that a mapping cannot say.</summary>
public static class LoadCheckServiceCollectionExtensions
{
    /// <summary>
    /// Adds a check in code, such as a stored balance of the old system against a computed one (spec/load.md section 12.2). It gets services of the tenant that was loaded and the old system; it reads both and writes nothing.
    /// </summary>
    /// <param name="services">The services of the load program.</param>
    /// <param name="id">The name of the check in the report.</param>
    /// <param name="check">The check.</param>
    /// <param name="compares">
    /// The entities (<c>Module.Entity</c>) whose values the check compares. An entity that the mapping loads and that neither this nor a check of the mapping names is compared by its rows and numbers alone, and the report says so.
    /// </param>
    public static IServiceCollection AddEolentLoadCheck(
        this IServiceCollection services, string id, Func<IServiceProvider, ILoadSnapshot, CancellationToken, Task<IReadOnlyList<LoadCheckSum>>> check, IReadOnlyList<string>? compares = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        ArgumentNullException.ThrowIfNull(check);
        return services.AddSingleton(new LoadSpecialCheck(id, check, compares ?? []));
    }
}

public static partial class LoadRunner
{
    private const int Samples = 20;

    /// <summary>
    /// Compares the old data with the new (spec/load.md section 12) and gives the report. There is no tolerance: the check passes only when every difference of every check, every rejected row and every conflict of the
    /// last run is zero or has its line among the accepted ones. It records a pass, which closing needs, only with <c>Record</c> set; a failure takes a pass away with or without it.
    /// </summary>
    /// <exception cref="LoadRefusedException">The mapping does not fit, a check in code names an entity that no module declares, no run has finished, or the accepted differences cannot be read.</exception>
    /// <exception cref="LoadFailedException">The check stopped.</exception>
    public static async Task<LoadReport> CheckAsync(IServiceProvider services, LoadCheckRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(request);
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("Eolent.Kernel.Load");
        return await InTenantAsync(
            services,
            () =>
            {
                RefuseUnknownCompares(services);
                using var scope = services.CreateScope();
                var plan = LoadPlan.Build(
                    request.Mapping, [.. services.GetServices<LoadWriter>()], [.. services.GetServices<LoadTransform>()], services.GetRequiredService<Modules.IModuleCatalog>(),
                    scope.ServiceProvider.GetRequiredService<EolentDbContext>().Model, [.. services.GetServices<LoadSeriesKey>()]);
                return (Plan: plan, Accepted: LoadAccepted.Parse(request.Accepted));
            },
            request.TenantId,
            async prepared =>
            {
                var report = await CompareAsync(services, request, prepared.Plan, prepared.Accepted, cancellationToken).ConfigureAwait(false);
                LogChecked(logger, report.Verdict);
                return report;
            },
            cancellationToken).ConfigureAwait(false);
    }

    // A wrong name would leave the entity it means to the comparison by rows, and nobody would know.
    private static void RefuseUnknownCompares(IServiceProvider services)
    {
        var known = services.GetRequiredService<Modules.IModuleCatalog>().Manifests
            .SelectMany(static m => m.Entities.Select(e => ManifestNaming.PascalModule(m.Name) + "." + e.Name))
            .ToHashSet(StringComparer.Ordinal);
        List<string> problems = [.. services.GetServices<LoadSpecialCheck>()
            .SelectMany(special => special.Compares.Where(name => !known.Contains(name))
                .Select(name => $"check \"{special.Id}\": it says that it compares {name}, which no installed module declares"))];
        if (problems.Count > 0)
        {
            throw new LoadRefusedException(problems);
        }
    }

    // How many records, or ids, one question to the map is about.
    private const int Page = 10_000;

    [LoggerMessage(Level = LogLevel.Information, Message = "Check of the load: {Verdict}")]
    private static partial void LogChecked(ILogger logger, string verdict);

    private static async Task<LoadReport> CompareAsync(IServiceProvider services, LoadCheckRequest request, LoadPlan plan, LoadAccepted accepted, CancellationToken cancellationToken)
    {
        var source = request.Mapping.Source;
        var scope = services.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var db = scope.ServiceProvider.GetRequiredService<EolentDbContext>();
            var state = await db.Set<LoadStateRow>().SingleOrDefaultAsync(s => s.Source == source, cancellationToken).ConfigureAwait(false);
            if (state is not { Finished: true, Outcome: { } stored })
            {
                throw new LoadRefusedException($"There is nothing to check: no run of the source \"{source}\" has finished in this tenant.");
            }

            var outcome = LoadOutcome.Parse(stored);
            var lines = await db.Set<LoadLineRow>().AsNoTracking().Where(l => l.Source == source).OrderBy(static l => l.Number).ToListAsync(cancellationToken).ConfigureAwait(false);
            var entities = plan.Entries.Select(static e => e.Entity).Distinct(StringComparer.Ordinal).ToList();
            // The map is as large as the load: it is never read as a whole. What is asked of it goes page by page, over a context of its own, while the records stream.
            var lookupScope = services.CreateAsyncScope();
            await using var disposal = lookupScope.ConfigureAwait(false);
            var lookup = lookupScope.ServiceProvider.GetRequiredService<EolentDbContext>();

            var snapshot = await request.Source.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using (snapshot.ConfigureAwait(false))
            {
                var sums = new List<LoadReportSum>();
                var unloaded = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var check in request.Mapping.Checks)
                {
                    var (groups, others) = await SumAsync(snapshot, db, lookup, plan, request.Mapping, check, cancellationToken).ConfigureAwait(false);
                    unloaded[check.Target.Entity] = others;
                    sums.AddRange(groups.Select(g => accepted.Judge(check.Id, check.By is null ? null : g.Group, g.Source, g.Target, check.Expected, -g.Merged)));
                }

                foreach (var special in services.GetServices<LoadSpecialCheck>())
                {
                    var own = services.CreateAsyncScope();
                    await using (own.ConfigureAwait(false))
                    {
                        sums.AddRange((await special.Run(own.ServiceProvider, snapshot, cancellationToken).ConfigureAwait(false)).Select(g => accepted.Judge(special.Id, g.Group, g.Source, g.Target, null)));
                    }
                }

                var (uncheckedSums, notCompared, differing) = await CompareUncheckedAsync(services, snapshot, db, lookup, plan, request.Mapping, services.GetServices<LoadSpecialCheck>(), lines, accepted, cancellationToken).ConfigureAwait(false);
                sums.AddRange(uncheckedSums);

                var rejected = lines.Where(static l => l.Kind == "rejected").Select(l => accepted.Judge(l.Entity, l.LegacyId, l.Field.Length == 0 ? null : l.Field, l.Code)).ToList();
                var conflicts = lines.Where(static l => l.Kind == "conflict").Select(l => accepted.Judge(l.Entity, l.LegacyId)).ToList();
                var prefix = source + ":";
                var marks = await db.Set<LoadMarkRow>().AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
                var merged = (await lookup.Set<LoadMapRow>().AsNoTracking().Where(r => entities.Contains(r.Entity) && r.State == "merged")
                        .Select(static r => new { r.Entity, r.LegacyId, r.NewId }).ToListAsync(cancellationToken).ConfigureAwait(false))
                    .Where(r => r.LegacyId.StartsWith(prefix, StringComparison.Ordinal)).ToList();
                // The legacy id of each record that the report names: a marked one, or one that rows were merged into.
                var byRecord = new Dictionary<(string Entity, Guid Id), string>();
                foreach (var page in marks.Select(static m => m.RecordId).Concat(merged.Select(static r => r.NewId)).Distinct().Chunk(Page))
                {
                    foreach (var row in await lookup.Set<LoadMapRow>().AsNoTracking().Where(r => page.Contains(r.NewId) && r.State != "merged")
                        .Select(static r => new { r.Entity, r.LegacyId, r.NewId }).ToListAsync(cancellationToken).ConfigureAwait(false))
                    {
                        if (row.LegacyId.StartsWith(prefix, StringComparison.Ordinal) && entities.Contains(row.Entity)
                            && (!byRecord.TryGetValue((row.Entity, row.NewId), out var first) || string.CompareOrdinal(row.LegacyId, first) < 0))
                        {
                            byRecord[(row.Entity, row.NewId)] = row.LegacyId;
                        }
                    }
                }

                var passed = sums.All(static s => s.Accepted || s.Difference == "0") && rejected.All(static r => r.Accepted) && conflicts.All(static c => c.Accepted);

                var report = new LoadReport
                {
                    Verdict = passed ? "passed" : "failed",
                    TenantId = request.TenantId,
                    ApplicationVersion = request.ApplicationVersion ?? Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "unknown",
                    MappingFingerprint = outcome.Mapping,
                    CheckedMappingFingerprint = outcome.Mapping == request.Mapping.Fingerprint ? null : request.Mapping.Fingerprint,
                    Source = new LoadReportSource(source, outcome.ReadAt),
                    SourceUserCanWrite = outcome.SourceUserCanWrite,
                    Counts = [.. outcome.Counts.Select(static c => new LoadReportCounts(c.Entity, c.Table, c.Read, c.Created, c.Updated, c.Unchanged, c.Kept, c.Merged, c.Rejected, c.LeftOut, c.Deleted, c.Erased, c.GoneAbsent, c.GoneLeftOut))],
                    Sums = sums,
                    Rejected = rejected,
                    Marked = [.. marks.Where(m => byRecord.ContainsKey((m.Entity, m.RecordId))).Select(m => new LoadReportMark(m.Entity, byRecord[(m.Entity, m.RecordId)], m.RecordId, m.Field, m.Code))
                        .OrderBy(static m => m.LegacyId, StringComparer.Ordinal).ThenBy(static m => m.Code, StringComparer.Ordinal).ThenBy(static m => m.Field, StringComparer.Ordinal)],
                    Merged = [.. merged.OrderBy(static r => r.LegacyId, StringComparer.Ordinal)
                        .Select(r => new LoadReportMerged(r.Entity, r.LegacyId, byRecord.GetValueOrDefault((r.Entity, r.NewId), string.Empty)))],
                    Conflicts = conflicts,
                    Listed = [.. lines.Where(static l => l.Kind == "listed").Select(static l => new LoadReportListed(l.Entity, l.LegacyId, l.Code)).Concat(differing).Concat(accepted.Unused())],
                    ChangedValues = outcome.ChangedValues,
                    NotCompared = notCompared,
                    Unloaded = [.. unloaded.Where(static u => u.Value > 0).Select(static u => new LoadReportUnloaded(u.Key, u.Value))],
                    Samples = await SampleAsync(snapshot, db, lookup, plan, request.Mapping, cancellationToken).ConfigureAwait(false),
                };

                // A pass is recorded only when its report is written: close reads it, and a report that nobody has is no check. A check that passed and writes no file leaves the record as it was; one that failed takes a pass
                // away, file or not. The run counts as not passed while the files are written.
                var written = request.ReportFolder is not null;
                if ((request.Record && written) || !passed)
                {
                    state.CheckedRun = state.Run;
                    state.CheckedMapping = request.Mapping.Fingerprint;
                    state.Passed = false;
                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                }

                if (request.ReportFolder is { } folder)
                {
                    LoadFiles.MakeFolder(folder);
                    LoadFiles.Write(Path.Combine(folder, "report.json"), report.ToJson());
                    LoadFiles.Write(Path.Combine(folder, "report.html"), LoadReportHtml.Write(report));
                }

                if (request.Record && written && passed)
                {
                    state.Passed = true;
                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                }

                return report;
            }
        }
    }

    // One check: the old side by its own query of the table, the new side from the records the map holds for it, group by group.
    private static async Task<(List<(string Group, decimal Source, decimal Target, decimal Merged)> Groups, int Unloaded)> SumAsync(
        ILoadSnapshot snapshot, EolentDbContext db, EolentDbContext lookup, LoadPlan plan, LoadMapping mapping, MappingCheck check, CancellationToken cancellationToken)
    {
        var entries = plan.Entries.Where(e => e.Entity == check.Target.Entity && e.Mapping.From == check.Table).ToList();
        var property = check.Target.By is { } by ? entries[0].Writer.RecordType.GetProperty(PlanSeries.PropertyName(by)) : null;
        var comparer = property is not null && (Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType).IsEnum ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var old = new SortedDictionary<string, decimal>(comparer);
        var now = new SortedDictionary<string, decimal>(comparer);
        var month = check.By is { } grouped && grouped.StartsWith("month(", StringComparison.Ordinal) && grouped.EndsWith(')');
        var column = month ? check.By![6..^1] : check.By;

        // The key only orders the rows; what is added and grouped is what the check names.
        var key = entries[0].Read.Columns.Take(entries[0].Read.KeyLength).Select(static c => c.Name).ToList();
        // The rows that were merged into another: a sum of the new records holds none of their amounts.
        var apart = (await lookup.Set<LoadMapRow>().AsNoTracking().Where(r => r.Entity == check.Target.Entity && r.State == "merged").Select(static r => r.LegacyId)
            .ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);
        var merged = new Dictionary<string, decimal>(comparer);
        // The check reads the table, not the query of an entry (spec/load.md section 12.2), and the key of such an entry may name columns that only its query has. The key only orders the rows and finds the merged ones,
        // so without merged amounts to set apart it is not read.
        // A sum with merged rows still reads it: there a key that only the query has stops the check, which the error names.
        if (entries[0].Mapping.Query is not null && (check.Kind != "sum" || apart.Count == 0))
        {
            key = [];
        }

        List<string> names = [.. key, .. check.Columns.Concat(new[] { column, check.Only?.Column }.OfType<string>()).Select(n => n.StartsWith(check.Table + ".", StringComparison.Ordinal) ? n[(check.Table.Length + 1)..] : n)];
        bool Secret(string name) => LoadPlan.IsSecretName(name) || mapping.SecretColumns.Contains(check.Table + "." + name, StringComparer.Ordinal);
        if (names.Any(Secret))
        {
            throw new LoadRefusedException($"The check \"{check.Id}\" names a secret column, which is never read.");
        }

        var read = new LoadRead { From = check.Table, Columns = [.. names.Select(static n => new LoadColumn(null, n))], KeyLength = key.Count, IsSecret = Secret };
        await foreach (var row in CheckedAsync(snapshot, read, check, cancellationToken).ConfigureAwait(false))
        {
            object? Old(string name) => row[names.IndexOf(name.StartsWith(check.Table + ".", StringComparison.Ordinal) ? name[(check.Table.Length + 1)..] : name, key.Count)];
            if (check.Only is { } only && !LoadValues.Holds([only], Old))
            {
                continue;
            }

            var group = column is null ? string.Empty : month ? Month(plan.TimeZone, Old(column)) : GroupText(Old(column));
            if (check.Map is { } translate && translate.TryGetValue(group, out var translated))
            {
                group = GroupText(LoadValues.Scalar(translated));
            }

            var amount = 1m;
            if (check.Kind == "sum")
            {
                amount = 0;
                foreach (var name in check.Columns)
                {
                    if (Amount(Old(name)) is { } part)
                    {
                        amount += part;
                    }
                    else
                    {
                        // Counted apart, so that it is seen and judged.
                        old[Unreadable] = old.GetValueOrDefault(Unreadable) + 1;
                    }
                }
            }

            old[group] = old.GetValueOrDefault(group) + amount;
            if (check.Kind == "sum" && apart.Count > 0 && entries.Any(e => LegacyIdOf(mapping, e, row) is { } id && apart.Contains(id)))
            {
                merged[group] = merged.GetValueOrDefault(group) + amount;
            }
        }

        var prefixes = entries.Select(e => mapping.Source + ":" + e.Mapping.Name + ":").ToList();
        var field = check.Target.Field is { } named ? entries[0].Writer.RecordType.GetProperty(PlanSeries.PropertyName(named)) : null;
        var others = 0;
        await foreach (var (id, record, stands) in MappedAsync(db, lookup, check.Target.Entity, entries, mapping.Source, cancellationToken).ConfigureAwait(false))
        {
            // A count counts the old rows the records stand for, so merged rows count too; a sum counts each record once.
            if (stands.Rows == 0)
            {
                others += stands.Made ? 0 : 1;
                continue;
            }

            var value = property?.GetValue(record);
            var group = property is null ? string.Empty : month ? Month(plan.TimeZone, value) : GroupText(value);
            var added = check.Kind == "sum" ? Amount(field!.GetValue(record)) : stands.Rows;
            if (added is null)
            {
                // Counted apart, as on the old side.
                now[Unreadable] = now.GetValueOrDefault(Unreadable) + 1;
            }

            now[group] = now.GetValueOrDefault(group) + (added ?? 0);
        }

        var groups = old.Keys.Union(now.Keys, comparer).Order(StringComparer.Ordinal).ToList();
        if (groups.Count == 0 && column is null)
        {
            groups.Add(string.Empty);
        }

        return ([.. groups.Select(g => (g, old.GetValueOrDefault(g), now.GetValueOrDefault(g), merged.GetValueOrDefault(g)))], others);
    }

    // The database says only a code: which check was being read is said with it.
    private static async IAsyncEnumerable<object?[]> CheckedAsync(ILoadSnapshot snapshot, LoadRead read, MappingCheck check, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var rows = snapshot.ReadAsync(read, cancellationToken).GetAsyncEnumerator(cancellationToken);
        while (true)
        {
            try
            {
                if (!await rows.MoveNextAsync().ConfigureAwait(false))
                {
                    yield break;
                }
            }
            catch (LoadFailedException failed)
            {
                throw new LoadFailedException($"The check \"{check.Id}\", which reads the table \"{check.Table}\" (not the query of an entry): {failed.Message}") { Trace = failed.Trace };
            }

            yield return rows.Current;
        }
    }

    private const string Unreadable = "(unreadable values)";

    private static decimal? Amount(object? value) => value switch
    {
        null => 0,
        string text when text.Trim().Length == 0 => 0,
        string text => decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : null,
        Money money => money.Amount,
        decimal number => number,
        sbyte or byte or short or ushort or int or uint or long or ulong => Convert.ToDecimal(value, CultureInfo.InvariantCulture),
        double or float => Convert.ToDecimal(value, CultureInfo.InvariantCulture),
        _ => null,
    };

    private static string GroupText(object? value) => value switch
    {
        null => string.Empty,
        Enum member => member.ToString(),
        _ => LegacyIds.Text(value) ?? Convert.ToString(value, CultureInfo.InvariantCulture)!.Trim(),
    };

    // The month of a date or a moment, in the zone of the mapping.
    private static string Month(TimeZoneInfo zone, object? value)
    {
        const string format = "yyyy-MM";
        return value switch
        {
            DateOnly date => date.ToString(format, CultureInfo.InvariantCulture),
            DateTimeOffset moment => TimeZoneInfo.ConvertTime(moment, zone).ToString(format, CultureInfo.InvariantCulture),
            DateTime moment => (moment.Kind == DateTimeKind.Utc ? TimeZoneInfo.ConvertTimeFromUtc(moment, zone) : moment).ToString(format, CultureInfo.InvariantCulture),
            string text when text.Length > 10 && (text.EndsWith('Z') || text.LastIndexOfAny(['+', '-']) > 10) && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var moment)
                => TimeZoneInfo.ConvertTime(moment, zone).ToString(format, CultureInfo.InvariantCulture),
            string text when DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var moment) => moment.ToString(format, CultureInfo.InvariantCulture),
            _ => string.Empty,
        };
    }

    // Every record of an entity with what the map says of it: the rows of these entries that it stands for, how many of them are not merged ones, and whether any row made it.
    private static async IAsyncEnumerable<(Guid Id, object Record, (int Rows, int Own, bool Made) Stands)> MappedAsync(
        EolentDbContext db, EolentDbContext lookup, string entity, List<PlanEntry> entries, string source, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var prefixes = entries.Select(e => source + ":" + e.Mapping.Name + ":").ToList();
        await foreach (var page in PagesAsync(LoadRecords.ReadAllAsync(db, entries[0].Writer.RecordType), cancellationToken).ConfigureAwait(false))
        {
            var ids = page.ConvertAll(static r => r.Id);
            var stands = new Dictionary<Guid, (int Rows, int Own, bool Made)>();
            foreach (var row in await lookup.Set<LoadMapRow>().AsNoTracking().Where(r => r.Entity == entity && ids.Contains(r.NewId))
                .Select(static r => new { r.LegacyId, r.NewId, r.State }).ToListAsync(cancellationToken).ConfigureAwait(false))
            {
                var of = prefixes.Any(p => row.LegacyId.StartsWith(p, StringComparison.Ordinal)) ? 1 : 0;
                var sofar = stands.GetValueOrDefault(row.NewId);
                stands[row.NewId] = (sofar.Rows + of, sofar.Own + (row.State == "merged" ? 0 : of), true);
            }

            foreach (var (id, record) in page)
            {
                yield return (id, record, stands.GetValueOrDefault(id));
            }
        }
    }

    private static async IAsyncEnumerable<List<(Guid Id, object Record)>> PagesAsync(IAsyncEnumerable<(Guid Id, object Record)> records, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var page = new List<(Guid Id, object Record)>(Page);
        await foreach (var record in records.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            page.Add(record);
            if (page.Count == Page)
            {
                yield return page;
                page = new(Page);
            }
        }

        if (page.Count > 0)
        {
            yield return page;
        }
    }

    // The records with the smallest ids of each entity, so that two checks show the same ones, each with its old row.
    private static async Task<IReadOnlyList<LoadReportSample>> SampleAsync(
        ILoadSnapshot snapshot, EolentDbContext db, EolentDbContext lookup, LoadPlan plan, LoadMapping mapping, CancellationToken cancellationToken)
    {
        var samples = new List<LoadReportSample>();
        foreach (var group in plan.Entries.GroupBy(static e => e.Entity))
        {
            var entries = group.ToList();
            var records = new SortedDictionary<string, (Guid Id, object Record)>(StringComparer.Ordinal);
            await foreach (var (id, record, stands) in MappedAsync(db, lookup, group.Key, entries, mapping.Source, cancellationToken).ConfigureAwait(false))
            {
                if (stands.Own > 0)
                {
                    records[id.ToString("D")] = (id, record);
                    if (records.Count > Samples)
                    {
                        records.Remove(records.Keys.Last());
                    }
                }
            }

            var chosen = records.Values.ToDictionary(static r => r.Id, static r => r.Record);
            var ids = chosen.Keys.ToList();
            var prefix = mapping.Source + ":";
            var loaded = (await lookup.Set<LoadMapRow>().AsNoTracking().Where(r => r.Entity == group.Key && r.State != "merged" && ids.Contains(r.NewId))
                    .Select(static r => new { r.LegacyId, r.NewId }).ToListAsync(cancellationToken).ConfigureAwait(false))
                .Where(r => r.LegacyId.StartsWith(prefix, StringComparison.Ordinal)).ToDictionary(static r => r.LegacyId, static r => r.NewId, StringComparer.Ordinal);
            var found = new List<LoadReportSample>();
            foreach (var entry in entries)
            {
                await foreach (var row in snapshot.ReadAsync(entry.Read, cancellationToken).ConfigureAwait(false))
                {
                    if (LegacyIdOf(mapping, entry, row) is not { } legacyId || !loaded.TryGetValue(legacyId, out var sample))
                    {
                        continue;
                    }

                    found.Add(new LoadReportSample(
                        entry.Entity,
                        legacyId,
                        sample,
                        entry.Columns.ToDictionary(static c => c.Key, c => row[c.Value] is { } value ? GroupText(value) : null, StringComparer.Ordinal),
                        entry.Fields.ToDictionary(
                            static f => f.Name,
                            f => chosen[sample].GetType().GetProperty(PlanSeries.PropertyName(f.Name))?.GetValue(chosen[sample]) is { } value ? Shown(value) : null,
                            StringComparer.Ordinal)));
                }
            }

            samples.AddRange(found.DistinctBy(static s => s.Id).OrderBy(static s => s.Id.ToString("D"), StringComparer.Ordinal));
        }

        return samples;
    }

    // Null for a row without a usable key, which the run rejected.
    private static string? LegacyIdOf(LoadMapping mapping, PlanEntry entry, object?[] row)
    {
        try
        {
            return LoadValues.Key(row.Take(entry.Read.KeyLength)) is { } key ? LegacyIds.Of(mapping.Source, entry.Mapping.Name, key).LegacyId : null;
        }
        catch (LoadRowException)
        {
            return null;
        }
    }

    private static string Shown(object value) => value switch
    {
        DateTimeOffset moment => moment.ToString("yyyy-MM-dd'T'HH:mm:ssK", CultureInfo.InvariantCulture),
        Money money => money.Amount.ToString(CultureInfo.InvariantCulture) + " " + money.Currency.Code,
        _ => GroupText(value),
    };
}
