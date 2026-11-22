using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Events;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Data;

/// <summary>
/// The unit of work over an <see cref="EolentDbContext"/>: domain events are dispatched from the aggregates the context tracks,
/// then the changes and the outbox rows are saved by one <c>SaveChangesAsync</c>, which is one database transaction, so a change
/// and the events it publishes are committed together or not at all.
/// </summary>
/// <typeparam name="TContext">The application's context.</typeparam>
public sealed class EfUnitOfWork<TContext> : UnitOfWorkBase
    where TContext : EolentDbContext
{
    private readonly TContext _context;
    private readonly AuditChangeRecorder? _audit;

    /// <summary>Creates the unit of work.</summary>
    /// <param name="context">The context whose changes are saved.</param>
    /// <param name="domainEvents">Dispatches domain events.</param>
    /// <param name="outbox">The events this unit of work publishes.</param>
    /// <param name="time">The clock.</param>
    /// <param name="signal">Wakes the dispatcher after a commit.</param>
    /// <param name="audit">Records the audit entries of the changes in the same transaction; null when the application does not call <c>AddEolentAudit</c>, in which case nothing is audited.</param>
    public EfUnitOfWork(TContext context, DomainEventDispatcher domainEvents, IOutbox outbox, TimeProvider time, OutboxSignal? signal = null, AuditChangeRecorder? audit = null)
        : base(domainEvents, outbox, time, signal)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        _audit = audit;
    }

    /// <inheritdoc />
    protected override IReadOnlyList<EventEnvelope> ChangeEvents()
    {
        if (_audit is null)
        {
            return [];
        }

        // Handlers of domain events may have changed more entities; the entries describe everything that is saved.
        _context.ChangeTracker.DetectChanges();
        return _audit.Collect(_context.ChangeTracker);
    }

    /// <inheritdoc />
    protected override IEnumerable<IHasDomainEvents> TrackedAggregates()
        => _context.ChangeTracker.Entries<IHasDomainEvents>().Select(static entry => entry.Entity).ToList();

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

        try
        {
            await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException exception) when (exception.Entries.Any(static e => e.Entity is Eolent.Kernel.Domain.IVersioned))
        {
            // Somebody changed or deleted a versioned row after this request read it: the version the caller named is stale (spec/api-conventions.md section 7).
            throw EolentException.PreconditionFailed();
        }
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
}
