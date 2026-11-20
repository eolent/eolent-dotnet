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

        // UseRouting stores its route builder here. Before it has run no endpoint is selected yet, so the middleware would skip
        // resolution and the endpoint would later run with no tenant check: refuse that order at startup. A WebApplication adds
        // routing itself.
        if (app is not IEndpointRouteBuilder && !app.Properties.ContainsKey(RoutingMarker))
        {
            throw new InvalidOperationException("UseEolentTenancy must be called after UseRouting (and UseAuthentication), so that the endpoint is known when the tenant is resolved.");
        }

        return app.UseMiddleware<TenantResolutionMiddleware>();
    }
}
