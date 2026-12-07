using System;
using System.Threading;

namespace Eolent.Kernel.Events;

/// <summary>The request or job context an event is stamped with: tenant and actor (spec/events.md section 3). The trace context comes from <see cref="System.Diagnostics.Activity"/>.</summary>
/// <param name="TenantId">The current tenant, or null when none is established.</param>
/// <param name="ActorType">Who is acting.</param>
/// <param name="ActorId">The acting person or agent; null for <see cref="ActorType.System"/>.</param>
/// <param name="OnBehalfOf">The person an agent acts for; required for an agent and absent otherwise.</param>
public sealed record EventContext(Guid? TenantId, ActorType ActorType, Guid? ActorId, Guid? OnBehalfOf = null)
{
    /// <summary>
    /// Extension members the audit entries made in this context add to their <c>actor</c> (hub <c>spec/audit.md</c>: names start with <c>x-</c>), for example the component that made a
    /// <see cref="ActorType.System"/> change and why. Events do not carry them. Null or empty adds nothing.
    /// </summary>
    public System.Collections.Generic.IReadOnlyDictionary<string, string>? ActorExtensions { get; init; }

    /// <summary>The context when nothing else is established: the system, with no tenant.</summary>
    public static EventContext System { get; } = new(null, ActorType.System, null);
}

/// <summary>Supplies the context of the current request or job. Tenancy (D5) and authentication set it.</summary>
public interface IEventContextAccessor
{
    /// <summary>The context events are stamped with.</summary>
    EventContext Current { get; }
}

/// <summary>An <see cref="IEventContextAccessor"/> that flows with the async call chain; the host or a job sets it with <see cref="Use"/>.</summary>
public sealed class AmbientEventContext : IEventContextAccessor
{
    private static readonly AsyncLocal<EventContext?> Value = new();

    /// <inheritdoc />
    public EventContext Current => Value.Value ?? EventContext.System;

    /// <summary>Makes <paramref name="context"/> current until the returned object is disposed.</summary>
    public static IDisposable Use(EventContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var previous = Value.Value;
        Value.Value = context;
        return new Restore(previous);
    }

    private sealed class Restore(EventContext? previous) : IDisposable
    {
        public void Dispose() => Value.Value = previous;
    }
}
