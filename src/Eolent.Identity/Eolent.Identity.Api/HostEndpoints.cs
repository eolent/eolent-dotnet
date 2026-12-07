using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Eolent.Identity.Application;
using Eolent.Identity.Domain;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Manifests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Eolent.Identity.Api;

/// <summary>A host operator as the API shows it.</summary>
public sealed record HostOperatorResponse(Guid Id, string Issuer, string Subject, string? DisplayName, string Status, IReadOnlyList<Guid> RoleIds, DateTimeOffset? LastSeenAt, string Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary>A host role as the API shows it: its permissions are the stored grants, and for the administrator role every host permission of the installed modules.</summary>
public sealed record HostRoleResponse(Guid Id, string Name, string? Description, bool IsAdministrator, IReadOnlyList<string> Permissions, string Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary>The envelope of a list of host operators.</summary>
public sealed record HostOperatorListResponse(IReadOnlyList<HostOperatorResponse> Items, string? NextCursor);

/// <summary>The envelope of a list of host roles.</summary>
public sealed record HostRoleListResponse(IReadOnlyList<HostRoleResponse> Items, string? NextCursor);

/// <summary>The operations of the host side of the identity module: operators, roles, and the invitation of a tenant's administrator. All need a host permission and no tenant.</summary>
public static class HostEndpoints
{
    private const string Module = IdentityEndpoints.Module;
    private const string OperatorCursor = "identity-host-operators";
    private const string RoleCursor = "identity-host-roles";

    private static readonly ListQuerySpec ListSpec = new()
    {
        Sortable = ["createdAt"],
        DefaultSort = new ListSort("createdAt", Descending: true),
    };

    /// <summary>Maps the host operations of the module (called by <see cref="IdentityEndpoints.MapEolentIdentity"/>).</summary>
    internal static IEndpointRouteBuilder MapHostOperations(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapGet("/api/v1/host/operators", (Func<HttpContext, HostService, ListCursorCodec, Task<IResult>>)ListOperatorsAsync)
            .RequirePermission("Identity.HostOperators.Manage")
            .EolentOperation(Module, "identityHostOperatorsList", Tenancy.None, "HostOperator", "The host operators of the deployment, newest first, with the host roles they hold.")
            .EolentList(ListSpec)
            .Produces<HostOperatorListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/host/operators", (Func<HttpContext, HostService, Task<IResult>>)CreateOperatorAsync)
            .RequirePermission("Identity.HostOperators.Manage")
            .EolentOperation(Module, "identityHostOperatorsCreate", Tenancy.None, "HostOperator", "Register a host operator by the issuer and subject that the identity provider sends for the person; it holds no role until one is given.")
            .Accepts<CreateHostOperator>("application/json")
            .EmitsETag()
            .Produces<HostOperatorResponse>(StatusCodes.Status201Created);
        endpoints.MapPost("/api/v1/host/operators/{operatorId}/actions/disable", (Func<string, HttpContext, HostService, Task<IResult>>)DisableOperatorAsync)
            .RequirePermission("Identity.HostOperators.Manage")
            .EolentOperation(Module, "identityHostOperatorsDisable", Tenancy.None, "HostOperator", "Disable a host operator. The last active host administrator cannot be disabled.")
            .EmitsETag()
            .Produces<HostOperatorResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/host/operators/{operatorId}/actions/enable", (Func<string, HttpContext, HostService, Task<IResult>>)EnableOperatorAsync)
            .RequirePermission("Identity.HostOperators.Manage")
            .EolentOperation(Module, "identityHostOperatorsEnable", Tenancy.None, "HostOperator", "Enable a disabled host operator again.")
            .EmitsETag()
            .Produces<HostOperatorResponse>(StatusCodes.Status200OK);
        endpoints.MapPut("/api/v1/host/operators/{operatorId}/roles/{roleId}", (Func<string, string, HttpContext, HostService, Task<IResult>>)AssignAsync)
            .RequirePermission("Identity.HostRoles.Manage")
            .EolentOperation(Module, "identityHostOperatorsRolesAssign", Tenancy.None, "HostOperator", "Give a host role to a host operator.")
            .ExternallyManaged()
            .EmitsETag()
            .Produces<HostOperatorResponse>(StatusCodes.Status200OK);
        endpoints.MapDelete("/api/v1/host/operators/{operatorId}/roles/{roleId}", (Func<string, string, HttpContext, HostService, Task<IResult>>)UnassignAsync)
            .RequirePermission("Identity.HostRoles.Manage")
            .EolentOperation(Module, "identityHostOperatorsRolesUnassign", Tenancy.None, "HostOperator", "Take a host role from a host operator. The last active host administrator keeps the administrator role.")
            .ExternallyManaged()
            .Produces(StatusCodes.Status204NoContent);

        endpoints.MapGet("/api/v1/host/roles", (Func<HttpContext, HostService, ListCursorCodec, Task<IResult>>)ListRolesAsync)
            .RequirePermission("Identity.HostRoles.Manage")
            .EolentOperation(Module, "identityHostRolesList", Tenancy.None, "HostRole", "The host roles of the deployment, newest first, with their permissions.")
            .EolentList(ListSpec)
            .Produces<HostRoleListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/host/roles", (Func<HttpContext, HostService, Task<IResult>>)CreateRoleAsync)
            .RequirePermission("Identity.HostRoles.Manage")
            .EolentOperation(Module, "identityHostRolesCreate", Tenancy.None, "HostRole", "Create a host role with no permissions.")
            .ExternallyManaged()
            .Accepts<CreateRole>("application/json")
            .EmitsETag()
            .Produces<HostRoleResponse>(StatusCodes.Status201Created);
        endpoints.MapDelete("/api/v1/host/roles/{roleId}", (Func<string, HttpContext, HostService, Task<IResult>>)DeleteRoleAsync)
            .RequirePermission("Identity.HostRoles.Manage")
            .EolentOperation(Module, "identityHostRolesDelete", Tenancy.None, "HostRole", "Delete a host role nobody holds. The host administrator role cannot be deleted.")
            .ExternallyManaged()
            .Produces(StatusCodes.Status204NoContent);
        endpoints.MapPost("/api/v1/host/roles/{roleId}/grants", (Func<string, HttpContext, HostService, Task<IResult>>)GrantAsync)
            .RequirePermission("Identity.HostRoles.Manage")
            .EolentOperation(Module, "identityHostRolesGrantsAdd", Tenancy.None, "HostRole", "Grant host permissions to a host role: single permissions of host scope, all or nothing.")
            .ExternallyManaged()
            .Accepts<GrantPermissions>("application/json")
            .EmitsETag()
            .Produces<HostRoleResponse>(StatusCodes.Status200OK);
        endpoints.MapDelete("/api/v1/host/roles/{roleId}/grants/{permission}", (Func<string, string, HttpContext, HostService, Task<IResult>>)RevokeAsync)
            .RequirePermission("Identity.HostRoles.Manage")
            .EolentOperation(Module, "identityHostRolesGrantsRemove", Tenancy.None, "HostRole", "Take a permission from a host role.")
            .ExternallyManaged()
            .Produces(StatusCodes.Status204NoContent);

        endpoints.MapPost("/api/v1/tenants/{tenantId}/administrators", (Func<string, HttpContext, HostService, Task<IResult>>)InviteAdministratorAsync)
            .RequirePermission("Identity.TenantAdministrators.Invite")
            .EolentOperation(Module, "identityTenantAdministratorsInvite", Tenancy.None, null, "Invite the administrator of a tenant (when it has none, or another one): the one act of a host operator that writes tenant data. It is audited as an action of the tenant.")
            .Accepts<InviteAdministrator>("application/json")
            .Produces(StatusCodes.Status204NoContent);
        return endpoints;
    }

    private static async Task<HostOperatorResponse> ShowAsync(HostOperator hostOperator, HostService service, HttpContext context)
    {
        var roles = await service.RoleIdsOfAsync([hostOperator.Id], context.RequestAborted).ConfigureAwait(false);
        return Show(hostOperator, roles.GetValueOrDefault(hostOperator.Id) ?? []);
    }

    private static HostOperatorResponse Show(HostOperator o, IReadOnlyList<Guid> roleIds)
        => new(o.Id, o.Issuer, o.Subject, o.DisplayName, o.Status.ToString().ToLowerInvariant(), roleIds, o.LastSeenAt, o.Version, o.CreatedAt, o.UpdatedAt);

    private static HostRoleResponse Show(HostRole role, IReadOnlyList<string> permissions)
        => new(role.Id, role.Name, role.Description, role.IsAdministrator, permissions, role.Version, role.CreatedAt, role.UpdatedAt);

    private static async Task<HostRoleResponse> ShowAsync(HostRole role, HostService service, HttpContext context)
        => Show(role, (await service.PermissionsOfAsync([role], context.RequestAborted).ConfigureAwait(false))[role.Id]);

    private static async Task<IResult> CreateOperatorAsync(HttpContext context, HostService service)
    {
        var request = await context.Request.ReadFromJsonAsync<CreateHostOperator>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        var created = await service.CreateOperatorAsync(request, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(created);
        return Results.Created($"/api/v1/host/operators/{created.Id}", await ShowAsync(created, service, context).ConfigureAwait(false));
    }

    private static async Task<IResult> DisableOperatorAsync(string operatorId, HttpContext context, HostService service)
    {
        var hostOperator = await service.DisableOperatorAsync(ParseId(operatorId), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(hostOperator);
        return Results.Ok(await ShowAsync(hostOperator, service, context).ConfigureAwait(false));
    }

    private static async Task<IResult> EnableOperatorAsync(string operatorId, HttpContext context, HostService service)
    {
        var hostOperator = await service.EnableOperatorAsync(ParseId(operatorId), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(hostOperator);
        return Results.Ok(await ShowAsync(hostOperator, service, context).ConfigureAwait(false));
    }

    private static async Task<IResult> AssignAsync(string operatorId, string roleId, HttpContext context, HostService service)
    {
        await service.AssignAsync(ParseId(operatorId), ParseId(roleId), context.RequestAborted).ConfigureAwait(false);
        var hostOperator = await service.GetOperatorAsync(ParseId(operatorId), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(hostOperator);
        return Results.Ok(await ShowAsync(hostOperator, service, context).ConfigureAwait(false));
    }

    private static async Task<IResult> UnassignAsync(string operatorId, string roleId, HttpContext context, HostService service)
    {
        await service.UnassignAsync(ParseId(operatorId), ParseId(roleId), context.RequestAborted).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static async Task<IResult> CreateRoleAsync(HttpContext context, HostService service)
    {
        var request = await context.Request.ReadFromJsonAsync<CreateRole>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        var role = await service.CreateRoleAsync(request, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(role);
        return Results.Created($"/api/v1/host/roles/{role.Id}", await ShowAsync(role, service, context).ConfigureAwait(false));
    }

    private static async Task<IResult> DeleteRoleAsync(string roleId, HttpContext context, HostService service)
    {
        await service.DeleteRoleAsync(ParseId(roleId), context.RequestAborted).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static async Task<IResult> GrantAsync(string roleId, HttpContext context, HostService service)
    {
        var role = await service.GetRoleAsync(ParseId(roleId), context.RequestAborted).ConfigureAwait(false);
        var request = await context.Request.ReadFromJsonAsync<GrantPermissions>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        await service.GrantAsync(role, request, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(role);
        return Results.Ok(await ShowAsync(role, service, context).ConfigureAwait(false));
    }

    private static async Task<IResult> RevokeAsync(string roleId, string permission, HttpContext context, HostService service)
    {
        var role = await service.GetRoleAsync(ParseId(roleId), context.RequestAborted).ConfigureAwait(false);
        await service.RevokeAsync(role, Uri.UnescapeDataString(permission), context.RequestAborted).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static async Task<IResult> InviteAdministratorAsync(string tenantId, HttpContext context, HostService service)
    {
        var request = await context.Request.ReadFromJsonAsync<InviteAdministrator>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        await service.InviteAdministratorAsync(ParseId(tenantId), request, context.RequestAborted).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static async Task<IResult> ListOperatorsAsync(HttpContext context, HostService service, ListCursorCodec codec)
    {
        var request = ListQueryParser.Parse(context.Request, ListSpec);
        var sort = request.Sort[0];
        if (request.Sort.Count > 1 || sort.Property != "createdAt" || !sort.Descending)
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("sort")]);
        }

        var page = await service.ListOperatorsAsync(request.Limit, Decode(codec, OperatorCursor, request), context.RequestAborted).ConfigureAwait(false);
        var roles = await service.RoleIdsOfAsync([.. page.Items.Select(static o => o.Id)], context.RequestAborted).ConfigureAwait(false);
        var next = page.HasMore ? Encode(codec, OperatorCursor, request, page.Items[^1].CreatedAt, page.Items[^1].Id) : null;
        return Results.Json(new HostOperatorListResponse([.. page.Items.Select(o => Show(o, roles.GetValueOrDefault(o.Id) ?? []))], next));
    }

    private static async Task<IResult> ListRolesAsync(HttpContext context, HostService service, ListCursorCodec codec)
    {
        var request = ListQueryParser.Parse(context.Request, ListSpec);
        var sort = request.Sort[0];
        if (request.Sort.Count > 1 || sort.Property != "createdAt" || !sort.Descending)
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("sort")]);
        }

        var page = await service.ListRolesAsync(request.Limit, Decode(codec, RoleCursor, request), context.RequestAborted).ConfigureAwait(false);
        var permissions = await service.PermissionsOfAsync([.. page.Items], context.RequestAborted).ConfigureAwait(false);
        var next = page.HasMore ? Encode(codec, RoleCursor, request, page.Items[^1].CreatedAt, page.Items[^1].Id) : null;
        return Results.Json(new HostRoleListResponse([.. page.Items.Select(r => Show(r, permissions[r.Id]))], next));
    }

    private static IdentityPosition? Decode(ListCursorCodec codec, string purpose, ListRequest request)
    {
        if (request.Cursor is null)
        {
            return null;
        }

        var position = codec.Decode(purpose, request, request.Cursor);
        return position is null || position.Count != 2 || !Guid.TryParse(position[1], out var id)
            || !DateTimeOffset.TryParse(position[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var created)
            ? throw new EolentValidationException([ValidationItem.InvalidParameter("cursor")])
            : new IdentityPosition(created, id);
    }

    private static string Encode(ListCursorCodec codec, string purpose, ListRequest request, DateTimeOffset createdAt, Guid id)
        => codec.Encode(purpose, request, [createdAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture), id.ToString()]);

    private static Guid ParseId(string text) => Guid.TryParse(text, out var id) ? id : throw EolentException.NotFound();
}
