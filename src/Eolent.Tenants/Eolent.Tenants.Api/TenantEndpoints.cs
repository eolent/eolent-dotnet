using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Tenants;
using Eolent.Tenants.Application;
using Eolent.Tenants.Contracts;
using Eolent.Tenants.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Tenants.Api;

/// <summary>A tenant as the API shows it: <c>id</c>, <c>createdAt</c> and <c>updatedAt</c> are on every persisted resource (spec/api-conventions.md section 4); <c>version</c> is the concurrency token (section 7), also sent as the <c>ETag</c>.</summary>
public sealed record TenantResponse(Guid Id, string Slug, string Name, string Status, DateTimeOffset? SuspendedAt, string Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Administrator = null);

/// <summary>The envelope of a list (spec/api-conventions.md section 5).</summary>
public sealed record TenantListResponse(IReadOnlyList<TenantResponse> Items, string? NextCursor, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TotalCount = null);

/// <summary>The operations of the tenants. All need a host permission and no tenant.</summary>
public static class TenantEndpoints
{
    private const string Module = TenantsEndpoints.Module;

    private const string CursorPurpose = "tenants-tenants";

    private static readonly ListQuerySpec Spec = new()
    {
        Filterable = [new ListFilterSpec("status")],
        Sortable = ["createdAt"],
        DefaultSort = new ListSort("createdAt", Descending: true),
        Searchable = true,
    };

    /// <summary>Maps the operations of the tenants.</summary>
    public static IEndpointRouteBuilder MapTenantOperations(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapGet("/api/v1/tenants", (Func<HttpContext, TenantService, ListCursorCodec, Task<IResult>>)ListAsync)
            .RequirePermission("Tenants.Tenants.Read")
            .EolentOperation(Module, "tenantsTenantsList", Tenancy.None, "Tenant", "The tenants of the deployment, newest first; filter[status]=active or suspended; q searches slug and name.")
            .EolentList(Spec)
            .Produces<TenantListResponse>(StatusCodes.Status200OK);
        // Not Idempotent(): the platform's idempotency store is tenant-scoped and a tenant operation has no tenant. The slug is unique, so a repeated create is a 409 Tenants.Tenants.SlugTaken.
        endpoints.MapPost("/api/v1/tenants", (Func<HttpContext, TenantService, Task<IResult>>)CreateAsync)
            .RequirePermission("Tenants.Tenants.Create")
            .EolentOperation(Module, "tenantsTenantsCreate", Tenancy.None, "Tenant", "Create a tenant, optionally naming its first administrator.")
            .Accepts<CreateTenant>("application/json")
            .EmitsETag()
            .Produces<TenantResponse>(StatusCodes.Status201Created);
        endpoints.MapGet("/api/v1/tenants/{tenantId}", (Func<string, HttpContext, TenantService, Task<IResult>>)GetAsync)
            .RequirePermission("Tenants.Tenants.Read")
            .EolentOperation(Module, "tenantsTenantsGet", Tenancy.None, "Tenant", "One tenant.")
            .EmitsETag()
            .Produces<TenantResponse>(StatusCodes.Status200OK);
        endpoints.MapPatch("/api/v1/tenants/{tenantId}", (Func<string, HttpContext, TenantService, Task<IResult>>)UpdateAsync)
            .RequirePermission("Tenants.Tenants.Update")
            .EolentOperation(Module, "tenantsTenantsUpdate", Tenancy.None, "Tenant", "Rename a tenant or change its slug (JSON Merge Patch).")
            .Accepts<UpdateTenant>("application/merge-patch+json", "application/json")
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<TenantResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/tenants/{tenantId}/actions/suspend", (Func<string, HttpContext, TenantService, Task<IResult>>)SuspendAsync)
            .RequirePermission("Tenants.Tenants.Suspend")
            .EolentOperation(Module, "tenantsTenantsSuspend", Tenancy.None, "Tenant", "Suspend a tenant: its data is kept and its users cannot use tenant-scoped operations. Suspending a suspended tenant changes nothing.")
            .EmitsETag()
            .Produces<TenantResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/tenants/{tenantId}/actions/reactivate", (Func<string, HttpContext, TenantService, Task<IResult>>)ReactivateAsync)
            .RequirePermission("Tenants.Tenants.Suspend")
            .EolentOperation(Module, "tenantsTenantsReactivate", Tenancy.None, "Tenant", "Reactivate a suspended tenant. Reactivating an active tenant changes nothing.")
            .EmitsETag()
            .Produces<TenantResponse>(StatusCodes.Status200OK);
        return endpoints;
    }

    private static TenantResponse Show(Tenant tenant)
        => new(tenant.Id, tenant.Slug, tenant.Name, TenantService.StatusName(tenant.Status), tenant.SuspendedAt, tenant.Version, tenant.CreatedAt, tenant.UpdatedAt);

