using System;
using Eolent.Kernel.Events;
using Eolent.Kernel.Outbox;

namespace Eolent.Kernel.Tenants;

/// <summary>
/// Sets the tenant context for the delivery of an event to a subscriber, from the event's <c>tenantid</c>
/// (spec/events.md section 5). An event with no <c>tenantid</c> delivers with no tenant, so a handler that needs one fails
/// instead of guessing. Events the handler publishes carry the same tenant and the actor of the event it handles.
/// </summary>
public sealed class TenantEventDeliveryScope : IEventDeliveryScope
{
    /// <inheritdoc />
    public IDisposable Enter(EventEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var tenant = AmbientTenantContext.Use(envelope.TenantId);
        var context = AmbientEventContext.Use(new EventContext(envelope.TenantId, envelope.ActorType, envelope.ActorId, envelope.OnBehalfOf));
        return new Both(context, tenant);
    }

    private sealed class Both(IDisposable first, IDisposable second) : IDisposable
    {
        public void Dispose()
        {
            first.Dispose();
            second.Dispose();
        }
    }
}
