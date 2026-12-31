using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Data;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Load;

// The old change history (spec/load.md section 7.2): what an entry of "history" reads, and one old change turned into an audit entry.

internal sealed class MappingHistory
{
    public string Entity { get; init; } = string.Empty;

    public string Table { get; init; } = string.Empty;

    public string From { get; init; } = string.Empty;

    public IReadOnlyList<string> Key { get; init; } = [];

    public IReadOnlyList<string> Record { get; init; } = [];

    public string At { get; init; } = string.Empty;

    public string? User { get; init; }

    public MappingHistoryKind Kind { get; init; } = new(string.Empty, new Dictionary<string, string>(StringComparer.Ordinal));

    public IReadOnlyList<MappingChange> Changes { get; init; } = [];
}

internal sealed record MappingHistoryKind(string Column, IReadOnlyDictionary<string, string> Map);

internal sealed class MappingChange
{
    public string Field { get; init; } = string.Empty;

    public string? Old { get; init; }

    public string? New { get; init; }

    public IReadOnlyList<MappingCondition> When { get; init; } = [];

    public bool Confirmed { get; init; }
}

// A carried field: with its values when Field is set, "redacted" and nothing read from the old values when it is null.
internal sealed record PlanChange(MappingChange Mapping, PlanField? Field);

internal sealed class PlanHistory
{
    public required MappingHistory Mapping { get; init; }

    // The entry that loads the records: its name is the one in their legacy identifiers.
    public required PlanEntry Entry { get; init; }

    public required LoadRead Read { get; init; }

    public required IReadOnlyDictionary<string, int> Columns { get; init; }

    public required IReadOnlyList<PlanChange> Changes { get; init; }

    public string Entity => Entry.Entity;

