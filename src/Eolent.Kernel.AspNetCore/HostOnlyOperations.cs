using System;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Manifests;
using Microsoft.AspNetCore.Http;

namespace Eolent.Kernel.AspNetCore;

/// <summary>
/// Host-only operations: <c>x-eolent-tenancy</c> <c>none</c> and a required permission that is a host permission (spec/tenancy.md section 3). A single
/// deployment has no host principals (section 2a), so nobody could pass them there: such an operation is not served (<c>404 Eolent.NotFound</c>) and is
/// left out of the OpenAPI description. Its endpoint stays mapped, so a module's manifest still matches the operations its code declares.
/// </summary>
public static class HostOnlyOperations
{
    /// <summary>Whether the endpoint with this metadata is a host-only operation, judged by the permission scopes the installed manifests declare.</summary>
    public static bool IsHostOnly(EndpointMetadataCollection metadata, IPermissionCatalog? catalog)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        var tenancy = metadata.GetMetadata<EolentTenancyAttribute>()?.Tenancy ?? Tenancy.TenantScoped;
        return tenancy == Tenancy.None
            && metadata.GetMetadata<RequirePermissionAttribute>()?.Permission is { } permission
            && catalog?.FindPermission(permission) is { Scope: PermissionScope.Host };
    }
}
