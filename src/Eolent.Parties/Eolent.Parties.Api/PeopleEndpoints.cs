using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Manifests;
using Eolent.Parties.Application;
using Eolent.Parties.Contracts;
using Eolent.Parties.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Eolent.Parties.Api;

/// <summary>
/// A person as the API shows it. The legacy identifier is never shown (PRD G1). <c>linkedCompanyId</c> is the company of kind <c>naturalPerson</c> that is the same human (C4). <c>companyIds</c> are the companies
/// the person is a member of today (P2). Both are filled on a single person and in a search, not in a plain list.
/// </summary>
public sealed record PersonResponse(
    Guid Id,
    string FirstName,
    string LastName,
    string? Title,
    string? Email,
    string? Phone,
    string? Language,
    string? Note,
    string Status,
    bool IsErased,
    Guid? LinkedCompanyId,
    IReadOnlyList<Guid> CompanyIds,
    string Version,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>The envelope of a list of people (spec/api-conventions.md section 5).</summary>
public sealed record PersonListResponse(IReadOnlyList<PersonResponse> Items, string? NextCursor, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TotalCount = null);

/// <summary>The operations on people (PRD P1 to P3, D1).</summary>
internal static class PeopleEndpoints
{
    private const string CursorPurpose = "parties-people";

    private static readonly ListQuerySpec Spec = new()
    {
        Filterable = [new ListFilterSpec("status")],
        Sortable = ["createdAt"],
        DefaultSort = new ListSort("createdAt", Descending: true),
        Searchable = true,
    };

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/people", (Func<HttpContext, PersonService, IMembershipLookup, ListCursorCodec, Task<IResult>>)ListAsync)
            .RequirePermission("Parties.People.Read")
            .EolentOperation(PartiesEndpoints.Module, "partiesPeopleList", Tenancy.TenantScoped, "Person", "The people of the current tenant: the active ones, or with filter[status]=active,deactivated; q searches by name and e-mail.")
            .EolentList(Spec)
            .Produces<PersonListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/people", (Func<HttpContext, PersonService, Task<IResult>>)CreateAsync)
            .RequirePermission("Parties.People.Create")
            .EolentOperation(PartiesEndpoints.Module, "partiesPeopleCreate", Tenancy.TenantScoped, "Person", "Create a person. A second person with the same e-mail is refused; one with the same name is refused unless confirmDistinct is true and the caller holds Parties.People.ConfirmDistinct.")
            .Idempotent()
            .Accepts<CreatePerson>("application/json")
            .EmitsETag()
            .Produces<PersonResponse>(StatusCodes.Status201Created);
        endpoints.MapGet("/api/v1/people/{personId}", (Func<string, HttpContext, PersonService, IMembershipLookup, Task<IResult>>)GetAsync)
            .RequirePermission("Parties.People.Read")
            .EolentOperation(PartiesEndpoints.Module, "partiesPeopleGet", Tenancy.TenantScoped, "Person", "One person of the current tenant.")
            .EmitsETag()
            .Produces<PersonResponse>(StatusCodes.Status200OK);
        endpoints.MapPatch("/api/v1/people/{personId}", (Func<string, HttpContext, PersonService, Task<IResult>>)UpdateAsync)
            .RequirePermission("Parties.People.Update")
            .EolentOperation(PartiesEndpoints.Module, "partiesPeopleUpdate", Tenancy.TenantScoped, "Person", "Change a person (JSON Merge Patch); confirmDistinct true confirms a namesake as a different human.")
            .Accepts<PersonPatchBody>("application/merge-patch+json", "application/json")
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<PersonResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/people/{personId}/deactivate", (Func<string, HttpContext, PersonService, Task<IResult>>)DeactivateAsync)
            .RequirePermission("Parties.People.Deactivate")
            .EolentOperation(PartiesEndpoints.Module, "partiesPeopleDeactivate", Tenancy.TenantScoped, "Person", "Deactivate a person: they stay readable and resolvable by id, and their memberships are not ended.")
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<PersonResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/people/{personId}/erase", (Func<string, HttpContext, PersonService, ErasureService, Task<IResult>>)EraseAsync)
            .RequirePermission("Parties.Erase")
            .EolentOperation(PartiesEndpoints.Module, "partiesPeopleErase", Tenancy.TenantScoped, "Person", "Erase a person for a data-protection request: their personal facts become placeholders and their legacy identifier is removed, the id and the memberships stay. The company of kind naturalPerson that is the same human is erased too. Cannot be undone.")
            .Idempotent()
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<PersonResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/people/{personId}/reactivate", (Func<string, HttpContext, PersonService, Task<IResult>>)ReactivateAsync)
            .RequirePermission("Parties.People.Deactivate")
            .EolentOperation(PartiesEndpoints.Module, "partiesPeopleReactivate", Tenancy.TenantScoped, "Person", "Reactivate a deactivated person.")
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<PersonResponse>(StatusCodes.Status200OK);
    }

    /// <summary>The body of a person change, for the OpenAPI description: every property is optional and <c>null</c> clears it (not the names).</summary>
    public sealed record PersonPatchBody(string? FirstName, string? LastName, string? Title, string? Email, string? Phone, string? Language, string? Note, bool? ConfirmDistinct);

    private static PersonResponse Show(Person p, Guid? linkedCompanyId = null, IReadOnlyList<Guid>? companyIds = null) => new(p.Id, p.FirstName, p.LastName, p.Title, p.Email, p.Phone, p.Language, p.Note, p.Status, p.IsErased, linkedCompanyId, companyIds ?? [], p.Version, p.CreatedAt, p.UpdatedAt);

    private static async Task<IReadOnlyList<Guid>> CompaniesOfAsync(IMembershipLookup memberships, Guid personId, CancellationToken cancellationToken)
        => [.. (await memberships.GetForPersonAsync(personId, null, cancellationToken).ConfigureAwait(false)).Select(static m => m.CompanyId).Distinct()];

    private static async Task<IResult> CreateAsync(HttpContext context, PersonService service)
    {
        var request = await context.Request.ReadFromJsonAsync<CreatePerson>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        var person = await service.CreateAsync(request, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(person);
        return Results.Created($"/api/v1/people/{person.Id}", Show(person));
    }

    private static async Task<IResult> GetAsync(string personId, HttpContext context, PersonService service, IMembershipLookup memberships)
    {
        var person = await service.GetRequiredAsync(ParseId(personId), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(person);
        return Results.Ok(Show(person, await service.FindLinkedCompanyAsync(person.Id, context.RequestAborted).ConfigureAwait(false), await CompaniesOfAsync(memberships, person.Id, context.RequestAborted).ConfigureAwait(false)));
    }

    private static async Task<IResult> UpdateAsync(string personId, HttpContext context, PersonService service)
    {
        var body = await JsonSerializer.DeserializeAsync<JsonElement>(context.Request.Body, cancellationToken: context.RequestAborted).ConfigureAwait(false);
        var person = await service.InSerializableAsync(async token =>
        {
            var loaded = await service.GetRequiredAsync(ParseId(personId), token).ConfigureAwait(false);
            context.Request.CheckIfMatch(loaded);
            await service.UpdateAsync(loaded, MergePatch.Read(body, PersonDraft.PatchNames, PersonDraft.PatchBooleans), token).ConfigureAwait(false);
            return loaded;
        }, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(person);
        return Results.Ok(Show(person, await service.FindLinkedCompanyAsync(person.Id, context.RequestAborted).ConfigureAwait(false)));
    }

    private static async Task<IResult> DeactivateAsync(string personId, HttpContext context, PersonService service)
    {
        var person = await service.GetRequiredAsync(ParseId(personId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(person);
        await service.DeactivateAsync(person, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(person);
        return Results.Ok(Show(person, await service.FindLinkedCompanyAsync(person.Id, context.RequestAborted).ConfigureAwait(false)));
    }

    private static async Task<IResult> EraseAsync(string personId, HttpContext context, PersonService service, ErasureService erasure)
    {
        var person = await service.GetRequiredAsync(ParseId(personId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(person);
        await erasure.ErasePersonAsync(person, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(person);
        return Results.Ok(Show(person));
    }

    private static async Task<IResult> ReactivateAsync(string personId, HttpContext context, PersonService service)
    {
        var person = await service.GetRequiredAsync(ParseId(personId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(person);
        await service.ReactivateAsync(person, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(person);
        return Results.Ok(Show(person, await service.FindLinkedCompanyAsync(person.Id, context.RequestAborted).ConfigureAwait(false)));
    }

    private static async Task<IResult> ListAsync(HttpContext context, PersonService service, IMembershipLookup memberships, ListCursorCodec codec)
    {
        var request = ListQueryParser.Parse(context.Request, Spec);
        var sort = request.Sort[0];
        if (request.Sort.Count > 1 || sort.Property != "createdAt" || !sort.Descending)
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("sort")]);
        }

        var statuses = request.Equal.TryGetValue("status", out var values) ? values.Select(static v => Convert.ToString(v, CultureInfo.InvariantCulture)).ToList() : ["active"];
        var includeDeactivated = statuses.Contains("deactivated");
        if (statuses.Any(static s => s is not ("active" or "deactivated")) || (includeDeactivated && !statuses.Contains("active")))
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("filter[status]")]);
        }

        if (request.Search is { } text)
        {
            var found = await service.SearchPeopleAsync(text, request.Limit, includeDeactivated, context.RequestAborted).ConfigureAwait(false);
            var shown = new List<PersonResponse>();
            foreach (var person in found)
            {
                shown.Add(Show(person, null, await CompaniesOfAsync(memberships, person.Id, context.RequestAborted).ConfigureAwait(false)));
            }

            return Results.Json(new PersonListResponse(shown, null));
        }

        PersonPosition? after = null;
        if (request.Cursor is not null)
        {
            var position = codec.Decode(CursorPurpose, request, request.Cursor);
            if (position is null || position.Count != 2 || !Guid.TryParse(position[1], out var id)
                || !DateTimeOffset.TryParse(position[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var created))
            {
                throw new EolentValidationException([ValidationItem.InvalidParameter("cursor")]);
            }

            after = new PersonPosition(created, id);
        }

        int? total = request.IncludeTotal ? await service.CountAsync(includeDeactivated, context.RequestAborted).ConfigureAwait(false) : null;
        var page = await service.ListAsync(request.Limit, after, includeDeactivated, context.RequestAborted).ConfigureAwait(false);
        string? next = null;
        if (page.HasMore)
        {
            var last = page.Items[^1];
            next = codec.Encode(CursorPurpose, request, [last.CreatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture), last.Id.ToString()]);
        }

        return Results.Json(new PersonListResponse([.. page.Items.Select(static p => Show(p))], next, total));
    }

    private static Guid ParseId(string text) => Guid.TryParse(text, out var id) ? id : throw EolentException.NotFound();
}
