using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Events;
using Eolent.Kernel.Tenants;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Eolent.Kernel.AspNetCore;

/// <summary>The claims of an Eolent access token that this integration reads. The token issuer (D11a, the identity module D14) writes them.</summary>
public static class EolentClaims
{
    /// <summary>The principal id: a user, an agent or a host operator (a UUID).</summary>
    public const string Subject = "sub";

    /// <summary>The tenant a tenant principal is bound to (a UUID). Absent for a host principal.</summary>
    public const string Tenant = "tenant_id";

    /// <summary>The kind of principal: <c>agent</c> for an AI agent; absent or any other value for a person.</summary>
    public const string PrincipalType = "principal_type";

    /// <summary>For an agent, the user it acts for (a UUID).</summary>
    public const string OnBehalfOf = "on_behalf_of";
}

/// <summary>The endpoint requires an authenticated caller and nothing else (for example <c>GET /api/v1/me/access</c>). A missing or invalid token is <c>401 Eolent.Unauthenticated</c>.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
public sealed class AuthenticatedAttribute : Attribute
{
}

/// <summary>Declares the permission an operation needs (<c>x-eolent-permission</c>). It must be declared by an installed module.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
public sealed class RequirePermissionAttribute : Attribute
{
    /// <summary>Creates the attribute.</summary>
    public RequirePermissionAttribute(string permission)
    {
        ArgumentException.ThrowIfNullOrEmpty(permission);
        Permission = permission;
    }

    /// <summary>The permission name.</summary>
    public string Permission { get; }
}

/// <summary>Declares the boolean feature that must be on for the tenant (<c>x-eolent-feature</c>). Only for tenant-scoped operations.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
public sealed class RequireFeatureAttribute : Attribute
{
    /// <summary>Creates the attribute.</summary>
    public RequireFeatureAttribute(string feature)
    {
        ArgumentException.ThrowIfNullOrEmpty(feature);
        Feature = feature;
    }

    /// <summary>The feature name.</summary>
    public string Feature { get; }
}

/// <summary>Reads the <see cref="Caller"/> from an access token.</summary>
public static class ClaimsCaller
{
    /// <summary>
    /// The caller of an authenticated principal: an agent when <c>principal_type</c> is <c>agent</c> (with <c>on_behalf_of</c>), a user when the token has
    /// <c>tenant_id</c>, a host principal otherwise. Returns null for an unauthenticated principal or a token whose ids are not UUIDs. The tenant of a host principal
    /// is the one tenant resolution established, passed as <paramref name="resolvedTenant"/>.
    /// </summary>
    public static Caller? From(ClaimsPrincipal user, Guid? resolvedTenant) => From(user, resolvedTenant, null);

    /// <summary>
    /// The caller, read with the deployment's tenancy mode. In a single deployment (spec/tenancy.md section 2a) there are no host principals: a token without
    /// <c>tenant_id</c> is a user (or an agent) of the built-in tenant, and a token whose <c>tenant_id</c> names another tenant has no caller (401). In a multi
    /// deployment, or with no <paramref name="tenancy"/>, it is <see cref="From(ClaimsPrincipal, Guid?)"/>.
    /// </summary>
    public static Caller? From(ClaimsPrincipal user, Guid? resolvedTenant, TenancyOptions? tenancy)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (user.Identity?.IsAuthenticated != true || !Guid.TryParse(user.FindFirst(EolentClaims.Subject)?.Value, out var id))
        {
            return null;
        }

        // A claim that is present but is not a UUID fails closed (no caller, 401). It must never fall through to a lower-privilege reading of the token:
        // a user token with a broken tenant claim would otherwise be taken for a host principal.
        Guid? tenantClaim = null;
        if (user.FindFirst(EolentClaims.Tenant)?.Value is { } tenantText)
        {
            if (!Guid.TryParse(tenantText, out var tenant))
            {
                return null;
            }

            tenantClaim = tenant;
        }

