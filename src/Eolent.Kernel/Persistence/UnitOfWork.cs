using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Events;
using Eolent.Kernel.Outbox;

namespace Eolent.Kernel.Persistence;

/// <summary>Saves the changes of one use case, and the events it publishes, in one transaction.</summary>
public interface IUnitOfWork
{
    /// <summary>
    /// Dispatches domain events, then saves the changes and the outbox messages together. Either all of it is committed
    /// or none of it: a failed commit publishes nothing, and the unit of work then refuses further commits.
    /// </summary>
    Task CommitAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The commit sequence every unit of work shares; the data layer (EF Core, D6) supplies what is tracked and how it is saved.
/// 1) domain events are dispatched until none are left, inside the unit of work, so handlers' changes and outbox messages are saved too;
/// 2) the changes and the outbox messages are saved in one transaction; 3) after the commit, the dispatcher is woken.
/// </summary>
public abstract class UnitOfWorkBase : IUnitOfWork
{
    private readonly DomainEventDispatcher _domainEvents;
    private readonly IOutbox _outbox;
    private readonly OutboxSignal? _signal;
    private readonly TimeProvider _time;
    private bool _failed;

    /// <summary>Creates the unit of work.</summary>
    /// <param name="domainEvents">Dispatches domain events to handlers.</param>
    /// <param name="outbox">The events this unit of work publishes.</param>
    /// <param name="time">The clock messages are stamped from; use the one the dispatcher uses, so the outbox has one clock.</param>
    /// <param name="signal">Wakes the dispatcher after a commit; null when no dispatcher runs in this process.</param>
    protected UnitOfWorkBase(DomainEventDispatcher domainEvents, IOutbox outbox, TimeProvider time, OutboxSignal? signal = null)
    {
        ArgumentNullException.ThrowIfNull(domainEvents);
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(time);
        _time = time;
        _domainEvents = domainEvents;
        _outbox = outbox;
        _signal = signal;
    }

    /// <summary>The tracked objects that may hold domain events.</summary>
    protected abstract IEnumerable<IHasDomainEvents> TrackedAggregates();

    /// <summary>
    /// Events that describe the tracked changes themselves (the audit entries of D10), created after the domain events are dispatched so they see every change, and saved with them.
    /// </summary>
    protected virtual IReadOnlyList<EventEnvelope> ChangeEvents() => [];

    /// <summary>The time messages are stamped with when written.</summary>
    protected DateTimeOffset Now => _time.GetUtcNow();

    /// <summary>
    /// Saves the tracked changes and writes <paramref name="messages"/> to the outbox table in the same transaction.
    /// If it throws, nothing is committed.
    /// </summary>
    protected abstract Task SaveAsync(IReadOnlyList<OutboxMessage> messages, CancellationToken cancellationToken);

    /// <inheritdoc />
    public async Task CommitAsync(CancellationToken cancellationToken)
    {
        if (_failed)
        {
            // The domain events of the failed attempt were already dispatched and cleared, so a second commit would save
            // the handlers' changes without the events that announce them. Start a new unit of work instead.
            throw new InvalidOperationException("A previous commit of this unit of work failed; discard it and start a new one.");
        }

        try
        {
            await _domainEvents.DispatchAsync(TrackedAggregates, cancellationToken).ConfigureAwait(false);
            var messages = new List<OutboxMessage>();
            foreach (var envelope in _outbox.Pending)
            {
                messages.Add(OutboxMessage.For(envelope, Now));
            }

            foreach (var envelope in ChangeEvents())
            {
                messages.Add(OutboxMessage.For(envelope, Now));
            }

            await SaveAsync(messages, cancellationToken).ConfigureAwait(false);
            _outbox.Clear();
            if (messages.Count > 0)
            {
                _signal?.Notify();
            }
        }
        catch
        {
            // Rolled back: the events of this attempt are never published, and this unit of work cannot be committed again.
            _failed = true;
            _outbox.Clear();
            throw;
        }
    }
}
