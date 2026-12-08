using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Events;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Tenants;
using Eolent.Tenants.Contracts;

namespace Eolent.Identity.Application;

/// <summary>
/// Takes over a new tenant: creates its built-in administrator role and, when the tenant was created with a first administrator, invites that address with the role. The address comes through
/// <see cref="ITenantAdministratorHandover"/>, never through the event. The tenants entity is host-level, so the event has no tenant: the handler sets the tenant context itself, from the event's data.
/// Delivery is at least once, so every step is idempotent.
/// </summary>
public sealed class TenantCreatedSubscriber : IEventSubscriber
{
    private readonly IdentityService _service;
    private readonly ITenantAdministratorHandover? _handover;

    /// <summary>
    /// Creates the subscriber. The tenants module is an optional dependency (hub ADR 0023): without it there is no handover, and no <c>tenants.tenant.created</c> event ever comes, but the outbox
    /// dispatcher still builds every subscriber for every event, so this one must be constructible.
    /// </summary>
    public TenantCreatedSubscriber(IdentityService service, ITenantAdministratorHandover? handover = null)
    {
        ArgumentNullException.ThrowIfNull(service);
        _service = service;
        _handover = handover;
    }

    /// <inheritdoc />
    public IReadOnlyCollection<string> EventTypes { get; } = [TenantEvents.Created];

    /// <inheritdoc />
    public async Task HandleAsync(EventEnvelope envelope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var data = envelope.Data.Deserialize<TenantCreatedData>(JsonSerializerOptions.Web)
            ?? throw new InvalidOperationException("The tenants.tenant.created event has no data.");
        using var tenant = AmbientTenantContext.Use(data.TenantId);
        await _service.EnsureAdministratorRoleAsync(cancellationToken).ConfigureAwait(false);
        if (!data.HasAdministrator)
        {
            return;
        }

        // A redelivery finds the address gone (completed) and has nothing more to do. Without the tenants module there is no handover (and no event).
        if (_handover is null)
        {
            return;
        }

        var email = await _handover.FindAsync(data.TenantId, cancellationToken).ConfigureAwait(false);
        if (email is null)
        {
            return;
        }

        await _service.InviteAdministratorAsync(email, cancellationToken).ConfigureAwait(false);
        await _handover.CompleteAsync(data.TenantId, cancellationToken).ConfigureAwait(false);
    }
}
