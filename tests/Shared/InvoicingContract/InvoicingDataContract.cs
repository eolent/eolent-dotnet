using Eolent.Kernel.Data.Contract;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Api;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Contracts;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Data;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Tenants;
using Eolent.Parties.Api;
using Eolent.Parties.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Invoicing.DataContract;

/// <summary>
/// What the database does for Invoicing, run on each real provider: the number of a confirmation comes from the platform's sequence inside the transaction (so concurrent confirmations get distinct, gap-free numbers,
/// and a year restarts the counter), the unique number per seller, the shape of a draft and of a confirmed invoice, the keys with the tenant in them, the one default account and the one active series.
/// </summary>
public abstract class InvoicingDataContract
{
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");
    private static readonly Guid SellerCompany = Guid.Parse("a1111111-0000-4000-8000-000000000001");
    private static readonly Guid CustomerCompany = Guid.Parse("a2222222-0000-4000-8000-000000000002");

    /// <summary>Configures the provider for the database called <paramref name="database"/>, creating the database and its schema when the provider needs it.</summary>
    protected abstract void UseProvider(DbContextOptionsBuilder builder, string database);

    private sealed class Context(DbContextOptions<Context> options, ITenantContext tenant, IModuleCatalog catalog, IEnumerable<IModuleModel> models)
        : EolentDbContext(options, tenant, catalog, models);

    private sealed class Companies : ICompanyLookup
    {
        public Task<CompanyInfo?> GetAsync(Guid id, CancellationToken cancellationToken)
            => Task.FromResult<CompanyInfo?>(new CompanyInfo(id, id == SellerCompany ? "Seller Ltd" : "Customer Ltd", "legalEntity", "12345678", "CZ12345678", "CZ", "info@example.test", "cs", "active", false, null, []));

        public Task<IReadOnlyList<CompanyInfo>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<CompanyInfo>>([]);

        public Task<IReadOnlyList<CompanyInfo>> SearchAsync(string text, int limit, bool includeDeactivated, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<CompanyInfo>>([]);
    }

    private sealed class OpenGuard : IInvoicingMigrationGuard
    {
        public Task RequireAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class ActiveTenants : ITenantDirectory
    {
        public Task<TenantInfo?> FindByIdAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(new(id, "t", TenantStatus.Active));

        public Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(null);
    }

    private ServiceProvider Host(string database)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IInvoicingMigrationGuard, OpenGuard>();
        services.AddSingleton<ICompanyLookup, Companies>();
        services.AddSingleton<ITenantDirectory, ActiveTenants>();
        services.AddEolent(modules => modules.AddModule(new PartiesModule()).AddModule(new InvoicingModule()));
        services.AddEolentTenancy();
        services.AddEolentData<Context>((_, options) => UseProvider(options, database));
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static async Task<(Guid Seller, Guid Rate)> SetUpAsync(ServiceProvider host, string format = "{yyyy}{counter:0000}", long first = 1)
    {
        await using var scope = host.CreateAsyncScope();
        var seller = await scope.ServiceProvider.GetRequiredService<SellerService>().CreateAsync(new CreateSeller(SellerCompany, "CZK", null, 14), CancellationToken.None);
        await scope.ServiceProvider.GetRequiredService<SellerService>().AddSeriesAsync(seller, new CreateSeries(format, first), CancellationToken.None);
        var rate = await scope.ServiceProvider.GetRequiredService<TaxRateService>().CreateAsync(new CreateTaxRate("Standard", 21m), CancellationToken.None);
        return (seller.Id, rate.Id);
    }

    private static async Task<(Guid Id, string Number)> ConfirmOneAsync(ServiceProvider host, Guid seller, Guid rate, DateOnly issue, decimal total = 100m)
    {
        await using var scope = host.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<InvoiceService>();
        var draft = await service.CreateAsync(new CreateInvoice(seller, CustomerCompany, issue), CancellationToken.None);
        await service.AddLineAsync(draft, new CreateLine(rate, "Work", LineTotal: total), CancellationToken.None);
        await service.ConfirmAsync(draft, CancellationToken.None);
        return (draft.Id, draft.DocumentNumber!);
    }