    public static IReadOnlyList<PlanHistory> Build(LoadMapping source, IReadOnlyList<MappingHistory> histories, IReadOnlyList<PlanEntry> entries, IReadOnlyList<Manifests.ModuleManifest?> manifests, List<string> problems)
    {
        var built = new List<PlanHistory>();
        for (var i = 0; i < histories.Count; i++)
        {
            var history = histories[i];
            var where = $"history of {history.Entity} from {history.From}";
            var count = problems.Count;
            var entry = entries.FirstOrDefault(e => e.Entity == history.Entity && e.Mapping.Name == history.Table);
            if (entry is null)
            {
                problems.Add($"{where}: no entry writes {history.Entity} with the name \"{history.Table}\"");
                continue;
            }

            if (histories.Count(h => h.Entity == history.Entity && h.From == history.From) > 1)
            {
                problems.Add($"{where}: two parts read the same table, and their changes would have the same identifiers");
            }

            if ((source.Source + ":" + history.From + ":").Length > LegacyIds.MaxPrefixLength)
            {
                problems.Add($"{where}: \"{source.Source}:{history.From}:\" is longer than {LegacyIds.MaxPrefixLength} characters");
            }

            var declared = manifests.Select(m => m?.Entities.FirstOrDefault(e => ManifestNaming.PascalModule(m.Name) + "." + e.Name == history.Entity)).FirstOrDefault(static e => e is not null);
            // The manifest says which properties are sensitive: without it a value that must not be logged could be.
            if (declared is null)
            {
                problems.Add($"{where}: the entity is in no manifest, so it is not known which of its values must not be logged");
                continue;
            }

            if (!declared.Auditing)
            {
                problems.Add($"{where}: the entity has no audit log, so no history can be carried");
            }

            var columns = new List<LoadColumn>();
            var at = new Dictionary<string, int>(StringComparer.Ordinal);
            bool Secret(string column) => LoadPlan.IsSecretName(column) || source.SecretColumns.Contains(history.From + "." + column, StringComparer.Ordinal);
            void Column(string name)
            {
                var column = name.StartsWith(history.From + ".", StringComparison.Ordinal) ? name[(history.From.Length + 1)..] : name;
                if (column.Contains('.', StringComparison.Ordinal))
                {
                    problems.Add($"{where}: the column \"{name}\" is of another table; the changes are read from one");
                }
                else if (Secret(column))
                {
                    problems.Add($"{where}: the column \"{name}\" is secret and is never read");
                }

                if (!at.ContainsKey(name))
                {
                    var found = columns.IndexOf(new LoadColumn(null, column));
                    if (found < 0)
                    {
                        found = columns.Count;
                        columns.Add(new LoadColumn(null, column));
                    }

                    at[name] = found;
                }
            }

            foreach (var key in history.Key)
            {
                Column(key);
            }

            var keyLength = columns.Count;
            foreach (var name in history.Record.Append(history.At).Append(history.Kind.Column))
            {
                Column(name);
            }

            if (history.User is { } user)
            {
                Column(user);
            }

            var changes = new List<PlanChange>();
            var properties = entry.Writer.Request.Properties.ToDictionary(static p => p.Name, StringComparer.Ordinal);
            foreach (var change in history.Changes)
            {
                if (!properties.TryGetValue(change.Field, out var property))
                {
                    problems.Add($"{where}: \"{change.Field}\" is not a field of the create request");
                    continue;
                }

                foreach (var condition in change.When)
                {
                    Column(condition.Column);
                }

                var rule = entry.Mapping.Fields.GetValueOrDefault(change.Field) ?? new MappingRule();
                var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
                // A secret, a sensitive property, a reference and every id: that the field changed, never what it held. A text only when a person confirmed that it names nobody.
                var redacted = AuditRedaction.IsSecret(change.Field, declared.SensitiveProperties)
                    || rule.Ref is not null || rule.User is not null || type == typeof(Guid) || type == typeof(byte[]) || !LoadValues.IsSupported(type)
                    || (type == typeof(string) && !change.Confirmed);
                if (!redacted)
                {
                    foreach (var column in new[] { change.Old, change.New }.OfType<string>())
                    {
                        Column(column);
                    }
                }

                LoadTransform? transform = null;
                if (!redacted && rule.Transform is not null)
                {
                    transform = entry.Fields.FirstOrDefault(f => f.Name == change.Field)?.Transform;
                }

                changes.Add(new PlanChange(change, redacted ? null : new PlanField(change.Field, property, rule, [], transform, null)));
            }

            if (problems.Count == count)
            {
                built.Add(new PlanHistory
                {
                    Mapping = history,
                    Entry = entry,
                    Columns = at,
                    Changes = changes,
                    Read = new LoadRead { From = history.From, Columns = columns, KeyLength = keyLength, IsSecret = Secret },
                });
            }
        }

        return built;
    }
}

// One old change. Rejection is why it is not carried; RecordId is null when its row names no record.
internal sealed class PreparedChange
{
    public string? LegacyId { get; set; }

    public string? LegacyKey { get; set; }

    public string? RecordLegacyId { get; set; }

    public DateTimeOffset OccurredAt { get; set; }

    public bool InexactTime { get; set; }

    public AuditKind Kind { get; set; }

    public string? User { get; set; }

    public List<AuditChange> Changes { get; } = [];

    public LoadRowException? Rejection { get; set; }
}

