using System;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;

namespace Eolent.Kernel.AspNetCore;

/// <summary>Adds tenant resolution to the pipeline.</summary>
public static class TenancyApplicationBuilderExtensions
{
    internal const string RoutingMarker = "__EndpointRouteBuilder";

    /// <summary>
    /// Adds <see cref="TenantResolutionMiddleware"/>. Call it after <c>UseRouting</c> and <c>UseAuthentication</c> and before
    /// <c>UseAuthorization</c>. The services come from <c>AddEolentTenancy</c> and an <c>ITenantDirectory</c> the host registers.
    /// </summary>
    public static IApplicationBuilder UseEolentTenancy(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // UseRouting stores its route builder under RoutingMarker, an ASP.NET Core detail (a renamed key makes this check reject a correct
        // pipeline: fail safe). Before routing has run no endpoint is selected, so resolution would be skipped; refuse that order.
        // A WebApplication adds routing itself.
        if (app is not IEndpointRouteBuilder && !app.Properties.ContainsKey(RoutingMarker))
        {
            throw new InvalidOperationException("UseEolentTenancy must be called after UseRouting (and UseAuthentication), so that the endpoint is known when the tenant is resolved.");
        }

        // Tenant resolution needs the directory and the options; a host that forgot to register them fails at startup, not on the first request.
        if (app.ApplicationServices.GetService(typeof(Eolent.Kernel.Tenants.ITenantDirectory)) is null || app.ApplicationServices.GetService(typeof(Eolent.Kernel.Tenants.TenancyOptions)) is null)
        {
            throw new InvalidOperationException("UseEolentTenancy needs services.AddEolentTenancy() and an ITenantDirectory registration.");
        }

        return app.UseMiddleware<TenantResolutionMiddleware>();
    }
}