    private static async Task<IResult> CreateAsync(HttpContext context, TenantService service)
    {
        // A body that is not JSON is a Malformed validation error (the problem-details middleware); a body that is JSON but not valid is the validator's.
        var request = await context.Request.ReadFromJsonAsync<CreateTenant>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        var tenant = await service.CreateAsync(request, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(tenant);
        return Results.Created($"/api/v1/tenants/{tenant.Id}", Show(tenant));
    }

    private static async Task<IResult> GetAsync(string tenantId, HttpContext context, TenantService service)
    {
        var tenant = await service.GetRequiredAsync(ParseId(tenantId), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(tenant);
        var states = await AdministratorsAsync(context, [tenant.Id]).ConfigureAwait(false);
        return Results.Ok(Show(tenant) with { Administrator = Name(states, tenant.Id) });
    }

    private static async Task<IResult> UpdateAsync(string tenantId, HttpContext context, TenantService service)
    {
        var tenant = await service.GetRequiredAsync(ParseId(tenantId), context.RequestAborted).ConfigureAwait(false);

        // The precondition comes before the body is looked at: a stale or missing If-Match is 412 or 428 whatever the body says.
        context.Request.CheckIfMatch(tenant);

        var patch = await JsonSerializer.DeserializeAsync<JsonElement>(context.Request.Body, cancellationToken: context.RequestAborted).ConfigureAwait(false);
        if (patch.ValueKind != JsonValueKind.Object)
        {
            throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        }

        // JSON Merge Patch: a property that is absent is left alone; a value that is not text is invalid (the empty text fails the validator).
        var change = new UpdateTenant { Name = Text(patch, "name"), Slug = Text(patch, "slug") };
        await service.UpdateAsync(tenant, change, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(tenant);
        return Results.Ok(Show(tenant));
    }

    private static async Task<IResult> SuspendAsync(string tenantId, HttpContext context, TenantService service)
    {
        var tenant = await service.GetRequiredAsync(ParseId(tenantId), context.RequestAborted).ConfigureAwait(false);
        await service.SuspendAsync(tenant, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(tenant);
        return Results.Ok(Show(tenant));
    }

    private static async Task<IResult> ReactivateAsync(string tenantId, HttpContext context, TenantService service)
    {
        var tenant = await service.GetRequiredAsync(ParseId(tenantId), context.RequestAborted).ConfigureAwait(false);
        await service.ReactivateAsync(tenant, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(tenant);
        return Results.Ok(Show(tenant));
    }

    private static async Task<IResult> ListAsync(HttpContext context, TenantService service, ListCursorCodec codec)
    {
        var request = ListQueryParser.Parse(context.Request, Spec);
        var sort = request.Sort[0];
        if (request.Sort.Count > 1 || sort.Property != "createdAt" || !sort.Descending)
        {
            // Newest first only; add the sorts the list needs here and in Spec.
            throw new EolentValidationException([ValidationItem.InvalidParameter("sort")]);
        }

        // filter[status]: none or both names mean every tenant; one name filters.
        var names = request.Equal.TryGetValue("status", out var values) ? values.Select(static v => Convert.ToString(v, CultureInfo.InvariantCulture)).ToList() : [];
        var statuses = new List<TenantStatus>();
        foreach (var name in names)
        {
            statuses.Add(TenantService.ParseStatus(name) ?? throw new EolentValidationException([ValidationItem.InvalidParameter("filter[status]")]));
        }

        TenantStatus? status = statuses.Distinct().Count() == 1 ? statuses[0] : null;

        TenantPosition? after = null;
        if (request.Cursor is not null)
        {
            var position = codec.Decode(CursorPurpose, request, request.Cursor);
            if (position is null || position.Count != 2 || !Guid.TryParse(position[1], out var id)
                || !DateTimeOffset.TryParse(position[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var created))
            {
                throw new EolentValidationException([ValidationItem.InvalidParameter("cursor")]);
            }

            after = new TenantPosition(created, id);
        }

        int? total = request.IncludeTotal ? await service.CountAsync(status, request.Search, context.RequestAborted).ConfigureAwait(false) : null;
        var page = await service.ListAsync(request.Limit, after, status, request.Search, context.RequestAborted).ConfigureAwait(false);
        string? next = null;
        if (page.HasMore)
        {
            var last = page.Items[^1];
            next = codec.Encode(CursorPurpose, request, [last.CreatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture), last.Id.ToString()]);
        }

        var administrators = await AdministratorsAsync(context, [.. page.Items.Select(static t => t.Id)]).ConfigureAwait(false);
        return Results.Json(new TenantListResponse([.. page.Items.Select(t => Show(t) with { Administrator = Name(administrators, t.Id) })], next, total));
    }

    // Only the two reads report it. A host without the module that holds the roles says nothing.
    private static async Task<IReadOnlyDictionary<Guid, TenantAdministratorState>?> AdministratorsAsync(HttpContext context, IReadOnlyCollection<Guid> ids)
        => context.RequestServices.GetService<ITenantAdministratorReport>() is { } report ? await report.GetAsync(ids, context.RequestAborted).ConfigureAwait(false) : null;

    private static string? Name(IReadOnlyDictionary<Guid, TenantAdministratorState>? states, Guid tenantId) => states?[tenantId] switch
    {
        TenantAdministratorState.Active => "active",
        TenantAdministratorState.Invited => "invited",
        TenantAdministratorState.None => "none",
        _ => null,
    };

    private static string? Text(JsonElement patch, string name)
        => patch.TryGetProperty(name, out var value) ? (value.ValueKind == JsonValueKind.String ? value.GetString() : string.Empty) : null;

    // An id that is not a UUID names nothing: the same 404.
    private static Guid ParseId(string text) => Guid.TryParse(text, out var id) ? id : throw EolentException.NotFound();
}
