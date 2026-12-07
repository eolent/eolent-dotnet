using System;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Manifests;

namespace Eolent.Kernel.Tenants;

/// <summary>What a request says about its tenant, as read from the token, headers and host.</summary>
/// <param name="Authenticated">Whether the caller presented valid credentials.</param>
/// <param name="TokenTenantId">The <c>tenant_id</c> claim of the token; null for a host principal and for no token.</param>
/// <param name="Header">The raw <c>X-Eolent-Tenant</c> value, or null when the header is absent.</param>
/// <param name="HostName">The request host name without a port.</param>
/// <param name="Mode">The deployment's tenancy mode. In <see cref="TenancyMode.SingleTenant"/> there are no host principals: every authenticated caller belongs to the built-in tenant.</param>
public sealed record TenantSignals(bool Authenticated, Guid? TokenTenantId, string? Header, string? HostName, TenancyMode Mode = TenancyMode.MultiTenant)
{
    /// <summary>A caller bound to one tenant: by its token, or in a single deployment to the built-in tenant whether or not its token names one.</summary>
    public bool IsTenantPrincipal => Authenticated && (TokenTenantId is not null || Mode == TenancyMode.SingleTenant);

    /// <summary>An authenticated caller bound to no tenant: an operator of the deployment. Never in a single deployment.</summary>
    public bool IsHostPrincipal => Authenticated && TokenTenantId is null && Mode == TenancyMode.MultiTenant;
}

/// <summary>A resolution that failed: the response status, the error code, and for a malformed header the parameter at fault.</summary>
/// <param name="Status">The HTTP status.</param>
/// <param name="Code">The platform error code (spec/error-format.md).</param>
/// <param name="Parameter">For <c>Eolent.Validation</c>: the header that was invalid.</param>
public sealed record TenantError(int Status, string Code, string? Parameter = null)
{
    /// <summary>The header named a value that is not a tenant id.</summary>
    public static TenantError InvalidHeader { get; } = new(400, "Eolent.Validation", TenantResolver.HeaderName);

    /// <summary>A tenant-scoped operation, and no tenant.</summary>
    public static TenantError Required { get; } = new(400, "Eolent.TenantRequired");

    /// <summary>The named tenant does not exist (unauthenticated callers and host principals that may switch).</summary>
    public static TenantError NotFound { get; } = new(404, "Eolent.TenantNotFound");

    /// <summary>Token, header and host name name different tenants.</summary>
    public static TenantError Mismatch { get; } = new(403, "Eolent.TenantMismatch");

    /// <summary>The resolved tenant is suspended.</summary>
    public static TenantError Suspended { get; } = new(403, "Eolent.TenantSuspended");

    /// <summary>A host principal named a tenant without the switching permission.</summary>
    public static TenantError Forbidden { get; } = new(403, "Eolent.Forbidden");

    /// <summary>The token names a tenant that does not exist.</summary>
    public static TenantError Unauthenticated { get; } = new(401, "Eolent.Unauthenticated");
}

/// <summary>The outcome of resolving a request's tenant: a tenant (or none, which is not an error for a <c>none</c> operation) or an error.</summary>
public sealed record TenantResolution
{
    /// <summary>The tenant to work in; null for a <c>none</c> operation, which establishes no tenant.</summary>
    public TenantInfo? Tenant { get; init; }

    /// <summary>Why resolution failed, or null.</summary>
    public TenantError? Error { get; init; }

    /// <summary>True when the request may proceed.</summary>
    public bool Succeeded => Error is null;
}

/// <summary>
/// Resolves the tenant of a request exactly as spec/tenancy.md sections 2, 3 and 5 define: token claim, then header, then host
/// name, then the fixed tenant; a mismatch between the signals present is an error; nothing is ever guessed. A single deployment
/// (section 2a) resolves nothing: every request runs in the built-in tenant.
/// </summary>
public static class TenantResolver
{
    /// <summary>The header that names a tenant.</summary>
    public const string HeaderName = "X-Eolent-Tenant";

    /// <summary>Resolves the tenant.</summary>
    /// <param name="signals">What the request says.</param>
    /// <param name="operation">The <c>x-eolent-tenancy</c> of the operation called.</param>
    /// <param name="directory">Finds tenants.</param>
    /// <param name="options">Base domain, reserved labels, fixed tenant.</param>
    /// <param name="canSwitchTenants">Whether the caller, a host principal, holds <c>Tenants.Tenants.Switch</c>. Asked only when it matters, and before any tenant is looked up.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    public static async Task<TenantResolution> ResolveAsync(
        TenantSignals signals,
        Tenancy operation,
        ITenantDirectory directory,
        TenancyOptions options,
        Func<CancellationToken, Task<bool>> canSwitchTenants,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(signals);
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(canSwitchTenants);

        if (options.Mode == TenancyMode.SingleTenant)
        {
            return ResolveSingle(signals, operation, options);
        }

        // The format check comes before the permission check and any lookup.
        Guid? headerId = null;
        if (signals.Header is not null)
        {
            if (!Guid.TryParse(signals.Header, out var parsed))
            {
                return Fail(TenantError.InvalidHeader);
            }

            headerId = parsed;
        }