        // Keep this in step with TenantResolutionMiddleware: there, a token naming another tenant is ignored (served as anonymous) on an operation that needs no caller,
        // which is safe only because it gives no caller here. A change to one of the two must be made in the other.
        if (tenancy is { Mode: TenancyMode.SingleTenant, BuiltInTenantId: { } builtIn })
        {
            if (tenantClaim is { } named && named != builtIn)
            {
                return null;
            }

            tenantClaim = builtIn;
        }

        if (user.FindFirst(EolentClaims.PrincipalType)?.Value == "agent")
        {
            return tenantClaim is { } agentTenant && Guid.TryParse(user.FindFirst(EolentClaims.OnBehalfOf)?.Value, out var onBehalfOf)
                ? new Caller(PrincipalKind.Agent, id, agentTenant, onBehalfOf)
                : null;
        }

        return tenantClaim is { } userTenant ? new Caller(PrincipalKind.User, id, userTenant) : new Caller(PrincipalKind.Host, id, resolvedTenant);
    }
}

/// <summary>Reads the caller of a request with the deployment's tenancy mode.</summary>
internal static class RequestCaller
{
    public static Caller? Of(HttpContext context, Guid? resolvedTenant)
        => ClaimsCaller.From(context.User, resolvedTenant, context.RequestServices.GetService<TenancyOptions>());
}

/// <summary>The tenant switch policy backed by the permission system: a host principal may act within a tenant when it holds <c>Tenants.Tenants.Switch</c>.</summary>
public sealed class PermissionTenantSwitchPolicy : ITenantSwitchPolicy
{
    /// <summary>The permission, declared by the tenants module (spec/permissions.md section 5).</summary>
    public const string Permission = "Tenants.Tenants.Switch";

    private readonly IPermissionChecker _checker;
    private readonly IPermissionCatalog _catalog;

    /// <summary>Creates the policy.</summary>
    public PermissionTenantSwitchPolicy(IPermissionChecker checker, IPermissionCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(checker);
        ArgumentNullException.ThrowIfNull(catalog);
        _checker = checker;
        _catalog = catalog;
    }

