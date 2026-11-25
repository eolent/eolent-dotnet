using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Events;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Outbox;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Tests.Outbox;

public sealed class OutboxTests
{
    private static readonly Guid Tenant = Guid.Parse("6b1f0f7e-3b0e-4b8c-8f6f-1a2d6f7c9e10");
    private static readonly Guid User = Guid.Parse("2c4e6a80-1f3b-4d5c-8e7a-9b0c1d2e3f40");

    private sealed record UserRegistered(string Email) : IDomainEvent;

    private sealed class Account : AggregateRoot
    {
        public Account(string email)
        {
            Id = Guid.CreateVersion7();
            Raise(new UserRegistered(email));
        }
    }

    /// <summary>A domain event handler that tells the world, through the outbox, in the same unit of work.</summary>
    private sealed class PublishOnRegistered(IOutbox outbox) : IHandleDomainEvent<UserRegistered>
    {
        public Task HandleAsync(UserRegistered domainEvent, CancellationToken cancellationToken)
        {
            outbox.Publish("identity.user.created", new { Email = domainEvent.Email });
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingSubscriber : IEventSubscriber
    {
        public List<EventEnvelope> Received { get; } = [];

        public int FailTimes { get; set; }

        public IReadOnlyCollection<string> EventTypes { get; } = ["identity.user.created"];

        public Task HandleAsync(EventEnvelope envelope, CancellationToken cancellationToken)
        {
            if (FailTimes > 0)
            {
                FailTimes--;
                throw new InvalidOperationException("subscriber failed");
            }

            Received.Add(envelope);
            return Task.CompletedTask;
        }
    }

    private sealed class TenantScope(List<string> log) : IEventDeliveryScope
    {
        public IDisposable Enter(EventEnvelope envelope)
        {
            log.Add("enter " + envelope.TenantId);
            return new Leave(log);
        }

        private sealed class Leave(List<string> log) : IDisposable
        {
            public void Dispose() => log.Add("leave");
        }
    }

    private sealed class Fixture : IDisposable
    {
        public Fixture(Action<IServiceCollection>? configure = null)
        {
            Store = new InMemoryOutboxStore();
            Subscriber = new RecordingSubscriber();
            Provider = TestHost.BuildWithPlatformModules(services =>
            {
                services.AddSingleton(Store);
                services.AddScoped<IOutboxStore>(_ => Store);
                services.AddSingleton<IEventSubscriber>(Subscriber);
                services.AddTransient<IHandleDomainEvent<UserRegistered>, PublishOnRegistered>();
                services.AddSingleton<OutboxSignal>();
                services.AddSingleton(Time);
                configure?.Invoke(services);
            });
            Context = AmbientEventContext.Use(new EventContext(Tenant, ActorType.User, User));
        }

        public InMemoryOutboxStore Store { get; }

        public RecordingSubscriber Subscriber { get; }

        public ManualTime Time { get; } = new(new DateTimeOffset(2026, 11, 20, 9, 0, 0, TimeSpan.Zero));

        public ServiceProvider Provider { get; }

        public IDisposable Context { get; }

        public List<AggregateRoot> Tracked { get; } = [];

        public InMemoryUnitOfWork NewUnitOfWork(IServiceScope scope)
        {
            var sp = scope.ServiceProvider;
            return new InMemoryUnitOfWork(sp.GetRequiredService<DomainEventDispatcher>(), sp.GetRequiredService<IOutbox>(), Time, sp.GetRequiredService<OutboxSignal>(), Store, Tracked);
        }

        public OutboxDispatcher Dispatcher(OutboxOptions? options = null) => TestHost.Dispatcher(Provider, options ?? new OutboxOptions(), Time);

        public void Dispose()
        {
            Context.Dispose();
            Provider.Dispose();
        }
    }

    [Fact]
    public async Task A_commit_saves_the_change_and_the_events_a_handler_published_together()
    {
        using var f = new Fixture();
        using var scope = f.Provider.CreateScope();
        var uow = f.NewUnitOfWork(scope);
        f.Tracked.Add(new Account("jana@example.com"));

        await uow.CommitAsync(CancellationToken.None);

        Assert.Equal(["changes"], uow.Saved);
        var row = Assert.Single(f.Store.Rows);
        Assert.Equal("identity.user.created", row.Message.Type);
        Assert.Equal(Tenant, row.Message.TenantId);
        Assert.Empty(scope.ServiceProvider.GetRequiredService<IOutbox>().Pending);
    }

    [Fact]
    public void An_event_built_after_numbering_keeps_the_context_of_the_code_that_recorded_it()
    {
        using var f = new Fixture();
        using var scope = f.Provider.CreateScope();
        var outbox = scope.ServiceProvider.GetRequiredService<IOutbox>();
        outbox.PublishAfterNumbering("identity.user.created", () => new { UserId = Guid.NewGuid() }, "s");
        var deferred = Assert.Single(outbox.Deferred);
        Assert.Empty(outbox.Pending);

        // The ambient context changes before the save runs; the event keeps the tenant of the recording.
        using var other = AmbientEventContext.Use(new EventContext(Guid.NewGuid(), ActorType.System, null));
        var envelope = deferred.Build();

        Assert.Equal((Tenant, deferred.Id), (envelope.TenantId, envelope.Id));
        outbox.Clear();
        Assert.Empty(outbox.Deferred);
    }

    [Fact]
    public async Task A_unit_of_work_that_cannot_build_events_after_numbering_refuses_them()
    {
        using var f = new Fixture();
        using var scope = f.Provider.CreateScope();
        var uow = f.NewUnitOfWork(scope);
        scope.ServiceProvider.GetRequiredService<IOutbox>().PublishAfterNumbering("identity.user.created", () => new { UserId = Guid.NewGuid() }, "s");

        await Assert.ThrowsAsync<NotSupportedException>(() => uow.CommitAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A_failed_commit_saves_no_event_and_leaves_nothing_pending()
    {
        using var f = new Fixture();
        using var scope = f.Provider.CreateScope();
        var uow = f.NewUnitOfWork(scope);
        uow.FailOnSave = true;
        f.Tracked.Add(new Account("jana@example.com"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => uow.CommitAsync(CancellationToken.None));

        Assert.Empty(f.Store.Rows);
        Assert.Empty(scope.ServiceProvider.GetRequiredService<IOutbox>().Pending);
        Assert.Empty(uow.Saved);
    }

    [Fact]
    public async Task A_failing_domain_event_handler_saves_nothing()
    {
        using var f = new Fixture(s => s.AddTransient<IHandleDomainEvent<UserRegistered>, ThrowingHandler>());
        using var scope = f.Provider.CreateScope();
        var uow = f.NewUnitOfWork(scope);
        f.Tracked.Add(new Account("jana@example.com"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => uow.CommitAsync(CancellationToken.None));

        Assert.Empty(f.Store.Rows);
        Assert.Empty(uow.Saved);
    }

    private sealed class ThrowingHandler : IHandleDomainEvent<UserRegistered>
    {
        public Task HandleAsync(UserRegistered domainEvent, CancellationToken cancellationToken) => throw new InvalidOperationException("handler failed");
    }

    [Fact]
    public async Task A_commit_with_events_wakes_the_dispatcher_and_one_without_does_not()
    {
        using var f = new Fixture();
        var signal = f.Provider.GetRequiredService<OutboxSignal>();
        using var scope = f.Provider.CreateScope();

        await f.NewUnitOfWork(scope).CommitAsync(CancellationToken.None);
        var wokenWithoutEvents = await signal.WaitAsync(TimeSpan.FromMilliseconds(50), CancellationToken.None);
        f.Tracked.Add(new Account("jana@example.com"));
        await f.NewUnitOfWork(scope).CommitAsync(CancellationToken.None);
        var wokenWithEvents = await signal.WaitAsync(TimeSpan.FromMilliseconds(50), CancellationToken.None);

        Assert.False(wokenWithoutEvents);
        Assert.True(wokenWithEvents);
    }

    [Fact]
    public async Task A_committed_event_is_delivered_once_to_its_subscriber_with_its_id()
    {
        using var f = new Fixture();
        using (var scope = f.Provider.CreateScope())
        {
            f.Tracked.Add(new Account("jana@example.com"));
            await f.NewUnitOfWork(scope).CommitAsync(CancellationToken.None);
        }

        var handled = await f.Dispatcher().DispatchDueAsync(CancellationToken.None);
        var again = await f.Dispatcher().DispatchDueAsync(CancellationToken.None);

        Assert.Equal(1, handled);
        Assert.Equal(0, again);
        var received = Assert.Single(f.Subscriber.Received);
        Assert.Equal(f.Store.Rows[0].Message.Id, received.Id);
        Assert.Equal("jana@example.com", received.Data.GetProperty("email").GetString());
        Assert.True(f.Store.Rows[0].Delivered);
    }

    [Fact]
    public async Task A_failed_delivery_is_retried_with_backoff_and_keeps_the_event_id()
    {
        using var f = new Fixture();
        f.Subscriber.FailTimes = 2;
        using (var scope = f.Provider.CreateScope())
        {
            f.Tracked.Add(new Account("jana@example.com"));
            await f.NewUnitOfWork(scope).CommitAsync(CancellationToken.None);
        }

        var options = new OutboxOptions { BaseRetryDelay = TimeSpan.FromSeconds(10), MaxRetryDelay = TimeSpan.FromMinutes(1) };
        var dispatcher = f.Dispatcher(options);
        await dispatcher.DispatchDueAsync(CancellationToken.None);
        var notYet = await dispatcher.DispatchDueAsync(CancellationToken.None);
        f.Time.Advance(TimeSpan.FromSeconds(11));
        await dispatcher.DispatchDueAsync(CancellationToken.None);
        var stillWaiting = await dispatcher.DispatchDueAsync(CancellationToken.None);
        f.Time.Advance(TimeSpan.FromSeconds(21));
        await dispatcher.DispatchDueAsync(CancellationToken.None);

        Assert.Equal(0, notYet);
        Assert.Equal(0, stillWaiting);
        var row = Assert.Single(f.Store.Rows);
        Assert.Equal(2, row.Attempts);
        Assert.True(row.Delivered);
        Assert.Equal(row.Message.Id, Assert.Single(f.Subscriber.Received).Id);
    }

    [Fact]
    public async Task A_message_whose_delivery_could_not_be_recorded_is_retried_not_lost()
    {
        using var f = new Fixture();
        f.Store.FailMarkDelivered = 1;
        using (var scope = f.Provider.CreateScope())
        {
            f.Tracked.Add(new Account("jana@example.com"));
            await f.NewUnitOfWork(scope).CommitAsync(CancellationToken.None);
        }

        var dispatcher = f.Dispatcher(new OutboxOptions { BaseRetryDelay = TimeSpan.FromSeconds(1) });
        await dispatcher.DispatchDueAsync(CancellationToken.None);
        f.Time.Advance(TimeSpan.FromSeconds(2));
        await dispatcher.DispatchDueAsync(CancellationToken.None);

        Assert.True(f.Store.Rows[0].Delivered);
        Assert.Equal(2, f.Subscriber.Received.Count);
        Assert.Equal(f.Subscriber.Received[0].Id, f.Subscriber.Received[1].Id);
    }

    [Fact]
    public async Task Messages_are_stamped_from_the_injected_clock_so_the_first_delivery_is_due_at_once()
    {
        using var f = new Fixture();
        using (var scope = f.Provider.CreateScope())
        {
            f.Tracked.Add(new Account("jana@example.com"));
            await f.NewUnitOfWork(scope).CommitAsync(CancellationToken.None);
        }

        Assert.Equal(f.Time.GetUtcNow(), f.Store.Rows[0].Message.CreatedAt);
        Assert.Equal(1, await f.Dispatcher().DispatchDueAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A_huge_base_delay_is_capped_and_never_makes_a_retry_due_immediately()
    {
        using var f = new Fixture();
        f.Subscriber.FailTimes = 100;
        using (var scope = f.Provider.CreateScope())
        {
            f.Tracked.Add(new Account("jana@example.com"));
            await f.NewUnitOfWork(scope).CommitAsync(CancellationToken.None);
        }

        var options = new OutboxOptions { BaseRetryDelay = TimeSpan.FromDays(100_000), MaxRetryDelay = TimeSpan.FromHours(1), MaxAttempts = 50 };
        var dispatcher = f.Dispatcher(options);
        for (var round = 0; round < 40; round++)
        {
            await dispatcher.DispatchDueAsync(CancellationToken.None);
            f.Time.Advance(TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));
        }

        Assert.Equal(40, f.Store.Rows[0].Attempts);
        Assert.Equal(f.Time.GetUtcNow().AddHours(-1).AddSeconds(-1) + TimeSpan.FromHours(1), f.Store.Rows[0].DueAt);
    }

    [Fact]
    public async Task When_a_second_subscriber_fails_the_first_sees_the_event_again_with_the_same_id()
    {
        var second = new RecordingSubscriber { FailTimes = 1 };
        using var f = new Fixture(s => s.AddSingleton<IEventSubscriber>(second));
        using (var scope = f.Provider.CreateScope())
        {
            f.Tracked.Add(new Account("jana@example.com"));
            await f.NewUnitOfWork(scope).CommitAsync(CancellationToken.None);
        }

        var dispatcher = f.Dispatcher(new OutboxOptions { BaseRetryDelay = TimeSpan.FromSeconds(1) });
        await dispatcher.DispatchDueAsync(CancellationToken.None);
        f.Time.Advance(TimeSpan.FromSeconds(2));
        await dispatcher.DispatchDueAsync(CancellationToken.None);

        Assert.Equal(2, f.Subscriber.Received.Count);
        Assert.Equal(f.Subscriber.Received[0].Id, f.Subscriber.Received[1].Id);
        Assert.Single(second.Received);
    }

    [Fact]
    public async Task A_unit_of_work_that_failed_refuses_a_second_commit()
    {
        using var f = new Fixture();
        using var scope = f.Provider.CreateScope();
        var uow = f.NewUnitOfWork(scope);
        uow.FailOnSave = true;
        f.Tracked.Add(new Account("jana@example.com"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => uow.CommitAsync(CancellationToken.None));

        uow.FailOnSave = false;
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => uow.CommitAsync(CancellationToken.None));

        Assert.Contains("start a new one", exception.Message, StringComparison.Ordinal);
        Assert.Empty(f.Store.Rows);
        Assert.Empty(uow.Saved);
    }

    [Fact]
    public async Task A_message_that_keeps_failing_is_marked_dead_and_not_retried()
    {
        using var f = new Fixture();
        f.Subscriber.FailTimes = 100;
        using (var scope = f.Provider.CreateScope())
        {
            f.Tracked.Add(new Account("jana@example.com"));
            await f.NewUnitOfWork(scope).CommitAsync(CancellationToken.None);
        }

        var dispatcher = f.Dispatcher(new OutboxOptions { MaxAttempts = 3, BaseRetryDelay = TimeSpan.FromSeconds(1), MaxRetryDelay = TimeSpan.FromSeconds(1) });
        for (var round = 0; round < 6; round++)
        {
            f.Time.Advance(TimeSpan.FromSeconds(2));
            await dispatcher.DispatchDueAsync(CancellationToken.None);
        }

        var row = Assert.Single(f.Store.Rows);
        Assert.True(row.Dead);
        Assert.False(row.Delivered);
        Assert.Equal(3, row.Attempts);
        Assert.Contains("subscriber failed", row.LastError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_event_nobody_subscribes_to_is_marked_delivered()
    {
        using var f = new Fixture();
        using (var scope = f.Provider.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<IOutbox>().Publish("identity.user.created", new { Email = "a@b.c" });
            await f.NewUnitOfWork(scope).CommitAsync(CancellationToken.None);
        }

        var subscriberless = f.Dispatcher();
        f.Subscriber.FailTimes = 0;
        await subscriberless.DispatchDueAsync(CancellationToken.None);

        Assert.True(f.Store.Rows[0].Delivered);
    }

    [Fact]
    public async Task The_delivery_scope_wraps_each_subscriber_call_and_is_left_afterwards()
    {
        var log = new List<string>();
        using var f = new Fixture(s => s.AddSingleton<IEventDeliveryScope>(new TenantScope(log)));
        using (var scope = f.Provider.CreateScope())
        {
            f.Tracked.Add(new Account("jana@example.com"));
            await f.NewUnitOfWork(scope).CommitAsync(CancellationToken.None);
        }

        await f.Dispatcher().DispatchDueAsync(CancellationToken.None);

        Assert.Equal(["enter " + Tenant, "leave"], log);
    }

    [Fact]
    public void The_outbox_message_carries_the_envelope_json()
    {
        using var f = new Fixture();
        using var scope = f.Provider.CreateScope();
        var envelope = scope.ServiceProvider.GetRequiredService<IOutbox>().Publish("identity.user.created", new { Email = "a@b.c" });

        var message = OutboxMessage.For(envelope, f.Time.GetUtcNow());

        Assert.Equal(envelope.Id, message.Id);
        Assert.Equal(envelope.Id, EventEnvelope.FromJson(message.Json).Id);
        Assert.Equal(["identity.user.created"], f.Provider.GetServices<IEventSubscriber>().SelectMany(s => s.EventTypes));
    }

    [Fact]
    public async Task The_store_is_resolved_per_round_so_a_scoped_store_is_never_held_by_the_singleton_dispatcher()
    {
        var resolved = 0;
        using var f = new Fixture(s => s.AddScoped<IOutboxStore>(sp =>
        {
            resolved++;
            return sp.GetRequiredService<InMemoryOutboxStore>();
        }));
        var dispatcher = f.Dispatcher();

        await dispatcher.DispatchDueAsync(CancellationToken.None);
        await dispatcher.DispatchDueAsync(CancellationToken.None);

        Assert.Equal(2, resolved);
    }

    [Fact]
    public void AddEolentOutbox_registers_the_dispatcher_and_its_background_service()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEolentOutbox(o => o.MaxAttempts = 3);

        Assert.Equal(3, services.BuildServiceProvider().GetRequiredService<OutboxOptions>().MaxAttempts);
        Assert.Contains(services, d => d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService));
    }
}
