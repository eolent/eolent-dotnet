using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Data;
using Eolent.Kernel.Modules;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Load;

/// <summary>What a plan looks at.</summary>
public sealed class LoadPlanRequest
{
    /// <summary>The mapping.</summary>
    public required LoadMapping Mapping { get; init; }

    /// <summary>The old system.</summary>
    public required ILoadSource Source { get; init; }

    /// <summary>The tenant the load is for.</summary>
    public required Guid TenantId { get; init; }

    /// <summary>The path of <c>load/users.csv</c>: it is read, never written.</summary>
    public string? UsersFile { get; init; }

    /// <summary>The path of <c>load/merge.csv</c>: its confirmed groups are counted as merged.</summary>
    public string? MergeFile { get; init; }

    /// <summary>The load key when there is one; a plan makes no record, so it does not need it.</summary>
    public LoadKey? Key { get; init; }

    /// <summary>As <see cref="LoadRequest.HistoryRetention"/>.</summary>
    public TimeSpan? HistoryRetention { get; init; }

    /// <summary>As <see cref="LoadRequest.MappingFolder"/>.</summary>
    public string? MappingFolder { get; init; }
}

/// <summary>What one entry would read.</summary>
public sealed record LoadPlanEntry(string Entity, string Table, int Read, int LeftOut, int Merged, int Rejected)
{
    /// <summary>How many of the rejected rows are rejected only because a row that they refer to is. A reference to a row of the same entity that comes further down in the old data is not counted: that row has not been judged yet.</summary>
    public int ForReferred { get; init; }
}

/// <summary>Records that would be loaded with a mark that the values alone give. Marks of a module's rules appear in a run.</summary>
public sealed record LoadPlanMark(string Entity, string Field, string Code, int Count);

/// <summary>What a run would find of one part of "files". The type, size and content of a file are checked by the run.</summary>
/// <param name="Entity">The entity.</param>
/// <param name="From">The table of the files.</param>
/// <param name="Read">The rows with a path.</param>
/// <param name="Missing">The files that are not there.</param>
/// <param name="Outside">The paths that leave the folder.</param>
public sealed record LoadPlanFiles(string Entity, string From, int Read, int Missing, int Outside);

/// <summary>What a run would carry of one part of "history".</summary>
/// <param name="Entity">The entity.</param>
/// <param name="From">The table of the changes.</param>
/// <param name="Read">The rows read.</param>
/// <param name="Rejected">The rows that cannot be read.</param>
/// <param name="Expired">The rows older than the retention period.</param>
/// <param name="Values">The fields whose old and new values would be in the audit log.</param>
/// <param name="Redacted">The fields of which the log would only say that they changed.</param>
public sealed record LoadPlanHistory(string Entity, string From, int Read, int Rejected, int Expired, IReadOnlyList<string> Values, IReadOnlyList<string> Redacted);

/// <summary>
/// What a run would do, as far as the old data, the mapping and the application's model say (spec/load.md section 1), with the unique values that the model and the writers declare. What only the module and the database
/// can tell, such as a business rule, shows in a run. It names old rows, which can be personal data.
/// </summary>
public sealed class LoadPlanReport
{
    /// <summary>Per entry, in the order of loading.</summary>
    public required IReadOnlyList<LoadPlanEntry> Entries { get; init; }

    /// <summary>The rows that would not be written.</summary>
    public required IReadOnlyList<LoadRejection> Rejected { get; init; }

    /// <summary>Other things to look at.</summary>
    public required IReadOnlyList<LoadListed> Listed { get; init; }

    /// <summary>The rows that hold one value of which only one record may.</summary>
    public IReadOnlyList<LoadPlanRepeat> Repeated { get; init; } = [];

    /// <summary>What would be found of the old files.</summary>
    public IReadOnlyList<LoadPlanFiles> Files { get; init; } = [];

    /// <summary>What would be carried of the old change history.</summary>
    public IReadOnlyList<LoadPlanHistory> History { get; init; } = [];

    /// <summary>The marks.</summary>
    public required IReadOnlyList<LoadPlanMark> Marked { get; init; }

    /// <summary>The entities whose manifest does not declare <c>import</c>: creating their records may call an outside service.</summary>
    public required IReadOnlyList<string> NoImport { get; init; }

    /// <summary>The groups of the merge file with rows that are not confirmed.</summary>
    public required IReadOnlyList<LoadUnconfirmedGroup> UnconfirmedGroups { get; init; }

