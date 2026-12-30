using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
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
        if (services.GetService<LoadProgramMarker>() is null)
        {
            throw new InvalidOperationException("The services are not those of a load program: call AddEolentLoad.");
        }

        if (new AmbientCaller().Current is not null)
        {
            throw new InvalidOperationException("A load does not run for a caller: it is not part of a request (spec/load.md section 2).");
        }

        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("Eolent.Kernel.Load");
        try
        {
            var plan = Plan(services, request);
            await CheckTenantAsync(services, request.TenantId, cancellationToken).ConfigureAwait(false);
            using var tenant = AmbientTenantContext.Use(request.TenantId);
            using var records = AmbientRecordScope.UseSystem();
            using var actor = AmbientEventContext.Use(new EventContext(request.TenantId, ActorType.System, null)
            {
                ActorExtensions = new Dictionary<string, string>(StringComparer.Ordinal) { ["x-component"] = "load" },
            });

            var lockScope = services.CreateAsyncScope();
            await using (lockScope.ConfigureAwait(false))
            {
                var held = await LoadLock.TakeAsync(lockScope.ServiceProvider.GetRequiredService<EolentDbContext>(), request.TenantId, cancellationToken).ConfigureAwait(false);
                await using (held.ConfigureAwait(false))
                {
                    await CheckKeyAsync(services, request.Key, cancellationToken).ConfigureAwait(false);
                    return await new Run(services, request, plan, logger).ExecuteAsync(cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (Exception exception) when (exception is not (LoadRefusedException or LoadFailedException or OperationCanceledException))
        {
            // Neither the message nor the exception goes on: either can repeat a value. Its type and where it was thrown say what happened.
            throw new LoadFailedException($"The run stopped: {exception.GetType().Name}{((exception.InnerException ?? exception) is DbException { SqlState: { } state } ? " " + state : string.Empty)}.\n{exception.StackTrace}");
        }
    }

    private static LoadPlan Plan(IServiceProvider services, LoadRequest request)
    {
        using var scope = services.CreateScope();
        if (request.Mapping.Users is not null && (request.UsersFile is null || scope.ServiceProvider.GetService<ILoadUserDirectory>() is null))
        {
            throw new LoadRefusedException("The mapping has \"users\": the run needs a users file, and the load program an ILoadUserDirectory.");
        }

        return LoadPlan.Build(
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

    [LoggerMessage(Level = LogLevel.Information, Message = "Load of {Entity}: {Read} rows read, {Created} created so far, {Rejected} rejected, {Unchanged} unchanged")]
    private static partial void LogBatch(ILogger logger, string entity, int read, int created, int rejected, int unchanged);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Load of {Entity}: a row is rejected, {Code} {Field}, record {Id}")]
    private static partial void LogRejected(ILogger logger, string entity, string code, string? field, Guid? id);

    private sealed class Run(IServiceProvider services, LoadRequest request, LoadPlan plan, ILogger logger)
    {
        private readonly List<LoadRejection> _rejected = [];
        private readonly List<LoadListed> _listed = [];
        private readonly List<LoadMarked> _marked = [];
        private readonly Dictionary<(string Entity, string Field, string Rule), (int Count, decimal Difference)> _changes = [];
        private readonly HashSet<string> _unmatched = new(StringComparer.Ordinal);
        private Dictionary<string, Guid?>? _users;

        public async Task<LoadResult> ExecuteAsync(CancellationToken cancellationToken)
        {
            var snapshot = await request.Source.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using (snapshot.ConfigureAwait(false))
            {
                var canWrite = await snapshot.CanWriteAsync([.. plan.Entries.SelectMany(static e => e.Mapping.Join.Select(static j => j.Table).Prepend(e.Mapping.From)).Distinct(StringComparer.Ordinal)], cancellationToken).ConfigureAwait(false);
                var results = new List<LoadEntryResult>();
                if (request.Mapping.Users is { } users)
                {
                    _users = await LoadUsers.ResolveAsync(snapshot, users, request.Mapping.SecretColumns, request.UsersFile!, services, cancellationToken).ConfigureAwait(false);
                }

                // Read before anything is written: a number that would exist twice refuses the whole run.
                var highest = await LoadSeriesNumbers.CheckAsync(snapshot, plan, request, services, _users, _listed, cancellationToken).ConfigureAwait(false);
                // Before the first record: from here on nobody types a number that a row still to come holds, also when the run stops half way. A series raised too early only leaves a gap.
                await LoadSeriesNumbers.RaiseAsync(services, highest, cancellationToken).ConfigureAwait(false);
                for (var i = 0; i < plan.Entries.Count; i++)
                {
                    var entry = plan.Entries[i];
                    var result = new LoadEntryResult { Entity = entry.Entity, Table = entry.Mapping.Name };
                    results.Add(result);
                    await LoadAsync(snapshot, entry, result, cancellationToken).ConfigureAwait(false);

                    var rest = plan.Entries.Skip(i + 1).ToList();
                    if (!rest.Any(e => e.Entity == entry.Entity))
                    {
                        await CountAsync(entry, cancellationToken).ConfigureAwait(false);
                    }

                    if (!rest.Any(e => e.Writer.Module == entry.Writer.Module))
                    {
                        await RebuildAsync(entry.Writer.Module, cancellationToken).ConfigureAwait(false);
                    }
                }

                return new LoadResult
                {
                    ReadAt = snapshot.ReadAt,
                    SourceUserCanWrite = canWrite,
                    Entries = results,
                    Rejected = _rejected,
                    Listed = _listed,
                    Marked = _marked,
                    ChangedValues = [.. _changes.Select(static c => new LoadChangedValue(c.Key.Entity, c.Key.Field, c.Key.Rule, c.Value.Count, c.Value.Difference))],
                };
            }
        }

        private async Task LoadAsync(ILoadSnapshot snapshot, PlanEntry entry, LoadEntryResult result, CancellationToken cancellationToken)
        {
            var batch = new List<PreparedRow>(request.BatchSize);
            PreparedRow? previous = null;
            var repeated = 0;

            // Rows with one key follow each other: a key that is not unique, or a joined table with more than one row for it. All of them are one rejection.
            async Task TakeAsync()
            {
                if (previous is null)
                {
                    return;
                }

                if (repeated > 0)
                {
                    result.Rejected += repeated;
                    previous.Rejection = new LoadRowException(LoadRowException.Duplicate);
                }

                if (previous.Rejection is { } rejection)
                {
                    Reject(entry, result, previous, rejection);
                }
                else
                {
                    batch.Add(previous);
                    if (batch.Count == request.BatchSize)
                    {
                        await WriteAsync(entry, result, batch, cancellationToken).ConfigureAwait(false);
                        batch.Clear();
                    }
                }

                previous = null;
                repeated = 0;
            }

            await foreach (var row in snapshot.ReadAsync(entry.Read, cancellationToken).ConfigureAwait(false))
            {
                result.Read++;
                if (!LoadValues.Keeps(entry, row))
                {
                    result.LeftOut++;
                    continue;
                }

                var prepared = LoadValues.Prepare(plan, request.Mapping.Source, entry, row, _users);
                if (previous?.LegacyId is not null && previous.LegacyId == prepared.LegacyId)
                {
                    repeated++;
                    continue;
                }

                await TakeAsync().ConfigureAwait(false);
                Notice(entry, prepared);
                previous = prepared;
            }

            await TakeAsync().ConfigureAwait(false);
            if (batch.Count > 0)
            {
                await WriteAsync(entry, result, batch, cancellationToken).ConfigureAwait(false);
            }
        }

        private void Reject(PlanEntry entry, LoadEntryResult result, PreparedRow row, LoadRowException rejection)
        {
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
                var loaded = await MapAsync(db, entry.Entity, rows.Select(static r => r.LegacyKey!), cancellationToken).ConfigureAwait(false);
                var fresh = new List<PreparedRow>();
                foreach (var row in rows)
                {
                    if (!loaded.TryGetValue(row.LegacyKey!, out var known))
                    {
                        fresh.Add(row);
                    }
                    else if (known.Hash == row.Hash)
                    {
                        result.Unchanged++;
                    }
                    else
                    {
                        result.Kept++;
                        _listed.Add(new LoadListed(entry.Entity, row.LegacyId!, "not-updatable"));
                    }
                }

                var ready = await ResolveAsync(db, entry, result, fresh, cancellationToken).ConfigureAwait(false);
                if (ready.Count > 0)
                {
                    var rejected = await CreateAsync(scope.ServiceProvider, db, entry, ready, cancellationToken).ConfigureAwait(false);
                    result.Created += ready.Count - rejected.Count;
                    foreach (var (row, rejection) in rejected)
                    {
                        Reject(entry, result, row, rejection);
                    }

                    foreach (var row in ready.Except(rejected.Select(static r => r.Item1)))
                    {
                        Report(entry, row);
                    }
                }
            }

            LogBatch(logger, entry.Entity, result.Read, result.Created, result.Rejected, result.Unchanged);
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

        // The new ids of the references, from the map of this tenant; a row whose reference has no record is rejected.
        private async Task<List<PreparedRow>> ResolveAsync(EolentDbContext db, PlanEntry entry, LoadEntryResult result, List<PreparedRow> rows, CancellationToken cancellationToken)
        {
            var ids = new Dictionary<(string Entity, string LegacyKey), Guid>();
            foreach (var target in rows.SelectMany(static r => r.References).GroupBy(static r => r.Field.Target!.Entity, static r => LegacyIds.Sha256(r.LegacyId)))
            {
                var found = await MapAsync(db, target.Key, target, cancellationToken).ConfigureAwait(false);
                var type = plan.Entries.First(e => e.Entity == target.Key).Writer.RecordType;
                var records = await LoadRecords.ReadAsync(db, type, [.. found.Values.Select(static r => r.NewId)], cancellationToken).ConfigureAwait(false);
                foreach (var (key, row) in found)
                {
                    // A reference to a record that is deleted has nothing to point to (spec/load.md section 5.1).
                    if (records.TryGetValue(row.NewId, out var record) && !record.Deleted)
                    {
                        ids[(target.Key, key)] = row.NewId;
                    }
                }
            }

            var ready = new List<PreparedRow>();
            foreach (var row in rows)
            {
                LoadRowException? missing = null;
                foreach (var (field, legacyId) in row.References)
                {
                    if (ids.TryGetValue((field.Target!.Entity, LegacyIds.Sha256(legacyId)), out var id))
                    {
                        row.Values[field.Name] = id.ToString("D");
                    }
                    else
                    {
                        missing = new LoadRowException(LoadRowException.UnknownValue, field.Name);
                    }
                }

                if (missing is null)
                {
                    ready.Add(row);
                }
                else
                {
                    Reject(entry, result, row, missing);
                }
            }

            return ready;
        }

        // One batch: one transaction with the records and their map rows. It is first written without a savepoint per row, which takes far fewer round trips; when anything in it fails, all of it is rolled back
        // and written again row by row, so a bad row is rejected alone.
        private async Task<List<(PreparedRow, LoadRowException)>> CreateAsync(IServiceProvider scope, EolentDbContext db, PlanEntry entry, List<PreparedRow> rows, CancellationToken cancellationToken)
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
                    await WriteBatchAsync(scope, db, unit, load, entry, rows, alone: false, () => failedSaves, cancellationToken).ConfigureAwait(false);
                    return [];
                }
#pragma warning disable CA1031 // Whatever failed, the second pass finds the row or fails with what stops the run.
                catch (Exception exception) when (exception is not (OperationCanceledException or LoadRefusedException))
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

        private Task<List<(PreparedRow, LoadRowException)>> WriteBatchAsync(
            IServiceProvider scope, EolentDbContext db, IUnitOfWork unit, LoadScope load, PlanEntry entry, List<PreparedRow> rows, bool alone, Func<int> failedSaves, CancellationToken cancellationToken)
            => unit.ExecuteBatchAsync(
                async (batch, token) =>
                {
                    // Inside the work: a batch that the database makes repeat starts again from nothing.
                    var rejected = new List<(PreparedRow, LoadRowException)>();
                    if (!await db.Set<LoadKeyRow>().AsNoTracking().AnyAsync(token).ConfigureAwait(false))
                    {
                        db.Set<LoadKeyRow>().Add(new LoadKeyRow { Id = 1, Fingerprint = request.Key.Fingerprint });
                        await unit.CommitAsync(token).ConfigureAwait(false);
                    }

                    var changed = new Dictionary<Guid, (string From, string To)>();
                    var map = new List<LoadMapRow>(rows.Count);
                    var marks = new List<LoadMarkRow>();
                    foreach (var row in rows)
                    {
                        try
                        {
                            (LoadMapRow Map, List<LoadMarkRow> Marks) written = (null!, null!);
                            await batch.RunAsync(
                                async item =>
                                {
                                    written = await CreateOneAsync(scope, db, unit, load, entry, row, item).ConfigureAwait(false);
                                    // Alone, the map row and the marks belong to the savepoint of their record.
                                    if (alone)
                                    {
                                        db.Set<LoadMapRow>().Add(written.Map);
                                        db.Set<LoadMarkRow>().AddRange(written.Marks);
                                        await unit.CommitAsync(item).ConfigureAwait(false);
                                    }
                                },
                                token).ConfigureAwait(false);
                            map.Add(written.Map!);
                            marks.AddRange(written.Marks!);
                            // Only of an item that is kept.
                            foreach (var (id, (from, to)) in load.Changed)
                            {
                                changed[id] = (changed.TryGetValue(id, out var earlier) ? earlier.From : from, to);
                            }
                        }
                        catch (Exception exception) when (alone && Rejection(exception) is { } rejection)
                        {
                            rejected.Add((row, rejection));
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
                    return rejected;
                },
                static _ => true,
                cancellationToken);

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
            var record = new LoadRecord(id, legacyId) { MayMark = entry.Writer.MayMark.ToHashSet(StringComparer.Ordinal) };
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
                State = "created",
            }, marks);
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
