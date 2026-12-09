using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Events;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Tenants;
using Eolent.Tenants.Contracts;

namespace Eolent.Tenants.Application;

/// <summary>
/// Gives a new tenant the starting data of the installed modules: runs every registered <see cref="ITenantSeed"/> for the tenant of <c>tenants.tenant.created</c>. Delivery is at least once and a
/// failure is retried by the outbox, which a seed allows: it adds only what is missing. Without seeds (no module called <c>AddEolentTenantSeed</c>) there is no seeder and nothing to do.
/// </summary>
public sealed class TenantSeedSubscriber : IEventSubscriber
{
    private readonly TenantSeeder? _seeder;

    /// <summary>Creates the subscriber. The outbox dispatcher builds every subscriber for every event, so it must be constructible without seeds.</summary>
    public TenantSeedSubscriber(TenantSeeder? seeder = null) => _seeder = seeder;

    /// <inheritdoc />
    public IReadOnlyCollection<string> EventTypes { get; } = [TenantEvents.Created];

    /// <inheritdoc />
    public async Task HandleAsync(EventEnvelope envelope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        if (_seeder is null)
        {
            return;
        }

        var data = envelope.Data.Deserialize<TenantCreatedData>(JsonSerializerOptions.Web)
            ?? throw new InvalidOperationException("The tenants.tenant.created event has no data.");
        await _seeder.SeedAsync(data.TenantId, cancellationToken).ConfigureAwait(false);
    }
}
