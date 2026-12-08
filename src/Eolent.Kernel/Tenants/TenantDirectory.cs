using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Kernel.Tenants;

/// <summary>Whether a tenant's users can use tenant-scoped operations (spec/tenancy.md section 1).</summary>
public enum TenantStatus
{
    /// <summary>Normal use.</summary>
    Active,

    /// <summary>The data is kept, the tenant's users cannot use tenant-scoped operations; a host principal that may switch tenants still can.</summary>
    Suspended,
}

/// <summary>What resolution needs to know about a tenant.</summary>
/// <param name="Id">The immutable tenant id.</param>
/// <param name="Slug">The DNS label that selects the tenant by host name.</param>
/// <param name="Status">Active or suspended.</param>
/// <param name="Name">The tenant's display name, or null when the directory has none (GET /api/v1/me/access returns it as <c>tenantName</c> when it is known).</param>
public sealed record TenantInfo(Guid Id, string Slug, TenantStatus Status, string? Name = null);

/// <summary>Looks tenants up for resolution. The tenants module (D15) implements it; hosts without one can supply their own.</summary>
public interface ITenantDirectory
{
    /// <summary>Finds a tenant by id, or null.</summary>
    Task<TenantInfo?> FindByIdAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Finds a tenant by slug (already lower case), or null.</summary>
    Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken);
}

/// <summary>The tenancy mode of a deployment (spec/tenancy.md section 2a, hub ADR 0017). The contract's names, used in configuration and in <c>GET /api/v1/me/access</c>, are <c>single</c> and <c>multi</c> (<see cref="TenancyModes"/>).</summary>
public enum TenancyMode
{
    /// <summary><c>multi</c>: many tenants, resolved from the token, the header and the host name; host principals are separate from tenant principals.</summary>
    MultiTenant,

    /// <summary><c>single</c>: one built-in tenant, no tenant resolution, no host principals; a token without <c>tenant_id</c> belongs to the built-in tenant's users.</summary>
    SingleTenant,
}

/// <summary>The contract's names of the tenancy modes.</summary>
public static class TenancyModes
{
    /// <summary>The name of a mode as the contract writes it: <c>single</c> or <c>multi</c>.</summary>
    public static string Name(TenancyMode mode) => mode == TenancyMode.SingleTenant ? "single" : "multi";

    /// <summary>Reads a mode from its contract name, <c>single</c> or <c>multi</c> in any case; false for anything else, the member names included, so configuration uses only the contract's words.</summary>
    public static bool TryParse(string? value, out TenancyMode mode)
    {
        switch (value?.Trim().ToUpperInvariant())
        {
            case "SINGLE":
                mode = TenancyMode.SingleTenant;
                return true;
            case "MULTI":
                mode = TenancyMode.MultiTenant;
                return true;
            default:
                mode = TenancyMode.MultiTenant;
                return false;
        }
    }
}

/// <summary>The tenancy mode of the deployment, for code that runs without a request (jobs, event handlers, migrations) and needs the built-in tenant.</summary>
public interface ITenancyMode
{
    /// <summary>The deployment's mode.</summary>
    TenancyMode Mode { get; }

    /// <summary>The built-in tenant of a <see cref="TenancyMode.SingleTenant"/> deployment; null in a <see cref="TenancyMode.MultiTenant"/> deployment.</summary>
    Guid? BuiltInTenantId { get; }
}

/// <summary>Settings of tenant resolution (spec/tenancy.md sections 2 and 2a).</summary>
public sealed class TenancyOptions : ITenancyMode
{
    /// <summary>The slug the built-in tenant of a single deployment has in the directory. It never selects the tenant: a single deployment does not resolve host names.</summary>
    public const string BuiltInTenantSlug = "default";

    /// <summary>
    /// The deployment's mode. <see cref="TenancyMode.MultiTenant"/> when nothing is configured, so an existing host keeps working unchanged; a new application gets
    /// <see cref="TenancyMode.SingleTenant"/> from the application template.
    /// </summary>
    public TenancyMode Mode { get; set; } = TenancyMode.MultiTenant;

