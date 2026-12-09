using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Events;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Tenants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eolent.Kernel.Tests.Tenants;

/// <summary>The starting data of every tenant (<see cref="ITenantSeed"/>): who runs it, for which tenants, in which context.</summary>
public sealed class TenantSeedTests
{
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");

    private sealed class Calls
    {
        public ConcurrentQueue<(string Seed, Guid? Tenant, ActorType? Actor)> Seen { get; } = new();
    }

    private sealed class FirstSeed(Calls calls, ITenantContext tenant, IEventContextAccessor events) : ITenantSeed
    {
        public Task SeedAsync(CancellationToken cancellationToken)
        {
            calls.Seen.Enqueue(("first", tenant.CurrentTenantId, events.Current.ActorType));
            return Task.CompletedTask;
        }
    }

    private sealed class FailingSeed(Calls calls, ITenantContext tenant) : ITenantSeed
    {
        public Task SeedAsync(CancellationToken cancellationToken)
        {
            calls.Seen.Enqueue(("failing", tenant.CurrentTenantId, null));
            throw new InvalidOperationException("a bad row");
        }
    }

    private sealed class BrokenSeed : ITenantSeed
    {
        public BrokenSeed() => throw new InvalidOperationException("a seed that cannot be built");

        public Task SeedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class Unreadable : IActiveTenantList
    {
        public Task<IReadOnlyList<Guid>> ListActiveAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("relation \"tenants_tenants\" does not exist");
    }

    private sealed class Active(params Guid[] tenants) : IActiveTenantList
    {
        public Task<IReadOnlyList<Guid>> ListActiveAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Guid>>(tenants);
    }

    private static (ServiceProvider Services, Calls Calls) Build(Action<IServiceCollection> configure)
    {
        var calls = new Calls();
        var services = new ServiceCollection();
        services.AddSingleton(calls);
        services.AddSingleton<ITenantContext, AmbientTenantContext>();
        services.AddSingleton<IEventContextAccessor, AmbientEventContext>();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        configure(services);
        return (services.BuildServiceProvider(), calls);
    }

    [Fact]
    public async Task Every_seed_runs_for_the_tenant_in_a_scope_of_its_own_as_the_system_and_registering_twice_registers_once()
    {
        var (services, calls) = Build(static s => s.AddEolentTenantSeed<FirstSeed>().AddEolentTenantSeed<FirstSeed>());
        await using var _ = services;
        await services.GetRequiredService<TenantSeeder>().SeedAsync(TenantA, CancellationToken.None);
        Assert.Equal([("first", (Guid?)TenantA, (ActorType?)ActorType.System)], calls.Seen.ToArray());
        Assert.Single(services.GetServices<IHostedService>().OfType<TenantSeedStartup>());
    }

    [Fact]
    public async Task A_failing_seed_does_not_stop_the_others_and_its_failure_is_thrown_afterwards()
    {
        var (services, calls) = Build(static s => s.AddEolentTenantSeed<FailingSeed>().AddEolentTenantSeed<FirstSeed>());
        await using var _ = services;
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => services.GetRequiredService<TenantSeeder>().SeedAsync(TenantA, CancellationToken.None));
        Assert.Contains("a bad row", failure.Message, StringComparison.Ordinal);
        Assert.Equal(["failing", "first"], calls.Seen.Select(static c => c.Seed));
    }

    [Fact]
    public async Task A_seed_that_cannot_be_built_does_not_stop_the_others()
    {
        var (services, calls) = Build(static s => s.AddEolentTenantSeed<BrokenSeed>().AddEolentTenantSeed<FirstSeed>());
        await using var _ = services;
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => services.GetRequiredService<TenantSeeder>().SeedAsync(TenantA, CancellationToken.None));
        Assert.Contains("cannot be built", failure.InnerException?.Message ?? failure.Message, StringComparison.Ordinal);
        Assert.Equal(["first"], calls.Seen.Select(static c => c.Seed));
    }

    [Fact]
    public async Task At_the_start_a_multi_deployment_seeds_every_active_tenant_and_a_failure_is_logged_not_thrown()
    {
        var (services, calls) = Build(static s => s.AddEolentTenantSeed<FailingSeed>().AddScoped<IActiveTenantList>(static _ => new Active(TenantA, TenantB)));
        await using var _ = services;
        await services.GetServices<IHostedService>().OfType<TenantSeedStartup>().Single().StartAsync(CancellationToken.None);
        Assert.Equal([TenantA, TenantB], calls.Seen.Select(static c => c.Tenant!.Value));
    }

    [Fact]
    public async Task At_the_start_a_single_deployment_seeds_its_built_in_tenant_and_a_host_without_a_tenant_list_seeds_none()
    {
        var (single, calls) = Build(static s => s.AddEolentTenantSeed<FirstSeed>().AddSingleton<ITenancyMode>(new TenancyOptions { Mode = TenancyMode.SingleTenant, BuiltInTenantId = TenantB }).AddScoped<IActiveTenantList>(static _ => new Active(TenantA)));
        await using (single)
        {
            await single.GetServices<IHostedService>().OfType<TenantSeedStartup>().Single().StartAsync(CancellationToken.None);
            Assert.Equal([TenantB], calls.Seen.Select(static c => c.Tenant!.Value));
        }

        var (none, nothing) = Build(static s => s.AddEolentTenantSeed<FirstSeed>());
        await using (none)
        {
            await none.GetServices<IHostedService>().OfType<TenantSeedStartup>().Single().StartAsync(CancellationToken.None);
            Assert.Empty(nothing.Seen);
        }
    }

    [Fact]
    public async Task A_tenant_list_that_cannot_be_read_at_the_start_does_not_stop_the_host()
    {
        var (services, calls) = Build(static s => s.AddEolentTenantSeed<FirstSeed>().AddScoped<IActiveTenantList, Unreadable>());
        await using var _ = services;
        await services.GetServices<IHostedService>().OfType<TenantSeedStartup>().Single().StartAsync(CancellationToken.None);
        Assert.Empty(calls.Seen);
    }
}
