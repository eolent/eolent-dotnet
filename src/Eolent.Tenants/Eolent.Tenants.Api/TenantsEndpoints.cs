using System;
using Microsoft.AspNetCore.Routing;

namespace Eolent.Tenants.Api;

/// <summary>
/// The operations of the module are those of its entities: each entity has its own <c>Map&lt;Entity&gt;Operations</c> in its own file, declared once with <c>EolentOperation</c> (the OpenAPI description and the
/// manifest <c>operations</c> are generated from these declarations; run the module's tests with <c>EOLENT_UPDATE_MANIFESTS=1</c> to rewrite <c>module.json</c>, then build and run them again to check).
/// </summary>
public static class TenantsEndpoints
{
    /// <summary>The module's manifest name.</summary>
    public const string Module = "tenants";

    /// <summary>Maps the operations of the module.</summary>
    public static IEndpointRouteBuilder MapEolentTenants(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapTenantOperations();
        return endpoints;
    }
}
