using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Events;

namespace Eolent.Kernel.Outbox;

/// <summary>
/// Collects the events a unit of work publishes. They are written in the same transaction as the change
/// (spec/events.md section 5), so either both are committed or neither is, and are delivered after the commit.
/// </summary>
public interface IOutbox
{
    /// <summary>The events recorded in this unit of work and not yet saved.</summary>
    IReadOnlyList<EventEnvelope> Pending { get; }

    /// <summary>Records an envelope created by <see cref="EventEnvelopeFactory"/>.</summary>
    void Add(EventEnvelope envelope);

    /// <summary>Creates the envelope of a declared event with the current context and records it.</summary>
    /// <returns>The envelope, for tests and logging.</returns>
    EventEnvelope Publish<TData>(string type, TData data, string? subject = null)
        where TData : notnull;

    /// <summary>The events whose data is built after the numbers of the save are taken (<see cref="PublishAfterNumbering{TData}"/>).</summary>
    IReadOnlyList<DeferredEvent> Deferred => [];

    /// <summary>
    /// Records an event whose <paramref name="data"/> depends on a value the save computes (a document number from a gap-free series). The data is built after the numbers are taken and before the
    /// commit, and the event is saved in the same transaction as the change: there is no moment in which the change is committed and the event is lost.
    /// </summary>
    void PublishAfterNumbering<TData>(string type, Func<TData> data, string? subject = null)
        where TData : notnull
        => throw new NotSupportedException("This outbox cannot record an event built after numbering.");

    /// <summary>Forgets the pending events: the unit of work was saved or abandoned.</summary>
    void Clear();
}

/// <summary>An event recorded with <see cref="IOutbox.PublishAfterNumbering{TData}"/>: its id is known now, its envelope is built later.</summary>
/// <param name="Id">The event id.</param>
/// <param name="Type">The event type.</param>
/// <param name="Build">Builds the envelope; the data layer calls it once the numbers exist.</param>
public sealed record DeferredEvent(Guid Id, string Type, Func<EventEnvelope> Build);

/// <summary>The default <see cref="IOutbox"/>, one per unit of work (scoped).</summary>
public sealed class OutboxCollector : IOutbox
{
    private readonly EventEnvelopeFactory _factory;
    private readonly List<EventEnvelope> _pending = [];
    private readonly List<DeferredEvent> _deferred = [];

    /// <summary>Creates the collector.</summary>
    public OutboxCollector(EventEnvelopeFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        _factory = factory;
    }

    /// <inheritdoc />
    public IReadOnlyList<EventEnvelope> Pending => _pending;

    /// <inheritdoc />
    public void Add(EventEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        _pending.Add(envelope);
    }

    /// <inheritdoc />
    public EventEnvelope Publish<TData>(string type, TData data, string? subject = null)
        where TData : notnull
    {
        var envelope = _factory.Create(type, data, subject);
        _pending.Add(envelope);
        return envelope;
    }

    /// <inheritdoc />
    public IReadOnlyList<DeferredEvent> Deferred => _deferred;

    /// <inheritdoc />
    public void PublishAfterNumbering<TData>(string type, Func<TData> data, string? subject = null)
        where TData : notnull
    {
        ArgumentNullException.ThrowIfNull(data);
        var id = Guid.CreateVersion7();
        // The context is captured now: the tenant, actor and trace of the event are those of the code that recorded it, whatever the ambient context is when the save runs.
        var context = _factory.CurrentContext;
        _deferred.Add(new DeferredEvent(id, type, () => _factory.CreateWithId(type, data(), subject, id, context)));
    }

    /// <inheritdoc />
    public void Clear()
    {
        _pending.Clear();
        _deferred.Clear();
    }
}

/// <summary>An event waiting for delivery, as the store keeps it.</summary>
/// <param name="Id">The event id; a redelivery keeps it.</param>
/// <param name="Type">The event type, for filtering.</param>
/// <param name="TenantId">The tenant, when the event has one.</param>
/// <param name="Json">The envelope in CloudEvents structured mode (<see cref="EventEnvelope.ToJson"/>).</param>
/// <param name="CreatedAt">When the message was written.</param>
/// <param name="Attempts">How many deliveries failed so far.</param>
public sealed record OutboxMessage(Guid Id, string Type, Guid? TenantId, string Json, DateTimeOffset CreatedAt, int Attempts = 0)
{
    /// <summary>Creates the message for an envelope.</summary>
    public static OutboxMessage For(EventEnvelope envelope, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        return new OutboxMessage(envelope.Id, envelope.Type, envelope.TenantId, envelope.ToJson(), now);
    }
}

