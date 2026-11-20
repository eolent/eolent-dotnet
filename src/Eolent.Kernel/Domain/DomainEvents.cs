using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Kernel.Domain;

/// <summary>
/// Something that happened inside a module's domain, raised by an aggregate. Domain events are handled in process,
/// inside the unit of work that raised them. They are not the events other modules or systems see: a handler that
/// wants to tell the outside world records an event envelope in the outbox (<see cref="Eolent.Kernel.Outbox.IOutbox"/>).
/// </summary>
public interface IDomainEvent
{
}

/// <summary>Handles one type of domain event, in the unit of work that raised it, before the unit of work is saved.</summary>
/// <typeparam name="TEvent">The domain event type.</typeparam>
public interface IHandleDomainEvent<in TEvent>
    where TEvent : IDomainEvent
{
    /// <summary>Handles the event. A handler may change data and add outbox messages; both are saved or rolled back with the unit of work.</summary>
    Task HandleAsync(TEvent domainEvent, CancellationToken cancellationToken);
}

/// <summary>An object that collects domain events until the unit of work dispatches them.</summary>
public interface IHasDomainEvents
{
    /// <summary>The events raised and not yet dispatched.</summary>
    IReadOnlyList<IDomainEvent> DomainEvents { get; }

    /// <summary>Forgets the events, after they were dispatched.</summary>
    void ClearDomainEvents();
}

/// <summary>Base class of aggregate roots: an entity with an id that raises domain events.</summary>
public abstract class AggregateRoot : IHasDomainEvents
{
    private readonly List<IDomainEvent> _events = [];

    /// <summary>The identifier, a UUIDv7 from <see cref="Eolent.Kernel.Identifiers.IIdGenerator"/>.</summary>
    public Guid Id { get; protected set; }

    /// <inheritdoc />
    public IReadOnlyList<IDomainEvent> DomainEvents => _events;

    /// <inheritdoc />
    public void ClearDomainEvents() => _events.Clear();

    /// <summary>Records a domain event, to be dispatched when the unit of work is committed.</summary>
    protected void Raise(IDomainEvent domainEvent)
    {
        ArgumentNullException.ThrowIfNull(domainEvent);
        _events.Add(domainEvent);
    }
}
