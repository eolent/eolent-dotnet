using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Events;
using Eolent.Kernel.Tenants;
using Eolent.Tenants.Application;
using Eolent.Tenants.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Tenants.Tests;

/// <summary>A new tenant gets the starting data of the installed modules from the event of its creation.</summary>
public sealed class TenantSeedSubscriberTests
{
    private sealed class Seen
    {
        public List<Guid?> Tenants { get; } = [];
    }

    private sealed class RecordingSeed(Seen seen, ITenantContext tenant) : ITenantSeed
    {
        public Task SeedAsync(CancellationToken cancellationToken)
        {
            seen.Tenants.Add(tenant.CurrentTenantId);
            return Task.CompletedTask;
        }
    }

    private static EventEnvelope Created(Guid tenant) => new()
    {
        Id = Guid.CreateVersion7(),
        Source = "urn:eolent:module:tenants",
        Type = TenantEvents.Created,
        Time = DateTimeOffset.UtcNow,
        Data = JsonSerializer.SerializeToElement(new TenantCreatedData(tenant, "beta", "Beta", false), JsonSerializerOptions.Web),
        TraceParent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01",
        ActorType = ActorType.System,
    };

    [Fact]
    public async Task The_seeds_run_for_the_new_tenant_and_without_seeds_nothing_happens()
    {
        var tenant = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");
        var seen = new Seen();
        var services = new ServiceCollection();
        services.AddSingleton(seen);
        services.AddSingleton<ITenantContext, AmbientTenantContext>();
        services.AddSingleton<IEventContextAccessor, AmbientEventContext>();
        services.AddEolentTenantSeed<RecordingSeed>();
        await using var provider = services.BuildServiceProvider();
        var subscriber = new TenantSeedSubscriber(provider.GetRequiredService<TenantSeeder>());
        Assert.Equal([TenantEvents.Created], subscriber.EventTypes);
        await subscriber.HandleAsync(Created(tenant), CancellationToken.None);
        Assert.Equal([(Guid?)tenant], seen.Tenants);

        await new TenantSeedSubscriber().HandleAsync(Created(tenant), CancellationToken.None);
        Assert.Single(seen.Tenants);
    }
}
