using System;
using System.Collections.Generic;
using System.Linq;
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

    /// <summary>
    /// Runs a whole use case (its reads, its checks and its commits) in one <b>serialisable</b> transaction, for rules that span rows and that no database constraint can express (overlapping periods,
    /// namesakes, loops in a tree). A serialisation conflict or a deadlock repeats <paramref name="work"/> from the start with a clean change tracker, so load the entities inside it, and record the events inside it too: a repeat forgets the events recorded before and during the failed attempt, including any recorded before the call.
    /// A store with no transactions (tests) just runs <paramref name="work"/>. The repeat is the data layer's retry of transient failures: with the provider's retry turned off (<c>retryOnTransientFailure: false</c>) the work runs once and a lost conflict reaches the caller as the provider's error.
    /// </summary>
    /// <typeparam name="T">What the use case answers.</typeparam>
    /// <param name="work">The use case; it may commit more than once.</param>
    /// <param name="cancellationToken">Cancels the work.</param>
    Task<T> ExecuteSerializableAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);
        return work(cancellationToken);
    }
}

/// <summary>
/// A unique index rejected a save: another request got there first. The data layer raises it for PostgreSQL (23505) and SQL Server (2601, 2627). An application that has a good message for the rule catches it
/// where its own check runs first and answers with that message; uncaught, it is an unexpected error.
/// </summary>
public sealed class UniqueViolationException : Exception
{
    /// <summary>Creates the exception.</summary>
    public UniqueViolationException()
        : base("A unique index rejected the save.")
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    public UniqueViolationException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with the database error and the name of the index or constraint, when the database names it.</summary>
    public UniqueViolationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>The unique index or constraint that rejected the save; null when the database did not say.</summary>
    public string? ConstraintName { get; init; }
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
    /// Runs after the domain events are dispatched and before the outbox and the changes are read, so what it changes and publishes is saved with them.
    /// </summary>
    protected virtual Task BeforeSaveAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// Events that describe the tracked changes themselves (the audit entries of D10), created after the domain events are dispatched so they see every change, and saved with them.
    /// </summary>
    protected virtual IReadOnlyList<EventEnvelope> ChangeEvents() => [];

    /// <summary>Called when a commit failed at any point, after its events were dropped; a store clears state that it set up for the save.</summary>
    protected virtual void AfterCommitFailed()
    {
    }

    /// <summary>
    /// Saves the tracked changes and writes <paramref name="messages"/> and the <paramref name="deferred"/> events to the outbox table in the same transaction. A deferred event is built after the numbers
    /// of the save are taken and before the commit. A store that cannot do that refuses; the default refuses.
    /// </summary>
    protected virtual Task SaveAsync(IReadOnlyList<OutboxMessage> messages, IReadOnlyList<DeferredEvent> deferred, CancellationToken cancellationToken)
        => deferred.Count == 0 ? SaveAsync(messages, cancellationToken) : throw new NotSupportedException("This unit of work cannot record an event built after numbering (IOutbox.PublishAfterNumbering).");

    /// <summary>Whether a commit of this unit of work failed and it has not been reset since.</summary>
    protected bool HasFailed => _failed;

    /// <summary>Forgets the failure of an attempt that was rolled back and is about to be repeated as a whole (<see cref="IUnitOfWork.ExecuteSerializableAsync{T}"/>).</summary>
    protected void ResetAfterRollback()
    {
        _failed = false;
        _outbox.Clear();
    }

    /// <inheritdoc />
    public virtual Task<T> ExecuteSerializableAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);
        return work(cancellationToken);
    }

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
            throw new InvalidOperationException("A previous commit of this unit of work failed; discard it and start a new one: a new DI scope per attempt, or ConflictRetry (Eolent.Kernel.Data) when the failure was a lost race (ConcurrencyConflictException).");
        }

        try
        {
            await _domainEvents.DispatchAsync(TrackedAggregates, cancellationToken).ConfigureAwait(false);
            await BeforeSaveAsync(cancellationToken).ConfigureAwait(false);
            var messages = new List<OutboxMessage>();
            foreach (var envelope in _outbox.Pending)
            {
                messages.Add(OutboxMessage.For(envelope, Now));
            }

            foreach (var envelope in ChangeEvents())
            {
                messages.Add(OutboxMessage.For(envelope, Now));
            }

            var deferred = _outbox.Deferred.ToList();
            await SaveAsync(messages, deferred, cancellationToken).ConfigureAwait(false);
            _outbox.Clear();
            if (messages.Count > 0 || deferred.Count > 0)
            {
                _signal?.Notify();
            }
        }
        catch
        {
            // Rolled back: the events of this attempt are never published, and this unit of work cannot be committed again.
            _failed = true;
            _outbox.Clear();
            AfterCommitFailed();
            throw;
        }
    }
}