    /// <inheritdoc />
    public async Task<bool> CanSwitchTenantsAsync(ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        var caller = ClaimsCaller.From(principal, null);

        // Without the tenants module the permission does not exist and nobody may switch; a tenant principal never may.
        if (caller is not { Kind: PrincipalKind.Host } || _catalog.FindPermission(Permission) is null)
        {
            return false;
        }

        return await _checker.HasAsync(caller, Permission, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// The first stage of the checks of an operation (spec/permissions.md section 1): an operation that needs a caller (it requires a permission or a feature, or is
/// marked <see cref="AuthenticatedAttribute"/>) is answered <c>401 Eolent.Unauthenticated</c> when there is none, before tenant resolution runs. Place it
/// before <c>UseEolentTenancy</c>.
/// </summary>
public sealed class AuthenticationCheckMiddleware
{
    private readonly RequestDelegate _next;

    /// <summary>Creates the middleware.</summary>
    public AuthenticationCheckMiddleware(RequestDelegate next)
    {
        ArgumentNullException.ThrowIfNull(next);
        _next = next;
    }

    /// <summary>Answers 401 for an operation that needs a caller when there is none, otherwise calls the rest of the pipeline.</summary>
    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var metadata = context.GetEndpoint()?.Metadata;
        var needsCaller = metadata?.GetMetadata<AuthenticatedAttribute>() is not null
            || metadata?.GetMetadata<RequirePermissionAttribute>() is not null
            || metadata?.GetMetadata<RequireFeatureAttribute>() is not null;
        if (needsCaller && RequestCaller.Of(context, null) is null)
        {
            throw EolentException.Unauthenticated();
        }

        await _next(context).ConfigureAwait(false);
    }
}

/// <summary>
/// Enforces the checks of an operation in the order of spec/permissions.md section 1: authentication (401), then, after tenant resolution, the permission
/// (403 <c>Eolent.Forbidden</c>), then the feature (403 <c>Eolent.FeatureDisabled</c>). Place it after <c>UseEolentTenancy</c>.
/// </summary>
public sealed partial class AuthorizationMiddleware
{
    internal const string AuthorizationDoneKey = "Eolent.AuthorizationDone";

    private readonly RequestDelegate _next;

    /// <summary>Creates the middleware.</summary>
    public AuthorizationMiddleware(RequestDelegate next)
    {
        ArgumentNullException.ThrowIfNull(next);
        _next = next;
    }

    // The record access scope of the caller (spec/record-access.md): who the caller is, its departments and the ReadAll and WriteAll it holds. Without owned entities nothing is resolved;
    // a caller that is nobody gets no scope, so the filter lets no owned row through. A host principal outside a tenant has none either.
    // The scope is resolved here and set by the caller: a value set in an async method is lost when it returns (an AsyncLocal flows down, never back up).
    private static async Task<Eolent.Kernel.RecordAccess.RecordScope?> ResolveRecordScopeAsync(IServiceProvider services, Caller? caller, Guid? tenant, CancellationToken cancellationToken)
    {
        if (caller is null || tenant is null || services.GetService<Eolent.Kernel.RecordAccess.IRecordScopeResolver>() is not { AnyOwnedEntity: true } resolver)
        {
            return null;
        }

        try
        {
            return await resolver.ResolveAsync(caller, cancellationToken).ConfigureAwait(false);
        }
        catch (Eolent.Kernel.Errors.EolentUnavailableException unavailable)
        {
            // A source of the caller's grants did not answer. Only an owned entity needs the scope: it fails with 503 when the filter reads it, while an operation that touches none (an Everyone permission) is served.
            return Eolent.Kernel.RecordAccess.RecordScope.Unresolved(unavailable);
        }
    }

    // Getting the recorder can fail (a dependency that cannot be built) as well as running it; neither may turn the refusal into another response.
    private static async Task RecordDeniedAsync(IServiceProvider services, DeniedAttempt attempt)
    {
        try
        {
            if (services.GetService<IDeniedAuditRecorder>() is { } recorder)
            {
                await recorder.RecordAsync(attempt, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (services.GetService<ILoggerFactory>()?.CreateLogger("Eolent.Authorization") is { } logger)
            {
                LogRecorderFailed(logger, exception, attempt.OperationId ?? attempt.Path);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The audit entry of a denied attempt on {Operation} could not be recorded")]
    private static partial void LogRecorderFailed(ILogger logger, Exception exception, string operation);

    private static IReadOnlyCollection<string> Confirmations(HttpContext context) => AmbientConfirmation.Parse(context.Request.Headers[AmbientConfirmation.Header]);

    /// <summary>Checks the endpoint's requirements, then calls the rest of the pipeline.</summary>
    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var metadata = context.GetEndpoint()?.Metadata;
        var permission = metadata?.GetMetadata<RequirePermissionAttribute>()?.Permission;
        var feature = metadata?.GetMetadata<RequireFeatureAttribute>()?.Feature;
        var authenticated = metadata?.GetMetadata<AuthenticatedAttribute>() is not null;
        var services = context.RequestServices;
        var resolvedTenant = services.GetService<ITenantContext>()?.CurrentTenantId;
        var caller = RequestCaller.Of(context, resolvedTenant);
        var operation = context.GetEndpoint()?.Metadata.GetMetadata<EndpointNameMetadata>()?.EndpointName;
        if (permission is null && feature is null && !authenticated)
        {
            // No requirement, but the endpoint code may still ask who is calling.
            using (AmbientCaller.Use(caller))
            using (AmbientEventContext.Use(CallerEvents.ContextOf(caller, resolvedTenant)))
            using (AmbientAuditOperation.Use(operation))
            using (AmbientConfirmation.Use(Confirmations(context)))
            using (Eolent.Kernel.RecordAccess.AmbientRecordScope.Use(await ResolveRecordScopeAsync(services, caller, resolvedTenant, context.RequestAborted).ConfigureAwait(false)))
            {
                await _next(context).ConfigureAwait(false);
            }

            return;
        }

        if (caller is null)
        {
            throw EolentException.Unauthenticated();
        }

        context.Items[typeof(Caller)] = caller;

        try
        {
            if (permission is not null)
            {
                if (caller.TenantId is null && caller.Kind != PrincipalKind.Host)
                {
                    throw new InvalidOperationException($"The operation requires the permission \"{permission}\" of a tenant principal but no tenant is resolved: mark it tenantScoped, or require a host permission.");
                }

                var checker = services.GetRequiredService<IPermissionChecker>();
                await checker.RequireAsync(caller, permission, context.RequestAborted).ConfigureAwait(false);
                foreach (var also in metadata!.GetOrderedMetadata<AlsoRequiresPermissionAttribute>())
                {
                    await checker.RequireAsync(caller, also.Permission, context.RequestAborted).ConfigureAwait(false);
                }
            }

            if (feature is not null)
            {
                // Features are evaluated for the resolved tenant: a feature gate on an operation with no tenant is a defect of the operation.
                var tenant = resolvedTenant ?? throw new InvalidOperationException($"The operation is gated by the feature \"{feature}\" but has no tenant: x-eolent-feature belongs on tenantScoped operations only.");
                await services.GetRequiredService<IFeatureChecker>().RequireEnabledAsync(tenant, feature, context.RequestAborted).ConfigureAwait(false);
            }
        }
        catch (EolentException refusal) when (refusal.Code is "Eolent.Forbidden" or "Eolent.FeatureDisabled")
        {
            // The attempt is audited (spec/audit.md section 1), best effort: the recorder never throws, and the response is the refusal as it is without auditing.
            await RecordDeniedAsync(services, new DeniedAttempt(caller, resolvedTenant, operation, context.Request.Method, context.Request.Path.Value ?? string.Empty)).ConfigureAwait(false);
            throw;
        }

        // The proof, for the endpoint filter, that the permission and feature checks above ran and passed for this request.
        context.Items[AuthorizationDoneKey] = true;

        // The caller is current for the rest of the request, like the tenant: handlers, the unit of work and the audit read it through ICallerAccessor.
        using (AmbientCaller.Use(caller))
        using (AmbientEventContext.Use(CallerEvents.ContextOf(caller, resolvedTenant)))
        using (AmbientAuditOperation.Use(operation))
        using (AmbientConfirmation.Use(Confirmations(context)))
        using (Eolent.Kernel.RecordAccess.AmbientRecordScope.Use(await ResolveRecordScopeAsync(services, caller, resolvedTenant, context.RequestAborted).ConfigureAwait(false)))
        {
            try
            {
                await _next(context).ConfigureAwait(false);
            }
            catch (EolentPermissionNotHeldException)
            {
                // A grant or an assignment that asked for more than the caller holds is an attempt at privilege escalation: audited like a refused permission
                // (spec/audit.md section 1, proposed with ADR 0011). The handler refused before it changed anything, and the recorder never throws.
                await RecordDeniedAsync(services, new DeniedAttempt(caller, resolvedTenant, operation, context.Request.Method, context.Request.Path.Value ?? string.Empty)).ConfigureAwait(false);
                throw;
            }
        }
    }
}

// A second permission that an operation needs next to the one it is described with (an import: the import and the create permission). Checked only together with RequirePermission.
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true)]
internal sealed class AlsoRequiresPermissionAttribute(string permission) : Attribute
{
    public string Permission { get; } = permission;
}

/// <summary>
/// Declares what an operation needs and makes the requirement <b>fail closed</b>. <c>RequirePermission</c> and <c>RequireFeature</c> add the metadata and an endpoint
/// filter that runs before the handler and refuses (500, the handler is not called) when the authorization middleware did not run for the request, so a host that
/// forgets <c>UseEolentAuthorization</c> (or the whole security pipeline) never serves an unprotected operation. The attributes alone are metadata and enforce nothing.
/// </summary>
public static class EndpointRequirementExtensions
{
    /// <summary>The operation needs <paramref name="permission"/> (<c>x-eolent-permission</c>).</summary>
    public static TBuilder RequirePermission<TBuilder>(this TBuilder builder, string permission)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.WithMetadata(new RequirePermissionAttribute(permission));
        return builder.AddEndpointFilter(RequireAuthorizationRan);
    }

    /// <summary>The operation needs <paramref name="permission"/> as well as the one of <see cref="RequirePermission"/>, which it is described with.</summary>
    public static TBuilder AlsoRequirePermission<TBuilder>(this TBuilder builder, string permission)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithMetadata(new AlsoRequiresPermissionAttribute(permission));
    }

    /// <summary>The operation needs the boolean feature <paramref name="feature"/> to be on for the tenant (<c>x-eolent-feature</c>); tenant-scoped operations only.</summary>
    public static TBuilder RequireFeature<TBuilder>(this TBuilder builder, string feature)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.WithMetadata(new RequireFeatureAttribute(feature));

        // Checked when the endpoint is built, with its final metadata: a feature gate needs a tenant, so the operation must not be tenancy none (spec/permissions.md section 3).
        builder.Finally(endpoint =>
        {
            if (endpoint.Metadata.OfType<EolentTenancyAttribute>().LastOrDefault()?.Tenancy == Kernel.Manifests.Tenancy.None)
            {
                throw new InvalidOperationException($"The operation {endpoint.DisplayName} is gated by the feature \"{feature}\" but is tenancy none: x-eolent-feature belongs on tenantScoped operations only.");
            }
        });
        return builder.AddEndpointFilter(RequireAuthorizationRan);
    }

    /// <summary>The operation needs an authenticated caller and nothing else.</summary>
    public static TBuilder RequireAuthenticatedCaller<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.WithMetadata(new AuthenticatedAttribute());

        // Fails closed on its own terms: it checks the token itself, so the operation is never served to an anonymous caller even when the host forgot the
        // authentication check and authorization middleware.
        return builder.AddEndpointFilter((context, next) => RequestCaller.Of(context.HttpContext, null) is null
            ? throw EolentException.Unauthenticated()
            : next(context));
    }

