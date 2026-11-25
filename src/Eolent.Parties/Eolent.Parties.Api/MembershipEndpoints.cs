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
using Eolent.Parties.Application;
using Eolent.Parties.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Eolent.Parties.Api;

/// <summary>A relationship name as the API shows it: the code and the display name per language.</summary>
public sealed record RelationshipNameResponse(Guid Id, string Code, bool IsActive, IReadOnlyDictionary<string, string> Texts, string Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary>The list of relationship names: a tenant has a handful, so it is one page.</summary>
public sealed record RelationshipNameListResponse(IReadOnlyList<RelationshipNameResponse> Items);

/// <summary>A membership as the API shows it. The legacy identifier is never shown (PRD G1). <c>isCurrent</c> is true when the membership is in force today.</summary>
public sealed record MembershipResponse(
    Guid Id,
    Guid CompanyId,
    Guid PersonId,
    Guid RelationshipNameId,
    string? Position,
    DateOnly ValidFrom,
    DateOnly? ValidTo,
    Guid? ReportsToMembershipId,
    bool IsCurrent,
    string Version,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>The envelope of a list of memberships (spec/api-conventions.md section 5).</summary>
public sealed record MembershipListResponse(IReadOnlyList<MembershipResponse> Items, string? NextCursor, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TotalCount = null);

/// <summary>Memberships without paging: the nodes of a company's hierarchy, the direct reports and the chain of managers (PRD M5).</summary>
public sealed record MembershipSetResponse(IReadOnlyList<MembershipResponse> Items);

/// <summary>The operations on relationship names and memberships (PRD R1, R2, M1 to M7).</summary>
internal static class MembershipEndpoints
{
    private const string CursorPurpose = "parties-memberships";

    private static readonly ListQuerySpec Spec = new()
    {
        Filterable =
        [
            new ListFilterSpec("companyId", ListFilterType.Uuid),
            new ListFilterSpec("personId", ListFilterType.Uuid),
            new ListFilterSpec("relationshipNameId", ListFilterType.Uuid),
            new ListFilterSpec("asOf"),
        ],
        Sortable = ["createdAt"],
        DefaultSort = new ListSort("createdAt", Descending: true),
    };

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        MapNames(endpoints);
        endpoints.MapGet("/api/v1/memberships", (Func<HttpContext, MembershipService, TimeProvider, ListCursorCodec, Task<IResult>>)ListAsync)
            .RequirePermission("Parties.Memberships.Read")
            .EolentOperation(PartiesEndpoints.Module, "partiesMembershipsList", Tenancy.TenantScoped, "Membership", "The memberships of the current tenant in force today; filter[asOf]=2026-01-31 for a day, filter[asOf]=all for the whole history, and filter[companyId], filter[personId], filter[relationshipNameId].")
            .EolentList(Spec)
            .Produces<MembershipListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/memberships", (Func<HttpContext, MembershipService, TimeProvider, Task<IResult>>)CreateAsync)
            .RequirePermission("Parties.Memberships.Create")
            .EolentOperation(PartiesEndpoints.Module, "partiesMembershipsCreate", Tenancy.TenantScoped, "Membership", "Link a person to a company with a relationship name and a period, optionally under another membership of the same company.")
            .Idempotent()
            .Accepts<CreateMembership>("application/json")
            .EmitsETag()
            .Produces<MembershipResponse>(StatusCodes.Status201Created);
        endpoints.MapGet("/api/v1/memberships/{membershipId}", (Func<string, HttpContext, MembershipService, TimeProvider, Task<IResult>>)GetAsync)
            .RequirePermission("Parties.Memberships.Read")
            .EolentOperation(PartiesEndpoints.Module, "partiesMembershipsGet", Tenancy.TenantScoped, "Membership", "One membership of the current tenant.")
            .EmitsETag()
            .Produces<MembershipResponse>(StatusCodes.Status200OK);
        endpoints.MapPatch("/api/v1/memberships/{membershipId}", (Func<string, HttpContext, MembershipService, TimeProvider, Task<IResult>>)UpdateAsync)
            .RequirePermission("Parties.Memberships.Update")
            .EolentOperation(PartiesEndpoints.Module, "partiesMembershipsUpdate", Tenancy.TenantScoped, "Membership", "Change the position, the first day or the manager of a membership (JSON Merge Patch).")
            .Accepts<MembershipPatchBody>("application/merge-patch+json", "application/json")
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<MembershipResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/memberships/{membershipId}/end", (Func<string, HttpContext, MembershipService, TimeProvider, Task<IResult>>)EndAsync)
            .RequirePermission("Parties.Memberships.End")
            .EolentOperation(PartiesEndpoints.Module, "partiesMembershipsEnd", Tenancy.TenantScoped, "Membership", "End a membership on a day. A membership with subordinates still in force after that day cannot be ended.")
            .Accepts<EndMembership>("application/json")
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<MembershipResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/memberships/{membershipId}/reopen", (Func<string, HttpContext, MembershipService, TimeProvider, Task<IResult>>)ReopenAsync)
            .RequirePermission("Parties.Memberships.Update")
            .EolentOperation(PartiesEndpoints.Module, "partiesMembershipsReopen", Tenancy.TenantScoped, "Membership", "Clear the last day of a membership again, when the rules of overlap still hold.")
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<MembershipResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/memberships/{membershipId}/direct-reports", (Func<string, HttpContext, MembershipService, TimeProvider, Task<IResult>>)DirectReportsAsync)
            .RequirePermission("Parties.Memberships.Read")
            .EolentOperation(PartiesEndpoints.Module, "partiesMembershipsDirectReports", Tenancy.TenantScoped, "Membership", "The memberships that report directly to this one, in force today (filter[asOf]=day or all).")
            .Produces<MembershipSetResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/memberships/{membershipId}/managers", (Func<string, HttpContext, MembershipService, TimeProvider, Task<IResult>>)ManagersAsync)
            .RequirePermission("Parties.Memberships.Read")
            .EolentOperation(PartiesEndpoints.Module, "partiesMembershipsManagers", Tenancy.TenantScoped, "Membership", "The chain of managers above a membership, the nearest first.")
            .Produces<MembershipSetResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/companies/{companyId}/hierarchy", (Func<string, HttpContext, MembershipService, TimeProvider, Task<IResult>>)HierarchyAsync)
            .RequirePermission("Parties.Memberships.Read")
            .EolentOperation(PartiesEndpoints.Module, "partiesCompaniesHierarchy", Tenancy.TenantScoped, "Membership", "The reporting tree of a company as a list of memberships that each name their manager: in force today, on a day (asOf=2026-01-31) or the whole history (asOf=all).")
            .WithQueryParameter("asOf", "string", "A day (2026-01-31) for the tree in force on it, or all for the whole history; absent means today.")
            .Produces<MembershipSetResponse>(StatusCodes.Status200OK);
    }

    private static void MapNames(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/relationship-names", (Func<HttpContext, RelationshipNameService, Task<IResult>>)ListNamesAsync)
            .RequirePermission("Parties.Memberships.Read")
            .EolentOperation(PartiesEndpoints.Module, "partiesRelationshipNamesList", Tenancy.TenantScoped, "RelationshipName", "The relationship names of the tenant; includeDeactivated=true adds the deactivated ones. A tenant starts with none until the starting set is added (starting-set) or a write needs a name.")
            .WithQueryParameter("includeDeactivated", "boolean", "true adds the deactivated records to the answer.").Produces<RelationshipNameListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/relationship-names/starting-set", (Func<HttpContext, RelationshipNameService, Task<IResult>>)SeedNamesAsync)
            .RequirePermission("Parties.RelationshipNames.Manage")
            .EolentOperation(PartiesEndpoints.Module, "partiesRelationshipNamesSeed", Tenancy.TenantScoped, "RelationshipName", "Add the starting set (owner, director, employee, contact, accountant) when the tenant has no relationship name yet, and answer the names. Safe to repeat.")
            .Produces<RelationshipNameListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/relationship-names", (Func<HttpContext, RelationshipNameService, Task<IResult>>)CreateNameAsync)
            .RequirePermission("Parties.RelationshipNames.Manage")
            .EolentOperation(PartiesEndpoints.Module, "partiesRelationshipNamesCreate", Tenancy.TenantScoped, "RelationshipName", "Add a relationship name: a code and a display name per language.")
            .Idempotent()
            .Accepts<CreateRelationshipName>("application/json")
            .EmitsETag()
            .Produces<RelationshipNameResponse>(StatusCodes.Status201Created);
        endpoints.MapGet("/api/v1/relationship-names/{relationshipNameId}", (Func<string, HttpContext, RelationshipNameService, Task<IResult>>)GetNameAsync)
            .RequirePermission("Parties.Memberships.Read")
            .EolentOperation(PartiesEndpoints.Module, "partiesRelationshipNamesGet", Tenancy.TenantScoped, "RelationshipName", "One relationship name.")
            .EmitsETag()
            .Produces<RelationshipNameResponse>(StatusCodes.Status200OK);
        endpoints.MapPatch("/api/v1/relationship-names/{relationshipNameId}", (Func<string, HttpContext, RelationshipNameService, Task<IResult>>)RenameAsync)
            .RequirePermission("Parties.RelationshipNames.Manage")
            .EolentOperation(PartiesEndpoints.Module, "partiesRelationshipNamesUpdate", Tenancy.TenantScoped, "RelationshipName", "Rename a relationship name: texts maps a language to its display name, null removes a language. The code does not change.")
            .Accepts<RelationshipNamePatchBody>("application/merge-patch+json", "application/json")
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<RelationshipNameResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/relationship-names/{relationshipNameId}/deactivate", (Func<string, HttpContext, RelationshipNameService, Task<IResult>>)DeactivateNameAsync)
            .RequirePermission("Parties.RelationshipNames.Manage")
            .EolentOperation(PartiesEndpoints.Module, "partiesRelationshipNamesDeactivate", Tenancy.TenantScoped, "RelationshipName", "Deactivate a relationship name: it is no longer offered for new memberships and stays on the existing ones.")
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<RelationshipNameResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/relationship-names/{relationshipNameId}/reactivate", (Func<string, HttpContext, RelationshipNameService, Task<IResult>>)ReactivateNameAsync)
            .RequirePermission("Parties.RelationshipNames.Manage")
            .EolentOperation(PartiesEndpoints.Module, "partiesRelationshipNamesReactivate", Tenancy.TenantScoped, "RelationshipName", "Reactivate a relationship name.")
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<RelationshipNameResponse>(StatusCodes.Status200OK);
    }

    /// <summary>The body of a relationship name change, for the OpenAPI description.</summary>
    public sealed record RelationshipNamePatchBody(IReadOnlyDictionary<string, string?>? Texts);

    /// <summary>The body of a membership change, for the OpenAPI description: <c>null</c> clears the position or the manager.</summary>
    public sealed record MembershipPatchBody(string? Position, DateOnly? ValidFrom, Guid? ReportsToMembershipId);

    private static RelationshipNameResponse ShowName(RelationshipName n) => new(n.Id, n.Code, n.IsActive, n.Texts.OrderBy(static t => t.Language, StringComparer.Ordinal).ToDictionary(static t => t.Language, static t => t.Text), n.Version, n.CreatedAt, n.UpdatedAt);

    private static MembershipResponse Show(Membership m, DateOnly today) => new(m.Id, m.CompanyId, m.PersonId, m.RelationshipNameId, m.Position, m.ValidFrom, m.ValidTo, m.ReportsToMembershipId, m.IsCurrentOn(today), m.Version, m.CreatedAt, m.UpdatedAt);

    private static DateOnly Today(TimeProvider time) => DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);

    // The day a read is about: today, a day given as yyyy-MM-dd, or the whole history ("all", returned as null).
    private static (DateOnly? AsOf, bool History) ParseAsOf(string? text, TimeProvider time, string parameter)
    {
        if (string.IsNullOrEmpty(text))
        {
            return (Today(time), false);
        }

        if (text == "all")
        {
            return (null, true);
        }

        return DateOnly.TryParseExact(text, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? (day, false) : throw new EolentValidationException([ValidationItem.InvalidParameter(parameter)]);
    }

    private static async Task<IResult> ListNamesAsync(HttpContext context, RelationshipNameService service)
    {
        var all = bool.TryParse(context.Request.Query["includeDeactivated"], out var includeDeactivated) && includeDeactivated;
        var names = await service.ListAsync(all, context.RequestAborted).ConfigureAwait(false);
        return Results.Json(new RelationshipNameListResponse([.. names.Select(ShowName)]));
    }

    private static async Task<IResult> SeedNamesAsync(HttpContext context, RelationshipNameService service)
        => Results.Json(new RelationshipNameListResponse([.. (await service.SeedAsync(context.RequestAborted).ConfigureAwait(false)).Select(ShowName)]));

    private static async Task<IResult> CreateNameAsync(HttpContext context, RelationshipNameService service)
    {
        var request = await context.Request.ReadFromJsonAsync<CreateRelationshipName>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        var name = await service.CreateAsync(request, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(name);
        return Results.Created($"/api/v1/relationship-names/{name.Id}", ShowName(name));
    }

    private static async Task<IResult> GetNameAsync(string relationshipNameId, HttpContext context, RelationshipNameService service)
    {
        var name = await service.GetRequiredAsync(ParseId(relationshipNameId), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(name);
        return Results.Ok(ShowName(name));
    }

    private static async Task<IResult> RenameAsync(string relationshipNameId, HttpContext context, RelationshipNameService service)
    {
        var raw = await RequestBodies.ReadAsync(context).ConfigureAwait(false);
        var name = await service.InSerializableAsync(async token =>
        {
            var loaded = await service.GetRequiredAsync(ParseId(relationshipNameId), token).ConfigureAwait(false);
            context.Request.CheckIfMatch(loaded);
            var body = RequestBodies.Json(raw);
            if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("texts", out var texts) || texts.ValueKind != JsonValueKind.Object)
            {
                throw new EolentValidationException([ValidationItem.Invalid("texts")]);
            }

            var map = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var property in texts.EnumerateObject())
            {
                map[property.Name] = property.Value.ValueKind switch
                {
                    JsonValueKind.Null => null,
                    JsonValueKind.String => property.Value.GetString(),
                    _ => throw new EolentValidationException([ValidationItem.Invalid("texts")]),
                };
            }

            await service.RenameAsync(loaded, map, token).ConfigureAwait(false);
            return loaded;
        }, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(name);
        return Results.Ok(ShowName(name));
    }

    private static async Task<IResult> DeactivateNameAsync(string relationshipNameId, HttpContext context, RelationshipNameService service)
    {
        var name = await service.GetRequiredAsync(ParseId(relationshipNameId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(name);
        await service.DeactivateAsync(name, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(name);
        return Results.Ok(ShowName(name));
    }

    private static async Task<IResult> ReactivateNameAsync(string relationshipNameId, HttpContext context, RelationshipNameService service)
    {
        var name = await service.GetRequiredAsync(ParseId(relationshipNameId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(name);
        await service.ReactivateAsync(name, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(name);
        return Results.Ok(ShowName(name));
    }

    private static async Task<IResult> CreateAsync(HttpContext context, MembershipService service, TimeProvider time)
    {
        var request = await context.Request.ReadFromJsonAsync<CreateMembership>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        var membership = await service.CreateAsync(request, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(membership);
        return Results.Created($"/api/v1/memberships/{membership.Id}", Show(membership, Today(time)));
    }

    private static async Task<IResult> GetAsync(string membershipId, HttpContext context, MembershipService service, TimeProvider time)
    {
        var membership = await service.GetRequiredAsync(ParseId(membershipId), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(membership);
        return Results.Ok(Show(membership, Today(time)));
    }

    private static async Task<IResult> UpdateAsync(string membershipId, HttpContext context, MembershipService service, TimeProvider time)
    {
        var body = await RequestBodies.ReadAsync(context).ConfigureAwait(false);
        var membership = await service.InSerializableAsync(async token =>
        {
            var loaded = await service.GetRequiredAsync(ParseId(membershipId), token).ConfigureAwait(false);
            context.Request.CheckIfMatch(loaded);
            await service.UpdateAsync(loaded, MergePatch.Read(RequestBodies.Json(body), MembershipDraft.PatchNames), token).ConfigureAwait(false);
            return loaded;
        }, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(membership);
        return Results.Ok(Show(membership, Today(time)));
    }

    private static async Task<IResult> EndAsync(string membershipId, HttpContext context, MembershipService service, TimeProvider time)
    {
        var body = await RequestBodies.ReadAsync(context).ConfigureAwait(false);
        var membership = await service.InSerializableAsync(async token =>
        {
            var loaded = await service.GetRequiredAsync(ParseId(membershipId), token).ConfigureAwait(false);
            context.Request.CheckIfMatch(loaded);
            await service.EndAsync(loaded, RequestBodies.Typed<EndMembership>(context, body), token).ConfigureAwait(false);
            return loaded;
        }, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(membership);
        return Results.Ok(Show(membership, Today(time)));
    }

    private static async Task<IResult> ReopenAsync(string membershipId, HttpContext context, MembershipService service, TimeProvider time)
    {
        var membership = await service.InSerializableAsync(async token =>
        {
            var loaded = await service.GetRequiredAsync(ParseId(membershipId), token).ConfigureAwait(false);
            context.Request.CheckIfMatch(loaded);
            await service.ReopenAsync(loaded, token).ConfigureAwait(false);
            return loaded;
        }, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(membership);
        return Results.Ok(Show(membership, Today(time)));
    }

    private static async Task<IResult> DirectReportsAsync(string membershipId, HttpContext context, MembershipService service, TimeProvider time)
    {
        var membership = await service.GetRequiredAsync(ParseId(membershipId), context.RequestAborted).ConfigureAwait(false);
        var (asOf, history) = ParseAsOf(context.Request.Query["filter[asOf]"], time, "filter[asOf]");
        var reports = await service.GetDirectReportsAsync(membership, asOf, history, context.RequestAborted).ConfigureAwait(false);
        return Results.Json(new MembershipSetResponse([.. reports.Select(m => Show(m, Today(time)))]));
    }

    private static async Task<IResult> ManagersAsync(string membershipId, HttpContext context, MembershipService service, TimeProvider time)
    {
        var membership = await service.GetRequiredAsync(ParseId(membershipId), context.RequestAborted).ConfigureAwait(false);
        var chain = await service.GetManagerChainAsync(membership, context.RequestAborted).ConfigureAwait(false);
        return Results.Json(new MembershipSetResponse([.. chain.Select(m => Show(m, Today(time)))]));
    }

    private static async Task<IResult> HierarchyAsync(string companyId, HttpContext context, MembershipService service, TimeProvider time)
    {
        var (asOf, history) = ParseAsOf(context.Request.Query["asOf"], time, "asOf");
        var nodes = await service.GetHierarchyAsync(ParseId(companyId), asOf, history, context.RequestAborted).ConfigureAwait(false);
        return Results.Json(new MembershipSetResponse([.. nodes.Select(m => Show(m, Today(time)))]));
    }

    private static async Task<IResult> ListAsync(HttpContext context, MembershipService service, TimeProvider time, ListCursorCodec codec)
    {
        var request = ListQueryParser.Parse(context.Request, Spec);
        var sort = request.Sort[0];
        if (request.Sort.Count > 1 || sort.Property != "createdAt" || !sort.Descending)
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("sort")]);
        }

        Guid? One(string name) => request.Equal.TryGetValue(name, out var values) && values.Count == 1 && values[0] is Guid id ? id : null;
        var asOfText = request.Equal.TryGetValue("asOf", out var asOfValues) && asOfValues.Count == 1 ? Convert.ToString(asOfValues[0], CultureInfo.InvariantCulture) : null;
        var (asOf, _) = ParseAsOf(asOfText, time, "filter[asOf]");
        var filter = new MembershipFilter(One("companyId"), One("personId"), One("relationshipNameId"), asOf);
        MembershipPosition? after = null;
        if (request.Cursor is not null)
        {
            var position = codec.Decode(CursorPurpose, request, request.Cursor);
            if (position is null || position.Count != 2 || !Guid.TryParse(position[1], out var id)
                || !DateTimeOffset.TryParse(position[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var created))
            {
                throw new EolentValidationException([ValidationItem.InvalidParameter("cursor")]);
            }

            after = new MembershipPosition(created, id);
        }

        int? total = request.IncludeTotal ? await service.CountAsync(filter, context.RequestAborted).ConfigureAwait(false) : null;
        var page = await service.ListAsync(request.Limit, after, filter, context.RequestAborted).ConfigureAwait(false);
        string? next = null;
        if (page.HasMore)
        {
            var last = page.Items[^1];
            next = codec.Encode(CursorPurpose, request, [last.CreatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture), last.Id.ToString()]);
        }

        return Results.Json(new MembershipListResponse([.. page.Items.Select(m => Show(m, Today(time)))], next, total));
    }

    private static Guid ParseId(string text) => Guid.TryParse(text, out var id) ? id : throw EolentException.NotFound();
}
