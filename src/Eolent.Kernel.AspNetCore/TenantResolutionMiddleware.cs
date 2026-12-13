using System;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Tenants;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Eolent.Kernel.AspNetCore;

/// <summary>
/// Resolves the tenant of each request (spec/tenancy.md) and makes it the current tenant for the rest of the request. A request
/// that cannot be resolved is answered here with the error of the contract and never reaches the endpoint. Place it after
/// authentication and routing and before authorization: <c>UseRouting(); UseAuthentication(); UseEolentTenancy();</c>.
/// </summary>
public sealed partial class TenantResolutionMiddleware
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

    /// <summary>The <see cref="HttpContext.Items"/> key under which the resolved tenant id (or null) is kept for the rest of the request, including error responses written after the tenant context ended.</summary>
    internal const string ResolvedTenantItem = "Eolent.ResolvedTenantId";

    /// <summary>Resolves the tenant, then calls the rest of the pipeline inside the tenant context.</summary>
    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        // No endpoint matched (a 404 or 405 is coming): nothing tenant-scoped can run, so there is nothing to resolve.
        var endpoint = context.GetEndpoint();
        // Routing's own answers for a wrong method ("405 HTTP Method Not Supported") are not operations of a module: they say 405 whatever the tenant.
        if (endpoint is null || endpoint.DisplayName is { } name && name.StartsWith("405 ", StringComparison.Ordinal))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var services = context.RequestServices;
        var tenancy = services.GetRequiredService<TenancyOptions>();

        // A single deployment has no host principals, so a host-only operation does not exist there (spec/tenancy.md section 2a): not served, whoever calls.
        if (tenancy.Mode == TenancyMode.SingleTenant && HostOnlyOperations.IsHostOnly(endpoint.Metadata, services.GetService<Eolent.Kernel.Authorization.IPermissionCatalog>()))
        {
            await ProblemResponder.WriteAsync(context, new ProblemSpec("Eolent.NotFound", StatusCodes.Status404NotFound)).ConfigureAwait(false);
            return;
        }

        var operation = endpoint.Metadata.GetMetadata<EolentTenancyAttribute>()?.Tenancy ?? Tenancy.TenantScoped;
        var user = context.User;
        var authenticated = user.Identity?.IsAuthenticated == true;

        // A single deployment: on an operation that needs no caller, a token naming another tenant is ignored and the request is served as an anonymous one;
        // only the tenant check is skipped (spec/tenancy.md section 2a). An operation that needs a caller still answers 401 from the resolver.
        if (authenticated && tenancy is { Mode: TenancyMode.SingleTenant, BuiltInTenantId: { } builtInTenant }
            && Guid.TryParse(user.FindFirst(TenantClaim)?.Value, out var namedTenant) && namedTenant != builtInTenant
            && endpoint.Metadata.GetMetadata<AuthenticatedAttribute>() is null
            && endpoint.Metadata.GetMetadata<RequirePermissionAttribute>() is null
            && endpoint.Metadata.GetMetadata<RequireFeatureAttribute>() is null)
        {
            user = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity());
            authenticated = false;
        }

        Guid? tokenTenant = null;
        var claim = authenticated ? user.FindFirst(TenantClaim)?.Value : null;
        if (claim is not null)
        {
            if (!Guid.TryParse(claim, out var parsed))
            {
                // A token that names no valid tenant id is not a token this deployment issued.
                await ProblemResponder.WriteAsync(context, ProblemOf(TenantError.Unauthenticated)).ConfigureAwait(false);
                return;
            }

            tokenTenant = parsed;
        }

        // Several values join with a comma, which is not a tenant id, so the contract's validation error applies.
        var header = context.Request.Headers.TryGetValue(TenantResolver.HeaderName, out var values) ? values.ToString() : null;
        var signals = new TenantSignals(authenticated, tokenTenant, header, context.Request.Host.Host, tenancy.Mode);
        // No ITenantSwitchPolicy registered means nobody may switch tenants: this is the one place that decides the default.
        var policy = services.GetService<ITenantSwitchPolicy>();
        var resolution = await TenantResolver.ResolveAsync(
            signals,
            operation,
            services.GetRequiredService<ITenantDirectory>(),
            tenancy,
            token => policy is null ? Task.FromResult(false) : policy.CanSwitchTenantsAsync(user, token),
            context.RequestAborted).ConfigureAwait(false);

        var operationId = endpoint.Metadata.GetMetadata<EndpointNameMetadata>()?.EndpointName;
        if (resolution.Error is { } error)
        {
            if (error == TenantError.Forbidden && signals.IsHostPrincipal && ClaimsCaller.From(user, null) is { } refused)
            {
                // The refusal is answered first and the tenant is looked up after, so the response is the same whether or not the named tenant exists (spec/audit.md section 1).
                var named = new NamedTenant(Guid.TryParse(signals.Header, out var headerId) ? headerId : null, TenantResolver.HostLabel(signals.HostName, services.GetRequiredService<TenancyOptions>()));
                // After the response the request's scope may be gone: the entry is recorded from a scope of its own.
                var scopes = services.GetRequiredService<IServiceScopeFactory>();
                var logger = services.GetService<ILoggerFactory>()?.CreateLogger("Eolent.Tenancy");
                context.Response.OnCompleted(async () =>
                {
                    // Best effort all the way: building the scope or the auditor can fail as well as writing, and nothing may escape after the response has been sent.
                    try
                    {
                        var scope = scopes.CreateAsyncScope();
                        await using (scope.ConfigureAwait(false))
                        {
                            if (scope.ServiceProvider.GetService<ITenantSwitchAuditor>() is { } own)
                            {
                                await own.RecordRefusedAsync(refused, named, operationId, CancellationToken.None).ConfigureAwait(false);
                            }
                        }
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        if (logger is not null)
                        {
                            LogRefusalNotRecorded(logger, exception);
                        }
                    }
                });
            }

            await ProblemResponder.WriteAsync(context, ProblemOf(error)).ConfigureAwait(false);
            return;
        }

        // A host principal acting within a tenant: recorded before anything else is done, and the request fails if it cannot be (spec/audit.md section 1).
        if (signals.IsHostPrincipal && resolution.Tenant is { } switched && ClaimsCaller.From(user, switched.Id) is { } host)
        {
            try
            {
                // No auditor registered is a failure, not a pass: startup refuses it, and this is the last guard.
                var required = services.GetService<ITenantSwitchAuditor>() ?? throw new InvalidOperationException("A host principal switched tenants but no ITenantSwitchAuditor is registered.");
                await required.RecordAcceptedAsync(host, switched.Id, operationId, context.RequestAborted).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
            {
                if (services.GetService<ILoggerFactory>()?.CreateLogger("Eolent.Tenancy") is { } logger)
                {
                    LogSwitchNotRecorded(logger, exception);
                }

                await ProblemResponder.WriteAsync(context, new ProblemSpec("Eolent.Unavailable", StatusCodes.Status503ServiceUnavailable)).ConfigureAwait(false);
                return;
            }
        }

        // The ambient tenant context ends with this call, but an error that surfaces in the outer problem-details middleware still has to be localized for the tenant.
        context.Items[ResolvedTenantItem] = resolution.Tenant?.Id;

        // A none operation gets no tenant at all, so it cannot reach tenant-scoped data even by mistake.
        using (AmbientTenantContext.Use(resolution.Tenant?.Id))
        {
            await _next(context).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The audit entry of a refused tenant switch could not be recorded")]
    private static partial void LogRefusalNotRecorded(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "The tenant switch of a host principal could not be recorded; the request is refused")]
    private static partial void LogSwitchNotRecorded(ILogger logger, Exception exception);

    private static ProblemSpec ProblemOf(TenantError error)
        => new(error.Code, error.Status, null, error.Parameter is null ? null : [ValidationItem.InvalidParameter(error.Parameter)]);
}