    private static ValueTask<object?> RequireAuthorizationRan(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        if (context.HttpContext.Items.TryGetValue(AuthorizationMiddleware.AuthorizationDoneKey, out var done) && done is true)
        {
            return next(context);
        }

        // Nothing has been checked: refuse instead of serving the operation. This is a defect of the host's pipeline, answered as an unexpected failure and logged.
        throw new InvalidOperationException("The operation requires a permission or a feature but the authorization middleware did not run: add app.UseEolentAuthenticationCheck(), app.UseEolentTenancy() and app.UseEolentAuthorization() between routing and the endpoints.");
    }
}

/// <summary>Adds authorization to the pipeline and the access endpoint to the routes.</summary>
public static class AuthorizationExtensions
{
    /// <summary>
    /// Adds <see cref="AuthenticationCheckMiddleware"/>: the 401 for an operation that needs a caller. Call it after <c>UseAuthentication</c> and before
    /// <c>UseEolentTenancy</c>, because authentication is checked before the tenant is resolved.
    /// </summary>
    public static IApplicationBuilder UseEolentAuthenticationCheck(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.UseMiddleware<AuthenticationCheckMiddleware>();
    }

    /// <summary>
    /// Adds <see cref="AuthorizationMiddleware"/>. Call it after <c>UseEolentTenancy</c>. Needs <c>AddEolentAuthorization</c> and an <see cref="IGrantStore"/>.
    /// </summary>
    public static IApplicationBuilder UseEolentAuthorization(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        TenancyApplicationBuilderExtensions.RefuseLoadProgram(app);
        // Check registrations without resolving them: the stores are usually scoped, which the root provider cannot resolve.
        var registered = app.ApplicationServices.GetService<IServiceProviderIsService>()
            ?? throw new InvalidOperationException("The service provider cannot tell which services are registered.");
        if (!registered.IsService(typeof(AuthorizationOptions)))
        {
            throw new InvalidOperationException("UseEolentAuthorization needs services.AddEolent(...) and services.AddEolentAuthorization().");
        }

        if (!registered.IsService(typeof(IGrantStore)) || !registered.IsService(typeof(IFeatureOverrideStore)))
        {
            throw new InvalidOperationException("UseEolentAuthorization needs an IGrantStore and an IFeatureOverrideStore: the identity module and the settings and features module supply them, or register the in-memory ones for tests and development.");
        }

        return app.UseMiddleware<AuthorizationMiddleware>();
    }

