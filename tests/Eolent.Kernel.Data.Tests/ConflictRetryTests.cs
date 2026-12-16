using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Data.Tests;

/// <summary>The retry helper of an update without a precondition: what it retries, what it does not, the scope of each attempt, the waits and the answer when the attempts are used up.</summary>
public sealed class ConflictRetryTests
{
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");

    private sealed class Counter
    {
        public int Handled;
    }

    private sealed class Scoped : IAsyncDisposable
    {
        public bool Disposed { get; private set; }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed record Touched(string Name) : IDomainEvent;

    private sealed class Thing : AggregateRoot, ITenantScoped, IVersioned
    {
        public Thing()
        {
            Id = Guid.CreateVersion7();
        }

        public Guid TenantId { get; set; }

        public string Name { get; private set; } = string.Empty;

        public string Version { get; set; } = string.Empty;

        public void Rename(string name)
        {
            Name = name;
            Raise(new Touched(name));
        }
    }

    private sealed class CountingHandler(Counter counter) : IHandleDomainEvent<Touched>
    {
        public Task HandleAsync(Touched domainEvent, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref counter.Handled);
            return Task.CompletedTask;
        }
    }

    // A context type of its own: EF builds one model per context type.
    private sealed class ThingContext(DbContextOptions<ThingContext> options, ITenantContext tenant) : EolentDbContext(options, tenant)
    {
        public DbSet<Thing> Things => Set<Thing>();
    }