        var label = HostLabel(signals.HostName, options);
        return signals.IsTenantPrincipal
            ? await ResolveTenantPrincipalAsync(signals.TokenTenantId!.Value, headerId, label, operation, directory, cancellationToken).ConfigureAwait(false)
            : await ResolveOtherAsync(signals, headerId, label, operation, directory, options, canSwitchTenants, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The first label of <paramref name="host"/> when it is <c>label.baseDomain</c> and the label is not reserved, otherwise null.</summary>
    public static string? HostLabel(string? host, TenancyOptions options)
    {
        if (string.IsNullOrEmpty(options.BaseDomain) || string.IsNullOrEmpty(host))
        {
            return null;
        }

        var suffix = "." + options.BaseDomain.TrimStart('.');
        if (!host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var label = host[..^suffix.Length];
        return label.Length == 0 || label.Contains('.', StringComparison.Ordinal) || options.ReservedLabels.Contains(label)
            ? null
            : label.ToLowerInvariant();
    }

    // spec/tenancy.md section 2a: the header and the host name are ignored, whatever they say, and the built-in tenant is always active, so
    // TenantRequired, TenantNotFound, TenantMismatch and TenantSuspended cannot occur. A token that names another tenant is not this deployment's.
    private static TenantResolution ResolveSingle(TenantSignals signals, Tenancy operation, TenancyOptions options)
    {
        if (options.BuiltInTenantId is not { } builtIn || builtIn == Guid.Empty)
        {
            throw new InvalidOperationException("A single deployment needs TenancyOptions.BuiltInTenantId.");
        }

        if (signals.Authenticated && signals.TokenTenantId is { } claimed && claimed != builtIn)
        {
            return Fail(TenantError.Unauthenticated);
        }

        return operation == Tenancy.None
            ? new TenantResolution()
            : new TenantResolution { Tenant = new TenantInfo(builtIn, TenancyOptions.BuiltInTenantSlug, TenantStatus.Active, options.BuiltInTenantName) };
    }

    private static async Task<TenantResolution> ResolveTenantPrincipalAsync(Guid tokenTenant, Guid? headerId, string? label, Tenancy operation, ITenantDirectory directory, CancellationToken cancellationToken)
    {
        var tenant = await directory.FindByIdAsync(tokenTenant, cancellationToken).ConfigureAwait(false);
        if (tenant is null)
        {
            return Fail(TenantError.Unauthenticated);
        }

        // A tenant principal never learns whether another tenant exists: any other tenant named is a mismatch.
        if (headerId is not null && headerId != tokenTenant)
        {
            return Fail(TenantError.Mismatch);
        }

        if (label is not null)
        {
            var named = await directory.FindBySlugAsync(label, cancellationToken).ConfigureAwait(false);
            if (named is null || named.Id != tokenTenant)
            {
                return Fail(TenantError.Mismatch);
            }
        }

        return Finish(tenant, operation, canActInSuspended: false);
    }

    private static async Task<TenantResolution> ResolveOtherAsync(
        TenantSignals signals,
        Guid? headerId,
        string? label,
        Tenancy operation,
        ITenantDirectory directory,
        TenancyOptions options,
        Func<CancellationToken, Task<bool>> canSwitchTenants,
        CancellationToken cancellationToken)
    {
        var canActInSuspended = false;
        if (headerId is not null || label is not null || options.FixedTenant is not null)
        {
            if (signals.IsHostPrincipal)
            {
                // The permission is checked before any tenant is looked up, so the answer never depends on whether the tenant exists.
                if (!await canSwitchTenants(cancellationToken).ConfigureAwait(false))
                {
                    return Fail(TenantError.Forbidden);
                }

                canActInSuspended = true;
            }
        }

        TenantInfo? fromHeader = null;
        if (headerId is { } id)
        {
            fromHeader = await directory.FindByIdAsync(id, cancellationToken).ConfigureAwait(false);
            if (fromHeader is null)
            {
                return Fail(TenantError.NotFound);
            }
        }

        TenantInfo? fromHost = null;
        if (label is not null)
        {
            fromHost = await directory.FindBySlugAsync(label, cancellationToken).ConfigureAwait(false);
            if (fromHost is null)
            {
                return Fail(TenantError.NotFound);
            }
        }

        if (fromHeader is not null && fromHost is not null && fromHeader.Id != fromHost.Id)
        {
            return Fail(TenantError.Mismatch);
        }

        var tenant = fromHeader ?? fromHost;
        if (tenant is null && options.FixedTenant is { } fixedId)
        {
            tenant = await directory.FindByIdAsync(fixedId, cancellationToken).ConfigureAwait(false);
            if (tenant is null)
            {
                return Fail(TenantError.NotFound);
            }
        }

        if (tenant is null)
        {
            return operation == Tenancy.TenantScoped ? Fail(TenantError.Required) : new TenantResolution();
        }

        return Finish(tenant, operation, canActInSuspended);
    }

    private static TenantResolution Finish(TenantInfo tenant, Tenancy operation, bool canActInSuspended)
    {
        if (operation == Tenancy.None)
        {
            // Resolution ran and its errors applied; a none operation establishes no tenant, so it cannot touch tenant data.
            return new TenantResolution();
        }

        if (tenant.Status == TenantStatus.Suspended && !canActInSuspended)
        {
            return Fail(TenantError.Suspended);
        }

        return new TenantResolution { Tenant = tenant };
    }

    private static TenantResolution Fail(TenantError error) => new() { Error = error };
}
