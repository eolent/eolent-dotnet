using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Manifests;
using AppPrefix.ModuleName.Application;
using AppPrefix.ModuleName.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace AppPrefix.ModuleName.Api;

/// <summary>An entity as the API shows it: <c>id</c>, <c>createdAt</c> and <c>updatedAt</c> are on every persisted resource (spec/api-conventions.md section 4); <c>version</c> is the concurrency token (section 7), also sent as the <c>ETag</c>.</summary>
public sealed record EntityNameResponse(Guid Id, string Name, string Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary>The envelope of a list (spec/api-conventions.md section 5).</summary>
public sealed record EntityNameListResponse(IReadOnlyList<EntityNameResponse> Items, string? NextCursor, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TotalCount = null);

/// <summary>
/// The operations of the entity. Each is declared once, with <c>EolentOperation</c>: the OpenAPI description and the manifest <c>operations</c> are generated from these declarations
/// (run the module's tests with <c>EOLENT_UPDATE_MANIFESTS=1</c> to rewrite <c>module.json</c>, then build and run them again to check).
/// </summary>
public static class EntityNameEndpoints
{
    private const string Module = ModuleNameEndpoints.Module;

    private const string CursorPurpose = "modulekey-entityplural";

    private static readonly ListQuerySpec Spec = new()
    {
        Sortable = ["createdAt"],
        Filterable = [new ListFilterSpec("id", ListFilterType.Uuid)],
        DefaultSort = new ListSort("createdAt", Descending: true),
    };

    /// <summary>Maps the operations of the entity.</summary>
    public static IEndpointRouteBuilder MapEntityNameOperations(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapGet("/api/v1/entityplural", (Func<HttpContext, EntityNameService, ListCursorCodec, Task<IResult>>)ListAsync)
            .RequirePermission("ModuleName.EntityPlural.Read")
            .EolentOperation(Module, "modulekeyEntityPluralList", Tenancy.TenantScoped, "EntityName", "The EntityPlural of the current tenant.")
            .EolentList(Spec)
            .Produces<EntityNameListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/entityplural", (Func<HttpContext, EntityNameService, Task<IResult>>)CreateAsync)
            .RequirePermission("ModuleName.EntityPlural.Create")
            .EolentOperation(Module, "modulekeyEntityPluralCreate", Tenancy.TenantScoped, "EntityName", "Create a EntityName.")
            .Idempotent()
            .Accepts<CreateEntityName>("application/json")
            .EmitsETag()
            .Produces<EntityNameResponse>(StatusCodes.Status201Created);
        endpoints.MapGet("/api/v1/entityplural/{entitynameId}", (Func<string, HttpContext, EntityNameService, Task<IResult>>)GetAsync)
            .RequirePermission("ModuleName.EntityPlural.Read")
            .EolentOperation(Module, "modulekeyEntityPluralGet", Tenancy.TenantScoped, "EntityName", "One EntityName of the current tenant.")
            .EmitsETag()
            .Produces<EntityNameResponse>(StatusCodes.Status200OK);
        endpoints.MapPatch("/api/v1/entityplural/{entitynameId}", (Func<string, HttpContext, EntityNameService, Task<IResult>>)UpdateAsync)
            .RequirePermission("ModuleName.EntityPlural.Update")
            .EolentOperation(Module, "modulekeyEntityPluralUpdate", Tenancy.TenantScoped, "EntityName", "Change a EntityName (JSON Merge Patch).")
            .Accepts<UpdateEntityName>("application/merge-patch+json", "application/json")
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<EntityNameResponse>(StatusCodes.Status200OK);
        return endpoints;
    }

    private static EntityNameResponse Show(EntityName entity) => new(entity.Id, entity.Name, entity.Version, entity.CreatedAt, entity.UpdatedAt);

    private static async Task<IResult> CreateAsync(HttpContext context, EntityNameService service)
    {
        // A body that is not JSON is a Malformed validation error (the problem-details middleware); a body that is JSON but not valid is the validator's.
        var request = await context.Request.ReadFromJsonAsync<CreateEntityName>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        var entity = await service.CreateAsync(request, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(entity);
        return Results.Created($"/api/v1/entityplural/{entity.Id}", Show(entity));
    }

    private static async Task<IResult> GetAsync(string entitynameId, HttpContext context, EntityNameService service)
    {
        var entity = await service.GetRequiredAsync(ParseId(entitynameId), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(entity);
        return Results.Ok(Show(entity));
    }

    private static async Task<IResult> UpdateAsync(string entitynameId, HttpContext context, EntityNameService service)
    {
        var entity = await service.GetRequiredAsync(ParseId(entitynameId), context.RequestAborted).ConfigureAwait(false);

        // The precondition comes before the body is looked at: a stale or missing If-Match is 412 or 428 whatever the body says.
        context.Request.CheckIfMatch(entity);

        var patch = await JsonSerializer.DeserializeAsync<JsonElement>(context.Request.Body, cancellationToken: context.RequestAborted).ConfigureAwait(false);
        if (patch.ValueKind != JsonValueKind.Object)
        {
            throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        }

        // JSON Merge Patch: a property that is absent is left alone; a name that is not text is invalid.
        string? name = null;
        if (patch.TryGetProperty("name", out var value))
        {
            name = value.ValueKind == JsonValueKind.String ? value.GetString() : string.Empty;
        }

        await service.UpdateAsync(entity, new UpdateEntityName { Name = name }, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(entity);
        return Results.Ok(Show(entity));
    }

    private static async Task<IResult> ListAsync(HttpContext context, EntityNameService service, ListCursorCodec codec)
    {
        var request = ListQueryParser.Parse(context.Request, Spec);
        var sort = request.Sort[0];
        if (request.Sort.Count > 1 || sort.Property != "createdAt" || !sort.Descending)
        {
            // The template lists newest first only; add the sorts the entity needs here and in Spec.
            throw new EolentValidationException([ValidationItem.InvalidParameter("sort")]);
        }

        EntityNamePosition? after = null;
        if (request.Cursor is not null)
        {
            var position = codec.Decode(CursorPurpose, request, request.Cursor);
            if (position is null || position.Count != 2 || !Guid.TryParse(position[1], out var id)
                || !DateTimeOffset.TryParse(position[0], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var created))
            {
                throw new EolentValidationException([ValidationItem.InvalidParameter("cursor")]);
            }

            after = new EntityNamePosition(created, id);
        }

        // filter[id]=a,b: the names of many rows are read at once this way. The parser has already checked that each is a UUID.
        Guid[]? ids = request.Equal.TryGetValue("id", out var values) ? [.. values.Cast<Guid>()] : null;
        int? total = request.IncludeTotal ? await service.CountAsync(ids, context.RequestAborted).ConfigureAwait(false) : null;
        var page = await service.ListAsync(request.Limit, after, ids, context.RequestAborted).ConfigureAwait(false);
        string? next = null;
        if (page.HasMore)
        {
            var last = page.Items[^1];
            next = codec.Encode(CursorPurpose, request, [last.CreatedAt.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture), last.Id.ToString()]);
        }

        return Results.Json(new EntityNameListResponse([.. page.Items.Select(Show)], next, total));
    }

    // An id that is not a UUID names nothing, like an id of another tenant: the same 404.
    private static Guid ParseId(string text) => Guid.TryParse(text, out var id) ? id : throw EolentException.NotFound();
}