    /// <summary>
    /// The id of the built-in tenant of a <see cref="TenancyMode.SingleTenant"/> deployment: a UUID chosen when the application is created, never the nil UUID, so the data keeps a real tenant id
    /// if the deployment later becomes multi-tenant. Required in single mode and refused in multi mode.
    /// </summary>
    public Guid? BuiltInTenantId { get; set; }

    /// <summary>The display name of the built-in tenant, returned as <c>tenantName</c> by <c>GET /api/v1/me/access</c>. Optional, single mode only.</summary>
    public string? BuiltInTenantName { get; set; }

    /// <summary>The base domain of tenant host names: <c>acme.example.com</c> selects the tenant with slug <c>acme</c> when this is <c>example.com</c>. Null disables host-name resolution. Multi mode only.</summary>
    public string? BaseDomain { get; set; }

    /// <summary>Labels that never select a tenant, for example <c>api</c> or <c>www</c>.</summary>
    public ICollection<string> ReservedLabels { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The tenant of a deployment that has exactly one: used when the token, header and host name name none. A deployment
    /// with more than one tenant must not set it. A host principal is bound to it only when it may switch tenants
    /// (spec/tenancy.md section 2, step 4); without that permission it gets <c>403 Eolent.Forbidden</c>, as when it names a tenant.
    /// </summary>
    [Obsolete("The fixed tenant is deprecated by hub ADR 0017: a deployment with one tenant sets Mode to TenancyMode.SingleTenant and BuiltInTenantId instead. It is removed once every implementation supports the single mode.")]
    public Guid? FixedTenantId { get => FixedTenant; set => FixedTenant = value; }

    // The kernel's own reads of the deprecated setting, so that only hosts that set it are warned.
    internal Guid? FixedTenant { get; set; }

    /// <summary>The problems of these settings, empty when they are consistent. <c>AddEolentTenancy</c> refuses to start with any.</summary>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        if (Mode == TenancyMode.SingleTenant)
        {
            if (BuiltInTenantId is not { } id || id == Guid.Empty)
            {
                problems.Add("A single deployment needs BuiltInTenantId (Eolent:Tenancy:BuiltInTenantId), a UUID other than the nil UUID.");
            }

            if (FixedTenant is not null)
            {
                problems.Add("A single deployment has no fixed tenant: remove FixedTenantId, the single mode replaces it.");
            }

            if (!string.IsNullOrEmpty(BaseDomain))
            {
                problems.Add("A single deployment does not resolve tenants by host name: remove BaseDomain.");
            }
        }
        else
        {
            if (BuiltInTenantId is not null)
            {
                problems.Add("BuiltInTenantId belongs to a single deployment: set Mode to Single or remove it.");
            }

            if (BuiltInTenantName is not null)
            {
                problems.Add("BuiltInTenantName belongs to a single deployment: set Mode to Single or remove it.");
            }
        }

        return problems;
    }
}

/// <summary>
/// The tenant directory of a single deployment: exactly one tenant, the built-in one, always active (it cannot be suspended: there is no host principal and no
/// tenants module that could reactivate it), with the configured name. <c>AddEolentTenancy</c> registers it in single mode.
/// </summary>
public sealed class BuiltInTenantDirectory : ITenantDirectory
{
    private readonly TenantInfo _tenant;

    /// <summary>Creates the directory from the options of a single deployment.</summary>
    public BuiltInTenantDirectory(TenancyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Mode != TenancyMode.SingleTenant || options.BuiltInTenantId is not { } id || id == Guid.Empty)
        {
            throw new InvalidOperationException("BuiltInTenantDirectory is for a single deployment with a BuiltInTenantId.");
        }

        _tenant = new TenantInfo(id, TenancyOptions.BuiltInTenantSlug, TenantStatus.Active, options.BuiltInTenantName);
    }

    /// <inheritdoc />
    public Task<TenantInfo?> FindByIdAsync(Guid id, CancellationToken cancellationToken)
        => Task.FromResult(id == _tenant.Id ? _tenant : null);

    /// <inheritdoc />
    public Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken)
        => Task.FromResult(string.Equals(slug, _tenant.Slug, StringComparison.Ordinal) ? _tenant : null);
}
