using System;
using System.Threading.Tasks;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Tenants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.AspNetCore;

/// <summary>
/// Resolves the tenant of each request (spec/tenancy.md) and makes it the current tenant for the rest of the request. A request
/// that cannot be resolved is answered here with the error of the contract and never reaches the endpoint. Place it after
/// authentication and routing and before authorization: <c>UseRouting(); UseAuthentication(); UseEolentTenancy();</c>.
/// </summary>
public sealed class TenantResolutionMiddleware
{
    /// <summary>The claim that carries the tenant id in an access token.</summary>
    public const string TenantClaim = "tenant_id";

    private readonly RequestDelegate _next;

    /// <summary>Creates the middleware.</summary>
    public TenantResolutionMiddleware(RequestDelegate next)
    {
        ArgumentNullException.ThrowIfNull(next);
        _next = next;
    }

    /// <summary>Resolves the tenant, then calls the rest of the pipeline inside the tenant context.</summary>
    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        // No endpoint matched (a 404 or 405 is coming): nothing tenant-scoped can run, so there is nothing to resolve.
        var endpoint = context.GetEndpoint();
        if (endpoint is null)
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var services = context.RequestServices;
        var operation = endpoint.Metadata.GetMetadata<EolentTenancyAttribute>()?.Tenancy ?? Tenancy.TenantScoped;
        var user = context.User;
        var authenticated = user.Identity?.IsAuthenticated == true;

        Guid? tokenTenant = null;
        var claim = authenticated ? user.FindFirst(TenantClaim)?.Value : null;
        if (claim is not null)
        {
            if (!Guid.TryParse(claim, out var parsed))
            {
                // A token that names no valid tenant id is not a token this deployment issued.
                await ProblemWriter.WriteAsync(context, TenantError.Unauthenticated).ConfigureAwait(false);
                return;
            }

            tokenTenant = parsed;
        }

        // Several values join with a comma, which is not a tenant id, so the contract's validation error applies.
        var header = context.Request.Headers.TryGetValue(TenantResolver.HeaderName, out var values) ? values.ToString() : null;
        var signals = new TenantSignals(authenticated, tokenTenant, header, context.Request.Host.Host);
        // No ITenantSwitchPolicy registered means nobody may switch tenants: this is the one place that decides the default.
        var policy = services.GetService<ITenantSwitchPolicy>();
        var resolution = await TenantResolver.ResolveAsync(
            signals,
            operation,
            services.GetRequiredService<ITenantDirectory>(),
            services.GetRequiredService<TenancyOptions>(),
            () => policy?.CanSwitchTenants(user) ?? false,
            context.RequestAborted).ConfigureAwait(false);

        if (resolution.Error is { } error)
        {
            await ProblemWriter.WriteAsync(context, error).ConfigureAwait(false);
            return;
        }

        // A none operation gets no tenant at all, so it cannot reach tenant-scoped data even by mistake.
        using (AmbientTenantContext.Use(resolution.Tenant?.Id))
        {
            await _next(context).ConfigureAwait(false);
        }
    }
}
