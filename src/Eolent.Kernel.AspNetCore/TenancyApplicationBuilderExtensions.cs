using System;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;

namespace Eolent.Kernel.AspNetCore;

/// <summary>Adds tenant resolution to the pipeline.</summary>
public static class TenancyApplicationBuilderExtensions
{
    private const string RoutingMarker = "__EndpointRouteBuilder";

    /// <summary>
    /// Adds <see cref="TenantResolutionMiddleware"/>. Call it after <c>UseRouting</c> and <c>UseAuthentication</c> and before
    /// <c>UseAuthorization</c>. The services come from <c>AddEolentTenancy</c> and an <c>ITenantDirectory</c> the host registers.
    /// </summary>
    public static IApplicationBuilder UseEolentTenancy(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // The marker below is the key UseRouting stores its route builder under in app.Properties (an ASP.NET Core implementation
        // detail; if a later version renames it, this check fails safe by rejecting a correct pipeline, and the test of this method says so).
        // UseRouting stores its route builder here. Before it has run no endpoint is selected yet, so the middleware would skip
        // resolution and the endpoint would later run with no tenant check: refuse that order at startup. A WebApplication adds
        // routing itself.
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