    [Fact]
    [Trait("requirement", "N2")]
    public async Task Confirmations_at_the_same_time_get_distinct_numbers_without_a_gap()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, rate) = await SetUpAsync(host);
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            using var inner = AmbientTenantContext.Use(TenantA);
            return await ConfirmOneAsync(host, seller, rate, new DateOnly(2026, 11, 24));
        }));
        Assert.Equal(Enumerable.Range(1, 8).Select(static n => "2026" + n.ToString("D4", System.Globalization.CultureInfo.InvariantCulture)), results.Select(static r => r.Number).Order(StringComparer.Ordinal));
    }

    [Fact]
    [Trait("requirement", "I12c")]
    public async Task Of_many_requests_for_one_print_link_at_once_exactly_one_consumes_it_and_none_needs_a_tenant()
    {
        using var host = Host(Guid.NewGuid().ToString());
        string token;
        Guid invoiceId;
        using (AmbientTenantContext.Use(TenantA))
        {
            var (seller, rate) = await SetUpAsync(host);
            invoiceId = (await ConfirmOneAsync(host, seller, rate, new DateOnly(2026, 11, 24))).Id;
            await using var scope = host.CreateAsyncScope();
            var invoice = await scope.ServiceProvider.GetRequiredService<InvoiceService>().GetRequiredAsync(invoiceId, CancellationToken.None);
            token = (await scope.ServiceProvider.GetRequiredService<PrintLinkService>().CreateAsync(invoice, CancellationToken.None)).Token;
        }

        // The requests of a browser tab have no tenant at all.
        var opened = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            using var none = AmbientTenantContext.Use(null);
            await using var scope = host.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<PrintLinkService>().OpenAsync(token, CancellationToken.None);
        }));

        var winner = Assert.Single(opened, static i => i is not null);
        Assert.Equal(invoiceId, winner!.Id);
        Assert.NotEmpty(winner.Lines);
    }

    [Fact]
    [Trait("requirement", "K2")]
    public async Task The_confirmed_event_is_saved_with_the_invoice_and_carries_its_document_number()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, rate) = await SetUpAsync(host);
        var confirmed = await ConfirmOneAsync(host, seller, rate, new DateOnly(2026, 11, 24));

        await using var scope = host.CreateAsyncScope();
        var rows = await scope.ServiceProvider.GetRequiredService<Context>().Outbox.AsNoTracking().Where(r => r.Type == "invoicing.invoice.confirmed").ToListAsync();
        var row = Assert.Single(rows);
        var data = Eolent.Kernel.Events.EventEnvelope.FromJson(row.Json).Data;
        Assert.Equal((confirmed.Number, confirmed.Id.ToString(), TenantA), (data.GetProperty("documentNumber").GetString(), data.GetProperty("invoiceId").GetString(), row.TenantId));
    }

    [Theory]
    [Trait("requirement", "N1")]
    [InlineData("{yyyy}{counter:0000}", 1001L, "20261001", "20261002")]
    [InlineData("INV-{yyyy}-{counter:0000}", 1L, "INV-2026-0001", "INV-2026-0002")]
    [InlineData("{yyyy}{counter:0000}", 1L, "20260001", "20260002")]
    public async Task A_series_gives_the_numbers_of_its_own_format_from_its_first_counter(string format, long first, string expectedFirst, string expectedSecond)
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, rate) = await SetUpAsync(host, format, first);
        Assert.Equal(expectedFirst, (await ConfirmOneAsync(host, seller, rate, new DateOnly(2026, 11, 24))).Number);
        Assert.Equal(expectedSecond, (await ConfirmOneAsync(host, seller, rate, new DateOnly(2026, 11, 25))).Number);
    }

    [Fact]
    [Trait("requirement", "N1")]
    public async Task A_new_year_restarts_the_counter_and_a_series_without_a_year_goes_on()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, rate) = await SetUpAsync(host, "{yyyy}-{counter:000}", 5);
        Assert.Equal("2026-005", (await ConfirmOneAsync(host, seller, rate, new DateOnly(2026, 12, 31))).Number);
        Assert.Equal("2026-006", (await ConfirmOneAsync(host, seller, rate, new DateOnly(2026, 12, 31))).Number);
        Assert.Equal("2027-005", (await ConfirmOneAsync(host, seller, rate, new DateOnly(2027, 1, 1))).Number);
        await using (var scope = host.CreateAsyncScope())
        {
            var sellers = scope.ServiceProvider.GetRequiredService<SellerService>();
            await sellers.AddSeriesAsync(await sellers.GetRequiredAsync(seller, CancellationToken.None), new CreateSeries("INV{counter:0000}", 100), CancellationToken.None);
        }

        Assert.Equal("INV0100", (await ConfirmOneAsync(host, seller, rate, new DateOnly(2027, 2, 1))).Number);
        Assert.Equal("INV0101", (await ConfirmOneAsync(host, seller, rate, new DateOnly(2028, 2, 1))).Number);
    }

    [Fact]
    [Trait("requirement", "I3")]
    public async Task A_confirmed_invoice_is_stored_and_read_back_with_its_totals_VAT_rows_and_snapshot()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, rate) = await SetUpAsync(host);
        var confirmed = await ConfirmOneAsync(host, seller, rate, new DateOnly(2026, 11, 24), 1234.56m);
        await using var scope = host.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<InvoiceService>();
        var invoice = await service.GetRequiredAsync(confirmed.Id, CancellationToken.None);
        Assert.Equal((InvoiceStatuses.Confirmed, 1234.56m, 1493.82m), (invoice.Status, invoice.TotalLines, invoice.GrandTotal));
        var row = Assert.Single(invoice.VatRows);
        Assert.Equal((21m, 1234.56m, 259.26m), (row.RatePercent, row.Base, row.Vat));
        Assert.Contains("Customer Ltd", invoice.Snapshot, StringComparison.Ordinal);
        var info = await service.GetAsync(confirmed.Id, CancellationToken.None);
        Assert.Equal(confirmed.Number, info!.DocumentNumber);
        Assert.Single(await service.ListByTaxPointAsync(new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 31), 10, null, CancellationToken.None));
        Assert.Single(await service.SearchAsync("0001", 10, CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "N3")]
    public async Task A_document_number_is_unique_per_seller_and_a_tenant_never_sees_another_tenants_invoices()
    {
        var database = Guid.NewGuid().ToString();
        using var host = Host(database);
        Guid sellerA, rateA;
        using (AmbientTenantContext.Use(TenantA))
        {
            (sellerA, rateA) = await SetUpAsync(host);
            var first = await ConfirmOneAsync(host, sellerA, rateA, new DateOnly(2026, 11, 24));
            var second = await ConfirmOneAsync(host, sellerA, rateA, new DateOnly(2026, 11, 24));
            await using var scope = host.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<Context>();
            var loaded = await context.Set<Invoice>().SingleAsync(i => i.Id == second.Id);
            loaded.DocumentNumber = first.Number;
            await Rejects.SaveAsync(() => context.SaveChangesAsync());
        }

        using (AmbientTenantContext.Use(TenantB))
        {
            await using var scope = host.CreateAsyncScope();
            Assert.Empty(await scope.ServiceProvider.GetRequiredService<SellerService>().ListAsync(true, CancellationToken.None));
            var (sellerB, rateB) = await SetUpAsync(host);
            Assert.Equal("20260001", (await ConfirmOneAsync(host, sellerB, rateB, new DateOnly(2026, 11, 24))).Number);
        }
    }

    [Fact]
    [Trait("requirement", "I5")]
    public async Task The_shape_of_a_draft_and_of_a_confirmed_invoice_is_checked_by_the_database()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, rate) = await SetUpAsync(host);
        Guid draftId;
        await using (var scope = host.CreateAsyncScope())
        {
            var draft = await scope.ServiceProvider.GetRequiredService<InvoiceService>().CreateAsync(new CreateInvoice(seller, CustomerCompany, new DateOnly(2026, 11, 24)), CancellationToken.None);
            draftId = draft.Id;
        }

        await using (var scope = host.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<Context>();
            var draft = await context.Set<Invoice>().SingleAsync(i => i.Id == draftId);
            draft.DocumentNumber = "SNEAKY-1";
            await Rejects.SaveAsync(() => context.SaveChangesAsync());
        }

        await using (var scope = host.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<Context>();
            var draft = await context.Set<Invoice>().SingleAsync(i => i.Id == draftId);
            draft.Status = InvoiceStatuses.Confirmed;
            await Rejects.SaveAsync(() => context.SaveChangesAsync());
        }

        await using (var scope = host.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<Context>();
            var draft = await context.Set<Invoice>().SingleAsync(i => i.Id == draftId);
            draft.ConversionRate = 0m;
            await Rejects.SaveAsync(() => context.SaveChangesAsync());
        }

        Assert.NotEqual(Guid.Empty, rate);
    }

    [Fact]
    [Trait("requirement", "S2")]
    public async Task A_seller_has_one_default_account_and_one_active_series_and_an_invoice_uses_its_own_sellers_account()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, _) = await SetUpAsync(host);
        var otherCompany = Guid.Parse("a3333333-0000-4000-8000-000000000003");
        Guid otherSeller;
        await using (var scope = host.CreateAsyncScope())
        {
            var sellers = scope.ServiceProvider.GetRequiredService<SellerService>();
            var mine = await sellers.GetRequiredAsync(seller, CancellationToken.None);
            await sellers.AddBankAccountAsync(mine, new CreateBankAccount("Main", "CZ65", null, null), CancellationToken.None);
            await sellers.AddBankAccountAsync(mine, new CreateBankAccount("Second", "CZ66", null, null, IsDefault: true), CancellationToken.None);
            otherSeller = (await sellers.CreateAsync(new CreateSeller(otherCompany, "CZK"), CancellationToken.None)).Id;
        }

        await using (var scope = host.CreateAsyncScope())
        {
            var sellers = scope.ServiceProvider.GetRequiredService<SellerService>();
            var mine = await sellers.GetRequiredAsync(seller, CancellationToken.None);
            Assert.Equal(["Second"], mine.BankAccounts.Where(static a => a.IsDefault).Select(static a => a.Name));
            Assert.Single(mine.Series, static s => s.IsActive);
            var context = scope.ServiceProvider.GetRequiredService<Context>();

            // Two defaults, or two active series, are refused by the unique indexes.
            var extra = new SellerBankAccount { Id = Guid.CreateVersion7(), SellerId = seller, Name = "Third", Iban = "CZ67" };
            extra.SetDefault(true);
            context.Add(extra);
            await Rejects.SaveAsync(() => context.SaveChangesAsync());
        }

        await using (var scope = host.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<Context>();
            var otherAccount = new SellerBankAccount { Id = Guid.CreateVersion7(), SellerId = otherSeller, Name = "Other", Iban = "CZ68", CreatedAt = DateTimeOffset.UtcNow };
            otherAccount.SetDefault(true);
            context.Add(otherAccount);
            await context.SaveChangesAsync();
            var invoice = await scope.ServiceProvider.GetRequiredService<InvoiceService>().CreateAsync(new CreateInvoice(seller, CustomerCompany, new DateOnly(2026, 11, 24)), CancellationToken.None);
            var loaded = await context.Set<Invoice>().SingleAsync(i => i.Id == invoice.Id);
            loaded.BankAccountId = otherAccount.Id;
            await Rejects.SaveAsync(() => context.SaveChangesAsync());
        }
    }

    [Fact]
    [Trait("requirement", "T1")]
    public async Task A_tax_rate_name_is_unique_per_tenant()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using (AmbientTenantContext.Use(TenantA))
        {
            await SetUpAsync(host);
            await using var scope = host.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<Context>();
            context.Add(new TaxRate { Id = Guid.CreateVersion7(), Name = "Standard", RatePercent = 10m });
            await Rejects.SaveAsync(() => context.SaveChangesAsync());
        }

        using (AmbientTenantContext.Use(TenantB))
        {
            await using var scope = host.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<Context>();
            context.Add(new TaxRate { Id = Guid.CreateVersion7(), Name = "Standard", RatePercent = 10m });
            await context.SaveChangesAsync();
        }
    }

    [Fact]
    [Trait("requirement", "P3")]
    public async Task A_price_is_unique_per_list_product_and_currency_and_never_negative_and_a_sku_is_unique()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        Guid list, product;
        await using (var scope = host.CreateAsyncScope())
        {
            var catalog = scope.ServiceProvider.GetRequiredService<CatalogService>();
            var unit = await catalog.CreateUnitAsync("pcs", CancellationToken.None);
            var group = await catalog.CreateGroupAsync("Wholesale", CancellationToken.None);
            product = (await catalog.CreateProductAsync("Widget", "W-1", unit.Id, CancellationToken.None)).Id;
            list = (await catalog.CreatePriceListAsync("2026", group.Id, new DateOnly(2026, 1, 1), null, CancellationToken.None)).Id;
            await catalog.CreatePriceAsync(list, product, null, 10m, CancellationToken.None);
            await catalog.CreatePriceAsync(list, product, "EUR", 0.4m, CancellationToken.None);
            await catalog.CreatePriceAsync(list, product, "USD", 0.5m, CancellationToken.None);
            Assert.Equal(3, (await catalog.ListPricesAsync(list, CancellationToken.None)).Count);
        }

        await using (var scope = host.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<Context>();
            var duplicate = new ProductPrice { Id = Guid.CreateVersion7(), PriceListId = list, ProductId = product, UnitPrice = 11m, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
            duplicate.SetCurrency(null);
            context.Add(duplicate);
            await Rejects.SaveAsync(() => context.SaveChangesAsync());
        }

        await using (var scope = host.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<Context>();
            var negative = new ProductPrice { Id = Guid.CreateVersion7(), PriceListId = list, ProductId = product, UnitPrice = -1m, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
            negative.SetCurrency("GBP");
            context.Add(negative);
            await Rejects.SaveAsync(() => context.SaveChangesAsync());
        }

        await using (var scope = host.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<Context>();
            var twin = await context.Set<Product>().SingleAsync(p => p.Id == product);
            context.Add(new Product { Id = Guid.CreateVersion7(), Name = "Other", Sku = twin.Sku, UnitId = twin.UnitId, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
            await Rejects.SaveAsync(() => context.SaveChangesAsync());
        }

        // A product without a SKU may repeat: several nulls are allowed.
        await using (var scope = host.CreateAsyncScope())
        {
            var catalog = scope.ServiceProvider.GetRequiredService<CatalogService>();
            var unit = (await catalog.ListUnitsAsync(false, CancellationToken.None))[0];
            await catalog.CreateProductAsync("A", null, unit.Id, CancellationToken.None);
            await catalog.CreateProductAsync("B", null, unit.Id, CancellationToken.None);
        }
    }

    [Fact]
    [Trait("requirement", "P1")]
    public async Task The_price_list_query_translates_and_the_product_search_finds_by_name_and_sku()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        await using var scope = host.CreateAsyncScope();
        var catalog = scope.ServiceProvider.GetRequiredService<CatalogService>();
        var unit = await catalog.CreateUnitAsync("pcs", CancellationToken.None);
        var group = await catalog.CreateGroupAsync("Wholesale", CancellationToken.None);
        var widget = await catalog.CreateProductAsync("Widget", "W-1", unit.Id, CancellationToken.None);
        await catalog.CreateProductAsync("Gadget", "G-9", unit.Id, CancellationToken.None);
        var list = await catalog.CreatePriceListAsync("2026", group.Id, new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), CancellationToken.None);
        await catalog.CreatePriceAsync(list.Id, widget.Id, "CZK", 10m, CancellationToken.None);
        await catalog.SetSettingsAsync(CustomerCompany, group.Id, "x@example.test", CancellationToken.None);
        Assert.Equal(["Widget"], (await catalog.ListProductsAsync(false, "WIDG", 10, CancellationToken.None)).Select(static p => p.Name));
        Assert.Equal(["Gadget"], (await catalog.ListProductsAsync(false, "g-9", 10, CancellationToken.None)).Select(static p => p.Name));
        Assert.Equal(10m, (await catalog.ResolveAsync(CustomerCompany, widget.Id, new DateOnly(2026, 6, 1), "CZK", CancellationToken.None))!.UnitPrice);
        Assert.Null(await catalog.ResolveAsync(CustomerCompany, widget.Id, new DateOnly(2026, 6, 1), "EUR", CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "G3")]
    public async Task An_old_invoice_is_loaded_with_its_stored_figures_once_and_the_check_reads_it_back()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, rate) = await SetUpAsync(host);
        LegacyInvoice Old(string id, string number, decimal grand) => new(
            id, seller, CustomerCompany, number, "CZK", new DateOnly(2026, 10, 5), new DateOnly(2026, 9, 30), new DateOnly(2026, 10, 19), 14, 1m, false, "cs",
            100m, grand, 100m, grand, [new LegacyLine(1, "Work", 1m, 100m, rate, 21m)], [new LegacyVatRow(21m, 100m, grand - 100m, 100m, grand - 100m)]);
        Guid first;
        await using (var scope = host.CreateAsyncScope())
        {
            var migration = scope.ServiceProvider.GetRequiredService<IInvoicingMigration>();
            first = await migration.ImportInvoiceAsync(Old("erp:1", "20260042", 121m), CancellationToken.None);
            await migration.ImportInvoiceAsync(Old("erp:2", "20260043", 150m), CancellationToken.None);
            Assert.Equal(first, await migration.ImportInvoiceAsync(Old("erp:1", "20260042", 121m), CancellationToken.None));
        }

        await using (var scope = host.CreateAsyncScope())
        {
            var migration = scope.ServiceProvider.GetRequiredService<IInvoicingMigration>();
            Assert.Equal(first, await migration.ResolveInvoiceAsync("erp:1", CancellationToken.None));
            var differences = (await migration.FindDifferencesAsync(10, null, CancellationToken.None)).Items;
            Assert.All(differences, static d => Assert.Equal("20260043", d.DocumentNumber));
            Assert.NotEmpty(differences);
            await Assert.ThrowsAsync<EolentValidationException>(() => migration.ImportInvoiceAsync(Old("erp:3", "20260042", 121m), CancellationToken.None));
            var info = await scope.ServiceProvider.GetRequiredService<InvoiceService>().GetAsync(first, CancellationToken.None);
            Assert.Equal(("20260042", 121m), (info!.DocumentNumber, info.GrandTotal));
            Assert.Contains("Customer Ltd", info.Snapshot, StringComparison.Ordinal);
        }
    }
}
