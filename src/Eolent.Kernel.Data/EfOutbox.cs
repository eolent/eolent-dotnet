using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Events;
using Eolent.Kernel.Idempotency;
using Eolent.Kernel.Loading;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Data;

/// <summary>
/// The unit of work over an <see cref="EolentDbContext"/>: domain events are dispatched from the aggregates the context tracks,
/// then the changes and the outbox rows are saved by one <c>SaveChangesAsync</c>, which is one database transaction, so a change
/// and the events it publishes are committed together or not at all.
/// </summary>
/// <typeparam name="TContext">The application's context.</typeparam>
public sealed class EfUnitOfWork<TContext> : UnitOfWorkBase, IBatchWithoutSavepoints
    where TContext : EolentDbContext
{
    private readonly TContext _context;
    private readonly AuditChangeRecorder? _audit;
    private readonly List<DeferredEvent> _deferredAudit = [];
    private readonly EfIdempotencyStore<TContext>? _idempotency;
    private readonly IServiceProvider? _services;
    private bool _inBatch;
    private bool _inItem;
    private bool _skipItemSavepoints;

    /// <inheritdoc />
    public override bool InBatch => _inBatch;

    bool IBatchWithoutSavepoints.SkipItemSavepoints
    {
        set => _skipItemSavepoints = value;
    }

    /// <summary>Creates the unit of work.</summary>
    /// <param name="context">The context whose changes are saved.</param>
    /// <param name="domainEvents">Dispatches domain events.</param>
    /// <param name="outbox">The events this unit of work publishes.</param>
    /// <param name="time">The clock.</param>
    /// <param name="signal">Wakes the dispatcher after a commit.</param>
    /// <param name="audit">Records the audit entries of the changes in the same transaction; null when the application does not call <c>AddEolentAudit</c>, in which case nothing is audited.</param>
    /// <param name="idempotency">Holds the claims of <c>Idempotency-Key</c> requests, which are saved in the same transaction as the changes; null when the application has no idempotency store.</param>
    /// <param name="services">The scope of the unit of work: where it finds the <see cref="IDeletionHandler"/>s, at the commit that deletes something.</param>
    public EfUnitOfWork(TContext context, DomainEventDispatcher domainEvents, IOutbox outbox, TimeProvider time, OutboxSignal? signal = null, AuditChangeRecorder? audit = null, EfIdempotencyStore<TContext>? idempotency = null, IServiceProvider? services = null)
        : base(domainEvents, outbox, time, signal)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        _audit = audit;
        _idempotency = idempotency;
        _services = services;
    }

    /// <inheritdoc />
    protected override async Task BeforeSaveAsync(CancellationToken cancellationToken)
    {
        // A handler may delete rows that concern another handler, so this goes on until nothing new is deleted.
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        List<IDeletionHandler>? handlers = null;
        _context.PurgeAtOnce = false;
        int? days = null;
        try
        {
            while (true)
            {
                // Decided on every pass: a deletion handler may delete a soft-deletable row that the first pass did not see.
                days = await ChooseSoftDeleteModeAsync(days, cancellationToken).ConfigureAwait(false);
                // A soft delete is a change, not a deletion: it is converted here, so only a purge reaches the handlers.
                _context.ApplySoftDeletes(Now);
                _context.ChangeTracker.DetectChanges();
                var deleted = _context.ChangeTracker.Entries().Where(static e => e.State == EntityState.Deleted).Select(static e => e.Entity).Where(seen.Add).ToList();
                if (deleted.Count == 0)
                {
                    return;
                }

                // Not in the constructor: a handler may need a service that saves through this unit of work (the settings store does), which would be a circle.
                handlers ??= _services?.GetServices<IDeletionHandler>().ToList() ?? [];
                foreach (var handler in handlers)
                {
                    await handler.DeletingAsync(deleted, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch
        {
            // The flag stays on after a normal return, for the save that follows; a failure must not leave it on for a later save of this context.
            _context.PurgeAtOnce = false;
            throw;
        }
    }

    // With a retention period of 0 a delete is a purge at once (spec/soft-delete.md section 5): the entries stay deleted, so the handlers run and nothing is left to restore. The period is asked only
    // when a soft-deletable row is being deleted, and not in the constructor (the settings store saves through a unit of work, which would be a circle).
    private async Task<int?> ChooseSoftDeleteModeAsync(int? known, CancellationToken cancellationToken)
    {
        if (_context.PurgeAtOnce || _services?.GetService<ISoftDeleteRetention>() is not { } retention)
        {
            return known;
        }

        _context.ChangeTracker.DetectChanges();
        if (!_context.ChangeTracker.Entries<ISoftDeletable>().Any(static e => e.State == EntityState.Deleted))
        {
            return known;
        }

        known ??= await retention.GetDaysAsync(cancellationToken).ConfigureAwait(false);
        _context.PurgeAtOnce = known == 0;
        return known;
    }

    /// <inheritdoc />
    protected override void AfterCommitFailed() => _context.PurgeAtOnce = false;

    /// <inheritdoc />
    protected override IReadOnlyList<EventEnvelope> ChangeEvents()
    {
        _deferredAudit.Clear();
        if (_audit is null)
        {
            return [];
        }

        // Handlers of domain events may have changed more entities; the entries describe everything that is saved.
        _context.ChangeTracker.DetectChanges();
        return _audit.Collect(_context.ChangeTracker, _deferredAudit);
    }

    /// <inheritdoc />
    protected override IReadOnlyList<DeferredEvent> DeferredChangeEvents() => [.. _deferredAudit];

    /// <inheritdoc />
    protected override IEnumerable<IHasDomainEvents> TrackedAggregates()
        => _context.ChangeTracker.Entries<IHasDomainEvents>().Select(static entry => entry.Entity).ToList();

    /// <inheritdoc />
    protected override async Task SaveAsync(IReadOnlyList<OutboxMessage> messages, IReadOnlyList<DeferredEvent> deferred, CancellationToken cancellationToken)
    {
        var rows = new List<OutboxRow>();
        foreach (var message in deferred)
        {
            // The row is saved with the change; its data is built by the hook once the counters are taken, in the same save.
            var now = Now;
            var row = new OutboxRow { Id = message.Id, Type = message.Type, Json = "{}", CreatedAt = now, DueAt = now };
            rows.Add(row);
            _context.Outbox.Add(row);
            _context.AfterNumbering.Add(() =>
            {
                var envelope = message.Build();
                row.Type = envelope.Type;
                row.TenantId = envelope.TenantId;
                row.Json = envelope.ToJson();
            });
        }

        try
        {
            await SaveAsync(messages, cancellationToken).ConfigureAwait(false);
            _context.PurgeAtOnce = false;
        }
        catch
        {
            _context.PurgeAtOnce = false;
            // A failure before the save ran (the claims could not be read, say) leaves neither the placeholder rows nor their hooks behind for a later save on this context.
            _context.AfterNumbering.Clear();
            foreach (var row in rows)
            {
                _context.Entry(row).State = EntityState.Detached;
            }

            throw;
        }
    }

    /// <inheritdoc />
    public override async Task<T> ExecuteSerializableAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (_inItem && _context.Database.CurrentTransaction is { } batch && batch.GetDbTransaction().IsolationLevel != System.Data.IsolationLevel.Serializable)
        {
            throw new SerializableBatchRequired();
        }

        if (_context.Database.CurrentTransaction is not null || _context.Database.ProviderName?.Contains("InMemory", StringComparison.Ordinal) == true)
        {
            return await work(cancellationToken).ConfigureAwait(false);
        }

        return await ExecuteOwnedAsync(work, System.Data.IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
    }

    // A constraint or a trigger of the other application that is checked at the commit (PostgreSQL, deferred) speaks of the rows this transaction wrote to its tables, deleted ones included.
    private Exception? RefusedAtCommit(System.Data.Common.DbException exception)
    {
        if (!_context.WroteImported)
        {
            return null;
        }

        return (Exception?)UniqueViolations.Read(new DbUpdateException(exception.Message, exception)) ?? DatabaseRefusals.Read(exception);
    }

    /// <inheritdoc />
    public override async Task<T> ExecuteInTransactionAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (_context.Database.CurrentTransaction is not null || _context.Database.ProviderName?.Contains("InMemory", StringComparison.Ordinal) == true)
        {
            return await work(cancellationToken).ConfigureAwait(false);
        }

        return await ExecuteOwnedAsync(work, System.Data.IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
    }

    private async Task<T> ExecuteOwnedAsync<T>(Func<CancellationToken, Task<T>> work, System.Data.IsolationLevel isolation, CancellationToken cancellationToken)
    {
        var attempt = 0;
        try
        {
            return await ExecuteOwnedCoreAsync(work, isolation, () => attempt++ > 0, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not ConcurrencyConflictException && SerializationFailures.Is(exception))
        {
            // The attempts of the provider's retrying strategy are used up (or it is off) and the database still reports that this transaction lost against a concurrent one: that is a lost race,
            // the same as a stale version, and ConflictRetry repeats the use case for it.
            throw new ConcurrencyConflictException("The transaction lost against a concurrent one.", exception);
        }
    }

    private async Task<T> ExecuteOwnedCoreAsync<T>(Func<CancellationToken, Task<T>> work, System.Data.IsolationLevel isolation, Func<bool> repeated, CancellationToken cancellationToken)
    {
        return await _context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            if (repeated() || HasFailed)
            {
                // A repeated attempt starts from nothing: what the failed one tracked, claimed and published is gone with its rollback.
                _context.ChangeTracker.Clear();
                ResetAfterRollback();
                _services?.GetService<Eolent.Kernel.Errors.Warnings>()?.Forget();
                // The failed commit took the idempotency claims out of the store and their rows were rolled back with it: the attempt that succeeds must save them.
                _idempotency?.RestoreTakenClaims();
            }

            var transaction = await _context.Database.BeginTransactionAsync(isolation, cancellationToken).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                _context.WroteImported = false;
                var result = await work(cancellationToken).ConfigureAwait(false);
                try
                {
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (System.Data.Common.DbException exception) when (RefusedAtCommit(exception) is { } refused)
                {
                    throw refused;
                }

                _idempotency?.ForgetTakenClaims();
                return result;
            }
        }).ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override bool HoldsSignal => _inBatch;

    /// <inheritdoc />
    public override async Task<T> ExecuteBatchAsync<T>(Func<IUnitOfWorkBatch, CancellationToken, Task<T>> work, Func<T, bool> keep, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);
        ArgumentNullException.ThrowIfNull(keep);
        if (_context.Database.ProviderName?.Contains("InMemory", StringComparison.Ordinal) == true)
        {
            throw new NotSupportedException("A batch needs a database with transactions; the in-memory provider of the tests has none, so it could not roll back.");
        }

        if (_inBatch || _context.Database.CurrentTransaction is not null)
        {
            throw new InvalidOperationException("A batch owns its transaction: it does not run inside another batch or another transaction.");
        }

        _context.ChangeTracker.DetectChanges();
        if (_context.ChangeTracker.HasChanges())
        {
            throw new InvalidOperationException("The unit of work has changes that were not committed; a batch would save them with its first item. Commit or discard them first.");
        }

        _inBatch = true;
        BatchScope.IsOpen = true;
        try
        {
            try
            {
                return await ExecuteBatchCoreAsync(work, keep, System.Data.IsolationLevel.Unspecified, cancellationToken).ConfigureAwait(false);
            }
            catch (SerializableBatchRequired)
            {
                // An item asked for a serialisable transaction (ExecuteSerializableAsync): everything was rolled back, and the whole batch runs again in one.
                return await ExecuteBatchCoreAsync(work, keep, System.Data.IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _inBatch = false;
            BatchScope.IsOpen = false;
            _context.ChangeTracker.Clear();
            ResetAfterRollback();
        }
    }

    private async Task<T> ExecuteBatchCoreAsync<T>(Func<IUnitOfWorkBatch, CancellationToken, Task<T>> work, Func<T, bool> keep, System.Data.IsolationLevel isolation, CancellationToken cancellationToken)
    {
        var kept = false;
        var result = await _context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            // Also before the first attempt, which changes nothing: a repeated attempt starts from nothing, what the failed one tracked, claimed and published is gone with its rollback.
            _context.ChangeTracker.Clear();
            ResetAfterRollback();
            _idempotency?.RestoreTakenClaims();
            var transaction = isolation == System.Data.IsolationLevel.Unspecified
                ? await _context.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false)
                : await _context.Database.BeginTransactionAsync(isolation, cancellationToken).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                if (!transaction.SupportsSavepoints)
                {
                    throw new NotSupportedException("A batch needs savepoints, which this connection does not support (SQL Server with MultipleActiveResultSets).");
                }

                _context.UndoOnRollback = [];
                // Each attempt decides for itself: a repeated one may fail before its commit, although the one before it got that far.
                kept = false;
                try
                {
                    var answer = await work(new Batch(this, transaction), cancellationToken).ConfigureAwait(false);
                    kept = keep(answer);
                    if (kept)
                    {
                        await CommitBatchAsync(transaction, cancellationToken).ConfigureAwait(false);
                        _idempotency?.ForgetTakenClaims();
                    }
                    else
                    {
                        await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                        await _context.UndoAsync(0).ConfigureAwait(false);
                        // The claim of an Idempotency-Key was rolled back with the rest, or never taken: the next commit saves it, so that the answer can be kept.
                        _context.ChangeTracker.Clear();
                        _idempotency?.RestoreTakenClaims();
                    }

                    return answer;
                }
                catch (Exception exception) when (!kept || RefusedCommits.Is(exception))
                {
                    // Also when the request was cancelled. Not after a commit that may have happened: what it saved must then stay. Some errors say for certain that it did not happen.
                    await _context.UndoAsync(0).ConfigureAwait(false);
                    throw;
                }
                finally
                {
                    _context.UndoOnRollback = null;
                }
            }
        }).ConfigureAwait(false);

        if (kept)
        {
            Wake();
        }

        return result;
    }

    // Under CommitOnce a commit that failed without the database saying no is not repeated, neither by the execution strategy nor by the caller.
    private static async Task CommitBatchAsync(IDbContextTransaction transaction, CancellationToken cancellationToken)
    {
        try
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (CommitOnce.IsOn && exception is not OperationCanceledException && !RefusedCommits.Is(exception))
        {
            throw new CommitUnknownException(exception);
        }
    }

    private sealed class Batch(EfUnitOfWork<TContext> unit, IDbContextTransaction transaction) : IUnitOfWorkBatch
    {
        private const string Savepoint = "eolent_item";

        // A name that another table uses for a constraint that cannot be deferred is left out, because SET CONSTRAINTS would refuse it, and so is a schema this user may not use.
        private const string DeferredConstraints = """
            SELECT DISTINCT quote_ident(n.nspname) || '.' || quote_ident(c.conname) AS "Value"
            FROM pg_constraint c JOIN pg_namespace n ON n.oid = c.connamespace
            WHERE c.condeferred AND has_schema_privilege(n.oid, 'USAGE')
              AND NOT EXISTS (SELECT 1 FROM pg_constraint o WHERE o.connamespace = c.connamespace AND o.conname = c.conname AND NOT o.condeferrable)
            """;

        private Exception? _broken;
        private string? _checkDeferred;

        public async Task RunAsync(Func<CancellationToken, Task> item, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(item);
            if (_broken is not null)
            {
                throw new InvalidOperationException("The transaction of the batch cannot go on: an item that failed could not be undone alone.", _broken);
            }

            var context = unit._context;
            var undo = context.UndoOnRollback!.Count;
            var alone = !unit._skipItemSavepoints;
            if (alone)
            {
                await transaction.CreateSavepointAsync(Savepoint, cancellationToken).ConfigureAwait(false);
            }

            unit._inItem = true;
            try
            {
                await item(cancellationToken).ConfigureAwait(false);
                context.ChangeTracker.DetectChanges();
                if (context.ChangeTracker.HasChanges())
                {
                    throw new InvalidOperationException("An item of a batch returned with changes that it did not commit: they would be lost.");
                }

                // Without a savepoint a constraint that fails at the commit loses the batch like any other failure.
                if (alone)
                {
                    await CheckDeferredConstraintsAsync(context, cancellationToken).ConfigureAwait(false);
                    await transaction.ReleaseSavepointAsync(Savepoint, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception exception)
            {
                try
                {
                    if (alone)
                    {
                        await transaction.RollbackToSavepointAsync(Savepoint, CancellationToken.None).ConfigureAwait(false);
                    }
                    else
                    {
                        _broken = exception;
                    }
                }
#pragma warning disable CA1031 // The failure of the item is what the caller must see; a rollback that fails too only marks the batch as unable to go on.
                catch (Exception)
#pragma warning restore CA1031
                {
                    _broken = exception;
                }

                await context.UndoAsync(undo).ConfigureAwait(false);
                unit.ResetAfterRollback();
                context.AfterNumbering.Clear();
                context.PurgeAtOnce = false;
                throw;
            }
            finally
            {
                unit._inItem = false;
                context.ChangeTracker.Clear();
            }
        }

        // A constraint that PostgreSQL checks only at the commit (DEFERRABLE INITIALLY DEFERRED, usual in an existing database) would fail the whole batch there, or nothing at all when it is rolled back:
        // it is checked at the end of the item it belongs to, as the commit of the item alone would have checked it.
        private async Task CheckDeferredConstraintsAsync(EolentDbContext context, CancellationToken cancellationToken)
        {
            if (context.Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) != true)
            {
                return;
            }

            if (_checkDeferred is null)
            {
                // Only the constraints that are deferred from the start are put back for the next item: the others stay checked by each statement.
                var names = await context.Database.SqlQueryRaw<string>(DeferredConstraints).ToListAsync(cancellationToken).ConfigureAwait(false);
                _checkDeferred = "SET CONSTRAINTS ALL IMMEDIATE" + (names.Count == 0 ? string.Empty : "; SET CONSTRAINTS " + string.Join(", ", names) + " DEFERRED");
            }

            try
            {
                // A brace in a name is not a placeholder of a parameter.
                await context.Database.ExecuteSqlRawAsync(_checkDeferred.Replace("{", "{{", StringComparison.Ordinal).Replace("}", "}}", StringComparison.Ordinal), cancellationToken).ConfigureAwait(false);
            }
            catch (System.Data.Common.DbException exception) when (UniqueViolations.Read(new DbUpdateException(exception.Message, exception)) is { } violation)
            {
                throw violation;
            }
        }
    }

    // Thrown inside a batch whose transaction is not serialisable when an item asks for one; not an error of the item.
    private sealed class SerializableBatchRequired : Exception
    {
    }

    /// <inheritdoc />
    protected override async Task SaveAsync(IReadOnlyList<OutboxMessage> messages, CancellationToken cancellationToken)
    {
        foreach (var message in messages)
        {
            _context.Outbox.Add(new OutboxRow
            {
                Id = message.Id,
                Type = message.Type,
                TenantId = message.TenantId,
                Json = message.Json,
                CreatedAt = message.CreatedAt,
                DueAt = message.CreatedAt,
            });
        }

        // The claims of Idempotency-Key requests are saved with the work, in this transaction.
        // Inside an item of a batch they wait: the claim belongs to the request, not to one item, which may be undone.
        var claims = _idempotency is null || _inItem ? [] : await _idempotency.TakeClaimsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var claim in claims)
        {
            _context.Add(claim);
        }

        try
        {
            await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            _idempotency?.MarkCommitted(claims);
        }
        catch (DbUpdateConcurrencyException exception) when (exception.Entries.Any(static e => e.Entity is not IdempotencyRow))
        {
            // A save that fails only on the claim of an Idempotency-Key is decided by the next catch (the claim of another request that won). One that fails on the claim and on rows of its own, none of them
            // versioned, is decided the same way when the claim was lost; otherwise it is a lost race of the rows. A versioned row always makes it the typed conflict, as it always did.
            if (claims.Count > 0 && exception.Entries.Any(static e => e.Entity is IdempotencyRow) && !exception.Entries.Any(static e => e.Entity is Eolent.Kernel.Domain.IVersioned)
                && await AnyClaimLostAsync(claims, cancellationToken).ConfigureAwait(false))
            {
                throw new IdempotencyConflictException("Another request claimed the same idempotency key first.", exception);
            }

            // Somebody changed or deleted a row after this request read it: the version the caller named is stale (spec/api-conventions.md section 7). A row without a version is the same loss: every
            // tenant-scoped row carries the tenant as a concurrency token, so a join row that a concurrent change deleted fails the save of this one the same way (the update matches no row).
            // The typed exception answers exactly like the plain one; ConflictRetry repeats the use case for it.
            throw new ConcurrencyConflictException("A row changed or was deleted after it was read.", exception);
        }
        catch (Exception exception) when ((exception is DbUpdateException || exception is UniqueViolationException) && _idempotency is not null && claims.Count > 0)
        {
            // A failed save with a claim in it: a unique violation of the key, or the delete of an expired row of the key that another request already replaced (a concurrency exception, zero rows affected).
            // If another request with the same key committed first, this request's work was not saved and the caller answers from the winner.
            if (await AnyClaimLostAsync(claims, cancellationToken).ConfigureAwait(false))
            {
                throw new IdempotencyConflictException("Another request claimed the same idempotency key first.", exception);
            }

            throw;
        }
    }

    private async Task<bool> AnyClaimLostAsync(IReadOnlyList<IdempotencyRow> claims, CancellationToken cancellationToken)
    {
        foreach (var claim in claims)
        {
            // The failed save left the claim tracked as added; a query on the same context with no tracking sees what is committed.
            if (await _idempotency!.ExistsAsync(claim, cancellationToken).ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }
}

// Whether a batch runs on this flow of execution, for what would commit past it in a scope of its own.
internal static class BatchScope
{
    private static readonly AsyncLocal<bool> Open = new();

    public static bool IsOpen
    {
        get => Open.Value;
        set => Open.Value = value;
    }
}

/// <summary>
/// The <see cref="IOutboxWriter"/> over the outbox table: it saves events in a new scope with a context of its own, so it commits nothing of the request's unit of work and never joins its transaction.
/// </summary>
/// <typeparam name="TContext">The application's context.</typeparam>
public sealed class EfOutboxWriter<TContext> : IOutboxWriter
    where TContext : EolentDbContext
{
    private readonly IServiceScopeFactory _scopes;
    private readonly TimeProvider _time;
    private readonly OutboxSignal? _signal;

    /// <summary>Creates the writer.</summary>
    public EfOutboxWriter(IServiceScopeFactory scopes, TimeProvider time, OutboxSignal? signal = null)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(time);
        _scopes = scopes;
        _time = time;
        _signal = signal;
    }

    /// <inheritdoc />
    public async Task WriteAsync(IReadOnlyList<EventEnvelope> envelopes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(envelopes);
        if (envelopes.Count == 0)
        {
            return;
        }

        var scope = _scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var context = scope.ServiceProvider.GetRequiredService<TContext>();
            foreach (var message in envelopes.Select(envelope => OutboxMessage.For(envelope, _time.GetUtcNow())))
            {
                context.Outbox.Add(new OutboxRow { Id = message.Id, Type = message.Type, TenantId = message.TenantId, Json = message.Json, CreatedAt = message.CreatedAt, DueAt = message.CreatedAt });
            }

            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        _signal?.Notify();
    }
}

/// <summary>The <see cref="IOutboxStore"/> over the outbox table, for the in-process dispatcher.</summary>
/// <typeparam name="TContext">The application's context.</typeparam>
public sealed class EfOutboxStore<TContext> : IOutboxStore
    where TContext : EolentDbContext
{
    private readonly TContext _context;

    /// <summary>Creates the store; it lives as long as the dispatcher round's scope.</summary>
    public EfOutboxStore(TContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<OutboxMessage>> GetDueAsync(int batchSize, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var rows = await _context.Outbox
            .AsNoTracking()
            .Where(r => !r.Dead && r.DeliveredAt == null && r.DueAt <= now)
            .OrderBy(static r => r.DueAt)
            .ThenBy(static r => r.CreatedAt)
            .Take(batchSize)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return [.. rows.Select(static r => new OutboxMessage(r.Id, r.Type, r.TenantId, r.Json, r.CreatedAt, r.Attempts))];
    }

    /// <inheritdoc />
    public async Task MarkDeliveredAsync(Guid id, DateTimeOffset at, CancellationToken cancellationToken)
    {
        var row = await _context.Outbox.SingleAsync(r => r.Id == id, cancellationToken).ConfigureAwait(false);
        row.DeliveredAt = at;
        row.LastError = null;
        await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task MarkFailedAsync(Guid id, string reason, DateTimeOffset retryAt, bool dead, CancellationToken cancellationToken)
    {
        var row = await _context.Outbox.SingleAsync(r => r.Id == id, cancellationToken).ConfigureAwait(false);
        row.Attempts++;
        row.LastError = reason.Length > 2000 ? reason[..2000] : reason;
        row.DueAt = retryAt;
        row.Dead = dead;
        await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<int> PruneDeliveredAsync(DateTimeOffset deliveredBefore, int batchSize, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);
        // The ids first (oldest delivery first, at most one batch), then a delete of exactly those rows that re-checks the condition. A row another instance deleted in between is simply not there: each row is
        // deleted by one statement, so the counts of two instances that prune at once add up to the number of rows, never more.
        var ids = await _context.Outbox
            .AsNoTracking()
            .Where(r => !r.Dead && r.DeliveredAt != null && r.DeliveredAt < deliveredBefore)
            .OrderBy(static r => r.DeliveredAt)
            .Select(static r => r.Id)
            .Take(batchSize)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        if (ids.Count == 0)
        {
            return 0;
        }

        if (_context.Database.ProviderName?.Contains("InMemory", StringComparison.Ordinal) == true)
        {
            // The in-memory provider has no set-based delete.
            var rows = await _context.Outbox.Where(r => ids.Contains(r.Id) && !r.Dead && r.DeliveredAt != null && r.DeliveredAt < deliveredBefore).ToListAsync(cancellationToken).ConfigureAwait(false);
            _context.Outbox.RemoveRange(rows);
            await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return rows.Count;
        }

        return await _context.Outbox
            .Where(r => ids.Contains(r.Id) && !r.Dead && r.DeliveredAt != null && r.DeliveredAt < deliveredBefore)
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);
    }
}