internal static class LoadHistoryValues
{
    public static PreparedChange Prepare(LoadPlan plan, string source, PlanHistory history, object?[] row)
    {
        var prepared = new PreparedChange();
        object? At(string column) => row[history.Columns[column]];
        try
        {
            var key = LoadValues.Key(row.Take(history.Read.KeyLength)) ?? throw new LoadRowException(LoadRowException.Required);
            (prepared.LegacyId, _) = LegacyIds.Of(source, history.Mapping.From, key);
            prepared.LegacyKey = LegacyIds.Sha256(prepared.LegacyId);
            if (LoadValues.Key(history.Mapping.Record.Select(At)) is { } record)
            {
                prepared.RecordLegacyId = LegacyIds.Of(source, history.Mapping.Table, record).LegacyId;
            }

            var old = At(history.Mapping.At);
            var moment = old is null ? null : LoadValues.Moment(plan.TimeZone, old, out var inexact) is { } read ? Noted(read, inexact) : null;
            prepared.OccurredAt = moment ?? throw new LoadRowException(old is null ? LoadRowException.Required : LoadRowException.Invalid, history.Mapping.At);
            // A value that is there and cannot be read is not a missing one.
            var value = At(history.Mapping.Kind.Column);
            var kind = value is null or LoadBadValue ? null : LegacyIds.Text(value);
            prepared.Kind = kind is not null && history.Mapping.Kind.Map.TryGetValue(kind, out var mapped)
                ? mapped switch { "create" => AuditKind.Create, "delete" => AuditKind.Delete, _ => AuditKind.Update }
                : throw new LoadRowException(value is null ? LoadRowException.Required : kind is null ? LoadRowException.Invalid : LoadRowException.UnknownValue, history.Mapping.Kind.Column);

            // An id of the old system and nothing else: a column of names or addresses is left out of the entry.
            if (history.Mapping.User is { } column && At(column) is { } user and not LoadBadValue && LegacyIds.Text(user) is { } text
                && (long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out _) || Guid.TryParse(text, out _)))
            {
                prepared.User = text;
            }

            foreach (var change in history.Changes)
            {
                if (LoadValues.Holds(change.Mapping.When, At) && Change(plan, history, change, prepared.Kind, At) is { } carried)
                {
                    prepared.Changes.Add(carried);
                }
            }
        }
        catch (LoadRowException rejection)
        {
            prepared.Rejection = rejection;
        }

        return prepared;

        DateTimeOffset? Noted(DateTimeOffset read, bool inexact)
        {
            prepared.InexactTime = inexact;
            return read;
        }
    }

    private static AuditChange? Change(LoadPlan plan, PlanHistory history, PlanChange change, AuditKind kind, Func<string, object?> at)
    {
        var path = change.Mapping.Field;
        // What a create had before and what a delete left behind is nothing.
        var (oldColumn, newColumn) = (kind == AuditKind.Create ? null : change.Mapping.Old, kind == AuditKind.Delete ? null : change.Mapping.New);
        if (oldColumn is null && newColumn is null)
        {
            return null;
        }

        if (change.Field is not { } field)
        {
            return AuditChange.Secret(path);
        }

        JsonNode? before = null;
        JsonNode? after = null;
        // A value that is not of the field's type says nothing that can be trusted not to be free text.
        if ((oldColumn is not null && !LoadValues.TryCarry(plan, field, at(oldColumn), out before)) || (newColumn is not null && !LoadValues.TryCarry(plan, field, at(newColumn), out after)))
        {
            return AuditChange.Secret(path);
        }

        return (oldColumn, newColumn) switch
        {
            (null, _) => AuditChange.Created(path, after),
            (_, null) => AuditChange.Removed(path, before),
            _ => AuditChange.Changed(path, before, after),
        };
    }
}

public static partial class LoadRunner
{
    private sealed partial class Run
    {
        private readonly List<LoadHistoryResult> _history = [];