    private static ServiceProvider Provider(Counter? counter = null)
    {
        var database = Guid.NewGuid().ToString();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEolent(_ => { });
        services.AddEolentTenancy();
        services.AddEolentData<ThingContext>((_, options) => options.UseInMemoryDatabase(database));
        services.AddScoped<Scoped>();
        services.AddSingleton(counter ?? new Counter());
        services.AddScoped<IHandleDomainEvent<Touched>, CountingHandler>();
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static ConcurrencyConflictException Lost() => new("a versioned row changed", new DbUpdateConcurrencyException());

    private static readonly ConflictRetryOptions Instant = new() { InitialDelay = TimeSpan.Zero, MaxDelay = TimeSpan.Zero };

    private static ConflictRetryOptions Instantly(int attempts) => new() { MaxAttempts = attempts, InitialDelay = TimeSpan.Zero, MaxDelay = TimeSpan.Zero };

    private sealed class RecordingTime : TimeProvider
    {
        public List<TimeSpan> Delays { get; } = [];

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Delays.Add(dueTime);
            _ = Task.Run(() => callback(state));
            return new NoTimer();
        }

        private sealed class NoTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task A_conflict_is_repeated_and_the_result_of_the_attempt_that_committed_is_returned()
    {
        await using var provider = Provider();
        var attempts = 0;

        var result = await ConflictRetry.RunAsync(provider.GetRequiredService<IServiceScopeFactory>(), (_, _) =>
        {
            attempts++;
            return attempts < 3 ? throw Lost() : Task.FromResult("done");
        }, Instant);

        Assert.Equal(("done", 3), (result, attempts));
    }

    [Fact]
    public async Task The_plain_precondition_failure_of_a_stale_If_Match_is_not_repeated()
    {
        await using var provider = Provider();
        var attempts = 0;

        var error = await Assert.ThrowsAsync<EolentException>(() => ConflictRetry.RunAsync(provider.GetRequiredService<IServiceScopeFactory>(), (_, _) =>
        {
            attempts++;
            throw EolentException.PreconditionFailed();
        }, Instant));

        Assert.Equal(1, attempts);
        Assert.Equal((412, "Eolent.PreconditionFailed"), (error.Status, error.Code));
        Assert.IsNotType<ConcurrencyConflictException>(error);
    }

    [Fact]
    public async Task Any_other_exception_ends_the_call_at_once_unchanged()
    {
        await using var provider = Provider();
        var attempts = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(() => ConflictRetry.RunAsync(provider.GetRequiredService<IServiceScopeFactory>(), (_, _) =>
        {
            attempts++;
            throw new InvalidOperationException("broken");
        }, Instant));

        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task Every_attempt_has_a_new_scope_and_a_failed_one_is_disposed_before_the_next_starts()
    {
        await using var provider = Provider();
        var seen = new List<Scoped>();

        await ConflictRetry.RunAsync(provider.GetRequiredService<IServiceScopeFactory>(), (services, _) =>
        {
            Assert.All(seen, static s => Assert.True(s.Disposed));
            seen.Add(services.GetRequiredService<Scoped>());
            return seen.Count < 3 ? throw Lost() : Task.CompletedTask;
        }, Instant);

        Assert.Equal(3, seen.Distinct().Count());
        Assert.All(seen, static s => Assert.True(s.Disposed));
    }

    [Fact]
    public async Task When_the_attempts_are_used_up_the_answer_is_503_with_the_last_conflict_as_the_cause()
    {
        await using var provider = Provider();
        var attempts = 0;
        var last = new List<ConcurrencyConflictException>();

        var error = await Assert.ThrowsAsync<EolentUnavailableException>(() => ConflictRetry.RunAsync(provider.GetRequiredService<IServiceScopeFactory>(), (_, _) =>
        {
            attempts++;
            var conflict = Lost();
            last.Add(conflict);
            throw conflict;
        }, Instantly(4)));

        Assert.Equal(4, attempts);
        Assert.Equal((503, "Eolent.Unavailable"), (error.Status, error.Code));
        Assert.Same(last[^1], error.InnerException);
    }

    [Fact]
    public async Task One_attempt_does_not_repeat()
    {
        await using var provider = Provider();
        var attempts = 0;

        await Assert.ThrowsAsync<EolentUnavailableException>(() => ConflictRetry.RunAsync(provider.GetRequiredService<IServiceScopeFactory>(), (_, _) =>
        {
            attempts++;
            throw Lost();
        }, Instantly(1)));

        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task The_waits_grow_up_to_the_cap_and_are_between_half_and_all_of_the_step()
    {
        await using var provider = Provider();
        var time = new RecordingTime();
        var options = new ConflictRetryOptions { MaxAttempts = 6, InitialDelay = TimeSpan.FromMilliseconds(100), MaxDelay = TimeSpan.FromMilliseconds(350), TimeProvider = time };

        await Assert.ThrowsAsync<EolentUnavailableException>(() => ConflictRetry.RunAsync(provider.GetRequiredService<IServiceScopeFactory>(), (_, _) => throw Lost(), options));

        // Five waits for six attempts; the steps are 100, 200, 350 (capped), 350, 350.
        double[] steps = [100, 200, 350, 350, 350];
        Assert.Equal(steps.Length, time.Delays.Count);
        for (var i = 0; i < steps.Length; i++)
        {
            Assert.InRange(time.Delays[i].TotalMilliseconds, steps[i] * 0.5, steps[i]);
        }
    }

    [Fact]
    public async Task A_cancelled_token_ends_the_waits()
    {
        await using var provider = Provider();
        using var cancel = new CancellationTokenSource();
        var options = new ConflictRetryOptions { InitialDelay = TimeSpan.FromMinutes(10), MaxDelay = TimeSpan.FromMinutes(10) };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ConflictRetry.RunAsync(provider.GetRequiredService<IServiceScopeFactory>(), (_, _) =>
        {
            cancel.Cancel();
            throw Lost();
        }, options, cancel.Token));
    }

    [Fact]
    public async Task The_options_are_checked()
    {
        await using var provider = Provider();
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ConflictRetry.RunAsync(scopes, (_, _) => Task.CompletedTask, new ConflictRetryOptions { MaxAttempts = 0 }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ConflictRetry.RunAsync(scopes, (_, _) => Task.CompletedTask, new ConflictRetryOptions { InitialDelay = TimeSpan.FromSeconds(-1) }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ConflictRetry.RunAsync(scopes, (_, _) => Task.CompletedTask, new ConflictRetryOptions { InitialDelay = TimeSpan.FromSeconds(2), MaxDelay = TimeSpan.FromSeconds(1) }));
    }

    [Fact]
    public async Task A_use_case_that_loses_a_race_on_a_real_commit_is_repeated_and_its_domain_event_handlers_run_once_per_attempt()
    {
        var counter = new Counter();
        await using var provider = Provider(counter);
        using var tenant = AmbientTenantContext.Use(Tenant);
        Guid id;
        await using (var setup = provider.CreateAsyncScope())
        {
            var thing = new Thing();
            setup.ServiceProvider.GetRequiredService<ThingContext>().Things.Add(thing);
            await setup.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
            id = thing.Id;
        }

        var attempts = 0;
        await ConflictRetry.RunAsync(provider.GetRequiredService<IServiceScopeFactory>(), async (services, token) =>
        {
            attempts++;
            var thing = await services.GetRequiredService<ThingContext>().Things.SingleAsync(t => t.Id == id, token);
            if (attempts == 1)
            {
                // Another request commits a change of the same row after this one read it.
                await using var rival = provider.CreateAsyncScope();
                var other = await rival.ServiceProvider.GetRequiredService<ThingContext>().Things.SingleAsync(t => t.Id == id, token);
                other.Rename("rival");
                await rival.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(token);
            }

            thing.Rename("mine");
            await services.GetRequiredService<IUnitOfWork>().CommitAsync(token);
        }, Instant);

        Assert.Equal(2, attempts);
        // The rival's handler ran once, mine ran in both attempts: the cost of a repeat is that the handlers of the failed attempt run again.
        Assert.Equal(3, counter.Handled);
        await using var check = provider.CreateAsyncScope();
        Assert.Equal("mine", (await check.ServiceProvider.GetRequiredService<ThingContext>().Things.AsNoTracking().SingleAsync(t => t.Id == id)).Name);
    }

    [Fact]
    public async Task A_failed_commit_names_the_way_out_in_the_message_of_the_poisoned_unit_of_work()
    {
        await using var provider = Provider();
        using var tenant = AmbientTenantContext.Use(Tenant);
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ThingContext>();
        var unit = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        var thing = new Thing();
        db.Things.Add(thing);
        await unit.CommitAsync(CancellationToken.None);
        await using var rival = provider.CreateAsyncScope();
        var other = await rival.ServiceProvider.GetRequiredService<ThingContext>().Things.SingleAsync(t => t.Id == thing.Id);
        other.Rename("rival");
        await rival.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        thing.Rename("stale");
        await Assert.ThrowsAsync<ConcurrencyConflictException>(() => unit.CommitAsync(CancellationToken.None));

        var again = await Assert.ThrowsAsync<InvalidOperationException>(() => unit.CommitAsync(CancellationToken.None));

        Assert.Contains("ConflictRetry", again.Message, StringComparison.Ordinal);
        Assert.Contains("new DI scope", again.Message, StringComparison.Ordinal);
    }
    // The Application layer cannot use this package: it runs the same through IConflictRetry, which AddEolentData registers with the configured options. The shape is the one of a use case
    // that commits "in flight", calls out with no transaction open, and commits the result: the second commit loses a race and is repeated without repeating the call.
    [Fact]
    public async Task The_application_layer_repeats_a_lost_race_through_the_interface_the_data_layer_registers()
    {
        var services = new ServiceCollection();
        var database = Guid.NewGuid().ToString();
        services.AddLogging();
        services.AddEolent(_ => { });
        services.AddEolentTenancy();
        services.AddEolentData<ThingContext>((_, options) => options.UseInMemoryDatabase(database));
        services.Configure<ConflictRetryOptions>(static o =>
        {
            o.MaxAttempts = 3;
            o.InitialDelay = TimeSpan.Zero;
            o.MaxDelay = TimeSpan.Zero;
        });
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        using var tenant = AmbientTenantContext.Use(Tenant);
        var retry = provider.GetRequiredService<IConflictRetry>();

        var id = await retry.RunAsync(static async (scope, token) =>
        {
            var thing = new Thing();
            thing.Rename("in flight");
            scope.GetRequiredService<ThingContext>().Things.Add(thing);
            await scope.GetRequiredService<IUnitOfWork>().CommitAsync(token);
            return thing.Id;
        });

        // Here the use case calls the outside service, once, with no transaction open; then it commits the result.
        var attempts = 0;
        await retry.RunAsync(async (scope, token) =>
        {
            attempts++;
            var thing = await scope.GetRequiredService<ThingContext>().Things.SingleAsync(t => t.Id == id, token);
            if (attempts == 1)
            {
                // Another writer changes the row after this attempt read it.
                await using var rival = provider.CreateAsyncScope();
                (await rival.ServiceProvider.GetRequiredService<ThingContext>().Things.SingleAsync(t => t.Id == id, token)).Rename("rival");
                await rival.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(token);
            }

            thing.Rename("confirmed");
            await scope.GetRequiredService<IUnitOfWork>().CommitAsync(token);
        });

        Assert.Equal(2, attempts);
        await using var check = provider.CreateAsyncScope();
        Assert.Equal("confirmed", (await check.ServiceProvider.GetRequiredService<ThingContext>().Things.AsNoTracking().SingleAsync(t => t.Id == id)).Name);

        var exhausted = 0;
        await Assert.ThrowsAsync<EolentUnavailableException>(() => retry.RunAsync((_, _) =>
        {
            exhausted++;
            throw Lost();
        }));
        Assert.Equal(3, exhausted);
    }
}