    /// <summary>Whether the user of the source can write it.</summary>
    public required bool SourceUserCanWrite { get; init; }

    /// <summary>Whether the mapping declares no checks of its own.</summary>
    public required bool NoChecks { get; init; }

    /// <summary>Why a run would be refused as a whole, beyond the mapping itself.</summary>
    public required IReadOnlyList<string> Problems { get; init; }
}

public static partial class LoadRunner
{
    /// <summary>Reads and transforms the old data and says what a run would reject, mark, merge and leave out. It writes nothing, to no database and no file.</summary>
    /// <exception cref="LoadRefusedException">The mapping does not fit the application.</exception>
    /// <exception cref="LoadFailedException">It stopped.</exception>
    public static async Task<LoadPlanReport> PlanAsync(IServiceProvider services, LoadPlanRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(request);
        return await InTenantAsync(
            services,
            () =>
            {
                using var scope = services.CreateScope();
                return LoadPlan.Build(
                    request.Mapping, [.. services.GetServices<LoadWriter>()], [.. services.GetServices<LoadTransform>()], services.GetRequiredService<IModuleCatalog>(),
                    scope.ServiceProvider.GetRequiredService<EolentDbContext>().Model, [.. services.GetServices<LoadSeriesKey>()]);
            },
            request.TenantId,
            plan => LookAsync(services, request, plan, cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<LoadPlanReport> LookAsync(IServiceProvider services, LoadPlanRequest request, LoadPlan plan, CancellationToken cancellationToken)
    {
        var source = request.Mapping.Source;
        var lines = request.MergeFile is { } path ? LoadMergeFile.Read(path) : [];
        var into = LoadMergeFile.Confirmed(lines);
        var rejected = new List<LoadRejection>();
        var listed = new List<LoadListed>();
        var marks = new Dictionary<(string Entity, string Field, string Code), int>();
        var entries = new List<LoadPlanEntry>();
        var problems = new List<string>();
        // The rows that would have a record, per entity: those of this plan and those the database has.
        var waiting = new List<(string Entity, string Field, string Target, UInt128 Row)>();
        var there = new Dictionary<string, HashSet<UInt128>>(StringComparer.Ordinal);
        var unmatched = new HashSet<string>(StringComparer.Ordinal);
        var records = new Dictionary<string, Dictionary<UInt128, Guid>>(StringComparer.Ordinal);
        var refusedRows = new Dictionary<string, HashSet<UInt128>>(StringComparer.Ordinal);
        var repeated = new List<LoadPlanRepeat>();

        var scope = services.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var db = scope.ServiceProvider.GetRequiredService<EolentDbContext>();
            foreach (var entity in plan.Entries.Select(static e => e.Entity).Distinct(StringComparer.Ordinal))
            {
                var here = there[entity] = [];
                var made = records[entity] = [];
                refusedRows[entity] = [];
                // Page by page: a context that retries holds a whole answer in memory.
                var after = string.Empty;
                while (true)
                {
                    var page = await db.Set<LoadMapRow>().AsNoTracking().Where(r => r.Entity == entity && r.LegacyKey.CompareTo(after) > 0)
                        .OrderBy(static r => r.LegacyKey).Take(Page).Select(static r => new { r.LegacyKey, r.LegacyId, r.NewId }).ToListAsync(cancellationToken).ConfigureAwait(false);
                    foreach (var row in page)
                    {
                        var old = LegacyIds.Short(row.LegacyId);
                        here.Add(old);
                        made[old] = row.NewId;
                    }

                    if (page.Count < Page)
                    {
                        break;
                    }

                    after = page[^1].LegacyKey;
                }
            }

            var snapshot = await request.Source.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using (snapshot.ConfigureAwait(false))
            {
                var canWrite = await snapshot.CanWriteAsync([.. plan.Entries.SelectMany(static e => e.Mapping.Join.Select(static j => j.Table).Prepend(e.Mapping.From)).Concat(plan.History.Select(static h => h.Mapping.From)).Distinct(StringComparer.Ordinal)], cancellationToken).ConfigureAwait(false);
                Dictionary<string, Guid?>? users = null;
                if (request.Mapping.Users is { } mapped && request.UsersFile is { } file && services.GetService<IServiceScopeFactory>() is not null && scope.ServiceProvider.GetService<ILoadUserDirectory>() is not null)
                {
                    users = await LoadUsers.ResolveAsync(snapshot, mapped, request.Mapping.SecretColumns, file, services, cancellationToken, write: false).ConfigureAwait(false);
                }

                var series = new LoadRequest { Mapping = request.Mapping, Source = request.Source, TenantId = request.TenantId, Key = request.Key ?? LoadKey.FromBase64(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))) };
                try
                {
                    var highest = await LoadSeriesNumbers.CheckAsync(snapshot, plan, series, services, users, into, listed, cancellationToken).ConfigureAwait(false);
                    if (await LoadSeriesNumbers.WhyNotRaisedAsync(services, highest).ConfigureAwait(false) is { } why)
                    {
                        problems.Add(why);
                    }
                }
                catch (LoadRefusedException refused)
                {
                    problems.Add(refused.Message);
                }

                foreach (var entry in plan.Entries)
                {
                    var counts = new LoadEntryResult { Entity = entry.Entity, Table = entry.Mapping.Name };
                    var (merged, refused, behind) = (0, 0, 0);
                    var unique = await PlanUnique.ReadAsync(db, entry, records, cancellationToken).ConfigureAwait(false);
                    // A row is there for the entries after its own; a reference to a row of the same entry needs "later".
                    var added = new List<UInt128>();
                    await foreach (var (row, rows) in RowsOfAsync(snapshot, plan, source, entry, users, counts, cancellationToken).ConfigureAwait(false))
                    {
                        if (row.LegacyId is { } legacyId && rows == 1 && into.ContainsKey((entry.Entity, legacyId)))
                        {
                            merged++;
                            continue;
                        }

                        if (rows > 1)
                        {
                            row.Rejection = new LoadRowException(LoadRowException.Duplicate);
                        }

                        var later = new List<(string Field, string Entity, UInt128 Row)>();
                        // Behind: a reference to a row that is refused. Other: a cause that the row has by itself.
                        var (behindRow, otherCause) = (false, row.Rejection is not null);
                        var values = unique.Values(row, (field, target) =>
                        {
                            var entity = field.Target!.Entity;
                            var wanted = LegacyIds.Short(into.GetValueOrDefault((entity, target), target));
                            return (wanted, records[entity].TryGetValue(wanted, out var made) ? made : null);
                        });
                        foreach (var (field, target) in row.References)
                        {
                            var entity = field.Target!.Entity;
                            var wanted = LegacyIds.Short(into.GetValueOrDefault((entity, target), target));
                            if (!there[entity].Contains(wanted))
                            {
                                if (entry.Mapping.Later.Contains(field.Name, StringComparer.Ordinal))
                                {
                                    // The run fills it after every record is written, so a row further down is found too: it is counted when all rows are read.
                                    later.Add((field.Name, entity, wanted));
                                }
                                else
                                {
                                    var refusedOne = refusedRows[entity].Contains(wanted);
                                    behindRow |= refusedOne;
                                    otherCause |= !refusedOne;
                                    row.Rejection ??= new LoadRowException(LoadRowException.UnknownValue, field.Name);
                                }
                            }
                        }

                        // Only because of that row: nothing else would refuse this one.
                        var onlyBehind = behindRow && !otherCause && Try(entry, row) is null && !unique.Taken(values, row.LegacyId!);
                        row.Rejection ??= Try(entry, row);
                        if (row.Rejection is null && row.LegacyId is { } claiming && unique.Claim(values, claiming) is { } taken)
                        {
                            row.Rejection = new LoadRowException(taken.Code, taken.Field);
                        }

                        if (row.Rejection is { } rejection)
                        {
                            refused += rows;
                            behind += onlyBehind ? rows : 0;
                            if (row.LegacyId is { } lost)
                            {
                                refusedRows[entry.Entity].Add(LegacyIds.Short(lost));
                            }

                            rejected.Add(new LoadRejection(entry.Entity, row.LegacyId, rejection.Field, rejection.Code));
                            continue;
                        }

                        added.Add(LegacyIds.Short(row.LegacyId!));
                        waiting.AddRange(later.Select(l => (entry.Entity, l.Field, l.Entity, l.Row)));
                        foreach (var (code, field) in row.Marks)
                        {
                            marks[(entry.Entity, field, code)] = marks.GetValueOrDefault((entry.Entity, field, code)) + 1;
                        }

                        if (row.InexactTime)
                        {
                            listed.Add(new LoadListed(entry.Entity, row.LegacyId!, "inexact-time"));
                        }

                        foreach (var user in row.UnmatchedUsers.Where(unmatched.Add))
                        {
                            var table = request.Mapping.Users!.From;
                            listed.Add(new LoadListed(table, LegacyIds.Of(source, table, [user]).LegacyId, "unmatched-user"));
                        }
                    }

                    there[entry.Entity].UnionWith(added);
                    repeated.AddRange(unique.Repeats(entry.Entity));
                    entries.Add(new LoadPlanEntry(entry.Entity, entry.Mapping.Name, counts.Read, counts.LeftOut, merged, refused) { ForReferred = behind });
                }

                var carried = new List<LoadPlanHistory>();
                var oldest = request.HistoryRetention is { } kept ? (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow() - kept : DateTimeOffset.MinValue;
                foreach (var history in plan.History)
                {
                    var (read, unreadable, expired) = (0, 0, 0);
                    await foreach (var (change, rows) in ChangesOfAsync(snapshot, plan, source, history, cancellationToken).ConfigureAwait(false))
                    {
                        read += rows;
                        if (rows > 1)
                        {
                            change.Rejection = new LoadRowException(LoadRowException.Duplicate);
                        }

                        if (change.Rejection is { } rejection)
                        {
                            unreadable += rows;
                            rejected.Add(new LoadRejection(history.Entity, change.LegacyId, rejection.Field, rejection.Code));
                        }
                        else if (change.OccurredAt < oldest)
                        {
                            expired++;
                        }
                    }

                    carried.Add(new LoadPlanHistory(
                        history.Entity, history.Mapping.From, read, unreadable, expired,
                        [.. history.Changes.Where(static c => c.Field is not null).Select(static c => c.Mapping.Field).Distinct(StringComparer.Ordinal)],
                        [.. history.Changes.Where(static c => c.Field is null).Select(static c => c.Mapping.Field).Distinct(StringComparer.Ordinal)]));
                }

                var files = new List<LoadPlanFiles>();
                problems.AddRange(PlanFiles.Missing(services, plan.Files, request.MappingFolder));
                foreach (var part in plan.Files)
                {
                    var root = LoadFolder.Root(request.MappingFolder, part.Mapping.Folder);
                    var (read, missing, outside) = (0, 0, 0);
                    await foreach (var values in snapshot.ReadAsync(part.Read, cancellationToken).ConfigureAwait(false))
                    {
                        if (values[part.Columns[part.Mapping.Path]] is not string { Length: > 0 } old)
                        {
                            continue;
                        }

                        read++;
                        if (LoadFolder.Resolve(root, old) is not { } found)
                        {
                            outside++;
                        }
                        else if (!File.Exists(found))
                        {
                            missing++;
                        }
                    }

                    files.Add(new LoadPlanFiles(part.Entity, part.Mapping.From, read, missing, outside));
                }

                foreach (var (entity, field, target, wanted) in waiting)
                {
                    if (!there[target].Contains(wanted))
                    {
                        marks[(entity, field, "unresolved")] = marks.GetValueOrDefault((entity, field, "unresolved")) + 1;
                    }
                }

                var catalog = services.GetRequiredService<IModuleCatalog>();
                return new LoadPlanReport
                {
                    Entries = entries,
                    Rejected = rejected,
                    Repeated = repeated,
                    Listed = listed,
                    History = carried,
                    Files = files,
                    Marked = [.. marks.Select(static m => new LoadPlanMark(m.Key.Entity, m.Key.Field, m.Key.Code, m.Value))],
                    NoImport = [.. plan.Entries.Where(e => catalog.Find(e.Writer.Module)!.Entities.Single(x => x.Name == e.Writer.Entity).Import is false).Select(static e => e.Entity).Distinct(StringComparer.Ordinal)],
                    UnconfirmedGroups = LoadMergeFile.Unfinished(lines),
                    SourceUserCanWrite = canWrite,
                    NoChecks = request.Mapping.Checks.Count == 0,
                    Problems = problems,
                };
            }
        }
    }

    // What the request type and the writer's own validation say of the row; the ids of its references are not known yet.
    private static LoadRowException? Try(PlanEntry entry, PreparedRow row)
    {
        try
        {
            foreach (var (field, _) in row.References)
            {
                row.Values[field.Name] = Guid.CreateVersion7().ToString("D");
            }

            entry.Writer.Look(Bind(entry, row));
            return null;
        }
        catch (LoadRowException rejection)
        {
            return rejection;
        }
        catch (Errors.EolentException refused) when (refused.Status < 500)
        {
            return refused is Errors.EolentValidationException validation ? new(validation.Items[0].Code, validation.Items[0].BodyPath?.TrimStart('/')) : new(refused.Code);
        }
    }
}
