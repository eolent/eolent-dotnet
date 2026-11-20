using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Microsoft.EntityFrameworkCore;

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

    /// <summary>Creates the unit of work.</summary>
    public EfUnitOfWork(TContext context, DomainEventDispatcher domainEvents, IOutbox outbox, TimeProvider time, OutboxSignal? signal = null)
        : base(domainEvents, outbox, time, signal)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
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

        await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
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
