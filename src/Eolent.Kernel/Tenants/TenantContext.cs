using System;
using System.Threading;

namespace Eolent.Kernel.Tenants;

/// <summary>Tenant-scoped data was touched while no tenant is established. The contract is to fail, never to query across tenants (spec/tenancy.md section 4).</summary>
public sealed class TenantRequiredException : InvalidOperationException
{
    /// <summary>Creates the exception with the standard message.</summary>
    public TenantRequiredException()
        : base("No tenant is established. Code that runs without a request (a job, an event handler, a migration) must set the tenant context explicitly before it touches tenant-scoped data.")
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    public TenantRequiredException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and its cause.</summary>
    public TenantRequiredException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>The tenant the current request, job or event handler works in. There is no "all tenants" value.</summary>
public interface ITenantContext
{
    /// <summary>The current tenant id, or null when none is established.</summary>
    Guid? CurrentTenantId { get; }

    /// <summary>The current tenant id.</summary>
    /// <exception cref="TenantRequiredException">No tenant is established.</exception>
    Guid RequireTenantId();
}

/// <summary>An <see cref="ITenantContext"/> that flows with the async call chain. Requests, jobs and event handlers set it with <see cref="Use"/>.</summary>
public sealed class AmbientTenantContext : ITenantContext
{
    private static readonly AsyncLocal<Guid?> Value = new();

    /// <inheritdoc />
    public Guid? CurrentTenantId => Value.Value;

    /// <inheritdoc />
    public Guid RequireTenantId() => Value.Value ?? throw new TenantRequiredException();

    /// <summary>
    /// Makes <paramref name="tenantId"/> the current tenant until the returned object is disposed; null states explicitly that
    /// there is none, which hides an outer tenant.
    /// </summary>
    public static IDisposable Use(Guid? tenantId)
    {
        var previous = Value.Value;
        Value.Value = tenantId;
        return new Restore(previous);
    }

    private sealed class Restore(Guid? previous) : IDisposable
    {
        public void Dispose() => Value.Value = previous;
    }
}
