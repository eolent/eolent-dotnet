using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Eolent.Identity.Application;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Manifests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Eolent.Identity.Api;

/// <summary>One mapping row in the report of the mapping.</summary>
public sealed record GroupMappingRowResponse(string Group, string Role, string Scope, int Holders, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TenantsWithoutRole, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? LastSeenAt);

/// <summary>A group that tokens carried and no row maps.</summary>
public sealed record UnmappedGroupResponse(string Name, long Tokens, DateTimeOffset LastSeenAt);

/// <summary>Tokens without the groups claim.</summary>
public sealed record TokensWithoutGroupsResponse(string Claim, long Count, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? LastSeenAt);

/// <summary>One row of the external source's mapping in the report.</summary>
public sealed record ExternalGrantRowResponse(string Resource, string Verb, string Scope, IReadOnlyList<string> Grants, long Answers, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? LastAllowedAt);

/// <summary>The report of the mapping (hub <c>spec/permissions.md</c> section 2, Checking the mapping): what tokens carried over the last 90 days. It never says what exists at the company.</summary>
public sealed record GroupMappingResponse(
    DateTimeOffset Since,
    int WindowDays,
    IReadOnlyList<GroupMappingRowResponse> Rows,
    IReadOnlyList<UnmappedGroupResponse> UnmappedGroups,
    bool UnmappedTruncated,
    TokensWithoutGroupsResponse TokensWithoutGroups,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ExternalGrantRowResponse>? ExternalGrants);

/// <summary>The host operation that reports what the mapping of groups, and of the external source's permissions, matched.</summary>
public static class GroupMappingEndpoints
{
    /// <summary>Maps the operation (called by <see cref="IdentityEndpoints.MapEolentIdentity"/>).</summary>
    internal static IEndpointRouteBuilder MapGroupMapping(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapGet("/api/v1/group-mapping", (Func<HttpContext, GroupMappingReportService, Task<IResult>>)GetAsync)
            .RequirePermission("Identity.GroupMapping.Read")
            .EolentOperation(IdentityEndpoints.Module, "identityGroupMappingGet", Tenancy.None, null, "What the mapping of groups to roles (and of the external source's permissions) matched over the last 90 days: when each mapped group was last carried by a token, the groups that tokens carried and no row maps, the tokens without the groups claim. It shows what tokens carried, never what exists at the company.")
            .Produces<GroupMappingResponse>(StatusCodes.Status200OK);
        return endpoints;
    }

    private static async Task<IResult> GetAsync(HttpContext context, GroupMappingReportService service)
    {
        var report = await service.GetAsync(context.RequestAborted).ConfigureAwait(false);
        return Results.Json(new GroupMappingResponse(
            report.Since,
            GroupMappingReport.WindowDays,
            [.. report.Rows.Select(static r => new GroupMappingRowResponse(r.Group, r.Role, r.Scope, r.Holders, r.TenantsWithoutRole, r.LastSeenAt))],
            [.. report.UnmappedGroups.Select(static g => new UnmappedGroupResponse(g.Name, g.Tokens, g.LastSeenAt))],
            report.UnmappedTruncated,
            new TokensWithoutGroupsResponse(report.TokensWithoutGroups.Claim, report.TokensWithoutGroups.Count, report.TokensWithoutGroups.LastSeenAt),
            report.ExternalGrants is null ? null : [.. report.ExternalGrants.Select(static e => new ExternalGrantRowResponse(e.Resource, e.Verb, e.Scope, e.Grants, e.Answers, e.LastAllowedAt))]));
    }
}
