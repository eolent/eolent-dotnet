using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Data;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Events;
using Eolent.Kernel.Loading;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.RecordAccess;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Eolent.Kernel.Load;

/// <summary>What one run loads.</summary>
public sealed class LoadRequest
{
    /// <summary>The mapping.</summary>
    public required LoadMapping Mapping { get; init; }

    /// <summary>The old system.</summary>
    public required ILoadSource Source { get; init; }

    /// <summary>The one tenant the run writes into.</summary>
    public required Guid TenantId { get; init; }

    /// <summary>The load key.</summary>
    public required LoadKey Key { get; init; }

    /// <summary>The rows of one transaction.</summary>
    public int BatchSize { get; init; } = 500;

    /// <summary>
    /// The users file (spec/load.md section 11.1), needed when the mapping has <c>users</c>. It is written by the run, a person completes it, and the next run keeps what they wrote. It holds personal data: keep it
    /// out of version control.
    /// </summary>
    public string? UsersFile { get; init; }

    /// <summary>The entities (<c>Module.Entity</c>) whose records are updated from the old rows although a person changed them since the load.</summary>
    public IReadOnlyCollection<string> Overwrite { get; init; } = [];

    /// <summary>Whether a record whose old row is gone is deleted with the entity's ordinary delete, when nobody changed it since the load.</summary>
    public bool DeleteGone { get; init; }

    /// <summary>
    /// Asked before anything is written when <see cref="Overwrite"/> or <see cref="DeleteGone"/> would change a record: true goes on, with at most the numbers it was given. A run that would change one and has no
    /// confirmation is refused. A command line asks the person here, and never answers for them.
    /// </summary>
    public Func<LoadConfirmation, CancellationToken, Task<bool>>? Confirm { get; init; }

    /// <summary>The path of <c>load/merge.csv</c>, which <see cref="LoadRunner.DuplicatesAsync"/> writes and a person completes: its confirmed groups are merged. Null, or no such file, merges nothing new.</summary>
    public string? MergeFile { get; init; }

    /// <summary>A run on a closed load is refused without it (spec/load.md section 9.5); with it the load is open again.</summary>
    public bool Reopen { get; init; }

    /// <summary>
    /// How long the audit log of the deployment keeps entries: an older change of the history is not written, and is listed (spec/load.md section 7.2). Null when entries are not removed.
    /// </summary>
    public TimeSpan? HistoryRetention { get; init; }

    /// <summary>The folder of the mapping file, which the folders of "files" are relative to; the current directory when null.</summary>
    public string? MappingFolder { get; init; }
}

/// <summary>What <c>--overwrite</c> and <c>--delete-gone</c> would do (spec/load.md section 9.2).</summary>
/// <param name="Overwritten">The records that a person changed and the run would overwrite.</param>
/// <param name="Deleted">The records that the run would delete.</param>
public sealed record LoadConfirmation(int Overwritten, int Deleted)
{
    /// <summary>Those of <see cref="Deleted"/> whose old row is still there and that the entry now leaves out; the old rows of the others are no longer there.</summary>
    public int DeletedLeftOut { get; init; }

    // The two ways an old record is gone, told apart where a person is asked: a change of "where" is easy to make by mistake.
    internal string Cases()
        => Deleted == 0 ? string.Empty
            : string.Create(System.Globalization.CultureInfo.InvariantCulture, $" ({Deleted - DeletedLeftOut} whose old row is no longer there, {DeletedLeftOut} whose old row is there but the entry leaves it out)");

    /// <summary>Whether the run would change none.</summary>
    public bool IsEmpty => Overwritten == 0 && Deleted == 0;
}

