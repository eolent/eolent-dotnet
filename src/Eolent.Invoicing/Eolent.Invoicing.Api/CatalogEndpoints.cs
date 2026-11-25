using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Manifests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Eolent.Invoicing.Api;

/// <summary>A unit, a customer group: a name and a state.</summary>
public sealed record NamedResponse(Guid Id, string Name, string Status, string Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary>A product as the API shows it.</summary>
public sealed record ProductResponse(Guid Id, string Name, string? Sku, Guid UnitId, string Status, string Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary>A price list as the API shows it.</summary>
public sealed record PriceListResponse(Guid Id, string Name, Guid CustomerGroupId, DateOnly? ValidFrom, DateOnly? ValidTo, string Status, string Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary>A price as the API shows it.</summary>
public sealed record PriceResponse(Guid Id, Guid PriceListId, Guid ProductId, string? Currency, decimal UnitPrice, string Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary>The invoicing settings of a customer.</summary>
public sealed record CustomerSettingsResponse(Guid CustomerCompanyId, Guid? CustomerGroupId, string? InvoicingEmail, string Version, DateTimeOffset UpdatedAt);

/// <summary>A list of a small master record: a tenant has a handful, so it is one page.</summary>
/// <typeparam name="T">The record.</typeparam>
/// <param name="Items">The records.</param>
public sealed record MasterListResponse<T>(IReadOnlyList<T> Items);

/// <summary>What the price query answers (PRD P5): whether a price applies and, if it does, which.</summary>
public sealed record PriceQueryResponse(bool Found, decimal? UnitPrice, Guid? PriceListId, Guid? PriceId);

/// <summary>The operations of the catalog (PRD C1, C2, U1, P1 to P5).</summary>
internal static class CatalogEndpoints
{
    private static readonly string[] NamePatch = ["name"];
    private static readonly string[] ProductPatch = ["name", "sku", "unitId"];
    private static readonly string[] PriceListPatch = ["name", "customerGroupId", "validFrom", "validTo"];
    private static readonly string[] PricePatch = ["unitPrice", "currency"];
    private static readonly string[] PriceNumbers = ["unitPrice"];

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        MapNamed(endpoints, "units", "Unit", "invoicingUnits", ListUnitsAsync, CreateUnitAsync, GetUnitAsync, UpdateUnitAsync, DeactivateUnitAsync, ReactivateUnitAsync);
        MapNamed(endpoints, "customer-groups", "CustomerGroup", "invoicingCustomerGroups", ListGroupsAsync, CreateGroupAsync, GetGroupAsync, UpdateGroupAsync, DeactivateGroupAsync, ReactivateGroupAsync);

        endpoints.MapGet("/api/v1/products", (Func<HttpContext, CatalogService, Task<IResult>>)ListProductsAsync)
            .RequirePermission("Invoicing.Catalog.Read")
            .EolentOperation(InvoicingEndpoints.Module, "invoicingProductsList", Tenancy.TenantScoped, "Product", "The products by name; q is part of the name or the SKU; includeDeactivated=true adds the deactivated ones. At most 200.")
            .WithQueryParameter("includeDeactivated", "boolean", "true adds the deactivated records to the answer.").Produces<MasterListResponse<ProductResponse>>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/products", (Func<HttpContext, CatalogService, Task<IResult>>)CreateProductAsync)
            .RequirePermission("Invoicing.Catalog.Manage")
            .EolentOperation(InvoicingEndpoints.Module, "invoicingProductsCreate", Tenancy.TenantScoped, "Product", "Create a product: a name, an optional SKU, an active unit.")
            .Idempotent().Accepts<CreateProductBody>("application/json").EmitsETag().Produces<ProductResponse>(StatusCodes.Status201Created);
        endpoints.MapGet("/api/v1/products/{productId}", (Func<string, HttpContext, CatalogService, Task<IResult>>)GetProductAsync)
            .RequirePermission("Invoicing.Catalog.Read")
            .EolentOperation(InvoicingEndpoints.Module, "invoicingProductsGet", Tenancy.TenantScoped, "Product", "One product.")
            .EmitsETag().Produces<ProductResponse>(StatusCodes.Status200OK);
        endpoints.MapPatch("/api/v1/products/{productId}", (Func<string, HttpContext, CatalogService, Task<IResult>>)UpdateProductAsync)
            .RequirePermission("Invoicing.Catalog.Manage")
            .EolentOperation(InvoicingEndpoints.Module, "invoicingProductsUpdate", Tenancy.TenantScoped, "Product", "Change a product (JSON Merge Patch).")
            .Accepts<ProductPatchBody>("application/merge-patch+json", "application/json").RequiresIfMatch().EmitsETag().Produces<ProductResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/products/{productId}/deactivate", (Func<string, HttpContext, CatalogService, Task<IResult>>)DeactivateProductAsync)
            .RequirePermission("Invoicing.Catalog.Manage")
            .EolentOperation(InvoicingEndpoints.Module, "invoicingProductsDeactivate", Tenancy.TenantScoped, "Product", "Deactivate a product: no new line uses it.")
            .RequiresIfMatch().EmitsETag().Produces<ProductResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/products/{productId}/reactivate", (Func<string, HttpContext, CatalogService, Task<IResult>>)ReactivateProductAsync)
            .RequirePermission("Invoicing.Catalog.Manage")
            .EolentOperation(InvoicingEndpoints.Module, "invoicingProductsReactivate", Tenancy.TenantScoped, "Product", "Reactivate a product.")
            .RequiresIfMatch().EmitsETag().Produces<ProductResponse>(StatusCodes.Status200OK);

        endpoints.MapGet("/api/v1/price-lists", (Func<HttpContext, CatalogService, Task<IResult>>)ListPriceListsAsync)
            .RequirePermission("Invoicing.Catalog.Read")
            .EolentOperation(InvoicingEndpoints.Module, "invoicingPriceListsList", Tenancy.TenantScoped, "PriceList", "The price lists by name; includeDeactivated=true adds the deactivated ones.")
            .WithQueryParameter("includeDeactivated", "boolean", "true adds the deactivated records to the answer.").Produces<MasterListResponse<PriceListResponse>>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/price-lists", (Func<HttpContext, CatalogService, Task<IResult>>)CreatePriceListAsync)
            .RequirePermission("Invoicing.Catalog.Manage")
            .EolentOperation(InvoicingEndpoints.Module, "invoicingPriceListsCreate", Tenancy.TenantScoped, "PriceList", "Create a price list of a customer group, valid for a period (an open end is open).")
            .Idempotent().Accepts<CreatePriceListBody>("application/json").EmitsETag().Produces<PriceListResponse>(StatusCodes.Status201Created);
        endpoints.MapGet("/api/v1/price-lists/{priceListId}", (Func<string, HttpContext, CatalogService, Task<IResult>>)GetPriceListAsync)
            .RequirePermission("Invoicing.Catalog.Read")
            .EolentOperation(InvoicingEndpoints.Module, "invoicingPriceListsGet", Tenancy.TenantScoped, "PriceList", "One price list.")
            .EmitsETag().Produces<PriceListResponse>(StatusCodes.Status200OK);
        endpoints.MapPatch("/api/v1/price-lists/{priceListId}", (Func<string, HttpContext, CatalogService, Task<IResult>>)UpdatePriceListAsync)
            .RequirePermission("Invoicing.Catalog.Manage")
            .EolentOperation(InvoicingEndpoints.Module, "invoicingPriceListsUpdate", Tenancy.TenantScoped, "PriceList", "Change a price list (JSON Merge Patch).")
            .Accepts<PriceListPatchBody>("application/merge-patch+json", "application/json").RequiresIfMatch().EmitsETag().Produces<PriceListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/price-lists/{priceListId}/deactivate", (Func<string, HttpContext, CatalogService, Task<IResult>>)DeactivatePriceListAsync)
            .RequirePermission("Invoicing.Catalog.Manage")
            .EolentOperation(InvoicingEndpoints.Module, "invoicingPriceListsDeactivate", Tenancy.TenantScoped, "PriceList", "Deactivate a price list: its prices no longer apply.")
            .RequiresIfMatch().EmitsETag().Produces<PriceListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/price-lists/{priceListId}/reactivate", (Func<string, HttpContext, CatalogService, Task<IResult>>)ReactivatePriceListAsync)
            .RequirePermission("Invoicing.Catalog.Manage")
            .EolentOperation(InvoicingEndpoints.Module, "invoicingPriceListsReactivate", Tenancy.TenantScoped, "PriceList", "Reactivate a price list.")
            .RequiresIfMatch().EmitsETag().Produces<PriceListResponse>(StatusCodes.Status200OK);
        endpoints.MapDelete("/api/v1/price-lists/{priceListId}", (Func<string, HttpContext, CatalogService, Task<IResult>>)DeletePriceListAsync)
            .RequirePermission("Invoicing.Catalog.Manage")
            .EolentOperation(InvoicingEndpoints.Module, "invoicingPriceListsDelete", Tenancy.TenantScoped, "PriceList", "Delete a price list that has no prices.")
            .RequiresIfMatch().Produces(StatusCodes.Status204NoContent);
        endpoints.MapGet("/api/v1/price-lists/{priceListId}/prices", (Func<string, HttpContext, CatalogService, Task<IResult>>)ListPricesAsync)
            .RequirePermission("Invoicing.Catalog.Read")
            .EolentOperation(InvoicingEndpoints.Module, "invoicingProductPricesList", Tenancy.TenantScoped, "PriceList", "The prices of a price list.")
            .Produces<MasterListResponse<PriceResponse>>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/price-lists/{priceListId}/prices", (Func<string, HttpContext, CatalogService, Task<IResult>>)CreatePriceAsync)
            .RequirePermission("Invoicing.Catalog.Manage")
            .EolentOperation(InvoicingEndpoints.Module, "invoicingProductPricesCreate", Tenancy.TenantScoped, "PriceList", "Add the price of one unit of a product to the list, in a currency or in any (an empty currency).")
            .Idempotent().Accepts<CreatePriceBody>("application/json").EmitsETag().Produces<PriceResponse>(StatusCodes.Status201Created);
        endpoints.MapPatch("/api/v1/prices/{priceId}", (Func<string, HttpContext, CatalogService, Task<IResult>>)UpdatePriceAsync)
            .RequirePermission("Invoicing.Catalog.Manage")
            .EolentOperation(InvoicingEndpoints.Module, "invoicingProductPricesUpdate", Tenancy.TenantScoped, "PriceList", "Change a price: the amount and the currency (JSON Merge Patch).")
            .Accepts<PricePatchBody>("application/merge-patch+json", "application/json").RequiresIfMatch().EmitsETag().Produces<PriceResponse>(StatusCodes.Status200OK);
        endpoints.MapDelete("/api/v1/prices/{priceId}", (Func<string, HttpContext, CatalogService, Task<IResult>>)DeletePriceAsync)
            .RequirePermission("Invoicing.Catalog.Manage")
            .EolentOperation(InvoicingEndpoints.Module, "invoicingProductPricesDelete", Tenancy.TenantScoped, "PriceList", "Delete a price.")
            .RequiresIfMatch().Produces(StatusCodes.Status204NoContent);

        endpoints.MapGet("/api/v1/customers/{customerCompanyId}/invoicing-settings", (Func<string, HttpContext, CatalogService, Task<IResult>>)GetSettingsAsync)
            .RequirePermission("Invoicing.Catalog.Read")
            .EolentOperation(InvoicingEndpoints.Module, "invoicingCustomerSettingsGet", Tenancy.TenantScoped, "CustomerSetting", "The invoicing settings of a customer: the group and the invoicing e-mail.")
            .EmitsETag().Produces<CustomerSettingsResponse>(StatusCodes.Status200OK);
        endpoints.MapPut("/api/v1/customers/{customerCompanyId}/invoicing-settings", (Func<string, HttpContext, CatalogService, Task<IResult>>)PutSettingsAsync)
            .RequirePermission("Invoicing.Catalog.Manage")
            .EolentOperation(InvoicingEndpoints.Module, "invoicingCustomerSettingsPut", Tenancy.TenantScoped, "CustomerSetting", "Set the group and the invoicing e-mail of a customer; a customer without settings gets them. A change of existing settings needs If-Match.")
            .Accepts<SettingsBody>("application/json").EmitsETag().Produces<CustomerSettingsResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/invoices/{invoiceId}/price", (Func<string, HttpContext, InvoiceService, CatalogService, Task<IResult>>)PriceQueryAsync)
            .RequirePermission("Invoicing.Invoices.Read")
            .EolentOperation(InvoicingEndpoints.Module, "invoicingInvoicePrice", Tenancy.TenantScoped, "Invoice", "Which price would apply to a product (query parameter productId) on this invoice: found, the unit price and the list it comes from. Found false means type the price, and also that the product does not exist or is deactivated.")
            .WithQueryParameter("productId", "string", "The product (its id) whose price is asked.", required: true, format: "uuid")
            .Produces<PriceQueryResponse>(StatusCodes.Status200OK);
    }

    private static void MapNamed(
        IEndpointRouteBuilder endpoints, string path, string entity, string prefix,
        Func<HttpContext, CatalogService, Task<IResult>> list, Func<HttpContext, CatalogService, Task<IResult>> create, Func<string, HttpContext, CatalogService, Task<IResult>> get,
        Func<string, HttpContext, CatalogService, Task<IResult>> update, Func<string, HttpContext, CatalogService, Task<IResult>> deactivate, Func<string, HttpContext, CatalogService, Task<IResult>> reactivate)
    {
        var id = "{" + char.ToLowerInvariant(entity[0]) + entity[1..] + "Id}";
        endpoints.MapGet($"/api/v1/{path}", list).RequirePermission("Invoicing.Catalog.Read")
            .EolentOperation(InvoicingEndpoints.Module, prefix + "List", Tenancy.TenantScoped, entity, $"The {path} by name; includeDeactivated=true adds the deactivated ones.")
            .WithQueryParameter("includeDeactivated", "boolean", "true adds the deactivated records to the answer.").Produces<MasterListResponse<NamedResponse>>(StatusCodes.Status200OK);
        endpoints.MapPost($"/api/v1/{path}", create).RequirePermission("Invoicing.Catalog.Manage")
            .EolentOperation(InvoicingEndpoints.Module, prefix + "Create", Tenancy.TenantScoped, entity, "Create it: a name, unique within the tenant.")
            .Idempotent().Accepts<NameBody>("application/json").EmitsETag().Produces<NamedResponse>(StatusCodes.Status201Created);
        endpoints.MapGet($"/api/v1/{path}/{id}", get).RequirePermission("Invoicing.Catalog.Read")
            .EolentOperation(InvoicingEndpoints.Module, prefix + "Get", Tenancy.TenantScoped, entity, "One record.")
            .EmitsETag().Produces<NamedResponse>(StatusCodes.Status200OK);
        endpoints.MapPatch($"/api/v1/{path}/{id}", update).RequirePermission("Invoicing.Catalog.Manage")
            .EolentOperation(InvoicingEndpoints.Module, prefix + "Update", Tenancy.TenantScoped, entity, "Rename it (JSON Merge Patch).")
            .Accepts<NameBody>("application/merge-patch+json", "application/json").RequiresIfMatch().EmitsETag().Produces<NamedResponse>(StatusCodes.Status200OK);
        endpoints.MapPost($"/api/v1/{path}/{id}/deactivate", deactivate).RequirePermission("Invoicing.Catalog.Manage")
            .EolentOperation(InvoicingEndpoints.Module, prefix + "Deactivate", Tenancy.TenantScoped, entity, "Deactivate it; refused while it is in use.")
            .RequiresIfMatch().EmitsETag().Produces<NamedResponse>(StatusCodes.Status200OK);
        endpoints.MapPost($"/api/v1/{path}/{id}/reactivate", reactivate).RequirePermission("Invoicing.Catalog.Manage")
            .EolentOperation(InvoicingEndpoints.Module, prefix + "Reactivate", Tenancy.TenantScoped, entity, "Reactivate it.")
            .RequiresIfMatch().EmitsETag().Produces<NamedResponse>(StatusCodes.Status200OK);
    }

    /// <summary>The body that names a record, for the OpenAPI description.</summary>
    public sealed record NameBody(string? Name);

    /// <summary>The body of a new product.</summary>
    public sealed record CreateProductBody(string? Name, string? Sku, Guid? UnitId);

    /// <summary>The body of a product change.</summary>
    public sealed record ProductPatchBody(string? Name, string? Sku, Guid? UnitId);

    /// <summary>The body of a new price list.</summary>
    public sealed record CreatePriceListBody(string? Name, Guid? CustomerGroupId, DateOnly? ValidFrom, DateOnly? ValidTo);

    /// <summary>The body of a price list change.</summary>
    public sealed record PriceListPatchBody(string? Name, Guid? CustomerGroupId, DateOnly? ValidFrom, DateOnly? ValidTo);

    /// <summary>The body of a new price.</summary>
    public sealed record CreatePriceBody(Guid? ProductId, string? Currency, decimal? UnitPrice);

    /// <summary>The body of a price change.</summary>
    public sealed record PricePatchBody(decimal? UnitPrice, string? Currency);

    /// <summary>The body of the customer settings.</summary>
    public sealed record SettingsBody(Guid? CustomerGroupId, string? InvoicingEmail);

    private static Guid ParseId(string text) => Guid.TryParse(text, out var id) ? id : throw EolentException.NotFound();

    private static async Task<T> ReadAsync<T>(HttpContext context)
        => await context.Request.ReadFromJsonAsync<T>(context.RequestAborted).ConfigureAwait(false) ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);

    private static async Task<Patch> PatchAsync(HttpContext context, IReadOnlyCollection<string> names, IReadOnlyCollection<string>? numbers = null)
        => Patch.Read(await JsonSerializer.DeserializeAsync<JsonElement>(context.Request.Body, cancellationToken: context.RequestAborted).ConfigureAwait(false), names, null, numbers);

    // A boolean parameter, as the description says: true in any case (the list parameters parse the same way).
    private static bool All(HttpContext context) => bool.TryParse(context.Request.Query["includeDeactivated"], out var includeDeactivated) && includeDeactivated;

    private static NamedResponse Show(Unit u) => new(u.Id, u.Name, u.Status, u.Version, u.CreatedAt, u.UpdatedAt);

    private static NamedResponse Show(CustomerGroup g) => new(g.Id, g.Name, g.Status, g.Version, g.CreatedAt, g.UpdatedAt);

    private static ProductResponse Show(Product p) => new(p.Id, p.Name, p.Sku, p.UnitId, p.Status, p.Version, p.CreatedAt, p.UpdatedAt);

    private static PriceListResponse Show(PriceList l) => new(l.Id, l.Name, l.CustomerGroupId, l.ValidFrom, l.ValidTo, l.Status, l.Version, l.CreatedAt, l.UpdatedAt);

    private static PriceResponse Show(ProductPrice p) => new(p.Id, p.PriceListId, p.ProductId, p.Currency, p.UnitPrice, p.Version, p.CreatedAt, p.UpdatedAt);

    private static async Task<IResult> ListUnitsAsync(HttpContext context, CatalogService service) => Results.Json(new MasterListResponse<NamedResponse>([.. (await service.ListUnitsAsync(All(context), context.RequestAborted).ConfigureAwait(false)).Select(static u => Show(u))]));

    private static async Task<IResult> CreateUnitAsync(HttpContext context, CatalogService service)
    {
        var unit = await service.CreateUnitAsync((await ReadAsync<NameBody>(context).ConfigureAwait(false)).Name, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(unit);
        return Results.Created($"/api/v1/units/{unit.Id}", Show(unit));
    }

    private static async Task<IResult> GetUnitAsync([FromRoute(Name = "unitId")] string key, HttpContext context, CatalogService service)
    {
        var unit = await service.GetUnitAsync(ParseId(key), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(unit);
        return Results.Ok(Show(unit));
    }

    private static async Task<IResult> UpdateUnitAsync([FromRoute(Name = "unitId")] string key, HttpContext context, CatalogService service)
    {
        var unit = await service.GetUnitAsync(ParseId(key), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(unit);
        await service.RenameUnitAsync(unit, await PatchAsync(context, NamePatch).ConfigureAwait(false), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(unit);
        return Results.Ok(Show(unit));
    }

    private static async Task<IResult> DeactivateUnitAsync([FromRoute(Name = "unitId")] string key, HttpContext context, CatalogService service) => await SetUnitAsync(key, false, context, service).ConfigureAwait(false);

    private static async Task<IResult> ReactivateUnitAsync([FromRoute(Name = "unitId")] string key, HttpContext context, CatalogService service) => await SetUnitAsync(key, true, context, service).ConfigureAwait(false);

    private static async Task<IResult> SetUnitAsync(string key, bool active, HttpContext context, CatalogService service)
    {
        var unit = await service.GetUnitAsync(ParseId(key), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(unit);
        await (active ? service.ReactivateUnitAsync(unit, context.RequestAborted) : service.DeactivateUnitAsync(unit, context.RequestAborted)).ConfigureAwait(false);
        context.Response.SetETag(unit);
        return Results.Ok(Show(unit));
    }

    private static async Task<IResult> ListGroupsAsync(HttpContext context, CatalogService service) => Results.Json(new MasterListResponse<NamedResponse>([.. (await service.ListGroupsAsync(All(context), context.RequestAborted).ConfigureAwait(false)).Select(static g => Show(g))]));

    private static async Task<IResult> CreateGroupAsync(HttpContext context, CatalogService service)
    {
        var group = await service.CreateGroupAsync((await ReadAsync<NameBody>(context).ConfigureAwait(false)).Name, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(group);
        return Results.Created($"/api/v1/customer-groups/{group.Id}", Show(group));
    }

    private static async Task<IResult> GetGroupAsync([FromRoute(Name = "customerGroupId")] string key, HttpContext context, CatalogService service)
    {
        var group = await service.GetGroupAsync(ParseId(key), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(group);
        return Results.Ok(Show(group));
    }

    private static async Task<IResult> UpdateGroupAsync([FromRoute(Name = "customerGroupId")] string key, HttpContext context, CatalogService service)
    {
        var group = await service.GetGroupAsync(ParseId(key), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(group);
        await service.RenameGroupAsync(group, await PatchAsync(context, NamePatch).ConfigureAwait(false), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(group);
        return Results.Ok(Show(group));
    }

    private static async Task<IResult> DeactivateGroupAsync([FromRoute(Name = "customerGroupId")] string key, HttpContext context, CatalogService service) => await SetGroupAsync(key, false, context, service).ConfigureAwait(false);

    private static async Task<IResult> ReactivateGroupAsync([FromRoute(Name = "customerGroupId")] string key, HttpContext context, CatalogService service) => await SetGroupAsync(key, true, context, service).ConfigureAwait(false);

    private static async Task<IResult> SetGroupAsync(string key, bool active, HttpContext context, CatalogService service)
    {
        var group = await service.GetGroupAsync(ParseId(key), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(group);
        await (active ? service.ReactivateGroupAsync(group, context.RequestAborted) : service.DeactivateGroupAsync(group, context.RequestAborted)).ConfigureAwait(false);
        context.Response.SetETag(group);
        return Results.Ok(Show(group));
    }

    private static async Task<IResult> ListProductsAsync(HttpContext context, CatalogService service)
        => Results.Json(new MasterListResponse<ProductResponse>([.. (await service.ListProductsAsync(All(context), context.Request.Query["q"], 200, context.RequestAborted).ConfigureAwait(false)).Select(static p => Show(p))]));

    private static async Task<IResult> CreateProductAsync(HttpContext context, CatalogService service)
    {
        var body = await ReadAsync<CreateProductBody>(context).ConfigureAwait(false);
        var product = await service.CreateProductAsync(body.Name, body.Sku, body.UnitId, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(product);
        return Results.Created($"/api/v1/products/{product.Id}", Show(product));
    }

    private static async Task<IResult> GetProductAsync([FromRoute(Name = "productId")] string key, HttpContext context, CatalogService service)
    {
        var product = await service.GetProductAsync(ParseId(key), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(product);
        return Results.Ok(Show(product));
    }

    private static async Task<IResult> UpdateProductAsync([FromRoute(Name = "productId")] string key, HttpContext context, CatalogService service)
    {
        var product = await service.GetProductAsync(ParseId(key), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(product);
        await service.UpdateProductAsync(product, await PatchAsync(context, ProductPatch).ConfigureAwait(false), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(product);
        return Results.Ok(Show(product));
    }

    private static async Task<IResult> DeactivateProductAsync([FromRoute(Name = "productId")] string key, HttpContext context, CatalogService service) => await SetProductAsync(key, false, context, service).ConfigureAwait(false);

    private static async Task<IResult> ReactivateProductAsync([FromRoute(Name = "productId")] string key, HttpContext context, CatalogService service) => await SetProductAsync(key, true, context, service).ConfigureAwait(false);

    private static async Task<IResult> SetProductAsync(string key, bool active, HttpContext context, CatalogService service)
    {
        var product = await service.GetProductAsync(ParseId(key), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(product);
        await service.SetProductActiveAsync(product, active, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(product);
        return Results.Ok(Show(product));
    }

    private static async Task<IResult> ListPriceListsAsync(HttpContext context, CatalogService service)
        => Results.Json(new MasterListResponse<PriceListResponse>([.. (await service.ListPriceListsAsync(All(context), context.RequestAborted).ConfigureAwait(false)).Select(static l => Show(l))]));

    private static async Task<IResult> CreatePriceListAsync(HttpContext context, CatalogService service)
    {
        var body = await ReadAsync<CreatePriceListBody>(context).ConfigureAwait(false);
        var list = await service.CreatePriceListAsync(body.Name, body.CustomerGroupId, body.ValidFrom, body.ValidTo, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(list);
        return Results.Created($"/api/v1/price-lists/{list.Id}", Show(list));
    }

    private static async Task<IResult> GetPriceListAsync([FromRoute(Name = "priceListId")] string key, HttpContext context, CatalogService service)
    {
        var list = await service.GetPriceListAsync(ParseId(key), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(list);
        return Results.Ok(Show(list));
    }

    private static async Task<IResult> UpdatePriceListAsync([FromRoute(Name = "priceListId")] string key, HttpContext context, CatalogService service)
    {
        var list = await service.GetPriceListAsync(ParseId(key), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(list);
        await service.UpdatePriceListAsync(list, await PatchAsync(context, PriceListPatch).ConfigureAwait(false), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(list);
        return Results.Ok(Show(list));
    }

    private static async Task<IResult> DeactivatePriceListAsync([FromRoute(Name = "priceListId")] string key, HttpContext context, CatalogService service) => await SetPriceListAsync(key, false, context, service).ConfigureAwait(false);

    private static async Task<IResult> ReactivatePriceListAsync([FromRoute(Name = "priceListId")] string key, HttpContext context, CatalogService service) => await SetPriceListAsync(key, true, context, service).ConfigureAwait(false);

    private static async Task<IResult> SetPriceListAsync(string key, bool active, HttpContext context, CatalogService service)
    {
        var list = await service.GetPriceListAsync(ParseId(key), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(list);
        await service.SetPriceListActiveAsync(list, active, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(list);
        return Results.Ok(Show(list));
    }

    private static async Task<IResult> DeletePriceListAsync([FromRoute(Name = "priceListId")] string key, HttpContext context, CatalogService service)
    {
        var list = await service.GetPriceListAsync(ParseId(key), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(list);
        await service.DeletePriceListAsync(list, context.RequestAborted).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static async Task<IResult> ListPricesAsync([FromRoute(Name = "priceListId")] string key, HttpContext context, CatalogService service)
    {
        var id = ParseId(key);
        _ = await service.GetPriceListAsync(id, context.RequestAborted).ConfigureAwait(false);
        return Results.Json(new MasterListResponse<PriceResponse>([.. (await service.ListPricesAsync(id, context.RequestAborted).ConfigureAwait(false)).Select(static p => Show(p))]));
    }

    private static async Task<IResult> CreatePriceAsync([FromRoute(Name = "priceListId")] string key, HttpContext context, CatalogService service)
    {
        var body = await ReadAsync<CreatePriceBody>(context).ConfigureAwait(false);
        var price = await service.CreatePriceAsync(ParseId(key), body.ProductId, body.Currency, body.UnitPrice, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(price);
        return Results.Created($"/api/v1/prices/{price.Id}", Show(price));
    }

    private static async Task<IResult> UpdatePriceAsync([FromRoute(Name = "priceId")] string key, HttpContext context, CatalogService service)
    {
        var price = await service.GetPriceAsync(ParseId(key), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(price);
        await service.UpdatePriceAsync(price, await PatchAsync(context, PricePatch, PriceNumbers).ConfigureAwait(false), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(price);
        return Results.Ok(Show(price));
    }

    private static async Task<IResult> DeletePriceAsync([FromRoute(Name = "priceId")] string key, HttpContext context, CatalogService service)
    {
        var price = await service.GetPriceAsync(ParseId(key), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(price);
        await service.DeletePriceAsync(price, context.RequestAborted).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static async Task<IResult> GetSettingsAsync([FromRoute(Name = "customerCompanyId")] string key, HttpContext context, CatalogService service)
    {
        var settings = await service.GetSettingsAsync(ParseId(key), context.RequestAborted).ConfigureAwait(false) ?? throw EolentException.NotFound();
        context.Response.SetETag(settings);
        return Results.Ok(new CustomerSettingsResponse(settings.CustomerCompanyId, settings.CustomerGroupId, settings.InvoicingEmail, settings.Version, settings.UpdatedAt));
    }

    private static async Task<IResult> PutSettingsAsync([FromRoute(Name = "customerCompanyId")] string key, HttpContext context, CatalogService service)
    {
        var id = ParseId(key);
        if (await service.GetSettingsAsync(id, context.RequestAborted).ConfigureAwait(false) is { } existing)
        {
            context.Request.CheckIfMatch(existing);
        }

        var body = await ReadAsync<SettingsBody>(context).ConfigureAwait(false);
        var settings = await service.SetSettingsAsync(id, body.CustomerGroupId, body.InvoicingEmail, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(settings);
        return Results.Ok(new CustomerSettingsResponse(settings.CustomerCompanyId, settings.CustomerGroupId, settings.InvoicingEmail, settings.Version, settings.UpdatedAt));
    }

    private static async Task<IResult> PriceQueryAsync([FromRoute(Name = "invoiceId")] string key, HttpContext context, InvoiceService invoices, CatalogService service)
    {
        var invoice = await invoices.GetRequiredAsync(ParseId(key), context.RequestAborted).ConfigureAwait(false);
        if (!Guid.TryParse(context.Request.Query["productId"], out var productId))
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("productId")]);
        }

        var product = await service.FindProductAsync(productId, context.RequestAborted).ConfigureAwait(false);
        var price = product is { IsActive: true } ? await service.ResolveAsync(invoice.CustomerCompanyId, productId, invoice.TaxPointDate, invoice.Currency, context.RequestAborted).ConfigureAwait(false) : null;
        return Results.Ok(new PriceQueryResponse(price is not null, price?.UnitPrice, price?.PriceListId, price?.PriceId));
    }
}
