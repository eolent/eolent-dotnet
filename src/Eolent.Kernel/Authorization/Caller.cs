using System;
using System.Threading;

namespace Eolent.Kernel.Authorization;

/// <summary>What kind of principal makes a request (spec/tenancy.md section 1, spec/audit.md).</summary>
public enum PrincipalKind
{
    /// <summary>A person bound to one tenant.</summary>
    User,

    /// <summary>An AI agent acting for a user in one tenant.</summary>
    Agent,

    /// <summary>An operator of the deployment, bound to no tenant.</summary>
    Host,
}

/// <summary>The authenticated caller of a request or job.</summary>
/// <param name="Kind">User, agent or host.</param>
/// <param name="Id">The principal id (the user, the agent or the host operator).</param>
/// <param name="TenantId">The tenant the caller is bound to or acts in; null for a host principal outside a tenant.</param>
/// <param name="OnBehalfOf">For an agent, the user it acts for.</param>
public sealed record Caller(PrincipalKind Kind, Guid Id, Guid? TenantId = null, Guid? OnBehalfOf = null)
{
    /// <summary>The same caller acting within <paramref name="tenantId"/> (a host principal that switched tenant).</summary>
    public Caller In(Guid? tenantId) => this with { TenantId = tenantId };
}

/// <summary>How a caller appears on the events it causes.</summary>
public static class CallerEvents
{
    /// <summary>
    /// The event context of changes made by <paramref name="caller"/> in <paramref name="tenantId"/>: a person (a host operator included) is a user actor, an agent is an agent actor that acts
    /// for its user, and no caller is the system.
    /// </summary>
    public static Events.EventContext ContextOf(Caller? caller, Guid? tenantId) => caller switch
    {
        null => Events.EventContext.System with { TenantId = tenantId },
        { Kind: PrincipalKind.Agent } => new Events.EventContext(tenantId, Events.ActorType.Agent, caller.Id, caller.OnBehalfOf),
        _ => new Events.EventContext(tenantId, Events.ActorType.User, caller.Id),
    };
}

/// <summary>The caller of the current request, job or event handler; null when nobody is authenticated.</summary>
public interface ICallerAccessor
{
    /// <summary>The authenticated caller, or null.</summary>
    Caller? Current { get; }
}

/// <summary>An <see cref="ICallerAccessor"/> that flows with the async call chain, for jobs, handlers and tests; a request takes its caller from the access token.</summary>
public sealed class AmbientCaller : ICallerAccessor
{
    private static readonly AsyncLocal<Caller?> Value = new();

    /// <inheritdoc />
    public Caller? Current => Value.Value;

    /// <summary>Makes <paramref name="caller"/> current until the returned object is disposed.</summary>
    public static IDisposable Use(Caller? caller)
    {
        var previous = Value.Value;
        Value.Value = caller;
        return new Restore(previous);
    }

    private sealed class Restore(Caller? previous) : IDisposable
    {
        public void Dispose() => Value.Value = previous;
    }
}
