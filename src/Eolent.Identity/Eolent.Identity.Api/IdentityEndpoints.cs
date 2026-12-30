using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Eolent.Identity.Application;
using Eolent.Identity.Domain;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Manifests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Eolent.Identity.Api;

/// <summary>A user as the API shows it. <c>version</c> is the concurrency token, also sent as the <c>ETag</c>.</summary>
public sealed record UserResponse(Guid Id, string Email, string? DisplayName, string Status, string Source, IReadOnlyList<Guid> RoleIds, DateTimeOffset? LastSeenAt, string Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, bool AwaitingMove);

/// <summary>A role as the API shows it: its permissions are the stored grants, for the administrator role every tenant permission of the installed modules, and for the built-in Everyone role (<c>isEveryone</c>, read-only, not stored) those that declare <c>heldByEveryone</c>.</summary>
public sealed record RoleResponse(Guid Id, string Name, string? Description, bool IsAdministrator, bool IsEveryone, IReadOnlyList<string> Permissions, string Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary>A permission that a role may be granted.</summary>
public sealed record PermissionResponse(string Name, string? Parent, string Module);

/// <summary>A person as the names-only lookup shows it: the id and the display name, nothing else. The name is null for a user with no name and for one whose name contains <c>@</c>.</summary>
public sealed record PersonResponse(Guid Id, string? DisplayName);

/// <summary>The envelope of the names-only list of people.</summary>
public sealed record PersonListResponse(IReadOnlyList<PersonResponse> Items, string? NextCursor, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TotalCount = null);

/// <summary>The envelope of a list of users.</summary>
public sealed record UserListResponse(IReadOnlyList<UserResponse> Items, string? NextCursor, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TotalCount = null);

/// <summary>The envelope of a list of roles.</summary>
public sealed record RoleListResponse(IReadOnlyList<RoleResponse> Items, string? NextCursor, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TotalCount = null);

/// <summary>The permissions a role may hold: every permission of tenant scope that an installed module declares, by name.</summary>
public sealed record PermissionListResponse(IReadOnlyList<PermissionResponse> Items);

/// <summary>The operations of the identity module.</summary>
public static class IdentityEndpoints
{
    /// <summary>The module's manifest name.</summary>
    public const string Module = "identity";

    private const string UserCursor = "identity-users";
    private const string RoleCursor = "identity-roles";
    private const string PeopleCursor = "identity-people";

    // The names-only picker (hub spec/permissions.md section 2): q searches the display name only, the one sort is the display name, ascending, and there is no filter.
    private static readonly ListQuerySpec PeopleSpec = new()
    {
        Sortable = ["displayName"],
        DefaultSort = new ListSort("displayName", Descending: false),
        Searchable = true,
    };

    private static readonly ListQuerySpec UserSpec = new()
    {
        Filterable = [new ListFilterSpec("status"), new ListFilterSpec("awaitingMove")],
        Sortable = ["createdAt"],
        DefaultSort = new ListSort("createdAt", Descending: true),
        Searchable = true,
    };

    private static readonly ListQuerySpec RoleSpec = new()
    {
        Sortable = ["createdAt"],
        DefaultSort = new ListSort("createdAt", Descending: true),
    };

    /// <summary>Maps the operations of the module. This module serves <c>GET /api/v1/me/access</c> (<c>identityMeAccessGet</c>), which the tenants module served until the hosts moved to this module.</summary>
    public static IEndpointRouteBuilder MapEolentIdentity(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapHostOperations();
        endpoints.MapGroupMapping();
        endpoints.MapDepartments();

        // GET /api/v1/me/access: what the caller may do in the current tenant (spec/permissions.md section 4); the tenants module served it until this module existed.
        endpoints.MapEolentAccess(Module);

        endpoints.MapGet("/api/v1/users", (Func<HttpContext, IdentityService, ListCursorCodec, Task<IResult>>)ListUsersAsync)
            .RequirePermission("Identity.Users.Read")
            .EolentOperation(Module, "identityUsersList", Tenancy.TenantScoped, "Principal", "The users of the current tenant, newest first; filter[status]=invited, active or disabled; filter[awaitingMove]=true lists the users still bound to the former issuer while a change of identity provider is under way; q searches e-mail address and display name.")
            .EolentList(UserSpec)
            .Produces<UserListResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/user-lookup", (Func<HttpContext, IdentityService, ListCursorCodec, Task<IResult>>)ListPeopleAsync)
            .RequirePermission("Identity.People.Read")
            .EolentOperation(Module, "identityPeopleList", Tenancy.TenantScoped, "Principal", "The active users of the current tenant as an id and a display name, nothing else, for picking a person; every active user may call it. q matches the display name only, without regard to case, never an e-mail address; a name that contains @ counts as no name (it is not matched and is returned as null), and a user with no name is returned only without q. Ordered by display name ascending, ordinally by Unicode code point, unnamed users last, then by id.")
            .EolentList(PeopleSpec)
            .Produces<PersonListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/users", (Func<HttpContext, IdentityService, Task<IResult>>)InviteUserAsync)
            .RequirePermission("Identity.Users.Invite")
            .EolentOperation(Module, "identityUsersInvite", Tenancy.TenantScoped, "Principal", "Invite a user: the person signs in at the identity provider with this e-mail address and is bound to the invitation.")
            .Idempotent()
            .Accepts<InviteUser>("application/json")
            .EmitsETag()
            .Produces<UserResponse>(StatusCodes.Status201Created);
        endpoints.MapGet("/api/v1/users/{userId}", (Func<string, HttpContext, IdentityService, Task<IResult>>)GetUserAsync)
            .RequirePermission("Identity.Users.Read")
            .EolentOperation(Module, "identityUsersGet", Tenancy.TenantScoped, "Principal", "One user of the current tenant, with the ids of the roles it holds.")
            .EmitsETag()
            .Produces<UserResponse>(StatusCodes.Status200OK);
        endpoints.MapPatch("/api/v1/users/{userId}", (Func<string, HttpContext, IdentityService, Task<IResult>>)UpdateUserAsync)
            .RequirePermission("Identity.Users.Update")
            .EolentOperation(Module, "identityUsersUpdate", Tenancy.TenantScoped, "Principal", "Change a user's display name (JSON Merge Patch).")
            .Accepts<UpdateUser>("application/merge-patch+json", "application/json")
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<UserResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/users/{userId}/actions/disable", (Func<string, HttpContext, IdentityService, Task<IResult>>)DisableUserAsync)
            .RequirePermission("Identity.Users.Disable")
            .EolentOperation(Module, "identityUsersDisable", Tenancy.TenantScoped, "Principal", "Disable a user: it can no longer sign in. The last administrator of the tenant cannot be disabled. Disabling a disabled user changes nothing.")
            .EmitsETag()
            .Produces<UserResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/users/{userId}/actions/enable", (Func<string, HttpContext, IdentityService, Task<IResult>>)EnableUserAsync)
            .RequirePermission("Identity.Users.Disable")
            .EolentOperation(Module, "identityUsersEnable", Tenancy.TenantScoped, "Principal", "Enable a disabled user again. Enabling an enabled user changes nothing.")
            .EmitsETag()
            .Produces<UserResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/users/{userId}/actions/reset-sign-in", (Func<string, HttpContext, IdentityService, Task<IResult>>)ResetSignInAsync)
            .RequirePermission("Identity.Users.ResetSignIn")
            .EolentOperation(Module, "identityUsersResetSignIn", Tenancy.TenantScoped, "Principal", "Take a user's issuer and subject away and invite the user again, with the same id and roles; the person accepts the invitation by a verified address as anybody does. An optional new email address hands the person to whoever controls it and needs the permission Identity.Users.ResetSignIn.NewAddress, which the tenant administrator role holds. The caller must hold every permission the user's roles give. Refused with 409 Identity.Users.ResetSelf for oneself, Identity.Users.ResetDisabled for a disabled user, Identity.Roles.LastAdministrator for the last active administrator and Identity.Users.EmailTaken for an address another user has.")
            .Accepts<ResetSignIn>(isOptional: true, "application/json")
            .EmitsETag()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .Produces<UserResponse>(StatusCodes.Status200OK);
        endpoints.MapPut("/api/v1/users/{userId}/roles/{roleId}", (Func<string, string, HttpContext, IdentityService, Task<IResult>>)AssignRoleAsync)
            .RequirePermission("Identity.Users.AssignRoles")
            .EolentOperation(Module, "identityUsersRolesAssign", Tenancy.TenantScoped, "Principal", "Give a role to a user. A user that holds the role already is left as it is.")
            .ExternallyManaged()
            .EmitsETag()
            .Produces<UserResponse>(StatusCodes.Status200OK);
        endpoints.MapDelete("/api/v1/users/{userId}/roles/{roleId}", (Func<string, string, HttpContext, IdentityService, Task<IResult>>)UnassignRoleAsync)
            .RequirePermission("Identity.Users.AssignRoles")
            .EolentOperation(Module, "identityUsersRolesUnassign", Tenancy.TenantScoped, "Principal", "Take a role from a user. The last administrator keeps the administrator role.")
            .ExternallyManaged()
            .Produces(StatusCodes.Status204NoContent);

        endpoints.MapGet("/api/v1/roles", (Func<HttpContext, IdentityService, ListCursorCodec, Task<IResult>>)ListRolesAsync)
            .RequirePermission("Identity.Roles.Read")
            .EolentOperation(Module, "identityRolesList", Tenancy.TenantScoped, "Role", "The roles of the current tenant, newest first, with their permissions; the built-in Everyone role (isEveryone, read-only, held by every active user) is the last item.")
            .EolentList(RoleSpec)
            .Produces<RoleListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/roles", (Func<HttpContext, IdentityService, Task<IResult>>)CreateRoleAsync)
            .RequirePermission("Identity.Roles.Create")
            .EolentOperation(Module, "identityRolesCreate", Tenancy.TenantScoped, "Role", "Create a role with no permissions.")
            .ExternallyManaged()
            .Idempotent()
            .Accepts<CreateRole>("application/json")
            .EmitsETag()
            .Produces<RoleResponse>(StatusCodes.Status201Created);
        endpoints.MapGet("/api/v1/roles/{roleId}", (Func<string, HttpContext, IdentityService, Task<IResult>>)GetRoleAsync)
            .RequirePermission("Identity.Roles.Read")
            .EolentOperation(Module, "identityRolesGet", Tenancy.TenantScoped, "Role", "One role of the current tenant, with its permissions.")
            .EmitsETag()
            .Produces<RoleResponse>(StatusCodes.Status200OK);
        endpoints.MapPatch("/api/v1/roles/{roleId}", (Func<string, HttpContext, IdentityService, Task<IResult>>)UpdateRoleAsync)
            .RequirePermission("Identity.Roles.Update")
            .EolentOperation(Module, "identityRolesUpdate", Tenancy.TenantScoped, "Role", "Rename a role or change its description (JSON Merge Patch). The administrator role and the Everyone role cannot be changed.")
            .ExternallyManaged()
            .Accepts<UpdateRole>("application/merge-patch+json", "application/json")
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<RoleResponse>(StatusCodes.Status200OK);
        endpoints.MapDelete("/api/v1/roles/{roleId}", (Func<string, HttpContext, IdentityService, Task<IResult>>)DeleteRoleAsync)
            .RequirePermission("Identity.Roles.Delete")
            .EolentOperation(Module, "identityRolesDelete", Tenancy.TenantScoped, "Role", "Delete a role nobody holds. The administrator role and the Everyone role cannot be deleted.")
            .ExternallyManaged()
            .Produces(StatusCodes.Status204NoContent);
        endpoints.MapPost("/api/v1/roles/{roleId}/grants", (Func<string, HttpContext, IdentityService, IPermissionCatalog, Task<IResult>>)GrantAsync)
            .RequirePermission("Identity.Roles.Grant")
            .EolentOperation(Module, "identityRolesGrantsAdd", Tenancy.TenantScoped, "Role", "Grant permissions to a role: single permissions, all or nothing; a client that grants a group expands it first. One that is granted already is left as it is.")
            .ExternallyManaged()
            .Accepts<GrantPermissions>("application/json")
            .EmitsETag()
            .Produces<RoleResponse>(StatusCodes.Status200OK);
        endpoints.MapDelete("/api/v1/roles/{roleId}/grants/{permission}", (Func<string, string, HttpContext, IdentityService, Task<IResult>>)RevokeAsync)
            .RequirePermission("Identity.Roles.Grant")
            .EolentOperation(Module, "identityRolesGrantsRemove", Tenancy.TenantScoped, "Role", "Take a permission from a role. Taking one the role does not have changes nothing.")
            .ExternallyManaged()
            .Produces(StatusCodes.Status204NoContent);
        endpoints.MapGet("/api/v1/permissions", (Func<IPermissionCatalog, IResult>)ListPermissions)
            .RequirePermission("Identity.Roles.Read")
            .EolentOperation(Module, "identityPermissionsList", Tenancy.TenantScoped, "Role", "The permissions a role may be granted: every permission of tenant scope that an installed module declares, with its parent and module.")
            .Produces<PermissionListResponse>(StatusCodes.Status200OK);
        return endpoints;
    }

    private static UserResponse Show(Principal user, IReadOnlyList<Guid> roleIds, bool awaitingMove)
        => new(user.Id, user.Email, user.DisplayName, user.Status.ToString().ToLowerInvariant(), user.Source, roleIds, user.LastSeenAt, user.Version, user.CreatedAt, user.UpdatedAt, awaitingMove);

    private static RoleResponse Show(Role role, IReadOnlyList<string> permissions)
        => new(role.Id, role.Name, role.Description, role.IsAdministrator, EveryoneRole.Is(role), permissions, role.Version, role.CreatedAt, role.UpdatedAt);

    private static async Task<UserResponse> ShowUserAsync(Principal user, IdentityService service, HttpContext context)
    {
        var roles = await service.RoleIdsOfAsync([user.Id], context.RequestAborted).ConfigureAwait(false);
        return Show(user, roles.GetValueOrDefault(user.Id) ?? [], service.AwaitingMove(user));
    }

    private static async Task<RoleResponse> ShowRoleAsync(Role role, IdentityService service, HttpContext context)
    {
        var permissions = await service.PermissionsOfAsync([role], context.RequestAborted).ConfigureAwait(false);
        return Show(role, permissions[role.Id]);
    }

    private static async Task<IResult> InviteUserAsync(HttpContext context, IdentityService service)
    {
        var request = await context.Request.ReadFromJsonAsync<InviteUser>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        var user = await service.InviteAsync(request, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(user);
        return Results.Created($"/api/v1/users/{user.Id}", await ShowUserAsync(user, service, context).ConfigureAwait(false));
    }

    private static async Task<IResult> GetUserAsync(string userId, HttpContext context, IdentityService service)
    {
        var user = await service.GetUserAsync(ParseId(userId), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(user);
        return Results.Ok(await ShowUserAsync(user, service, context).ConfigureAwait(false));
    }

    private static async Task<IResult> UpdateUserAsync(string userId, HttpContext context, IdentityService service)
    {
        var user = await service.GetUserAsync(ParseId(userId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(user);
        var patch = await ReadPatchAsync(context).ConfigureAwait(false);
        await service.UpdateUserAsync(user, new UpdateUser { DisplayName = Text(patch, "displayName") }, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(user);
        return Results.Ok(await ShowUserAsync(user, service, context).ConfigureAwait(false));
    }

    private static async Task<IResult> DisableUserAsync(string userId, HttpContext context, IdentityService service)
    {
        var user = await service.DisableAsync(ParseId(userId), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(user);
        return Results.Ok(await ShowUserAsync(user, service, context).ConfigureAwait(false));
    }

    private static async Task<IResult> ResetSignInAsync(string userId, HttpContext context, IdentityService service)
    {
        var id = ParseId(userId);
        ResetSignIn? request = null;
        if (context.Request.ContentLength is > 0 || context.Request.Headers.ContainsKey("Transfer-Encoding"))
        {
            try
            {
                request = await context.Request.ReadFromJsonAsync<ResetSignIn>(context.RequestAborted).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
            }
        }

        var user = await service.ResetSignInAsync(id, request?.Email, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(user);
        return Results.Ok(await ShowUserAsync(user, service, context).ConfigureAwait(false));
    }

    private static async Task<IResult> EnableUserAsync(string userId, HttpContext context, IdentityService service)
    {
        var user = await service.GetUserAsync(ParseId(userId), context.RequestAborted).ConfigureAwait(false);
        await service.EnableAsync(user, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(user);
        return Results.Ok(await ShowUserAsync(user, service, context).ConfigureAwait(false));
    }

    private static async Task<IResult> AssignRoleAsync(string userId, string roleId, HttpContext context, IdentityService service)
    {
        var user = await service.GetUserAsync(ParseId(userId), context.RequestAborted).ConfigureAwait(false);
        var role = await service.GetRoleAsync(ParseId(roleId), context.RequestAborted).ConfigureAwait(false);
        await service.AssignAsync(user, role, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(user);
        return Results.Ok(await ShowUserAsync(user, service, context).ConfigureAwait(false));
    }

    private static async Task<IResult> UnassignRoleAsync(string userId, string roleId, HttpContext context, IdentityService service)
    {
        await service.UnassignAsync(ParseId(userId), ParseId(roleId), context.RequestAborted).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static async Task<IResult> CreateRoleAsync(HttpContext context, IdentityService service)
    {
        var request = await context.Request.ReadFromJsonAsync<CreateRole>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        var role = await service.CreateRoleAsync(request, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(role);
        return Results.Created($"/api/v1/roles/{role.Id}", await ShowRoleAsync(role, service, context).ConfigureAwait(false));
    }

    private static async Task<IResult> GetRoleAsync(string roleId, HttpContext context, IdentityService service)
    {
        var role = await service.GetRoleAsync(ParseId(roleId), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(role);
        return Results.Ok(await ShowRoleAsync(role, service, context).ConfigureAwait(false));
    }

    private static async Task<IResult> UpdateRoleAsync(string roleId, HttpContext context, IdentityService service)
    {
        var role = await service.GetRoleAsync(ParseId(roleId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(role);
        var patch = await ReadPatchAsync(context).ConfigureAwait(false);
        await service.UpdateRoleAsync(role, new UpdateRole { Name = Text(patch, "name"), Description = Text(patch, "description") }, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(role);
        return Results.Ok(await ShowRoleAsync(role, service, context).ConfigureAwait(false));
    }

    private static async Task<IResult> DeleteRoleAsync(string roleId, HttpContext context, IdentityService service)
    {
        var role = await service.GetRoleAsync(ParseId(roleId), context.RequestAborted).ConfigureAwait(false);
        await service.DeleteRoleAsync(role, context.RequestAborted).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static async Task<IResult> GrantAsync(string roleId, HttpContext context, IdentityService service, IPermissionCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var role = await service.GetRoleAsync(ParseId(roleId), context.RequestAborted).ConfigureAwait(false);
        var request = await context.Request.ReadFromJsonAsync<GrantPermissions>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        await service.GrantAsync(role, request, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(role);
        return Results.Ok(await ShowRoleAsync(role, service, context).ConfigureAwait(false));
    }

    private static async Task<IResult> RevokeAsync(string roleId, string permission, HttpContext context, IdentityService service)
    {
        var role = await service.GetRoleAsync(ParseId(roleId), context.RequestAborted).ConfigureAwait(false);
        await service.RevokeAsync(role, Uri.UnescapeDataString(permission), context.RequestAborted).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static IResult ListPermissions(IPermissionCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var items = catalog.Permissions.Where(static p => p.Scope == PermissionScope.Tenant).OrderBy(static p => p.Name, StringComparer.Ordinal).Select(static p => new PermissionResponse(p.Name, p.Parent, p.Module)).ToList();
        return Results.Json(new PermissionListResponse(items));
    }

    private static async Task<IResult> ListUsersAsync(HttpContext context, IdentityService service, ListCursorCodec codec)
    {
        var request = ListQueryParser.Parse(context.Request, UserSpec);
        var sort = request.Sort[0];
        if (request.Sort.Count > 1 || sort.Property != "createdAt" || !sort.Descending)
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("sort")]);
        }

        var names = request.Equal.TryGetValue("status", out var values) ? values.Select(static v => Convert.ToString(v, CultureInfo.InvariantCulture)).ToList() : [];
        var statuses = new List<PrincipalStatus>();
        foreach (var name in names)
        {
            statuses.Add(Enum.TryParse<PrincipalStatus>(name, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
                ? parsed
                : throw new EolentValidationException([ValidationItem.InvalidParameter("filter[status]")]));
        }

        statuses = [.. statuses.Distinct()];
        AwaitingMoveFilter? awaiting = null;
        if (request.Equal.TryGetValue("awaitingMove", out var flags))
        {
            // Both values at once would be everybody: the filter is a single boolean.
            var texts = flags.Select(static v => Convert.ToString(v, CultureInfo.InvariantCulture)).ToList();
            awaiting = texts.Count == 1 && bool.TryParse(texts[0], out var wanted) ? service.AwaitingMoveFilterFor(wanted) : throw new EolentValidationException([ValidationItem.InvalidParameter("filter[awaitingMove]")]);
        }

        var after = DecodePosition(codec, UserCursor, request);
        int? total = request.IncludeTotal ? await service.CountUsersAsync(statuses, request.Search, awaiting, context.RequestAborted).ConfigureAwait(false) : null;
        var page = await service.ListUsersAsync(request.Limit, after, statuses, request.Search, awaiting, context.RequestAborted).ConfigureAwait(false);
        var roles = await service.RoleIdsOfAsync([.. page.Items.Select(static u => u.Id)], context.RequestAborted).ConfigureAwait(false);
        var next = page.HasMore ? EncodePosition(codec, UserCursor, request, page.Items[^1].CreatedAt, page.Items[^1].Id) : null;
        return Results.Json(new UserListResponse([.. page.Items.Select(u => Show(u, roles.GetValueOrDefault(u.Id) ?? [], service.AwaitingMove(u)))], next, total));
    }

    private static async Task<IResult> ListPeopleAsync(HttpContext context, IdentityService service, ListCursorCodec codec)
    {
        var request = ListQueryParser.Parse(context.Request, PeopleSpec);
        if (request.Sort.Count > 1 || request.Sort[0].Descending)
        {
            // Ascending only: a descending sort is not offered.
            throw new EolentValidationException([new ValidationItem("Eolent.Validation.UnknownValue", null, "sort")]);
        }

        var position = request.Cursor is null ? null : codec.Decode(PeopleCursor, request, request.Cursor) is { Count: 1 } one ? one[0] : throw new EolentValidationException([ValidationItem.InvalidParameter("cursor")]);
        var page = await service.SearchAsync(request.Search, position, request.Limit, context.RequestAborted).ConfigureAwait(false);
        var next = page.NextCursor is null ? null : codec.Encode(PeopleCursor, request, [page.NextCursor]);
        return Results.Json(new PersonListResponse([.. page.Items.Select(static p => new PersonResponse(p.Id, p.DisplayName))], next, request.IncludeTotal ? page.TotalCount : null));
    }

    private static async Task<IResult> ListRolesAsync(HttpContext context, IdentityService service, ListCursorCodec codec)
    {
        var request = ListQueryParser.Parse(context.Request, RoleSpec);
        var sort = request.Sort[0];
        if (request.Sort.Count > 1 || sort.Property != "createdAt" || !sort.Descending)
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("sort")]);
        }

        var after = DecodePosition(codec, RoleCursor, request);
        int? total = request.IncludeTotal ? await service.CountRolesAsync(context.RequestAborted).ConfigureAwait(false) : null;
        var page = await service.ListRolesAsync(request.Limit, after, context.RequestAborted).ConfigureAwait(false);
        var permissions = await service.PermissionsOfAsync([.. page.Items], context.RequestAborted).ConfigureAwait(false);
        var next = page.HasMore ? EncodePosition(codec, RoleCursor, request, page.Items[^1].CreatedAt, page.Items[^1].Id) : null;
        return Results.Json(new RoleListResponse([.. page.Items.Select(r => Show(r, permissions[r.Id]))], next, total));
    }

    internal static IdentityPosition? DecodePosition(ListCursorCodec codec, string purpose, ListRequest request)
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

    internal static string EncodePosition(ListCursorCodec codec, string purpose, ListRequest request, DateTimeOffset createdAt, Guid id)
        => codec.Encode(purpose, request, [createdAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture), id.ToString()]);

    internal static async Task<JsonElement> ReadPatchAsync(HttpContext context)
    {
        var patch = await JsonSerializer.DeserializeAsync<JsonElement>(context.Request.Body, cancellationToken: context.RequestAborted).ConfigureAwait(false);
        return patch.ValueKind == JsonValueKind.Object ? patch : throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
    }

    // JSON Merge Patch: a property that is absent is left alone; null clears the property (the empty text, which the validators refuse where text is required); a value that is neither text nor null is malformed.
    internal static string? Text(JsonElement patch, string name)
    {
        if (!patch.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Null => string.Empty,
            _ => throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed", "/" + name)]),
        };
    }

    // An id that is not a UUID names nothing: the same 404.
    internal static Guid ParseId(string text) => Guid.TryParse(text, out var id) ? id : throw EolentException.NotFound();
}
