using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Data;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Loading;
using Eolent.Kernel.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Load;

public static partial class LoadRunner
{
    // The passes after the entries: the fields of "later", and the records whose old row is gone.
    private sealed partial class Run
    {
        // What --overwrite and --delete-gone would change, counted before anything is written.
        private async Task ConfirmAsync(ILoadSnapshot snapshot, CancellationToken cancellationToken)
        {
            if (request.Overwrite.Count == 0 && !request.DeleteGone)
            {
                return;
            }

            var overwritten = 0;
            var deleted = 0;
            var deletedLeftOut = 0;
            foreach (var entry in plan.Entries)
            {
                var overwrite = MayOverwrite(entry);
                var delete = request.DeleteGone && entry.Writer.Delete is not null;
                // An entry of which nothing is counted is not read for it.
                if (!overwrite && !delete)
                {
                    continue;
                }

                var seen = new HashSet<UInt128>();
                var leftOut = new HashSet<UInt128>();
                var batch = new List<PreparedRow>(request.BatchSize);
                async Task CountBatchAsync()
                {
                    var scope = services.CreateAsyncScope();
                    await using (scope.ConfigureAwait(false))
                    {
                        var db = scope.ServiceProvider.GetRequiredService<EolentDbContext>();
                        var loaded = await MapAsync(db, entry.Entity, batch.Select(static r => r.LegacyKey!), cancellationToken).ConfigureAwait(false);
                        var records = await LoadRecords.ReadAsync(db, entry.Writer.RecordType, [.. loaded.Values.Select(static r => r.NewId)], cancellationToken).ConfigureAwait(false);
                        overwritten += loaded.Values.Count(m => records.TryGetValue(m.NewId, out var r) && !r.Deleted && ChangedSinceLoad(r, m));
                    }

                    batch.Clear();
                }

                await foreach (var (row, rows) in ReadRowsAsync(snapshot, entry, null, cancellationToken, leftOut).ConfigureAwait(false))
                {
                    if (row.LegacyKey is null)
                    {
                        continue;
                    }

                    seen.Add(LegacyIds.ShortOfKey(row.LegacyKey));
                    if (rows == 1 && row.Rejection is null && overwrite)
                    {
                        batch.Add(row);
                        if (batch.Count == request.BatchSize)
                        {
                            await CountBatchAsync().ConfigureAwait(false);
                        }
                    }
                }

                await CountBatchAsync().ConfigureAwait(false);
                if (delete)
                {
                    var scope = services.CreateAsyncScope();
                    await using (scope.ConfigureAwait(false))
                    {
                        var db = scope.ServiceProvider.GetRequiredService<EolentDbContext>();
                        foreach (var chunk in (await GoneRowsAsync(db, entry, seen, cancellationToken).ConfigureAwait(false)).Chunk(request.BatchSize))
                        {
                            var records = await LoadRecords.ReadAsync(db, entry.Writer.RecordType, [.. chunk.Select(static r => r.NewId)], cancellationToken).ConfigureAwait(false);
                            var held = await HeldAsync(db, entry.Entity, chunk, cancellationToken).ConfigureAwait(false);
                            var deletable = chunk.Where(m => Untouched(records, m) && !held.Contains(m.NewId)).ToList();
                            deleted += deletable.Count;
                            deletedLeftOut += deletable.Count(m => leftOut.Contains(LegacyIds.ShortOfKey(m.LegacyKey)));
                        }
                    }
                }
            }

            var counts = new LoadConfirmation(overwritten, deleted) { DeletedLeftOut = deletedLeftOut };
            if (counts.IsEmpty)
            {
                return;
            }

            if (request.Confirm is null || !await request.Confirm(counts, cancellationToken).ConfigureAwait(false))
            {
                throw new LoadRefusedException($"The run would overwrite {overwritten} records that were changed in the application and delete {deleted}{counts.Cases()}; it was not confirmed, and nothing was written.");
            }

            _confirmed = counts;
        }

        // Whether a run may write over a change that a person made to records of the entry. The count that a person confirms and the run itself ask this and ChangedSinceLoad.
        private bool MayOverwrite(PlanEntry entry) => entry.Writer.CanUpdate && request.Overwrite.Contains(entry.Entity);

        // A record that somebody changed since the load wrote it. Without versions nobody can tell, so it is not.
        private static bool ChangedSinceLoad(RecordState record, LoadMapRow known) => record.Version is not null && known.Version is not null && record.Version != known.Version;

        private static bool Untouched(Dictionary<Guid, RecordState> records, LoadMapRow row)
            => row.Version is not null && records.TryGetValue(row.NewId, out var record) && !record.Deleted && record.Version == row.Version;

