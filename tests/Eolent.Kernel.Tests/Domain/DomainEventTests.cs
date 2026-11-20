using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Tests.Domain;

public sealed class DomainEventTests
{
    private sealed record Created(string Name) : IDomainEvent;

    private sealed record Renamed(string Name) : IDomainEvent;

    private sealed class Thing : AggregateRoot
    {
        public Thing(string name)
        {
            Id = Guid.CreateVersion7();
            Raise(new Created(name));
        }

        public void Rename(string name) => Raise(new Renamed(name));
    }

    private sealed class Log
    {
        public List<string> Entries { get; } = [];
    }

    private sealed class CreatedHandler(Log log, List<Thing> things) : IHandleDomainEvent<Created>
    {
        public Task HandleAsync(Created domainEvent, CancellationToken cancellationToken)
        {
            log.Entries.Add("created " + domainEvent.Name);
            // A handler can change other aggregates, which raises more events in the same unit of work.
            things[0].Rename(domainEvent.Name + "!");
            return Task.CompletedTask;
        }
    }

    private sealed class RenamedHandler(Log log) : IHandleDomainEvent<Renamed>
    {
        public Task HandleAsync(Renamed domainEvent, CancellationToken cancellationToken)
        {
            log.Entries.Add("renamed " + domainEvent.Name);
            return Task.CompletedTask;
        }
    }

    private sealed class LoopingHandler(List<Thing> things) : IHandleDomainEvent<Renamed>
    {
        public Task HandleAsync(Renamed domainEvent, CancellationToken cancellationToken)
        {
            things[0].Rename("again");
            return Task.CompletedTask;
        }
    }

    private sealed class FailingHandler : IHandleDomainEvent<Created>
    {
        public Task HandleAsync(Created domainEvent, CancellationToken cancellationToken) => throw new InvalidOperationException("boom");
    }

    private static (ServiceProvider Provider, Log Log, List<Thing> Things) Setup(Action<IServiceCollection> configure)
    {
        var log = new Log();
        var things = new List<Thing>();
        var services = new ServiceCollection();
        services.AddSingleton(log);
        services.AddSingleton(things);
        configure(services);
        return (services.BuildServiceProvider(), log, things);
    }

    [Fact]
    public async Task Events_are_dispatched_in_order_and_events_raised_by_handlers_are_dispatched_too()
    {
        var (provider, log, things) = Setup(s =>
        {
            s.AddTransient<IHandleDomainEvent<Created>, CreatedHandler>();
            s.AddTransient<IHandleDomainEvent<Renamed>, RenamedHandler>();
        });
        things.Add(new Thing("a"));

        await new DomainEventDispatcher(provider).DispatchAsync(() => things, CancellationToken.None);

        Assert.Equal(["created a", "renamed a!"], log.Entries);
        Assert.Empty(things[0].DomainEvents);
    }

    [Fact]
    public async Task An_event_without_a_handler_is_dropped_quietly()
    {
        var (provider, _, things) = Setup(_ => { });
        things.Add(new Thing("a"));

        await new DomainEventDispatcher(provider).DispatchAsync(() => things, CancellationToken.None);

        Assert.Empty(things[0].DomainEvents);
    }

    [Fact]
    public async Task A_handler_that_keeps_raising_events_fails_the_dispatch()
    {
        var (provider, _, things) = Setup(s => s.AddTransient<IHandleDomainEvent<Renamed>, LoopingHandler>());
        things.Add(new Thing("a"));
        things[0].Rename("start");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => new DomainEventDispatcher(provider).DispatchAsync(() => things, CancellationToken.None, maxRounds: 5));

        Assert.Contains("5 rounds", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failing_handler_propagates()
    {
        var (provider, _, things) = Setup(s => s.AddTransient<IHandleDomainEvent<Created>, FailingHandler>());
        things.Add(new Thing("a"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => new DomainEventDispatcher(provider).DispatchAsync(() => things, CancellationToken.None));
    }
}
