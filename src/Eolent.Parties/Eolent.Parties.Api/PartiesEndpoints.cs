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

/// <summary>An address as the API shows it.</summary>
public sealed record AddressResponse(Guid Id, string Type, string Line1, string? Line2, string City, string? PostalCode, string? Region, string Country, bool IsPrimary);

/// <summary>
/// A company as the API shows it: <c>id</c>, <c>createdAt</c> and <c>updatedAt</c> are on every persisted resource (spec/api-conventions.md section 4); <c>version</c> is the concurrency token (section 7), also sent as the <c>ETag</c>.
/// The legacy identifier is never shown (PRD G1).
/// </summary>
public sealed record CompanyResponse(
    Guid Id,
    string Name,
    string Kind,
    string? RegistrationNumber,
    string? TaxNumber,
    string? Country,
    string? Email,
    string? Phone,
    string? Language,
    string? Note,
    string Status,
    bool IsErased,
    IReadOnlyList<AddressResponse> Addresses,
    string Version,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>The envelope of a list (spec/api-conventions.md section 5).</summary>
public sealed record CompanyListResponse(IReadOnlyList<CompanyResponse> Items, string? NextCursor, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TotalCount = null);

/// <summary>
/// The operations of the module. Each is declared once, with <c>EolentOperation</c>: the OpenAPI description and the manifest <c>operations</c> are generated from these declarations
/// (run the module's tests with <c>EOLENT_UPDATE_MANIFESTS=1</c> to rewrite <c>module.json</c>, then build and run them again to check).
/// </summary>
public static class PartiesEndpoints
{
    /// <summary>The module's manifest name.</summary>
    public const string Module = "parties";

    private const string CursorPurpose = "parties-companies";

    private static readonly ListQuerySpec CompanySpec = new()
    {
        Filterable = [new ListFilterSpec("status")],
        Sortable = ["createdAt"],
        DefaultSort = new ListSort("createdAt", Descending: true),
        Searchable = true,
    };

    /// <summary>Maps the operations of the module.</summary>
    public static IEndpointRouteBuilder MapEolentParties(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapGet("/api/v1/companies", (Func<HttpContext, CompanyService, ListCursorCodec, Task<IResult>>)ListCompaniesAsync)
            .RequirePermission("Parties.Companies.Read")
            .EolentOperation(Module, "partiesCompaniesList", Tenancy.TenantScoped, "Company", "The companies of the current tenant: the active ones, or with filter[status]=deactivated or filter[status]=active,deactivated; q searches by name, registration number, tax number and e-mail.")
            .EolentList(CompanySpec)
            .Produces<CompanyListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/companies", (Func<HttpContext, CompanyService, Task<IResult>>)CreateCompanyAsync)
            .RequirePermission("Parties.Companies.Create")
            .EolentOperation(Module, "partiesCompaniesCreate", Tenancy.TenantScoped, "Company", "Create a company.")
            .Idempotent()
            .Accepts<CreateCompany>("application/json")
            .EmitsETag()
            .Produces<CompanyResponse>(StatusCodes.Status201Created);
        endpoints.MapGet("/api/v1/companies/{companyId}", (Func<string, HttpContext, CompanyService, Task<IResult>>)GetCompanyAsync)
            .RequirePermission("Parties.Companies.Read")
            .EolentOperation(Module, "partiesCompaniesGet", Tenancy.TenantScoped, "Company", "One company of the current tenant, with its addresses.")
            .EmitsETag()
            .Produces<CompanyResponse>(StatusCodes.Status200OK);
        endpoints.MapPatch("/api/v1/companies/{companyId}", (Func<string, HttpContext, CompanyService, Task<IResult>>)UpdateCompanyAsync)
            .RequirePermission("Parties.Companies.Update")
            .EolentOperation(Module, "partiesCompaniesUpdate", Tenancy.TenantScoped, "Company", "Change a company (JSON Merge Patch).")
            .Accepts<CompanyPatchBody>("application/merge-patch+json", "application/json")
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<CompanyResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/companies/{companyId}/deactivate", (Func<string, HttpContext, CompanyService, Task<IResult>>)DeactivateCompanyAsync)
            .RequirePermission("Parties.Companies.Deactivate")
            .EolentOperation(Module, "partiesCompaniesDeactivate", Tenancy.TenantScoped, "Company", "Deactivate a company: it stays readable and resolvable by id but cannot be chosen for a new reference.")
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<CompanyResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/companies/{companyId}/reactivate", (Func<string, HttpContext, CompanyService, Task<IResult>>)ReactivateCompanyAsync)
            .RequirePermission("Parties.Companies.Deactivate")
            .EolentOperation(Module, "partiesCompaniesReactivate", Tenancy.TenantScoped, "Company", "Reactivate a deactivated company.")
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<CompanyResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/companies/{companyId}/erase", (Func<string, HttpContext, CompanyService, ErasureService, Task<IResult>>)EraseCompanyAsync)
            .RequirePermission("Parties.Erase")
            .EolentOperation(Module, "partiesCompaniesErase", Tenancy.TenantScoped, "Company", "Erase a company for a data-protection request: its personal facts become placeholders, its addresses and legacy identifier are removed, the id stays. A company of kind naturalPerson is erased together with its person. Cannot be undone.")
            .Idempotent()
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<CompanyResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/companies/{companyId}/addresses", (Func<string, HttpContext, CompanyService, Task<IResult>>)CreateAddressAsync)
            .RequirePermission("Parties.Companies.Update")
            .EolentOperation(Module, "partiesCompanyAddressesCreate", Tenancy.TenantScoped, "Company", "Add an address to a company; the first address is primary. Answers with the company.")
            .Idempotent()
            .Accepts<CreateAddress>("application/json")
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<CompanyResponse>(StatusCodes.Status201Created);
        endpoints.MapPatch("/api/v1/companies/{companyId}/addresses/{addressId}", (Func<string, string, HttpContext, CompanyService, Task<IResult>>)UpdateAddressAsync)
            .RequirePermission("Parties.Companies.Update")
            .EolentOperation(Module, "partiesCompanyAddressesUpdate", Tenancy.TenantScoped, "Company", "Change an address (JSON Merge Patch); isPrimary true makes it the primary address. Answers with the company.")
            .Accepts<AddressPatchBody>("application/merge-patch+json", "application/json")
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<CompanyResponse>(StatusCodes.Status200OK);
        endpoints.MapDelete("/api/v1/companies/{companyId}/addresses/{addressId}", (Func<string, string, HttpContext, CompanyService, Task<IResult>>)DeleteAddressAsync)
            .RequirePermission("Parties.Companies.Update")
            .EolentOperation(Module, "partiesCompanyAddressesDelete", Tenancy.TenantScoped, "Company", "Remove an address; when it was the primary one the oldest remaining address becomes primary. Answers with the company.")
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<CompanyResponse>(StatusCodes.Status200OK);
        PeopleEndpoints.Map(endpoints);
        MembershipEndpoints.Map(endpoints);
        return endpoints;
    }

    /// <summary>The body of a company change, for the OpenAPI description: every property is optional and <c>null</c> clears it.</summary>
    public sealed record CompanyPatchBody(string? Name, string? Kind, string? RegistrationNumber, string? TaxNumber, string? Country, string? Email, string? Phone, string? Language, string? Note);

    /// <summary>The body of an address change, for the OpenAPI description.</summary>
    public sealed record AddressPatchBody(string? Type, string? Line1, string? Line2, string? City, string? PostalCode, string? Region, string? Country, bool? IsPrimary);

    private static CompanyResponse Show(Company c) => new(
        c.Id, c.Name, c.Kind, c.RegistrationNumber, c.TaxNumber, c.Country, c.Email, c.Phone, c.Language, c.Note, c.Status, c.IsErased,
        [.. c.Addresses.OrderBy(static a => a.CreatedAt).ThenBy(static a => a.Id).Select(static a => new AddressResponse(a.Id, a.Type, a.Line1, a.Line2, a.City, a.PostalCode, a.Region, a.Country, a.IsPrimary))],
        c.Version, c.CreatedAt, c.UpdatedAt);

    private static async Task<T> ReadBodyAsync<T>(HttpContext context)
        => await context.Request.ReadFromJsonAsync<T>(context.RequestAborted).ConfigureAwait(false) ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);

    private static async Task<JsonElement> ReadPatchAsync(HttpContext context)
        => await JsonSerializer.DeserializeAsync<JsonElement>(context.Request.Body, cancellationToken: context.RequestAborted).ConfigureAwait(false);

    private static async Task<IResult> CreateCompanyAsync(HttpContext context, CompanyService service)
    {
        // A body that is not JSON is a Malformed validation error (the problem-details middleware); a body that is JSON but not valid is the validator's.
        var company = await service.CreateAsync(await ReadBodyAsync<CreateCompany>(context).ConfigureAwait(false), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(company);
        return Results.Created($"/api/v1/companies/{company.Id}", Show(company));
    }

    private static async Task<IResult> GetCompanyAsync(string companyId, HttpContext context, CompanyService service)
    {
        var company = await service.GetRequiredAsync(ParseId(companyId), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(company);
        return Results.Ok(Show(company));
    }

    private static async Task<IResult> UpdateCompanyAsync(string companyId, HttpContext context, CompanyService service)
    {
        // The body is read once, before the use case (a repeated attempt, PRD X3, cannot read the stream again) and parsed after the precondition.
        var raw = await RequestBodies.ReadAsync(context).ConfigureAwait(false);
        var company = await service.InSerializableAsync(async token =>
        {
            var loaded = await service.GetRequiredAsync(ParseId(companyId), token).ConfigureAwait(false);

            // The precondition comes before the body is looked at: a stale or missing If-Match is 412 or 428 whatever the body says.
            context.Request.CheckIfMatch(loaded);
            await service.UpdateAsync(loaded, MergePatch.Read(RequestBodies.Json(raw), CompanyDraft.PatchNames), token).ConfigureAwait(false);
            return loaded;
        }, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(company);
        return Results.Ok(Show(company));
    }

    private static async Task<IResult> DeactivateCompanyAsync(string companyId, HttpContext context, CompanyService service)
    {
        var company = await service.GetRequiredAsync(ParseId(companyId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(company);
        await service.DeactivateAsync(company, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(company);
        return Results.Ok(Show(company));
    }

    private static async Task<IResult> ReactivateCompanyAsync(string companyId, HttpContext context, CompanyService service)
    {
        var company = await service.GetRequiredAsync(ParseId(companyId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(company);
        await service.ReactivateAsync(company, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(company);
        return Results.Ok(Show(company));
    }

    private static async Task<IResult> EraseCompanyAsync(string companyId, HttpContext context, CompanyService service, ErasureService erasure)
    {
        var company = await service.GetRequiredAsync(ParseId(companyId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(company);
        await erasure.EraseCompanyAsync(company, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(company);
        return Results.Ok(Show(company));
    }

    private static async Task<IResult> CreateAddressAsync(string companyId, HttpContext context, CompanyService service)
    {
        var raw = await RequestBodies.ReadAsync(context).ConfigureAwait(false);
        var (company, address) = await service.InSerializableAsync(async token =>
        {
            var loaded = await service.GetRequiredAsync(ParseId(companyId), token).ConfigureAwait(false);
            context.Request.CheckIfMatch(loaded);
            return (loaded, await service.AddAddressAsync(loaded, RequestBodies.Typed<CreateAddress>(context, raw), token).ConfigureAwait(false));
        }, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(company);
        return Results.Created($"/api/v1/companies/{company.Id}/addresses/{address.Id}", Show(company));
    }

    private static async Task<IResult> UpdateAddressAsync(string companyId, string addressId, HttpContext context, CompanyService service)
    {
        var raw = await RequestBodies.ReadAsync(context).ConfigureAwait(false);
        var company = await service.InSerializableAsync(async token =>
        {
            var loaded = await service.GetRequiredAsync(ParseId(companyId), token).ConfigureAwait(false);
            context.Request.CheckIfMatch(loaded);
            await service.UpdateAddressAsync(loaded, ParseId(addressId), MergePatch.Read(RequestBodies.Json(raw), AddressDraft.PatchNames, AddressDraft.PatchBooleans), token).ConfigureAwait(false);
            return loaded;
        }, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(company);
        return Results.Ok(Show(company));
    }

    private static async Task<IResult> DeleteAddressAsync(string companyId, string addressId, HttpContext context, CompanyService service)
    {
        var company = await service.InSerializableAsync(async token =>
        {
            var loaded = await service.GetRequiredAsync(ParseId(companyId), token).ConfigureAwait(false);
            context.Request.CheckIfMatch(loaded);
            await service.RemoveAddressAsync(loaded, ParseId(addressId), token).ConfigureAwait(false);
            return loaded;
        }, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(company);
        return Results.Ok(Show(company));
    }

    private static async Task<IResult> ListCompaniesAsync(HttpContext context, CompanyService service, ListCursorCodec codec)
    {
        var request = ListQueryParser.Parse(context.Request, CompanySpec);
        var sort = request.Sort[0];
        if (request.Sort.Count > 1 || sort.Property != "createdAt" || !sort.Descending)
        {
            // Newest first only; add the sorts the list needs here and in the spec.
            throw new EolentValidationException([ValidationItem.InvalidParameter("sort")]);
        }

        var statuses = request.Equal.TryGetValue("status", out var values) ? values.Select(static v => Convert.ToString(v, CultureInfo.InvariantCulture)).ToList() : ["active"];
        if (statuses.Any(static s => s is not ("active" or "deactivated")))
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("filter[status]")]);
        }

        // v1 lists either the active companies or everything: "deactivated" alone is not offered by the store, so it is refused rather than answered with the wrong set.
        var includeDeactivated = statuses.Contains("deactivated");
        if (includeDeactivated && !statuses.Contains("active"))
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("filter[status]")]);
        }

        if (request.Search is { } text)
        {
            var found = await service.SearchCompaniesAsync(text, request.Limit, includeDeactivated, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(new CompanyListResponse([.. found.Select(Show)], null));
        }

        CompanyPosition? after = null;
        if (request.Cursor is not null)
        {
            var position = codec.Decode(CursorPurpose, request, request.Cursor);
            if (position is null || position.Count != 2 || !Guid.TryParse(position[1], out var id)
                || !DateTimeOffset.TryParse(position[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var created))
            {
                throw new EolentValidationException([ValidationItem.InvalidParameter("cursor")]);
            }

            after = new CompanyPosition(created, id);
        }

        int? total = request.IncludeTotal ? await service.CountAsync(includeDeactivated, context.RequestAborted).ConfigureAwait(false) : null;
        var page = await service.ListAsync(request.Limit, after, includeDeactivated, context.RequestAborted).ConfigureAwait(false);
        string? next = null;
        if (page.HasMore)
        {
            var last = page.Items[^1];
            next = codec.Encode(CursorPurpose, request, [last.CreatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture), last.Id.ToString()]);
        }

        return Results.Json(new CompanyListResponse([.. page.Items.Select(Show)], next, total));
    }

    // An id that is not a UUID names nothing, like an id of another tenant: the same 404.
    private static Guid ParseId(string text) => Guid.TryParse(text, out var id) ? id : throw EolentException.NotFound();
}
