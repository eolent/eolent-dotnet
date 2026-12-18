using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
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

/// <summary>A department as the API shows it.</summary>
public sealed record DepartmentResponse(Guid Id, string Name, bool IsActive, string Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary>A department in a list of the caller's own departments.</summary>
public sealed record MyDepartmentResponse(Guid Id, string Name);

/// <summary>The envelope of a list of departments.</summary>
public sealed record DepartmentListResponse(IReadOnlyList<DepartmentResponse> Items, string? NextCursor, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TotalCount = null);

/// <summary>The caller's departments.</summary>
public sealed record MyDepartmentListResponse(IReadOnlyList<MyDepartmentResponse> Items);

/// <summary>A member of a department.</summary>
public sealed record DepartmentMemberResponse(Guid Id, string Email, string? DisplayName);

/// <summary>The members of a department.</summary>
public sealed record DepartmentMemberListResponse(IReadOnlyList<DepartmentMemberResponse> Items);

/// <summary>The departments and their members (spec/record-access.md section 5).</summary>
internal static class DepartmentEndpoints
{
    private const string Module = IdentityEndpoints.Module;
    private const string Cursor = "identity-departments";

    private static readonly ListQuerySpec Spec = new()
    {
        Sortable = ["createdAt"],
        DefaultSort = new ListSort("createdAt", Descending: true),
    };

    public static IEndpointRouteBuilder MapDepartments(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/departments", (Func<HttpContext, DepartmentService, ListCursorCodec, Task<IResult>>)ListAsync)
            .RequirePermission("Identity.Departments.Read")
            .EolentOperation(Module, "identityDepartmentsList", Tenancy.TenantScoped, "Department", "The departments of the current tenant, newest first.")
            .EolentList(Spec)
            .Produces<DepartmentListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/departments", (Func<HttpContext, DepartmentService, Task<IResult>>)CreateAsync)
            .RequirePermission("Identity.Departments.Create")
            .EolentOperation(Module, "identityDepartmentsCreate", Tenancy.TenantScoped, "Department", "Create a department. The name is unique in the tenant, in any case.")
            .Idempotent()
            .Accepts<CreateDepartment>("application/json")
            .EmitsETag()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .Produces<DepartmentResponse>(StatusCodes.Status201Created);
        endpoints.MapGet("/api/v1/departments/{departmentId}", (Func<string, HttpContext, DepartmentService, Task<IResult>>)GetAsync)
            .RequirePermission("Identity.Departments.Read")
            .EolentOperation(Module, "identityDepartmentsGet", Tenancy.TenantScoped, "Department", "One department of the current tenant.")
            .EmitsETag()
            .Produces<DepartmentResponse>(StatusCodes.Status200OK);
        endpoints.MapPatch("/api/v1/departments/{departmentId}", (Func<string, HttpContext, DepartmentService, Task<IResult>>)UpdateAsync)
            .RequirePermission("Identity.Departments.Update")
            .EolentOperation(Module, "identityDepartmentsUpdate", Tenancy.TenantScoped, "Department", "Rename a department or switch it on or off (JSON Merge Patch). A department is never deleted.")
            .Accepts<UpdateDepartment>("application/merge-patch+json", "application/json")
            .RequiresIfMatch()
            .EmitsETag()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .Produces<DepartmentResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/departments/{departmentId}/members", (Func<string, HttpContext, DepartmentService, IdentityService, Task<IResult>>)MembersAsync)
            .RequirePermission("Identity.Departments.Read")
            .EolentOperation(Module, "identityDepartmentsMembersList", Tenancy.TenantScoped, "Department", "The users that belong to a department.")
            .Produces<DepartmentMemberListResponse>(StatusCodes.Status200OK);
        endpoints.MapPut("/api/v1/departments/{departmentId}/members/{userId}", (Func<string, string, HttpContext, DepartmentService, Task<IResult>>)AddMemberAsync)
            .RequirePermission("Identity.Departments.Update")
            .EolentOperation(Module, "identityDepartmentsMembersAdd", Tenancy.TenantScoped, "Department", "Make a user a member of a department. A user that is a member already is left as it is.")
            .Produces(StatusCodes.Status204NoContent);
        endpoints.MapDelete("/api/v1/departments/{departmentId}/members/{userId}", (Func<string, string, HttpContext, DepartmentService, Task<IResult>>)RemoveMemberAsync)
            .RequirePermission("Identity.Departments.Update")
            .EolentOperation(Module, "identityDepartmentsMembersRemove", Tenancy.TenantScoped, "Department", "Take a user out of a department. A user that is not a member changes nothing.")
            .Produces(StatusCodes.Status204NoContent);
        endpoints.MapGet("/api/v1/me/departments", (Func<HttpContext, DepartmentService, Task<IResult>>)MineAsync)
            .RequireAuthenticatedCaller()
            .EolentOperation(Module, "identityMeDepartmentsList", Tenancy.TenantScoped, "Department", "The active departments of the caller.")
            .Produces<MyDepartmentListResponse>(StatusCodes.Status200OK);
        return endpoints;
    }

    private static DepartmentResponse Show(Department d) => new(d.Id, d.Name, d.IsActive, d.Version, d.CreatedAt, d.UpdatedAt);

    private static async Task<IResult> ListAsync(HttpContext context, DepartmentService service, ListCursorCodec codec)
    {
        var request = ListQueryParser.Parse(context.Request, Spec);
        var sort = request.Sort[0];
        if (request.Sort.Count > 1 || sort.Property != "createdAt" || !sort.Descending)
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("sort")]);
        }

        var after = IdentityEndpoints.DecodePosition(codec, Cursor, request);
        int? total = request.IncludeTotal ? await service.CountAsync(context.RequestAborted).ConfigureAwait(false) : null;
        var (items, hasMore) = await service.ListAsync(request.Limit, after, context.RequestAborted).ConfigureAwait(false);
        var next = hasMore ? IdentityEndpoints.EncodePosition(codec, Cursor, request, items[^1].CreatedAt, items[^1].Id) : null;
        return Results.Json(new DepartmentListResponse([.. items.Select(Show)], next, total));
    }

    private static async Task<IResult> CreateAsync(HttpContext context, DepartmentService service)
    {
        var request = await context.Request.ReadJsonBodyAsync<CreateDepartment>(context.RequestAborted).ConfigureAwait(false);
        var department = await service.CreateAsync(request, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(department);
        return Results.Created($"/api/v1/departments/{department.Id}", Show(department));
    }

    private static async Task<IResult> GetAsync(string departmentId, HttpContext context, DepartmentService service)
    {
        var department = await service.GetAsync(IdentityEndpoints.ParseId(departmentId), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(department);
        return Results.Ok(Show(department));
    }

    private static async Task<IResult> UpdateAsync(string departmentId, HttpContext context, DepartmentService service)
    {
        var department = await service.GetAsync(IdentityEndpoints.ParseId(departmentId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(department);
        var patch = await context.Request.ReadJsonBodyAsync<JsonElement>(context.RequestAborted).ConfigureAwait(false);
        if (patch.ValueKind != JsonValueKind.Object)
        {
            throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        }

        bool? active = null;
        if (patch.TryGetProperty("isActive", out var value))
        {
            active = value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : throw new EolentValidationException([new ValidationItem("Eolent.Validation.Invalid", "/isActive")]);
        }

        await service.UpdateAsync(department, IdentityEndpoints.Text(patch, "name"), active, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(department);
        return Results.Ok(Show(department));
    }

    private static async Task<IResult> MembersAsync(string departmentId, HttpContext context, DepartmentService service, IdentityService identity)
    {
        var department = await service.GetAsync(IdentityEndpoints.ParseId(departmentId), context.RequestAborted).ConfigureAwait(false);
        var members = await service.MembersAsync(department.Id, context.RequestAborted).ConfigureAwait(false);
        var principals = await identity.GetUsersAsync([.. members.Select(static m => m.PrincipalId)], context.RequestAborted).ConfigureAwait(false);
        return Results.Json(new DepartmentMemberListResponse([.. principals.Select(static p => new DepartmentMemberResponse(p.Id, p.Email, p.DisplayName))]));
    }

    private static async Task<IResult> AddMemberAsync(string departmentId, string userId, HttpContext context, DepartmentService service)
    {
        var department = await service.GetAsync(IdentityEndpoints.ParseId(departmentId), context.RequestAborted).ConfigureAwait(false);
        await service.AddMemberAsync(department, IdentityEndpoints.ParseId(userId), context.RequestAborted).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static async Task<IResult> RemoveMemberAsync(string departmentId, string userId, HttpContext context, DepartmentService service)
    {
        var department = await service.GetAsync(IdentityEndpoints.ParseId(departmentId), context.RequestAborted).ConfigureAwait(false);
        await service.RemoveMemberAsync(department, IdentityEndpoints.ParseId(userId), context.RequestAborted).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static async Task<IResult> MineAsync(HttpContext context, DepartmentService service)
    {
        var mine = await service.MineAsync(context.RequestAborted).ConfigureAwait(false);
        return Results.Json(new MyDepartmentListResponse([.. mine.Select(static d => new MyDepartmentResponse(d.Id, d.Name))]));
    }
}

/// <summary>The merge patch of a department, for the description: both properties are optional.</summary>
public sealed record UpdateDepartment(string? Name = null, bool? IsActive = null);
