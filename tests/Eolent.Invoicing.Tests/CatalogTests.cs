using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Persistence;

namespace Eolent.Invoicing.Tests;

/// <summary>The catalog and the price resolution: every tie-break of PRD P4 is a test.</summary>
public sealed class CatalogTests
{
    private sealed class Commit : IUnitOfWork
    {
        public Task CommitAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class Ids : IIdGenerator
    {
        public Guid NewId() => Guid.CreateVersion7();
    }

    // Every reading is a minute later than the one before, so "created last" is a fact the tests can rely on.
    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 11, 24, 10, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now = _now.AddMinutes(1);
    }

    private static readonly Guid Customer = Guid.Parse("a2222222-0000-4000-8000-000000000002");
    private static readonly DateOnly Day = new(2026, 10, 31);

    private static (CatalogService Service, MemoryCatalog Store) Create()
    {
        var store = new MemoryCatalog();
        return (new CatalogService(store, new Commit(), new Ids(), new Clock()), store);
    }

    private static Patch PatchOf(string json) => Patch.Read(JsonDocument.Parse(json).RootElement, ["name", "sku", "unitId", "customerGroupId", "validFrom", "validTo", "unitPrice", "currency"], null, ["unitPrice"]);

    private static async Task<EolentValidationException> RefusedAsync(Func<Task> action) => await Assert.ThrowsAsync<EolentValidationException>(action);

    private static async Task<(Guid Group, Guid Product)> SetUpAsync(CatalogService service)
    {
        var unit = await service.CreateUnitAsync("pcs", CancellationToken.None);
        var group = await service.CreateGroupAsync("Wholesale", CancellationToken.None);
        var product = await service.CreateProductAsync("Widget", "W-1", unit.Id, CancellationToken.None);
        await service.SetSettingsAsync(Customer, group.Id, "billing@example.test", CancellationToken.None);
        return (group.Id, product.Id);
    }

    private static async Task<PriceList> ListAsync(CatalogService service, Guid group, string name, string? from = null, string? to = null)
        => await service.CreatePriceListAsync(name, group, from is null ? null : DateOnly.Parse(from, System.Globalization.CultureInfo.InvariantCulture), to is null ? null : DateOnly.Parse(to, System.Globalization.CultureInfo.InvariantCulture), CancellationToken.None);