        // The records that other rows were merged into: they stand for those rows too, so they are not deleted when their own row is gone.
        private static async Task<HashSet<Guid>> HeldAsync(EolentDbContext db, string entity, IReadOnlyList<LoadMapRow> rows, CancellationToken cancellationToken)
        {
            var ids = rows.Select(static r => r.NewId).ToList();
            return (await db.Set<LoadMapRow>().AsNoTracking().Where(r => r.Entity == entity && r.State == "merged" && ids.Contains(r.NewId)).Select(static r => r.NewId)
                .ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet();
        }

        // The map rows of the entry that no row of it has the key of any more.
        private async Task<List<LoadMapRow>> GoneRowsAsync(EolentDbContext db, PlanEntry entry, HashSet<UInt128> seen, CancellationToken cancellationToken)
        {
            var prefix = request.Mapping.Source + ":" + entry.Mapping.Name + ":";
            var entity = entry.Entity;
            var gone = new List<LoadMapRow>();
            // Page by page: a context that retries holds a whole answer in memory.
            var after = string.Empty;
            while (true)
            {
                var page = await db.Set<LoadMapRow>().AsNoTracking().Where(r => r.Entity == entity && r.LegacyKey.CompareTo(after) > 0)
                    .OrderBy(static r => r.LegacyKey).Take(MapPage).ToListAsync(cancellationToken).ConfigureAwait(false);
                // Compared here: a database may compare text without case.
                gone.AddRange(page.Where(row => row.LegacyId.StartsWith(prefix, StringComparison.Ordinal) && !seen.Contains(LegacyIds.ShortOfKey(row.LegacyKey))));
                if (page.Count < MapPage)
                {
                    return gone;
                }

                after = page[^1].LegacyKey;
            }
        }

        private const int MapPage = 5000;

        // Records that refer are handled before the records they refer to.
        private async Task GoneAsync(IReadOnlyList<LoadEntryResult> results, CancellationToken cancellationToken)
        {
            foreach (var (entry, result) in plan.Entries.Zip(results).Reverse())
            {
                List<LoadMapRow> gone;
                var scope = services.CreateAsyncScope();
                await using (scope.ConfigureAwait(false))
                {
                    gone = await GoneRowsAsync(scope.ServiceProvider.GetRequiredService<EolentDbContext>(), entry, _seen[entry], cancellationToken).ConfigureAwait(false);
                }

                foreach (var chunk in gone.Chunk(request.BatchSize))
                {
                    await GoneBatchAsync(entry, result, chunk, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        private async Task GoneBatchAsync(PlanEntry entry, LoadEntryResult result, LoadMapRow[] rows, CancellationToken cancellationToken)
        {
            var scope = services.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var db = scope.ServiceProvider.GetRequiredService<EolentDbContext>();
                var unit = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
                var records = await LoadRecords.ReadAsync(db, entry.Writer.RecordType, [.. rows.Select(static r => r.NewId)], cancellationToken).ConfigureAwait(false);
                var held = await HeldAsync(db, entry.Entity, rows, cancellationToken).ConfigureAwait(false);
                var delete = new List<LoadMapRow>();
                foreach (var row in rows)
                {
                    var here = records.TryGetValue(row.NewId, out var record) && !record.Deleted;
                    // Counted whether it is deleted now or kept; one that was deleted before is not.
                    if (here && _leftOut[entry].Contains(LegacyIds.ShortOfKey(row.LegacyKey)))
                    {
                        result.GoneLeftOut++;
                    }
                    else if (here)
                    {
                        result.GoneAbsent++;
                    }

                    if (here && request.DeleteGone && entry.Writer.Delete is not null && Untouched(records, row) && !held.Contains(row.NewId) && _deletedGone + delete.Count < _confirmed.Deleted)
                    {
                        delete.Add(row);
                    }
                    else
                    {
                        _listed.Add(new LoadListed(entry.Entity, row.LegacyId, here ? "gone" : "deleted"));
                    }
                }

                if (delete.Count == 0)
                {
                    return;
                }

                using var silence = LoadScope.Enter();
                var load = LoadScope.Current!;
                var kept = await unit.ExecuteBatchAsync(
                    async (batch, token) =>
                    {
                        var refused = new HashSet<LoadMapRow>();
                        var changed = new Dictionary<Guid, (string From, string To)>();
                        foreach (var row in delete)
                        {
                            try
                            {
                                await batch.RunAsync(
                                    async item =>
                                    {
                                        using var one = load.Item(row.NewId, further => request.Key.IdOf(request.TenantId, entry.Entity, row.LegacyId + "\ndelete", further), exists: true);
                                        load.Audited = true;
                                        var now = await LoadRecords.ReadAsync(db, entry.Writer.RecordType, [row.NewId], item).ConfigureAwait(false);
                                        if (!Untouched(now, row))
                                        {
                                            throw new LoadChangedSinceException();
                                        }

                                        await entry.Writer.Delete!(scope.ServiceProvider, row.NewId, item).ConfigureAwait(false);
                                        if (db.ChangeTracker.HasChanges())
                                        {
                                            await unit.CommitAsync(item).ConfigureAwait(false);
                                        }

                                        // A change made between the look above and the delete.
                                        if (load.RecordBefore is { } before && before != row.Version)
                                        {
                                            throw new LoadChangedSinceException();
                                        }
                                    },
                                    token).ConfigureAwait(false);
                                foreach (var (id, (from, to)) in load.Changed)
                                {
                                    changed[id] = (changed.TryGetValue(id, out var earlier) ? earlier.From : from, to);
                                }
                            }
                            catch (Exception exception) when (exception is LoadChangedSinceException or ConcurrencyConflictException or DbUpdateConcurrencyException || Rejection(exception) is not null)
                            {
                                refused.Add(row);
                            }
                        }

                        await FollowAsync(db, unit, changed, token).ConfigureAwait(false);
                        return refused;
                    },
                    static _ => true,
                    cancellationToken).ConfigureAwait(false);
                _deletedGone += delete.Count - kept.Count;
                _listed.AddRange(kept.Select(r => new LoadListed(entry.Entity, r.LegacyId, "gone")));
            }
        }

        // The second pass of an entry with "later": every row that waits for it gets its fields. A run that stops in between goes on here.
        private async Task LaterAsync(ILoadSnapshot snapshot, PlanEntry entry, LoadEntryResult result, CancellationToken cancellationToken)
        {
            var batch = new List<PreparedRow>(request.BatchSize);
            await foreach (var (row, rows) in ReadRowsAsync(snapshot, entry, null, cancellationToken).ConfigureAwait(false))
            {
                if (rows == 1 && row.Rejection is null)
                {
                    batch.Add(row);
                    if (batch.Count == request.BatchSize)
                    {
                        await LaterBatchAsync(entry, batch, cancellationToken).ConfigureAwait(false);
                        batch.Clear();
                    }
                }
            }

            if (batch.Count > 0)
            {
                await LaterBatchAsync(entry, batch, cancellationToken).ConfigureAwait(false);
            }
        }

        private async Task LaterBatchAsync(PlanEntry entry, List<PreparedRow> rows, CancellationToken cancellationToken)
        {
            var scope = services.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var db = scope.ServiceProvider.GetRequiredService<EolentDbContext>();
                var unit = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
                var map = await MapAsync(db, entry.Entity, rows.Select(static r => r.LegacyKey!), cancellationToken).ConfigureAwait(false);
                var records = await LoadRecords.ReadAsync(db, entry.Writer.RecordType, [.. map.Values.Select(static r => r.NewId)], cancellationToken).ConfigureAwait(false);
                // A row that changed, or whose record a person changed, was listed by the first pass.
                var waiting = rows.Where(r => map.TryGetValue(r.LegacyKey!, out var m) && m.State == "pending" && m.Hash == r.Hash
                    && records.TryGetValue(m.NewId, out var record) && !record.Deleted && record.Version == m.Version).ToList();
                if (waiting.Count == 0)
                {
                    return;
                }

                var ids = await TargetsAsync(db, waiting, cancellationToken).ConfigureAwait(false);
                var name = entry.Entity;
                var recordIds = waiting.Select(r => map[r.LegacyKey!].NewId).ToList();
                var open = (await db.Set<LoadMarkRow>().AsNoTracking().Where(m => m.Entity == name && m.Code == "unresolved" && recordIds.Contains(m.RecordId)).ToListAsync(cancellationToken).ConfigureAwait(false))
                    .ToLookup(static m => m.RecordId, static m => m.Field);
                var ready = new List<PreparedRow>();
                foreach (var row in waiting)
                {
                    row.Marks.RemoveAll(static m => m.Code == "unresolved");
                    var missing = false;
                    foreach (var (field, legacyId) in row.References)
                    {
                        if (ids.TryGetValue((field.Target!.Entity, LegacyIds.Sha256(legacyId)), out var id))
                        {
                            row.Values[field.Name] = id.ToString("D");
                        }
                        else if (entry.Mapping.Later.Contains(field.Name, StringComparer.Ordinal))
                        {
                            row.Values[field.Name] = null;
                            row.Marks.Add(("unresolved", field.Name));
                        }
                        else
                        {
                            missing = true;
                        }
                    }

                    // A row whose references still have no target waits on, and its record is not written again for nothing.
                    var unresolved = row.Marks.Where(static m => m.Code == "unresolved").Select(static m => m.Field).ToHashSet();
                    if (!missing && (unresolved.Count == 0 || !unresolved.SetEquals(open[map[row.LegacyKey!].NewId])))
                    {
                        ready.Add(row);
                    }
                }

                using var silence = LoadScope.Enter();
                var load = LoadScope.Current!;
                var done = await unit.ExecuteBatchAsync(
                    async (batch, token) =>
                    {
                        var written = new List<(PreparedRow Row, LoadRowException? Rejection, bool Changed)>();
                        var changed = new Dictionary<Guid, (string From, string To)>();
                        foreach (var row in ready)
                        {
                            var known = map[row.LegacyKey!];
                            try
                            {
                                await batch.RunAsync(
                                    async item =>
                                    {
                                        var (record, version) = await WriteRecordAsync(scope.ServiceProvider, db, unit, load, entry, row, known.NewId, known.Version, audited: false, item).ConfigureAwait(false);
                                        var entity = entry.Entity;
                                        var id = known.NewId;
                                        var key = row.LegacyKey!;
                                        // The marks of the first pass stay; this pass adds its own, and a reference that has its target now loses its mark.
                                        var had = await db.Set<LoadMarkRow>().AsNoTracking().Where(m => m.Entity == entity && m.RecordId == id).ToListAsync(item).ConfigureAwait(false);
                                        var more = row.Marks.Where(static m => m.Code == "unresolved").Concat(record.Marks.Select(static m => (Code: m.Rule, m.Field))).Distinct()
                                            .Where(m => !had.Any(h => h.Code == m.Code && h.Field == m.Field));
                                        db.Set<LoadMarkRow>().AddRange(more.Select(m => new LoadMarkRow { Entity = entity, RecordId = id, Code = m.Code, Field = m.Field }));
                                        await unit.CommitAsync(item).ConfigureAwait(false);
                                        foreach (var solved in had.Where(h => h.Code == "unresolved" && !row.Marks.Any(m => m.Code == h.Code && m.Field == h.Field)))
                                        {
                                            var field = solved.Field;
                                            await db.Set<LoadMarkRow>().Where(m => m.Entity == entity && m.RecordId == id && m.Code == "unresolved" && m.Field == field).ExecuteDeleteAsync(item).ConfigureAwait(false);
                                        }

                                        // A reference without a target waits for a run that brings it.
                                        var state = row.Marks.Any(static m => m.Code == "unresolved") ? "pending" : "created";
                                        await db.Set<LoadMapRow>().Where(r => r.Entity == entity && r.LegacyKey == key)
                                            .ExecuteUpdateAsync(set => set.SetProperty(r => r.Version, version).SetProperty(r => r.State, state), item).ConfigureAwait(false);
                                    },
                                    token).ConfigureAwait(false);
                                written.Add((row, null, false));
                                foreach (var (id, (from, to)) in load.Changed)
                                {
                                    changed[id] = (changed.TryGetValue(id, out var earlier) ? earlier.From : from, to);
                                }
                            }
                            catch (Exception exception) when (exception is LoadChangedSinceException or ConcurrencyConflictException or DbUpdateConcurrencyException)
                            {
                                // A person got there first: the record is kept and listed.
                                written.Add((row, null, true));
                            }
                            catch (Exception exception) when (Rejection(exception) is { } rejection)
                            {
                                written.Add((row, rejection, false));
                            }
                        }

                        await FollowAsync(db, unit, changed, token).ConfigureAwait(false);
                        return written;
                    },
                    static _ => true,
                    cancellationToken).ConfigureAwait(false);

                foreach (var (row, rejection, changedByPerson) in done)
                {
                    var id = request.Key.IdOf(request.TenantId, entry.Entity, row.LegacyId!);
                    if (rejection is not null)
                    {
                        // The record is there without the field, and the row waits for the next run; its counts are those of the first pass.
                        _rejected.Add(new LoadRejection(entry.Entity, row.LegacyId, rejection.Field, rejection.Code));
                        LogRejected(logger, entry.Entity, rejection.Code, rejection.Field, id);
                    }
                    else if (changedByPerson)
                    {
                        // Counted by the first pass; the row waits, and the next run finds the record changed.
                        _listed.Add(new LoadListed(entry.Entity, row.LegacyId!, "kept") { Conflict = true });
                    }
                    else
                    {
                        _marked.AddRange(row.Marks.Where(static m => m.Code == "unresolved").Select(m => new LoadMarked(entry.Entity, row.LegacyId!, id, m.Field, m.Code)));
                    }
                }
            }
        }
    }
}