        private async Task CarryHistoryAsync(ILoadSnapshot snapshot, CancellationToken cancellationToken)
        {
            var oldest = request.HistoryRetention is { } kept ? (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow() - kept : DateTimeOffset.MinValue;
            foreach (var history in plan.History)
            {
                var result = new LoadHistoryResult { Entity = history.Entity, From = history.Mapping.From };
                _history.Add(result);
                var batch = new List<PreparedChange>(request.BatchSize);
                await foreach (var (change, rows) in ChangesOfAsync(snapshot, plan, request.Mapping.Source, history, cancellationToken).ConfigureAwait(false))
                {
                    result.Read += rows;
                    if (rows > 1)
                    {
                        change.Rejection = new LoadRowException(LoadRowException.Duplicate);
                    }

                    if (change.Rejection is { } rejection)
                    {
                        result.Rejected += rows;
                        _rejected.Add(new LoadRejection(history.Entity, change.LegacyId, rejection.Field, rejection.Code));
                        LogRejected(logger, history.Entity, rejection.Code, rejection.Field, null);
                        continue;
                    }

                    batch.Add(change);
                    if (batch.Count == request.BatchSize)
                    {
                        await CarryAsync(history, result, batch, oldest, cancellationToken).ConfigureAwait(false);
                        batch.Clear();
                    }
                }

                if (batch.Count > 0)
                {
                    await CarryAsync(history, result, batch, oldest, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        // The entries and the rows that say they are published are one transaction: a run that stops and goes on publishes each change once.
        private async Task CarryAsync(PlanHistory history, LoadHistoryResult result, List<PreparedChange> changes, DateTimeOffset oldest, CancellationToken cancellationToken)
        {
            var scope = services.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var db = scope.ServiceProvider.GetRequiredService<EolentDbContext>();
                var unit = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
                var audit = scope.ServiceProvider.GetRequiredService<IAuditTrail>();
                var entity = history.Entity;
                var carried = "history:" + entity;
                var there = await MapAsync(db, carried, changes.Select(static c => c.LegacyKey!), cancellationToken).ConfigureAwait(false);
                var recordKeys = changes.Where(static c => c.RecordLegacyId is not null).Select(static c => LegacyIds.Sha256(c.RecordLegacyId!)).ToList();
                var loaded = await MapAsync(db, entity, recordKeys, cancellationToken).ConfigureAwait(false);
                var erased = (await db.Set<LoadTombstoneRow>().AsNoTracking().Where(t => t.Entity == entity && recordKeys.Contains(t.LegacyKey)).Select(static t => t.LegacyKey)
                    .ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);
                var records = await LoadRecords.ReadAsync(db, history.Entry.Writer.RecordType, [.. loaded.Values.Select(static r => r.NewId)], cancellationToken).ConfigureAwait(false);

                var ready = new List<(PreparedChange Change, Guid RecordId, Guid Id)>();
                foreach (var change in changes)
                {
                    var key = change.RecordLegacyId is null ? null : LegacyIds.Sha256(change.RecordLegacyId);
                    if (there.ContainsKey(change.LegacyKey!))
                    {
                        result.Unchanged++;
                    }
                    else if (key is not null && erased.Contains(key))
                    {
                        result.Erased++;
                    }
                    else if (key is null || !loaded.TryGetValue(key, out var row))
                    {
                        result.NotLoaded++;
                    }
                    else if (!records.TryGetValue(row.NewId, out var record) || record.Deleted)
                    {
                        result.Deleted++;
                    }
                    else if (change.OccurredAt < oldest)
                    {
                        result.Expired++;
                        _listed.Add(new LoadListed(entity, change.LegacyId!, "expired-history"));
                    }
                    else
                    {
                        if (change.InexactTime)
                        {
                            _listed.Add(new LoadListed(entity, change.LegacyId!, "inexact-time"));
                        }

                        ready.Add((change, row.NewId, request.Key.IdOf(request.TenantId, carried, change.LegacyId!)));
                    }
                }

                if (ready.Count == 0)
                {
                    return;
                }

                await unit.ExecuteBatchAsync(
                    async (_, token) =>
                    {
                        db.ChangeTracker.Clear();
                        foreach (var (change, recordId, id) in ready)
                        {
                            db.Set<LoadMapRow>().Add(new LoadMapRow { Entity = carried, LegacyKey = change.LegacyKey!, LegacyId = change.LegacyId!, NewId = id, State = "history", Counted = true });
                            audit.RecordCarried(
                                history.Entry.Writer.Module, history.Entry.Writer.Entity, recordId.ToString("D"),
                                new CarriedAuditEntry(id, change.OccurredAt, change.Kind, request.Mapping.Source, change.User, change.Changes));
                        }

                        await unit.CommitAsync(token).ConfigureAwait(false);
                        return ready.Count;
                    },
                    static _ => true,
                    cancellationToken).ConfigureAwait(false);
                result.Written += ready.Count;
            }
        }
    }

    // The changes of an entry, prepared, each with the number of rows that have its key.
    private static async IAsyncEnumerable<(PreparedChange Change, int Rows)> ChangesOfAsync(
        ILoadSnapshot snapshot, LoadPlan plan, string source, PlanHistory history, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        PreparedChange? previous = null;
        var rows = 0;
        await foreach (var values in snapshot.ReadAsync(history.Read, cancellationToken).ConfigureAwait(false))
        {
            var prepared = LoadHistoryValues.Prepare(plan, source, history, values);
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
}
