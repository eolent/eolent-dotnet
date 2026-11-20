using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Domain;

/// <summary>Dispatches domain events to their handlers, in process and in the order the events were raised.</summary>
public sealed class DomainEventDispatcher
{
    private static readonly ConcurrentDictionary<Type, Invoker> Invokers = new();

    private readonly IServiceProvider _services;

    /// <summary>Creates the dispatcher; handlers are resolved from <paramref name="services"/> (the unit of work's scope).</summary>
    public DomainEventDispatcher(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        _services = services;
    }

    /// <summary>
    /// Dispatches the events of every source, then of the events that handlers raised in turn, until none are left.
    /// A handler exception stops the dispatch and propagates, so the unit of work is not saved.
    /// </summary>
    /// <param name="sources">The aggregates that may hold events. Re-read after each round, so a handler can raise events on other aggregates.</param>
    /// <param name="cancellationToken">Cancels the dispatch.</param>
    /// <param name="maxRounds">A cycle guard: handlers that keep raising events fail the unit of work instead of looping forever.</param>
    public async Task DispatchAsync(Func<IEnumerable<IHasDomainEvents>> sources, CancellationToken cancellationToken, int maxRounds = 100)
    {
        ArgumentNullException.ThrowIfNull(sources);
        for (var round = 0; ; round++)
        {
            var pending = sources().Where(static s => s.DomainEvents.Count > 0).ToList();
            if (pending.Count == 0)
            {
                return;
            }

            if (round >= maxRounds)
            {
                throw new InvalidOperationException($"Domain events were still being raised after {maxRounds} rounds; a handler probably raises an event that leads back to itself.");
            }

            var events = pending.SelectMany(static s => s.DomainEvents).ToList();
            foreach (var source in pending)
            {
                source.ClearDomainEvents();
            }

            foreach (var domainEvent in events)
            {
                await Invokers.GetOrAdd(domainEvent.GetType(), CreateInvoker).InvokeAsync(_services, domainEvent, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static Invoker CreateInvoker(Type eventType)
        => (Invoker)Activator.CreateInstance(typeof(Invoker<>).MakeGenericType(eventType))!;

    // Calls the handlers through the generic interface, so an exception of a handler reaches the caller as it is
    // (a reflection call would wrap it in a TargetInvocationException).
    private abstract class Invoker
    {
        public abstract Task InvokeAsync(IServiceProvider services, IDomainEvent domainEvent, CancellationToken cancellationToken);
    }

    private sealed class Invoker<TEvent> : Invoker
        where TEvent : IDomainEvent
    {
        public override async Task InvokeAsync(IServiceProvider services, IDomainEvent domainEvent, CancellationToken cancellationToken)
        {
            foreach (var handler in services.GetServices<IHandleDomainEvent<TEvent>>())
            {
                await handler.HandleAsync((TEvent)domainEvent, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