    /// <summary>
    /// Maps <c>GET /api/v1/me/access</c> (operationId <c>identityMeAccessGet</c>, spec/permissions.md section 4): the caller's tenant (and its display name, when the tenant directory knows one), its own user id when it has a user record, every permission it holds (the
    /// tenant administrator's computed set included), sorted, and the value of every feature. Tenant-scoped, authenticated, no permission, never cached.
    /// The identity module (D14) takes the endpoint over.
    /// </summary>
    public static IEndpointConventionBuilder MapEolentAccess(this IEndpointRouteBuilder endpoints, string module = "identity")
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentException.ThrowIfNullOrEmpty(module);
        return endpoints.MapGet("/api/v1/me/access", async (HttpContext context) =>
        {
            var services = context.RequestServices;
            var tenant = services.GetRequiredService<ITenantContext>().RequireTenantId();

            // Read from the token again instead of relying on the authorization middleware having run: the endpoint answers or fails on its own terms.
            var caller = RequestCaller.Of(context, tenant) ?? throw EolentException.Unauthenticated();
            var checker = services.GetRequiredService<IPermissionChecker>();
            var permissions = checker.Usable(caller, await checker.GetEffectivePermissionsAsync(caller, context.RequestAborted).ConfigureAwait(false));
            var features = await services.GetRequiredService<IFeatureChecker>().GetAllAsync(tenant, context.RequestAborted).ConfigureAwait(false);
            context.Response.Headers.CacheControl = "private, no-store";

            // The tenant's display name, when the directory knows one (optional in the response: spec/permissions.md section 4).
            var directory = services.GetService<ITenantDirectory>();
            var name = directory is null ? null : (await directory.FindByIdAsync(tenant, context.RequestAborted).ConfigureAwait(false))?.Name;
            var body = new Dictionary<string, object?> { ["tenantId"] = tenant };
            if (!string.IsNullOrEmpty(name))
            {
                body["tenantName"] = name;
            }

            // The deployment's mode, so that one web build hides tenant pickers and host screens in a single deployment (spec/permissions.md section 4).
            body["tenancy"] = TenancyModes.Name(services.GetService<TenancyOptions>()?.Mode ?? TenancyMode.MultiTenant);

            // The caller's own user record, the id ownerUserId carries on the rows it creates; left out when the caller has none in the tenant (a host principal).
            if (Eolent.Kernel.RecordAccess.RecordScopeResolver.UserOf(caller) is { } userId)
            {
                body["userId"] = userId;
            }

            body["permissions"] = permissions.Order(StringComparer.Ordinal).ToArray();
            body["features"] = features;
            return Results.Json(body, statusCode: StatusCodes.Status200OK);
        }).RequireAuthenticatedCaller().EolentOperation(module, Kernel.Manifests.ManifestNaming.CamelModule(module) + "MeAccessGet", Kernel.Manifests.Tenancy.TenantScoped, summary: "What the current caller may do in the current tenant: the permissions and the features.");
    }

    /// <summary>Registers <see cref="PermissionTenantSwitchPolicy"/> as the tenant switch policy, replacing the default that lets nobody switch.</summary>
    public static IServiceCollection AddEolentPermissionTenantSwitch(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<ITenantSwitchPolicy, PermissionTenantSwitchPolicy>();
        return services;
    }
}