/// <summary>
/// Runs a load (spec/load.md). Rows are written in batches, each one transaction with their map rows, and a rejected row is undone alone. After a stop or a crash the same request goes on: a row whose map row
/// has the same hash is not written again, and the ids are the same because they are derived. The log holds entity names, new ids, codes and counts only.
/// </summary>
public static partial class LoadRunner
{
    /// <summary>Runs the load with the services of a load program (<c>AddEolentLoad</c>).</summary>
    /// <exception cref="LoadRefusedException">The mapping, the key, the tenant or the source does not allow the load; nothing was written by this run, unless a source said so only while its rows were read.</exception>
    /// <exception cref="LoadFailedException">The run stopped. The same request goes on.</exception>
    public static async Task<LoadResult> RunAsync(IServiceProvider services, LoadRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfLessThan(request.BatchSize, 1, nameof(request));
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("Eolent.Kernel.Load");
        return await InTenantAsync(
            services,
            () => Plan(services, request),
            request.TenantId,
            async plan =>
            {
                await CheckKeyAsync(services, request.Key, cancellationToken).ConfigureAwait(false);
                var state = await StateAsync(services, request.Mapping.Source, cancellationToken).ConfigureAwait(false);
                if (state is { Closed: true } && !request.Reopen)
                {
                    throw new LoadRefusedException("This load is closed; a run needs to say that it reopens it.");
                }

                return await new Run(services, request, plan, logger).ExecuteAsync(cancellationToken).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

    // What every command does around its work: the tenant, the system as the actor, one command at a time, and no exception that can repeat a value.
    private static async Task<TResult> InTenantAsync<TPlan, TResult>(
        IServiceProvider services, Func<TPlan> prepare, Guid tenantId, Func<TPlan, Task<TResult>> work, CancellationToken cancellationToken)
    {
        if (services.GetService<LoadProgramMarker>() is null)
        {
            throw new InvalidOperationException("The services are not those of a load program: call AddEolentLoad.");
        }

        if (new AmbientCaller().Current is not null)
        {
            throw new InvalidOperationException("A load does not run for a caller: it is not part of a request (spec/load.md section 2).");
        }

        try
        {
            var prepared = prepare();
            await CheckTenantAsync(services, tenantId, cancellationToken).ConfigureAwait(false);
            using var tenant = AmbientTenantContext.Use(tenantId);
            using var once = CommitOnce.Enter();
            using var records = AmbientRecordScope.UseSystem();
            using var actor = AmbientEventContext.Use(new EventContext(tenantId, ActorType.System, null)
            {
                ActorExtensions = new Dictionary<string, string>(StringComparer.Ordinal) { ["x-component"] = "load" },
            });

            var lockScope = services.CreateAsyncScope();
            await using (lockScope.ConfigureAwait(false))
            {
                var held = await LoadLock.TakeAsync(lockScope.ServiceProvider.GetRequiredService<EolentDbContext>(), tenantId, cancellationToken).ConfigureAwait(false);
                await using (held.ConfigureAwait(false))
                {
                    return await work(prepared).ConfigureAwait(false);
                }
            }
        }
        catch (Exception exception) when (exception is not (LoadRefusedException or LoadFailedException or OperationCanceledException))
        {
            // Neither the message nor the exception goes on: either can repeat a value. Its type, and where it was thrown, say what happened.
            throw new LoadFailedException("The run stopped: " + LoadStopped.Describe(exception)) { Trace = LoadStopped.Trace(exception) };
        }
    }

    private static async Task<LoadStateRow?> StateAsync(IServiceProvider services, string source, CancellationToken cancellationToken)
    {
        var scope = services.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            return await scope.ServiceProvider.GetRequiredService<EolentDbContext>().Set<LoadStateRow>().AsNoTracking().SingleOrDefaultAsync(s => s.Source == source, cancellationToken).ConfigureAwait(false);
        }
    }

    private static LoadPlan Plan(IServiceProvider services, LoadRequest request)
    {
        using var scope = services.CreateScope();
        if (request.Mapping.Users is not null && (request.UsersFile is null || scope.ServiceProvider.GetService<ILoadUserDirectory>() is null))
        {
            throw new LoadRefusedException("The mapping has \"users\": the run needs a users file, and the load program an ILoadUserDirectory.");
        }

        if (request.Overwrite.Count == 0)
        {
            return Build();
        }

        var built = Build();
        var unknown = request.Overwrite.Where(o => !built.Entries.Any(e => e.Entity == o)).ToList();
        return unknown.Count == 0 ? built : throw new LoadRefusedException($"The mapping has no entry of {string.Join(", ", unknown)}, which the run is to overwrite.");

        LoadPlan Build() => LoadPlan.Build(
            request.Mapping, [.. services.GetServices<LoadWriter>()], [.. services.GetServices<LoadTransform>()], services.GetRequiredService<IModuleCatalog>(),
            scope.ServiceProvider.GetRequiredService<EolentDbContext>().Model, [.. services.GetServices<LoadSeriesKey>()]);
    }

    private static async Task CheckTenantAsync(IServiceProvider services, Guid tenantId, CancellationToken cancellationToken)
    {
        if (tenantId == Guid.Empty)
        {
            throw new LoadRefusedException("A load is given the id of its tenant.");
        }

        var scope = services.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            if (scope.ServiceProvider.GetService<ITenancyMode>() is { Mode: TenancyMode.SingleTenant } single)
            {
                if (single.BuiltInTenantId != tenantId)
                {
                    throw new LoadRefusedException("A single deployment has one tenant, and the run names another.");
                }
            }
            else if (scope.ServiceProvider.GetService<ITenantDirectory>() is { } directory && await directory.FindByIdAsync(tenantId, cancellationToken).ConfigureAwait(false) is null)
            {
                throw new LoadRefusedException($"There is no tenant {tenantId}.");
            }
        }
    }

    private static async Task CheckKeyAsync(IServiceProvider services, LoadKey key, CancellationToken cancellationToken)
    {
        var scope = services.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var stored = await scope.ServiceProvider.GetRequiredService<EolentDbContext>().Set<LoadKeyRow>().AsNoTracking().SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (stored is not null && stored.Fingerprint != key.Fingerprint)
            {
                throw new LoadRefusedException("This database holds records that were loaded with another load key.");
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Load of {Entity}: {Read} rows read, {Created} created and {Updated} updated so far, {Rejected} rejected, {Unchanged} unchanged")]
    private static partial void LogBatch(ILogger logger, string entity, int read, int created, int updated, int rejected, int unchanged);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Load of {Entity}: a row is rejected, {Code} {Field}, record {Id}")]
    private static partial void LogRejected(ILogger logger, string entity, string code, string? field, Guid? id);

    // The rows of an entry that it keeps, prepared, each with the number of rows that have its key: they follow each other.
    private static async IAsyncEnumerable<(PreparedRow Row, int Rows)> RowsOfAsync(
        ILoadSnapshot snapshot, LoadPlan plan, string source, PlanEntry entry, IReadOnlyDictionary<string, Guid?>? users, LoadEntryResult? result,
        [EnumeratorCancellation] CancellationToken cancellationToken, HashSet<UInt128>? leftOut = null)
    {
        PreparedRow? previous = null;
        var rows = 0;
        await foreach (var values in snapshot.ReadAsync(entry.Read, cancellationToken).ConfigureAwait(false))
        {
            if (result is not null)
            {
                result.Read++;
            }

            if (!LoadValues.Keeps(entry, values))
            {
                if (result is not null)
                {
                    result.LeftOut++;
                }

                if (leftOut is not null && MapKeyOf(source, entry, values) is { } leftOutKey)
                {
                    leftOut.Add(leftOutKey);
                }

                continue;
            }

            var prepared = LoadValues.Prepare(plan, source, entry, values, users);
            if (previous?.LegacyId is not null && previous.LegacyId == prepared.LegacyId)
            {
                rows++;
                continue;
            }

            if (previous is not null)
            {
                yield return (previous, rows);
            }

            (previous, rows) = (prepared, 1);
        }

        if (previous is not null)
        {
            yield return (previous, rows);
        }
    }

    // The key of a row in the load map; null when the row has no usable key, so that no record was made from it.
    private static UInt128? MapKeyOf(string source, PlanEntry entry, object?[] row)
    {
        try
        {
            return LoadValues.Key(row.Take(entry.Read.KeyLength)) is { } key ? LegacyIds.Short(LegacyIds.Of(source, entry.Mapping.Name, key).LegacyId) : null;
        }
        // A value the row cannot have, or of a type that cannot be a key: a row that is left out stops nothing.
        catch (Exception failure) when (failure is LoadRowException or LoadRefusedException)
        {
            return null;
        }
    }

    private static object Bind(PlanEntry entry, PreparedRow row)
    {
        try
        {
            return entry.Writer.Bind(row.Values);
        }
        catch (JsonException exception)
        {
            // The message holds the value; only the field is taken from it.
            var field = entry.Writer.Request.Properties.Select(static p => p.Name).FirstOrDefault(n => exception.Path == "$." + n)
                ?? row.Values.Where(static v => v.Value is null).Select(static v => v.Key).FirstOrDefault(n => exception.Message.Contains("'" + n, StringComparison.OrdinalIgnoreCase));
            throw new LoadRowException(field is not null && row.Values[field] is null ? LoadRowException.Required : LoadRowException.Invalid, field);
        }
    }

    private sealed partial class Run(IServiceProvider services, LoadRequest request, LoadPlan plan, ILogger logger)
    {
        private readonly HashSet<string> _entities = plan.Entries.Select(static e => e.Entity).ToHashSet(StringComparer.Ordinal);
        private readonly List<LoadRejection> _rejected = [];
        private readonly List<LoadListed> _listed = [];
        private readonly List<LoadMarked> _marked = [];
        private readonly Dictionary<(string Entity, string Field, string Rule), (int Count, decimal Difference)> _changes = [];
        private readonly HashSet<string> _unmatched = new(StringComparer.Ordinal);
        private Dictionary<string, Guid?>? _users;
        // The keys of the rows each entry read and keeps: what is in the map and not here is gone.
        private readonly Dictionary<PlanEntry, HashSet<UInt128>> _seen = [];

        // The keys of the rows each entry read and leaves out: a record that is gone and has one of them still has its old row.
        private readonly Dictionary<PlanEntry, HashSet<UInt128>> _leftOut = [];
        private LoadConfirmation _confirmed = new(0, 0);
        private int _overwritten;
        private int _deletedGone;

        public async Task<LoadResult> ExecuteAsync(CancellationToken cancellationToken)
        {
            var snapshot = await request.Source.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using (snapshot.ConfigureAwait(false))
            {
                var canWrite = await snapshot.CanWriteAsync([.. plan.Entries.SelectMany(static e => e.Mapping.Join.Select(static j => j.Table).Prepend(e.Mapping.From)).Concat(plan.History.Select(static h => h.Mapping.From)).Concat(plan.Files.Select(static f => f.Mapping.From)).Distinct(StringComparer.Ordinal)], cancellationToken).ConfigureAwait(false);
                var results = new List<LoadEntryResult>();
                if (PlanFiles.Missing(services, plan.Files, request.MappingFolder).ToList() is { Count: > 0 } missing)
                {
                    throw new LoadRefusedException(missing);
                }

                if (request.Mapping.Users is { } users)
                {
                    _users = await LoadUsers.ResolveAsync(snapshot, users, request.Mapping.SecretColumns, request.UsersFile!, services, cancellationToken).ConfigureAwait(false);
                }

                await PlanMergesAsync(cancellationToken).ConfigureAwait(false);

                // Read before anything is written: a number that would exist twice refuses the whole run.
                var highest = await LoadSeriesNumbers.CheckAsync(snapshot, plan, request, services, _users, _into, _listed, cancellationToken).ConfigureAwait(false);
                await ConfirmAsync(snapshot, cancellationToken).ConfigureAwait(false);
                // Before the first record: from here on nobody types a number that a row still to come holds, also when the run stops half way. A series raised too early only leaves a gap.
                await LoadSeriesNumbers.RaiseAsync(services, highest, cancellationToken).ConfigureAwait(false);
                // From here on the database is written: an earlier check no longer says anything about it.
                await BeginAsync(cancellationToken).ConfigureAwait(false);
                for (var i = 0; i < plan.Entries.Count; i++)
                {
                    var entry = plan.Entries[i];
                    var result = new LoadEntryResult { Entity = entry.Entity, Table = entry.Mapping.Name };
                    results.Add(result);
                    await LoadAsync(snapshot, entry, result, cancellationToken).ConfigureAwait(false);

                    var rest = plan.Entries.Skip(i + 1).ToList();
                    if (!rest.Any(e => e.Entity == entry.Entity))
                    {
                        // Before the entries of other entities: their references point to the survivors.
                        await MergeAsync(entry.Entity, cancellationToken).ConfigureAwait(false);
                        await CountAsync(entry, cancellationToken).ConfigureAwait(false);
                    }

                    if (!rest.Any(e => e.Writer.Module == entry.Writer.Module))
                    {
                        await RebuildAsync(entry.Writer.Module, cancellationToken).ConfigureAwait(false);
                    }
                }

                foreach (var (entry, result) in plan.Entries.Zip(results).Where(static p => p.First.Mapping.Later.Count > 0))
                {
                    await LaterAsync(snapshot, entry, result, cancellationToken).ConfigureAwait(false);
                }

                await GoneAsync(results, cancellationToken).ConfigureAwait(false);
                // After the records, the merges and what is gone: the history of a row is of the record that holds it now.
                await CarryHistoryAsync(snapshot, cancellationToken).ConfigureAwait(false);
                await AddFilesAsync(snapshot, cancellationToken).ConfigureAwait(false);

                // What the last passes wrote is in the read models too.
                foreach (var module in plan.Entries.Where(e => e.Mapping.Later.Count > 0 || _deletedGone > 0).Select(static e => e.Writer.Module).Distinct(StringComparer.Ordinal))
                {
                    await RebuildAsync(module, cancellationToken).ConfigureAwait(false);
                }
                var done = new LoadResult
                {
                    ReadAt = snapshot.ReadAt,
                    SourceUserCanWrite = canWrite,
                    Entries = results,
                    History = _history,
                    Files = _files,
                    Rejected = _rejected,
                    Listed = _listed,
                    UnconfirmedGroups = _unfinished,
                    Marked = _marked,
                    DeletedGone = _deletedGone,
                    ChangedValues = [.. _changes.Select(static c => new LoadChangedValue(c.Key.Entity, c.Key.Field, c.Key.Rule, c.Value.Count, c.Value.Difference))],
                };
                await FinishAsync(done, highest, cancellationToken).ConfigureAwait(false);
                return done;
            }
        }

        private async Task LoadAsync(ILoadSnapshot snapshot, PlanEntry entry, LoadEntryResult result, CancellationToken cancellationToken)
        {
            var batch = new List<PreparedRow>(request.BatchSize);
            var seen = _seen[entry] = [];
            var leftOut = _leftOut[entry] = [];
            await foreach (var (row, rows) in ReadRowsAsync(snapshot, entry, result, cancellationToken, leftOut).ConfigureAwait(false))
            {
                Notice(entry, row);
                if (row.LegacyKey is { } key)
                {
                    seen.Add(LegacyIds.ShortOfKey(key));
                }

                if (row.LegacyId is { } legacyId)
                {
                    // A row that cannot be loaded is rejected as any other, not merged.
                    if (rows == 1 && row.Rejection is null && _into.ContainsKey((entry.Entity, legacyId)))
                    {
                        // Written after the rows of the entity, when its survivor has its record.
                        _merging.Add((entry, row, result));
                        continue;
                    }

                    if (_survivors.ContainsKey((entry.Entity, legacyId)))
                    {
                        _survivors[(entry.Entity, legacyId)] = row;
                    }
                }

                // Rows with one key: a key that is not unique, or a joined table with more than one row for it. All of them are one rejection.
                if (rows > 1)
                {
                    result.Rejected += rows - 1;
                    row.Rejection = new LoadRowException(LoadRowException.Duplicate);
                }

                if (row.Rejection is { } rejection)
                {
                    Reject(entry, result, row, rejection);
                    continue;
                }

                batch.Add(row);
                if (batch.Count == request.BatchSize)
                {
                    await WriteAsync(entry, result, batch, cancellationToken).ConfigureAwait(false);
                    batch.Clear();
                }
            }

            if (batch.Count > 0)
            {
                await WriteAsync(entry, result, batch, cancellationToken).ConfigureAwait(false);
            }
        }

        private IAsyncEnumerable<(PreparedRow Row, int Rows)> ReadRowsAsync(ILoadSnapshot snapshot, PlanEntry entry, LoadEntryResult? result, CancellationToken cancellationToken, HashSet<UInt128>? leftOut = null)
            => RowsOfAsync(snapshot, plan, request.Mapping.Source, entry, _users, result, cancellationToken, leftOut);

        private void Reject(PlanEntry entry, LoadEntryResult result, PreparedRow row, LoadRowException rejection)
        {
            if (rejection.LeftOut)
            {
                result.LeftOut++;
                _listed.Add(new LoadListed(entry.Entity, row.LegacyId!, rejection.Code));
                return;
            }

            result.Rejected++;
            _rejected.Add(new LoadRejection(entry.Entity, row.LegacyId, rejection.Field, rejection.Code));
            LogRejected(logger, entry.Entity, rejection.Code, rejection.Field, row.LegacyId is null ? null : request.Key.IdOf(request.TenantId, entry.Entity, row.LegacyId));
        }

        private async Task WriteAsync(PlanEntry entry, LoadEntryResult result, List<PreparedRow> rows, CancellationToken cancellationToken)
        {
            var scope = services.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var db = scope.ServiceProvider.GetRequiredService<EolentDbContext>();
                var work = await ClassifyAsync(db, entry, result, rows, cancellationToken).ConfigureAwait(false);
                var ready = await ResolveAsync(db, entry, result, work, cancellationToken).ConfigureAwait(false);
                if (ready.Count > 0)
                {
                    var failed = await WriteRowsAsync(scope.ServiceProvider, db, entry, ready, cancellationToken).ConfigureAwait(false);
                    foreach (var one in ready)
                    {
                        if (failed.TryGetValue(one, out var rejection))
                        {
                            // Null: a person changed the record while the run was at work.
                            if (rejection is null)
                            {
                                Keep(entry, result, one.Row, "kept", conflict: true);
                            }
                            else
                            {
                                Reject(entry, result, one.Row, rejection);
                            }

                            continue;
                        }

                        if (one.Known is null)
                        {
                            result.Created++;
                        }
                        else
                        {
                            result.Updated++;
                        }

                        Report(entry, one.Row);
                    }
                }
            }

            LogBatch(logger, entry.Entity, result.Read, result.Created, result.Updated, result.Rejected, result.Unchanged);
        }

        private void Keep(PlanEntry entry, LoadEntryResult result, PreparedRow row, string code, bool conflict = false)
        {
            result.Kept++;
            _listed.Add(new LoadListed(entry.Entity, row.LegacyId!, code) { Conflict = conflict });
        }

        // What a row that is in the load map already gets: nothing, a place in the list, or an update (spec/load.md section 9.2).
        private async Task<List<Work>> ClassifyAsync(EolentDbContext db, PlanEntry entry, LoadEntryResult result, List<PreparedRow> rows, CancellationToken cancellationToken)
        {
            var loaded = await MapAsync(db, entry.Entity, rows.Select(static r => r.LegacyKey!), cancellationToken).ConfigureAwait(false);
            var fresh = rows.Where(r => !loaded.ContainsKey(r.LegacyKey!)).Select(static r => r.LegacyKey!).ToList();
            var erased = fresh.Count == 0
                ? []
                : (await db.Set<LoadTombstoneRow>().AsNoTracking().Where(t => t.Entity == entry.Entity && fresh.Contains(t.LegacyKey)).Select(static t => t.LegacyKey)
                    .ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);
            var records = await LoadRecords.ReadAsync(db, entry.Writer.RecordType, [.. loaded.Values.Select(static r => r.NewId)], cancellationToken).ConfigureAwait(false);
            var work = new List<Work>();
            foreach (var row in rows)
            {
                if (!loaded.TryGetValue(row.LegacyKey!, out var known))
                {
                    if (erased.Contains(row.LegacyKey!))
                    {
                        result.Erased++;
                        _listed.Add(new LoadListed(entry.Entity, row.LegacyId!, "erased"));
                    }
                    else
                    {
                        work.Add(new Work(row, null, null, false));
                    }

                    continue;
                }

                if (!records.TryGetValue(known.NewId, out var record) || record.Deleted)
                {
                    result.Deleted++;
                    _listed.Add(new LoadListed(entry.Entity, row.LegacyId!, "deleted"));
                    continue;
                }

                // Without versions nobody can tell whether a person changed the record, so it is never written again.
                var versioned = record.Version is not null && known.Version is not null;
                var changedRow = known.Hash != row.Hash;
                var changedRecord = ChangedSinceLoad(record, known);
                if (changedRecord)
                {
                    if (MayOverwrite(entry) && _overwritten < _confirmed.Overwritten)
                    {
                        _overwritten++;
                        work.Add(new Work(row, known, record.Version, true));
                    }
                    else
                    {
                        Keep(entry, result, row, "kept", conflict: changedRow);
                    }
                }
                else if (!changedRow)
                {
                    result.Unchanged++;
                }
                else if (entry.Writer.CanUpdate && versioned)
                {
                    work.Add(new Work(row, known, record.Version, false));
                }
                else
                {
                    Keep(entry, result, row, "not-updatable");
                }
            }

            return work;
        }

        // What is said of a row that was written.
        private void Report(PlanEntry entry, PreparedRow row)
        {
            var id = request.Key.IdOf(request.TenantId, entry.Entity, row.LegacyId!);
            _marked.AddRange(row.Marks.Distinct().Select(m => new LoadMarked(entry.Entity, row.LegacyId!, id, m.Field, m.Code)));
            foreach (var (field, rule, difference) in row.Changes)
            {
                var so = _changes.GetValueOrDefault((entry.Entity, field, rule));
                _changes[(entry.Entity, field, rule)] = (so.Count + 1, so.Difference + difference);
            }
        }

        // What is said of every old row that is read, written or not.
        private void Notice(PlanEntry entry, PreparedRow row)
        {
            if (row.InexactTime)
            {
                _listed.Add(new LoadListed(entry.Entity, row.LegacyId!, "inexact-time"));
            }

            foreach (var user in row.UnmatchedUsers)
            {
                var users = request.Mapping.Users!.From;
                if (_unmatched.Add(user))
                {
                    _listed.Add(new LoadListed(users, LegacyIds.Of(request.Mapping.Source, users, [user]).LegacyId, "unmatched-user"));
                }
            }
        }

        private static async Task<Dictionary<string, LoadMapRow>> MapAsync(EolentDbContext db, string entity, IEnumerable<string> keys, CancellationToken cancellationToken)
        {
            var wanted = keys.Distinct(StringComparer.Ordinal).ToList();
            return await db.Set<LoadMapRow>().AsNoTracking().Where(r => r.Entity == entity && wanted.Contains(r.LegacyKey))
                .ToDictionaryAsync(static r => r.LegacyKey, StringComparer.Ordinal, cancellationToken).ConfigureAwait(false);
        }

        // The new ids of the references, from the map of this tenant, for the records that are there and not deleted.
        private async Task<Dictionary<(string Entity, string LegacyKey), Guid>> TargetsAsync(EolentDbContext db, IEnumerable<PreparedRow> rows, CancellationToken cancellationToken)
        {
            var ids = new Dictionary<(string Entity, string LegacyKey), Guid>();
            foreach (var target in rows.SelectMany(static r => r.References).GroupBy(static r => r.Field.Target!.Entity, static r => r.LegacyId))
            {
                // A reference to a merged row points to the record of its survivor.
                var asked = target.Distinct(StringComparer.Ordinal).ToDictionary(static id => LegacyIds.Sha256(id), id => LegacyIds.Sha256(_into.GetValueOrDefault((target.Key, id), id)), StringComparer.Ordinal);
                var found = await MapAsync(db, target.Key, asked.Values, cancellationToken).ConfigureAwait(false);
                var type = plan.Entries.First(e => e.Entity == target.Key).Writer.RecordType;
                var records = await LoadRecords.ReadAsync(db, type, [.. found.Values.Select(static r => r.NewId)], cancellationToken).ConfigureAwait(false);
                foreach (var (key, lookup) in asked)
                {
                    // A reference to a record that is deleted has nothing to point to (spec/load.md section 5.1).
                    if (found.TryGetValue(lookup, out var row) && records.TryGetValue(row.NewId, out var record) && !record.Deleted)
                    {
                        ids[(target.Key, key)] = row.NewId;
                    }
                }
            }

            return ids;
        }

        // Of the references without a record, those whose old row has a tombstone (spec/load.md section 9.3).
        private async Task<Dictionary<(string Entity, string LegacyKey), Guid?>> ErasedAsync(
            EolentDbContext db, IEnumerable<PreparedRow> rows, Dictionary<(string Entity, string LegacyKey), Guid> found, CancellationToken cancellationToken)
        {
            var erased = new Dictionary<(string Entity, string LegacyKey), Guid?>();
            var missing = rows.SelectMany(static r => r.References)
                .Select(static r => (r.Field.Target!.Entity, r.LegacyId))
                .Where(r => !found.ContainsKey((r.Entity, LegacyIds.Sha256(r.LegacyId))))
                .GroupBy(static r => r.Entity, static r => r.LegacyId);
            foreach (var target in missing)
            {
                var entity = target.Key;
                // A merged row is erased with its survivor, also one that has no tombstone of its own.
                var asked = target.Distinct(StringComparer.Ordinal).ToDictionary(static id => LegacyIds.Sha256(id), id => LegacyIds.Sha256(_into.GetValueOrDefault((entity, id), id)), StringComparer.Ordinal);
                var keys = asked.Keys.Union(asked.Values, StringComparer.Ordinal).ToList();
                var there = await db.Set<LoadTombstoneRow>().AsNoTracking().Where(t => t.Entity == entity && keys.Contains(t.LegacyKey))
                    .ToDictionaryAsync(static t => t.LegacyKey, static t => t.RecordId, StringComparer.Ordinal, cancellationToken).ConfigureAwait(false);
                foreach (var (own, survivor) in asked.Where(a => there.ContainsKey(a.Key) || there.ContainsKey(a.Value)))
                {
                    // What the erasure left of the row's own record, or else of its survivor's.
                    erased[(entity, own)] = there.GetValueOrDefault(own) ?? there.GetValueOrDefault(survivor);
                }
            }

            return erased;
        }

        // A row whose reference has no record is rejected. A new record leaves the fields of "later" empty; an update fills what has a target already.
        private async Task<List<Work>> ResolveAsync(EolentDbContext db, PlanEntry entry, LoadEntryResult result, List<Work> work, CancellationToken cancellationToken)
        {
            var later = entry.Mapping.Later;
            var ids = await TargetsAsync(db, work.Select(static w => w.Row), cancellationToken).ConfigureAwait(false);
            var erased = await ErasedAsync(db, work.Select(static w => w.Row), ids, cancellationToken).ConfigureAwait(false);
            var ready = new List<Work>();
            foreach (var one in work)
            {
                var row = one.Row;
                LoadRowException? missing = null;
                foreach (var name in later)
                {
                    if (row.References.Any(r => r.Field.Name == name) || row.Values[name] is not null)
                    {
                        row.Pending |= one.Known is null || row.References.Any(r => r.Field.Name == name && !ids.ContainsKey((r.Field.Target!.Entity, LegacyIds.Sha256(r.LegacyId))));
                    }

                    if (one.Known is null)
                    {
                        row.Values[name] = null;
                    }
                }

                foreach (var (field, legacyId) in row.References)
                {
                    var waits = later.Contains(field.Name, StringComparer.Ordinal);
                    if (waits && one.Known is null)
                    {
                        continue;
                    }

                    if (ids.TryGetValue((field.Target!.Entity, LegacyIds.Sha256(legacyId)), out var id))
                    {
                        row.Values[field.Name] = id.ToString("D");
                    }
                    else if (waits)
                    {
                        row.Values[field.Name] = null;
                    }
                    else if (erased.TryGetValue((field.Target!.Entity, LegacyIds.Sha256(legacyId)), out var left) && left is { } kept && entry.Writer.ResolvesErased.Contains(field.Name, StringComparer.Ordinal))
                    {
                        row.Values[field.Name] = kept.ToString("D");
                        row.Erased.Add(field.Name);
                    }
                    else
                    {
                        var code = erased.ContainsKey((field.Target!.Entity, LegacyIds.Sha256(legacyId))) ? LoadRowException.ReferenceErased : LoadRowException.UnknownValue;
                        missing = new LoadRowException(code, field.Name);
                    }
                }

                if (missing is null)
                {
                    ready.Add(one);
                }
                else
                {
                    Reject(entry, result, row, missing);
                }
            }

            return ready;
        }

        // One batch: one transaction with the records and their map rows. It is first written without a savepoint per row, which takes far fewer round trips; when anything in it fails, all of it is rolled back
        // and written again row by row, so a bad row is rejected alone. Answers the rows that were not written: why, or null for a record that a person changed meanwhile.
        private async Task<Dictionary<Work, LoadRowException?>> WriteRowsAsync(IServiceProvider scope, EolentDbContext db, PlanEntry entry, List<Work> rows, CancellationToken cancellationToken)
        {
            var unit = scope.GetRequiredService<IUnitOfWork>();
            using var silence = LoadScope.Enter();
            var load = LoadScope.Current!;
            if (unit is IBatchWithoutSavepoints fast)
            {
                var failedSaves = 0;
                void Failed(object? sender, SaveChangesFailedEventArgs args) => failedSaves++;
                var savepoints = db.Database.AutoSavepointsEnabled;
                db.SaveChangesFailed += Failed;
                db.Database.AutoSavepointsEnabled = false;
                fast.SkipItemSavepoints = true;
                try
                {
                    return await WriteBatchAsync(scope, db, unit, load, entry, rows, alone: false, () => failedSaves, cancellationToken).ConfigureAwait(false);
                }
#pragma warning disable CA1031 // Whatever failed, the second pass finds the row or fails with what stops the run.
                catch (Exception exception) when (exception is not (OperationCanceledException or LoadRefusedException or CommitUnknownException))
#pragma warning restore CA1031
                {
                    db.ChangeTracker.Clear();
                }
                finally
                {
                    fast.SkipItemSavepoints = false;
                    db.Database.AutoSavepointsEnabled = savepoints;
                    db.SaveChangesFailed -= Failed;
                }
            }

            return await WriteBatchAsync(scope, db, unit, load, entry, rows, alone: true, static () => 0, cancellationToken).ConfigureAwait(false);
        }

        private Task<Dictionary<Work, LoadRowException?>> WriteBatchAsync(
            IServiceProvider scope, EolentDbContext db, IUnitOfWork unit, LoadScope load, PlanEntry entry, List<Work> rows, bool alone, Func<int> failedSaves, CancellationToken cancellationToken)
            => unit.ExecuteBatchAsync(
                async (batch, token) =>
                {
                    // Inside the work: a batch that the database makes repeat starts again from nothing.
                    var failed = new Dictionary<Work, LoadRowException?>();
                    if (!await db.Set<LoadKeyRow>().AsNoTracking().AnyAsync(token).ConfigureAwait(false))
                    {
                        db.Set<LoadKeyRow>().Add(new LoadKeyRow { Id = 1, Fingerprint = request.Key.Fingerprint });
                        await unit.CommitAsync(token).ConfigureAwait(false);
                    }

                    var changed = new Dictionary<Guid, (string From, string To)>();
                    var map = new List<LoadMapRow>(rows.Count);
                    var marks = new List<LoadMarkRow>();
                    foreach (var work in rows)
                    {
                        try
                        {
                            (LoadMapRow? Map, List<LoadMarkRow> Marks) written = (null, []);
                            await batch.RunAsync(
                                async item =>
                                {
                                    written = work.Known is null
                                        ? await CreateOneAsync(scope, db, unit, load, entry, work.Row, item).ConfigureAwait(false)
                                        : (null, await UpdateOneAsync(scope, db, unit, load, entry, work, item).ConfigureAwait(false));
                                    // Alone, the map row and the marks belong to the savepoint of their record.
                                    if (alone)
                                    {
                                        if (written.Map is { } one)
                                        {
                                            db.Set<LoadMapRow>().Add(one);
                                        }

                                        db.Set<LoadMarkRow>().AddRange(written.Marks);
                                        await unit.CommitAsync(item).ConfigureAwait(false);
                                    }
                                },
                                token).ConfigureAwait(false);
                            if (written.Map is { } created)
                            {
                                map.Add(created);
                            }

                            marks.AddRange(written.Marks);
                            // Only of an item that is kept.
                            foreach (var (id, (from, to)) in load.Changed)
                            {
                                changed[id] = (changed.TryGetValue(id, out var earlier) ? earlier.From : from, to);
                            }
                        }
                        catch (Exception exception) when (alone && work.Known is not null && exception is LoadChangedSinceException or ConcurrencyConflictException or DbUpdateConcurrencyException)
                        {
                            failed[work] = null;
                        }
                        catch (Exception exception) when (alone && Rejection(exception) is { } rejection)
                        {
                            failed[work] = rejection;
                        }
                    }

                    if (failedSaves() > 0)
                    {
                        // A create that went on after a failed save: without its savepoint a part of that save may still be there.
                        throw new InvalidOperationException("A save failed inside a batch without savepoints.");
                    }

                    if (!alone)
                    {
                        db.Set<LoadMapRow>().AddRange(map);
                        db.Set<LoadMarkRow>().AddRange(marks);
                        await unit.CommitAsync(token).ConfigureAwait(false);
                    }

                    await FollowAsync(db, unit, changed, token).ConfigureAwait(false);
                    return failed;
                },
                static _ => true,
                cancellationToken);

        // The update of a record by its old row. The map row and the marks are replaced in the same savepoint; the marks to add are answered.
        private async Task<List<LoadMarkRow>> UpdateOneAsync(
            IServiceProvider scope, EolentDbContext db, IUnitOfWork unit, LoadScope load, PlanEntry entry, Work work, CancellationToken cancellationToken)
        {
            var row = work.Row;
            var id = work.Known!.NewId;
            var version = await WriteRecordAsync(scope, db, unit, load, entry, row, id, work.Version, work.Overwrite, cancellationToken).ConfigureAwait(false);
            var record = version.Record;
            var rootWritten = load.RecordVersion is not null;

            row.Marks.RemoveAll(static m => m.Code != "defaulted");
            row.Marks.AddRange(record.Marks.Select(static m => (m.Rule, m.Field)));
            if (load.Unowned)
            {
                row.Marks.Add(("no-owner", string.Empty));
            }

            var entity = entry.Entity;
            var old = db.Set<LoadMarkRow>().Where(m => m.Entity == entity && m.RecordId == id);
            // An owner is only seen when the record itself was written; else what was said about it stays.
            await (rootWritten ? old : old.Where(static m => m.Code != "no-owner")).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
            var (key, hash, after, state) = (row.LegacyKey!, row.Hash, load.RecordVersion ?? work.Version, row.Pending ? "pending" : "created");
            await db.Set<LoadMapRow>().Where(r => r.Entity == entity && r.LegacyKey == key).ExecuteUpdateAsync(
                set => set.SetProperty(r => r.Hash, hash).SetProperty(r => r.Version, after).SetProperty(r => r.State, state).SetProperty(r => r.Counted, false),
                cancellationToken).ConfigureAwait(false);
            return row.Marks.Distinct().Select(m => new LoadMarkRow { Entity = entity, RecordId = id, Code = m.Code, Field = m.Field }).ToList();
        }

        // Calls the module's update for a record the load made. It never overwrites a change the run does not know of.
        private async Task<(LoadRecord Record, string? Version)> WriteRecordAsync(
            IServiceProvider scope, EolentDbContext db, IUnitOfWork unit, LoadScope load, PlanEntry entry, PreparedRow row, Guid id, string? expected, bool audited, CancellationToken cancellationToken)
        {
            var legacyId = row.LegacyId!;
            var body = Bind(entry, row);
            // Further ids of an update are not those of the create, nor those of another update.
            using var item = load.Item(id, further => request.Key.IdOf(request.TenantId, entry.Entity, legacyId + "\n" + row.Hash, further), exists: true);
            load.Audited = audited;
            var record = new LoadRecord(id, legacyId) { MayMark = entry.Writer.MayMark.ToHashSet(StringComparer.Ordinal), Entities = _entities, Erased = row.Erased };
            await entry.Writer.UpdateAsync(scope, body, record, cancellationToken).ConfigureAwait(false);
            if (db.ChangeTracker.HasChanges())
            {
                await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
            }

            return load.RecordBefore is { } before && before != expected ? throw new LoadChangedSinceException() : (record, load.RecordVersion ?? expected);
        }

        // The version in the map follows a write that the load made to a record it had loaded before. A version that no longer matched is a change somebody else made, and it stays visible.
        private static async Task FollowAsync(EolentDbContext db, IUnitOfWork unit, Dictionary<Guid, (string From, string To)> changed, CancellationToken cancellationToken)
        {
            if (changed.Count == 0)
            {
                return;
            }

            var ids = changed.Keys.ToList();
            foreach (var row in await db.Set<LoadMapRow>().Where(r => ids.Contains(r.NewId)).ToListAsync(cancellationToken).ConfigureAwait(false))
            {
                if (changed.TryGetValue(row.NewId, out var write) && row.Version == write.From)
                {
                    row.Version = write.To;
                }
            }

            await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        private async Task<(LoadMapRow Map, List<LoadMarkRow> Marks)> CreateOneAsync(IServiceProvider scope, EolentDbContext db, IUnitOfWork unit, LoadScope load, PlanEntry entry, PreparedRow row, CancellationToken cancellationToken)
        {
            var legacyId = row.LegacyId!;
            var id = request.Key.IdOf(request.TenantId, entry.Entity, legacyId);
            var body = Bind(entry, row);
            using var item = load.Item(id, further => request.Key.IdOf(request.TenantId, entry.Entity, legacyId, further));
            var record = new LoadRecord(id, legacyId) { MayMark = entry.Writer.MayMark.ToHashSet(StringComparer.Ordinal), MayLeaveOut = entry.Writer.MayLeaveOut.ToHashSet(StringComparer.Ordinal), Entities = _entities, Erased = row.Erased };
            var created = await entry.Writer.CreateAsync(scope, body, record, cancellationToken).ConfigureAwait(false);
            if (created != id)
            {
                throw new LoadRefusedException($"The create of {entry.Entity} does not take the id of its record from the load: it must take it from IIdGenerator before any other, or set the id it is given.");
            }

            // For a writer that leaves the commit to the load.
            if (db.ChangeTracker.HasChanges())
            {
                await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
            }

            // The marks of the values, of the module's rules and of a missing owner; the report of the row holds the same ones. A second attempt at the row starts from the values' own.
            row.Marks.RemoveAll(static m => m.Code != "defaulted");
            row.Marks.AddRange(record.Marks.Select(static m => (m.Rule, m.Field)));
            if (load.Unowned)
            {
                row.Marks.Add(("no-owner", string.Empty));
            }

            var marks = row.Marks.Distinct().Select(m => new LoadMarkRow { Entity = entry.Entity, RecordId = id, Code = m.Code, Field = m.Field }).ToList();
            return (new LoadMapRow
            {
                Entity = entry.Entity,
                LegacyKey = row.LegacyKey!,
                LegacyId = legacyId,
                FullKey = row.FullKey,
                NewId = id,
                Hash = row.Hash,
                Version = load.RecordVersion,
                State = row.Pending ? "pending" : "created",
            }, marks);
        }

        // Why a row is rejected, or null for what stops the run: a database that is gone, a fault of the program.
        private static LoadRowException? Rejection(Exception exception) => exception switch
        {
            LoadRowException row => row,
            EolentValidationException validation => new(validation.Items[0].Code, validation.Items[0].BodyPath?.TrimStart('/')),
            UniqueViolationException => new(LoadRowException.Duplicate),
            ConcurrencyConflictException => null,
            EolentException refused when refused.Status < 500 => new(refused.Code),
            DbUpdateConcurrencyException => null,
            DbUpdateException { InnerException: DbException { IsTransient: false } } => new(LoadRowException.Invalid),
            ArgumentException => new(LoadRowException.Invalid),
            // What PostgreSQL checks only at the commit is checked at the end of the row and arrives as the database's own exception: an integrity rule (class 23) or a trigger that raises.
            DbException { IsTransient: false, SqlState: { } state } when state.StartsWith("23", StringComparison.Ordinal) || state == "P0001" => new(LoadRowException.Invalid),
            _ => null,
        };

        // One entry of the audit log for what loads wrote and no entry has counted, in the transaction that marks it counted (spec/load.md section 7.1).
        private async Task CountAsync(PlanEntry entry, CancellationToken cancellationToken)
        {
            var scope = services.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var db = scope.ServiceProvider.GetRequiredService<EolentDbContext>();
                var unit = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
                var audit = scope.ServiceProvider.GetService<IAuditTrail>();
                var entity = entry.Entity;
                await unit.ExecuteBatchAsync(
                    async (_, token) =>
                    {
                        var count = await db.Set<LoadMapRow>().Where(r => r.Entity == entity && !r.Counted).ExecuteUpdateAsync(set => set.SetProperty(r => r.Counted, true), token).ConfigureAwait(false);
                        if (count > 0 && audit is not null)
                        {
                            audit.RecordLoad(entry.Writer.Module, entry.Writer.Entity, count);
                            await unit.CommitAsync(token).ConfigureAwait(false);
                        }

                        return count;
                    },
                    static _ => true,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        private async Task RebuildAsync(string module, CancellationToken cancellationToken)
        {
            foreach (var writer in plan.Entries.Select(static e => e.Writer).Where(w => w.Module == module && w.Rebuild is not null).Distinct())
            {
                var scope = services.CreateAsyncScope();
                await using (scope.ConfigureAwait(false))
                {
                    Dictionary<Guid, (string From, string To)> changed;
                    using (LoadScope.Enter())
                    {
                        var load = LoadScope.Current!;
                        await writer.Rebuild!(scope.ServiceProvider, cancellationToken).ConfigureAwait(false);
                        changed = new(load.Changed);
                    }

                    await FollowAsync(scope.ServiceProvider.GetRequiredService<EolentDbContext>(), scope.ServiceProvider.GetRequiredService<IUnitOfWork>(), changed, cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }
}

// A record that somebody changed between the moment the run looked and the moment it wrote.
internal sealed class LoadChangedSinceException : Exception;

// One row to write: a new record, or the update of the one the map names, whose version the run saw.
internal sealed record Work(PreparedRow Row, LoadMapRow? Known, string? Version, bool Overwrite);