    [Fact]
    [Trait("requirement", "P4")]
    public async Task A_price_of_a_list_valid_on_the_day_applies_to_a_customer_of_its_group()
    {
        var (service, _) = Create();
        var (group, product) = await SetUpAsync(service);
        var list = await ListAsync(service, group, "2026", "2026-01-01", "2026-12-31");
        await service.CreatePriceAsync(list.Id, product, null, 19.99m, CancellationToken.None);
        var found = await service.ResolveAsync(Customer, product, Day, "CZK", CancellationToken.None);
        Assert.Equal((19.99m, list.Id), (found!.UnitPrice, found.PriceListId));
        Assert.Null(await service.ResolveAsync(Customer, product, new DateOnly(2027, 1, 1), "CZK", CancellationToken.None));
        Assert.Null(await service.ResolveAsync(Guid.NewGuid(), product, Day, "CZK", CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "P4")]
    public async Task A_price_in_the_invoice_currency_wins_over_a_price_for_any_currency()
    {
        var (service, _) = Create();
        var (group, product) = await SetUpAsync(service);
        var list = await ListAsync(service, group, "All");
        await service.CreatePriceAsync(list.Id, product, null, 10m, CancellationToken.None);
        await service.CreatePriceAsync(list.Id, product, "EUR", 0.4m, CancellationToken.None);
        Assert.Equal(0.4m, (await service.ResolveAsync(Customer, product, Day, "EUR", CancellationToken.None))!.UnitPrice);
        Assert.Equal(10m, (await service.ResolveAsync(Customer, product, Day, "CZK", CancellationToken.None))!.UnitPrice);
    }

    [Fact]
    [Trait("requirement", "P4")]
    public async Task A_price_in_another_currency_does_not_apply_and_the_list_with_the_latest_start_wins_then_the_newest_price()
    {
        var (service, _) = Create();
        var (group, product) = await SetUpAsync(service);
        var older = await ListAsync(service, group, "Older", "2026-01-01");
        var newer = await ListAsync(service, group, "Newer", "2026-06-01");
        var open = await ListAsync(service, group, "Open start");
        await service.CreatePriceAsync(older.Id, product, null, 1m, CancellationToken.None);
        await service.CreatePriceAsync(open.Id, product, null, 2m, CancellationToken.None);
        await service.CreatePriceAsync(newer.Id, product, "USD", 3m, CancellationToken.None);
        Assert.Equal(1m, (await service.ResolveAsync(Customer, product, Day, "CZK", CancellationToken.None))!.UnitPrice);
        await service.CreatePriceAsync(newer.Id, product, null, 4m, CancellationToken.None);
        Assert.Equal(4m, (await service.ResolveAsync(Customer, product, Day, "CZK", CancellationToken.None))!.UnitPrice);

        // Two lists with the same start: the price that was created last (the larger id) wins.
        var twin = await ListAsync(service, group, "Twin", "2026-06-01");
        var last = await service.CreatePriceAsync(twin.Id, product, null, 5m, CancellationToken.None);
        Assert.Equal((5m, last.Id), ((await service.ResolveAsync(Customer, product, Day, "CZK", CancellationToken.None))!.UnitPrice, (await service.ResolveAsync(Customer, product, Day, "CZK", CancellationToken.None))!.PriceId));
    }

    [Fact]
    [Trait("requirement", "P4")]
    public async Task A_customer_without_a_group_and_a_deactivated_list_get_no_price()
    {
        var (service, _) = Create();
        var (group, product) = await SetUpAsync(service);
        var list = await ListAsync(service, group, "L");
        await service.CreatePriceAsync(list.Id, product, null, 7m, CancellationToken.None);
        await service.SetSettingsAsync(Customer, null, null, CancellationToken.None);
        Assert.Null(await service.ResolveAsync(Customer, product, Day, "CZK", CancellationToken.None));
        await service.SetSettingsAsync(Customer, group, null, CancellationToken.None);
        Assert.NotNull(await service.ResolveAsync(Customer, product, Day, "CZK", CancellationToken.None));
        await service.SetPriceListActiveAsync(list, false, CancellationToken.None);
        Assert.Null(await service.ResolveAsync(Customer, product, Day, "CZK", CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "P2")]
    public async Task A_price_list_has_a_group_a_period_that_runs_forward_and_is_not_deleted_with_prices()
    {
        var (service, _) = Create();
        var (group, product) = await SetUpAsync(service);
        await RefusedAsync(() => service.CreatePriceListAsync("Bad", group, new DateOnly(2026, 2, 1), new DateOnly(2026, 1, 1), CancellationToken.None));
        await RefusedAsync(() => service.CreatePriceListAsync("No group", Guid.NewGuid(), null, null, CancellationToken.None));
        await RefusedAsync(() => service.CreatePriceListAsync("", group, null, null, CancellationToken.None));
        var list = await ListAsync(service, group, "L", "2026-01-01", "2026-12-31");
        await service.UpdatePriceListAsync(list, PatchOf("""{ "validTo": null, "name": "Renamed" }"""), CancellationToken.None);
        Assert.Equal(("Renamed", null), (list.Name, list.ValidTo));
        await RefusedAsync(() => service.UpdatePriceListAsync(list, PatchOf("""{ "validTo": "2025-01-01" }"""), CancellationToken.None));
        await service.CreatePriceAsync(list.Id, product, null, 1m, CancellationToken.None);
        var refused = await RefusedAsync(() => service.DeletePriceListAsync(list, CancellationToken.None));
        Assert.Equal("Invoicing.PriceList.HasPrices", Assert.Single(refused.Items).Code);
        var empty = await ListAsync(service, group, "Empty");
        await service.DeletePriceListAsync(empty, CancellationToken.None);
        await Assert.ThrowsAsync<EolentException>(() => service.GetPriceListAsync(empty.Id, CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "P3")]
    public async Task A_price_is_not_negative_and_unique_per_product_list_and_currency()
    {
        var (service, _) = Create();
        var (group, product) = await SetUpAsync(service);
        var list = await ListAsync(service, group, "L");
        var price = await service.CreatePriceAsync(list.Id, product, null, 10m, CancellationToken.None);
        await RefusedAsync(() => service.CreatePriceAsync(list.Id, product, null, 11m, CancellationToken.None));
        await service.CreatePriceAsync(list.Id, product, "EUR", 1m, CancellationToken.None);
        await RefusedAsync(() => service.CreatePriceAsync(list.Id, product, "EUR", 2m, CancellationToken.None));
        await RefusedAsync(() => service.CreatePriceAsync(list.Id, product, "CZK", -1m, CancellationToken.None));
        await RefusedAsync(() => service.CreatePriceAsync(list.Id, product, "CZK", 1.005m, CancellationToken.None));
        await RefusedAsync(() => service.CreatePriceAsync(list.Id, product, "euro", 1m, CancellationToken.None));
        await RefusedAsync(() => service.CreatePriceAsync(list.Id, Guid.NewGuid(), "CZK", 1m, CancellationToken.None));
        await service.UpdatePriceAsync(price, PatchOf("""{ "unitPrice": 12.5 }"""), CancellationToken.None);
        Assert.Equal(12.5m, price.UnitPrice);
        await RefusedAsync(() => service.UpdatePriceAsync(price, PatchOf("""{ "currency": "EUR" }"""), CancellationToken.None));
        await service.UpdatePriceAsync(price, PatchOf("""{ "currency": "CZK" }"""), CancellationToken.None);
        Assert.Equal("CZK", price.CurrencyKey);
        await service.UpdatePriceAsync(price, PatchOf("""{ "currency": null }"""), CancellationToken.None);
        Assert.Equal(ProductPrice.AnyCurrency, price.CurrencyKey);
        await service.DeletePriceAsync(price, CancellationToken.None);
        Assert.Single(await service.ListPricesAsync(list.Id, CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "U1")]
    public async Task A_unit_is_unique_and_not_deactivated_while_active_products_use_it()
    {
        var (service, _) = Create();
        var unit = await service.CreateUnitAsync("kg", CancellationToken.None);
        await RefusedAsync(() => service.CreateUnitAsync("kg", CancellationToken.None));
        await RefusedAsync(() => service.CreateUnitAsync(" ", CancellationToken.None));
        var product = await service.CreateProductAsync("Flour", null, unit.Id, CancellationToken.None);
        var refused = await RefusedAsync(() => service.DeactivateUnitAsync(unit, CancellationToken.None));
        Assert.Equal("Invoicing.Unit.InUse", Assert.Single(refused.Items).Code);
        await service.SetProductActiveAsync(product, false, CancellationToken.None);
        await service.DeactivateUnitAsync(unit, CancellationToken.None);
        Assert.False(unit.IsActive);
        await RefusedAsync(() => service.CreateProductAsync("Sugar", null, unit.Id, CancellationToken.None));
        await service.ReactivateUnitAsync(unit, CancellationToken.None);
        await service.RenameUnitAsync(unit, PatchOf("""{ "name": "kilogram" }"""), CancellationToken.None);
        Assert.Equal("kilogram", unit.Name);
    }

    [Fact]
    [Trait("requirement", "P1")]
    public async Task A_product_has_a_name_a_unique_sku_and_an_active_unit()
    {
        var (service, _) = Create();
        var unit = await service.CreateUnitAsync("pcs", CancellationToken.None);
        var widget = await service.CreateProductAsync("Widget", " W-1 ", unit.Id, CancellationToken.None);
        Assert.Equal("W-1", widget.Sku);
        await service.CreateProductAsync("Gadget", null, unit.Id, CancellationToken.None);
        await service.CreateProductAsync("Gizmo", null, unit.Id, CancellationToken.None);
        await RefusedAsync(() => service.CreateProductAsync("Other", "W-1", unit.Id, CancellationToken.None));
        await RefusedAsync(() => service.CreateProductAsync("", null, unit.Id, CancellationToken.None));
        await RefusedAsync(() => service.CreateProductAsync("No unit", null, null, CancellationToken.None));
        await service.UpdateProductAsync(widget, PatchOf("""{ "name": "Widget 2", "sku": null }"""), CancellationToken.None);
        Assert.Equal(("Widget 2", null), (widget.Name, widget.Sku));
        Assert.Single(await service.ListProductsAsync(false, "widget", 10, CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "C2")]
    public async Task A_customer_group_is_unique_and_not_deactivated_while_customers_or_price_lists_use_it()
    {
        var (service, store) = Create();
        var group = await service.CreateGroupAsync("Retail", CancellationToken.None);
        await RefusedAsync(() => service.CreateGroupAsync("Retail", CancellationToken.None));
        await service.SetSettingsAsync(Customer, group.Id, null, CancellationToken.None);
        var refused = await RefusedAsync(() => service.DeactivateGroupAsync(group, CancellationToken.None));
        Assert.Equal("Invoicing.CustomerGroup.InUse", Assert.Single(refused.Items).Code);
        await service.SetSettingsAsync(Customer, null, null, CancellationToken.None);
        await service.DeactivateGroupAsync(group, CancellationToken.None);
        Assert.False(group.IsActive);
        await RefusedAsync(() => service.SetSettingsAsync(Customer, group.Id, null, CancellationToken.None));
        Assert.Single(store.Settings);
    }

    [Fact]
    [Trait("requirement", "C1")]
    public async Task A_customer_has_one_group_and_one_invoicing_e_mail_set_again_not_added()
    {
        var (service, store) = Create();
        var group = await service.CreateGroupAsync("Retail", CancellationToken.None);
        var settings = await service.SetSettingsAsync(Customer, group.Id, " billing@example.test ", CancellationToken.None);
        Assert.Equal("billing@example.test", settings.InvoicingEmail);
        var again = await service.SetSettingsAsync(Customer, null, null, CancellationToken.None);
        Assert.Same(settings, again);
        Assert.Single(store.Settings);
        Assert.Null(again.CustomerGroupId);
        await RefusedAsync(() => service.SetSettingsAsync(Customer, null, "no-at-sign", CancellationToken.None));
        await RefusedAsync(() => service.SetSettingsAsync(Customer, null, new string('x', 320) + "@e.test", CancellationToken.None));
        await RefusedAsync(() => service.SetSettingsAsync(Customer, Guid.NewGuid(), null, CancellationToken.None));
    }
}