/// <summary>
/// The dispatcher's view of the outbox table. Writing the messages is part of the unit of work's own save
/// (<see cref="Persistence.UnitOfWorkBase"/>), so that it shares the transaction; this interface only reads and marks them.
/// </summary>
public interface IOutboxStore
{
    /// <summary>
    /// Returns up to <paramref name="batchSize"/> messages that are due at <paramref name="now"/>, oldest first, and are neither
    /// delivered nor dead. It does not claim them: when more than one instance of the application runs a dispatcher against the
    /// same store, the instances can read and deliver the same message, which at-least-once delivery allows. A store that wants
    /// to avoid the duplicates (for example with a lease column or <c>FOR UPDATE SKIP LOCKED</c>) can claim the rows it returns.
    /// </summary>
    Task<IReadOnlyList<OutboxMessage>> GetDueAsync(int batchSize, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Records that every subscriber handled the message.</summary>
    Task MarkDeliveredAsync(Guid id, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>Records a failed delivery with its <paramref name="reason"/>. The message is due again at <paramref name="retryAt"/>, or never when <paramref name="dead"/> is true.</summary>
    Task MarkFailedAsync(Guid id, string reason, DateTimeOffset retryAt, bool dead, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes at most <paramref name="batchSize"/> messages that were delivered before <paramref name="deliveredBefore"/>, oldest first, and returns how many it deleted. It never deletes a message that is waiting,
    /// failed, or dead (a dead message is kept for an operator, however old). Two instances that prune at the same time never delete a row twice: each row is deleted by one of them. A store that cannot prune keeps the default,
    /// which deletes nothing.
    /// </summary>
    Task<int> PruneDeliveredAsync(DateTimeOffset deliveredBefore, int batchSize, CancellationToken cancellationToken) => Task.FromResult(0);
}

/// <summary>Names used by <see cref="IEventSubscriber.EventTypes"/>.</summary>
public static class OutboxSubscriptions
{
    /// <summary>A subscriber that names this gets every event, whatever its type: the webhook sink, which matches each event against its subscriptions itself.</summary>
    public const string AllTypes = "*";
}

/// <summary>Handles delivered events of the types it names (or of every type, <see cref="OutboxSubscriptions.AllTypes"/>). Delivery is at least once, so a subscriber must be idempotent: detect a repeat by <c>source</c> and <c>id</c>.</summary>
public interface IEventSubscriber
{
    /// <summary>The event types handled.</summary>
    IReadOnlyCollection<string> EventTypes { get; }

    /// <summary>Handles one event. An exception makes the dispatcher retry the whole message, later.</summary>
    Task HandleAsync(EventEnvelope envelope, CancellationToken cancellationToken);
}

/// <summary>
/// Wraps the delivery of an event to its subscribers. The tenancy layer sets the tenant context from <c>tenantid</c> here, as
/// spec/events.md section 5 requires: a subscriber has no ambient tenant otherwise.
/// </summary>
public interface IEventDeliveryScope
{
    /// <summary>Enters the context of <paramref name="envelope"/>; disposing it leaves again.</summary>
    IDisposable Enter(EventEnvelope envelope);
}

/// <summary>Settings of the in-process outbox dispatcher.</summary>
public sealed class OutboxOptions
{
    /// <summary>Messages read per round.</summary>
    public int BatchSize { get; set; } = 50;

    /// <summary>How long the background service waits for a signal before it looks again.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>A message that failed this many times is marked dead and left for an operator.</summary>
    public int MaxAttempts { get; set; } = 10;

    /// <summary>The wait after the first failure; it doubles with every failure.</summary>
    public TimeSpan BaseRetryDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>The longest wait between attempts.</summary>
    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long a delivered message is kept before the pruning service deletes it (setting <c>Outbox:RetainDelivered</c>). Seven days by default. Zero or less turns pruning off: delivered messages are kept for ever.
    /// A message that is waiting, failed or dead is never deleted, whatever its age.
    /// </summary>
    public TimeSpan RetainDelivered { get; set; } = TimeSpan.FromDays(7);

    /// <summary>How many delivered messages one delete removes; a round repeats until a delete removes fewer (setting <c>Outbox:PruneBatchSize</c>). The default is 500.</summary>
    public int PruneBatchSize { get; set; } = 500;

    /// <summary>How long the pruning service waits between rounds (setting <c>Outbox:PruneInterval</c>). One hour by default.</summary>
    public TimeSpan PruneInterval { get; set; } = TimeSpan.FromHours(1);
}
