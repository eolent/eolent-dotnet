using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Events;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Numbering;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Parties.Contracts;

namespace Eolent.Invoicing.Tests;

/// <summary>The use cases of invoices, sellers and tax rates, with the stores and the sequence replaced by lists in memory. Each test names the PRD requirement it proves.</summary>
public sealed class ServiceTests
{
    internal sealed class Invoices : IInvoiceStore
    {
        public List<Invoice> Rows { get; } = [];

        public Task<Invoice?> GetAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(Rows.SingleOrDefault(r => r.Id == id));

        public Task<IReadOnlyList<Invoice>> GetConfirmedAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<Invoice>>([.. Rows.Where(r => !r.IsDraft && ids.Contains(r.Id))]);

        public Task<IReadOnlyList<Invoice>> SearchConfirmedAsync(string documentNumber, int limit, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<Invoice>>([.. Rows.Where(r => !r.IsDraft && r.DocumentNumber!.Contains(documentNumber, StringComparison.Ordinal)).Take(limit)]);

        public Task<IReadOnlyList<Invoice>> ListConfirmedByTaxPointAsync(DateOnly firstDay, DateOnly lastDay, int limit, Guid? after, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<Invoice>>([.. Rows.Where(r => !r.IsDraft && r.TaxPointDate >= firstDay && r.TaxPointDate <= lastDay).OrderBy(static r => r.TaxPointDate).ThenBy(static r => r.Id).Take(limit)]);

        public Task<InvoicePage> ListAsync(int limit, InvoicePosition? after, InvoiceFilter filter, CancellationToken cancellationToken) => Task.FromResult(new InvoicePage([.. Rows.Take(limit)], Rows.Count > limit));

        public Task<int> CountAsync(InvoiceFilter filter, CancellationToken cancellationToken) => Task.FromResult(Rows.Count);

        public Task<Guid?> FindByLegacyIdAsync(string legacyId, CancellationToken cancellationToken) => Task.FromResult(Rows.FirstOrDefault(r => r.LegacyId == legacyId)?.Id);

        public Task<bool> DocumentNumberExistsAsync(Guid sellerId, string documentNumber, CancellationToken cancellationToken) => Task.FromResult(Rows.Any(r => r.SellerId == sellerId && r.DocumentNumber == documentNumber));

        public Task<IReadOnlyList<Invoice>> ListLegacyAsync(int limit, Guid? after, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<Invoice>>([.. Rows.Where(r => r.LegacyNumber && (after is not { } last || r.Id.CompareTo(last) > 0)).OrderBy(static r => r.Id).Take(limit)]);

        public void Add(Invoice invoice) => Rows.Add(invoice);

        public List<Guid> Discarded { get; } = [];

        public void Discard(Invoice invoice) => Discarded.Add(invoice.Id);

        public void AddLine(InvoiceLine line)
        {
        }

        public void RemoveLine(InvoiceLine line)
        {
        }

        public void AddVatRow(InvoiceVatRow row)
        {
        }

        public void RemoveVatRow(InvoiceVatRow row)
        {
        }

        public void Remove(Invoice invoice) => Rows.Remove(invoice);
    }

    internal sealed class Sellers : ISellerStore
    {
        public List<Seller> Rows { get; } = [];

        public Task<Seller?> GetAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(Rows.SingleOrDefault(r => r.Id == id));

        public Task<Guid?> FindByCompanyAsync(Guid companyId, CancellationToken cancellationToken) => Task.FromResult(Rows.FirstOrDefault(r => r.CompanyId == companyId)?.Id);

        public Task<IReadOnlyList<Seller>> ListAsync(bool includeDeactivated, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Seller>>([.. Rows.Where(r => includeDeactivated || r.IsActive)]);

        public void Add(Seller seller) => Rows.Add(seller);

        public void AddBankAccount(SellerBankAccount account)
        {
        }

        public void RemoveBankAccount(SellerBankAccount account)
        {
        }

        public void AddSeries(NumberSeries series)
        {
        }
    }

    internal sealed class Rates : ITaxRateStore
    {
        public List<TaxRate> Rows { get; } = [];

        public Task<TaxRate?> GetAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(Rows.SingleOrDefault(r => r.Id == id));

        public Task<IReadOnlyList<TaxRate>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<TaxRate>>([.. Rows.Where(r => ids.Contains(r.Id))]);

        public Task<Guid?> FindByNameAsync(string name, CancellationToken cancellationToken) => Task.FromResult(Rows.FirstOrDefault(r => r.Name == name)?.Id);

        public Task<IReadOnlyList<TaxRate>> ListAsync(bool includeDeactivated, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<TaxRate>>([.. Rows.Where(r => includeDeactivated || r.IsActive)]);

        public void Add(TaxRate taxRate) => Rows.Add(taxRate);
    }

    internal sealed class Companies : ICompanyLookup
    {
        public Dictionary<Guid, CompanyInfo> Rows { get; } = [];

        public Task<CompanyInfo?> GetAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(Rows.GetValueOrDefault(id));

        public Task<IReadOnlyList<CompanyInfo>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<CompanyInfo>>([.. ids.Where(Rows.ContainsKey).Select(id => Rows[id])]);

        public Task<IReadOnlyList<CompanyInfo>> SearchAsync(string text, int limit, bool includeDeactivated, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<CompanyInfo>>([]);
    }

    internal sealed class Sequences : ISequenceAdmin
    {
        public Dictionary<string, (long First, long Next)> Rows { get; } = [];

        public Task EnsureAsync(string key, long first, CancellationToken cancellationToken)
        {
            Rows.TryAdd(key, (first, first));
            return Task.CompletedTask;
        }

        public Task<long?> LastAsync(string key, CancellationToken cancellationToken) => Task.FromResult<long?>(Rows.TryGetValue(key, out var row) && row.Next > row.First ? row.Next - 1 : null);

        public long Take(string key)
        {
            var (first, next) = Rows[key];
            Rows[key] = (first, next + 1);
            return next;
        }
    }

    // Plays the part of the data layer: a commit gives a number to the invoice that asks for one.
    internal sealed class Unit(Invoices invoices, Sequences sequences, Events events) : IUnitOfWork
    {
        public int Commits { get; private set; }

        public Task CommitAsync(CancellationToken cancellationToken)
        {
            Commits++;
            foreach (var invoice in invoices.Rows.Where(static i => i.NumberSequenceKey is not null))
            {
                invoice.AssignNumber(sequences.Take(invoice.NumberSequenceKey!));
            }

            // The data layer builds the events that need the number after it is taken, in the same commit.
            foreach (var (type, data) in events.Later)
            {
                events.Published.Add((type, data()));
            }

            events.Later.Clear();
            return Task.CompletedTask;
        }
    }

    internal sealed class Ids : IIdGenerator
    {
        public Guid NewId() => Guid.CreateVersion7();
    }

    internal sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 11, 24, 10, 0, 0, TimeSpan.Zero);
    }

    internal sealed class Events : IOutbox
    {
        public List<(string Type, object Data)> Published { get; } = [];

        public IReadOnlyList<EventEnvelope> Pending => [];

        public void Add(EventEnvelope envelope)
        {
        }

        public EventEnvelope Publish<TData>(string type, TData data, string? subject = null)
            where TData : notnull
        {
            Published.Add((type, data));
            return null!;
        }

        public List<(string Type, Func<object> Data)> Later { get; } = [];

        public void PublishAfterNumbering<TData>(string type, Func<TData> data, string? subject = null)
            where TData : notnull
            => Later.Add((type, () => data()));

        public void Clear() => Published.Clear();
    }

    internal sealed class Fixture
    {
        public Fixture()
        {
            Unit = new Unit(Invoices, Sequences, Events);
            Catalog = new CatalogService(CatalogStore, Unit, new Ids(), new Clock());
            Invoicing = new InvoiceService(Invoices, SellerStore, RateStore, Companies, Sequences, Unit, new Ids(), new Clock(), Events, Catalog);
            SellerService = new SellerService(SellerStore, Companies, Unit, new Ids(), new Clock(), Events);
            RateService = new TaxRateService(RateStore, Unit, new Ids(), new Clock());
            Seller = new Seller { Id = Guid.CreateVersion7(), CompanyId = SellerCompany, DefaultCurrency = "CZK", AccountingCurrency = "CZK", DefaultPaymentTermDays = 14, DefaultPrintLanguage = "cs" };
            Seller.Series.Add(new NumberSeries { Id = Guid.CreateVersion7(), SellerId = Seller.Id, Format = "{yyyy}{counter:0000}", FirstCounter = 1 });
            SellerStore.Rows.Add(Seller);
            Companies.Rows[SellerCompany] = Company(SellerCompany, "Seller Ltd");
            Companies.Rows[CustomerCompany] = Company(CustomerCompany, "Customer Ltd");
            Standard = new TaxRate { Id = Guid.CreateVersion7(), Name = "Standard", RatePercent = 21m };
            Reduced = new TaxRate { Id = Guid.CreateVersion7(), Name = "Reduced", RatePercent = 12m };
            RateStore.Rows.AddRange([Standard, Reduced]);
        }

        public static Guid SellerCompany { get; } = Guid.Parse("a1111111-0000-4000-8000-000000000001");

        public static Guid CustomerCompany { get; } = Guid.Parse("a2222222-0000-4000-8000-000000000002");

        public Invoices Invoices { get; } = new();

        public Sellers SellerStore { get; } = new();

        public Rates RateStore { get; } = new();

        public Companies Companies { get; } = new();

        public Sequences Sequences { get; } = new();

        public Events Events { get; } = new();

        public Unit Unit { get; }

        internal MemoryCatalog CatalogStore { get; } = new();

        public CatalogService Catalog { get; }

        public InvoiceService Invoicing { get; }

        public SellerService SellerService { get; }

        public TaxRateService RateService { get; }

        public Seller Seller { get; }

        public TaxRate Standard { get; }

        public TaxRate Reduced { get; }

        private static CompanyInfo Company(Guid id, string name) => new(id, name, "legalEntity", "12345678", "CZ12345678", "CZ", "info@example.test", "cs", "active", false, new AddressInfo(Guid.NewGuid(), "registeredOffice", "Main 1", null, "Brno", "60200", null, "CZ", true), []);

        public Task<Invoice> DraftAsync(DateOnly? issue = null) => Invoicing.CreateAsync(new CreateInvoice(Seller.Id, CustomerCompany, issue ?? new DateOnly(2026, 11, 24)), CancellationToken.None);

        public async Task<Invoice> ConfirmedAsync(DateOnly? issue = null, decimal total = 100m)
        {
            var invoice = await DraftAsync(issue);
            await Invoicing.AddLineAsync(invoice, new CreateLine(Standard.Id, "Work", LineTotal: total), CancellationToken.None);
            await Invoicing.ConfirmAsync(invoice, CancellationToken.None);
            return invoice;
        }
    }

    private static readonly JsonSerializerOptions SnapshotJson = new(JsonSerializerDefaults.Web);

    private static async Task<EolentValidationException> RefusedAsync(Func<Task> action) => await Assert.ThrowsAsync<EolentValidationException>(action);

    private static Patch PatchOf(string json, params string[] numbers) => Patch.Read(JsonDocument.Parse(json).RootElement, ["customerCompanyId", "currency", "issueDate", "taxPointDate", "dueDate", "paymentTermDays", "printLanguage", "isReverseCharge", "bankAccountId", "note", "conversionRate", "narration", "quantity", "unitPrice", "lineTotal", "taxRateId", "defaultCurrency", "accountingCurrency", "defaultPaymentTermDays", "defaultPrintLanguage", "name", "ratePercent", "isStandard", "validFrom", "validTo"], ["isReverseCharge", "isStandard"], [.. numbers, "paymentTermDays", "conversionRate", "quantity", "unitPrice", "lineTotal", "defaultPaymentTermDays", "ratePercent"]);

    [Fact]
    [Trait("requirement", "I1")]
    public async Task A_draft_takes_its_defaults_from_the_seller_and_has_no_totals_and_no_number()
    {
        var f = new Fixture();
        var invoice = await f.DraftAsync(new DateOnly(2026, 11, 24));
        Assert.Equal("CZK", invoice.Currency);
        Assert.Equal(14, invoice.PaymentTermDays);
        Assert.Equal(new DateOnly(2026, 12, 8), invoice.DueDate);
        Assert.Equal(new DateOnly(2026, 10, 31), invoice.TaxPointDate);
        Assert.Equal("cs", invoice.PrintLanguage);
        Assert.Equal(1m, invoice.ConversionRate);
        Assert.Equal(InvoiceStatuses.Draft, invoice.Status);
        Assert.Null(invoice.DocumentNumber);
        Assert.Null(invoice.GrandTotal);
        Assert.Contains(f.Events.Published, static e => e.Type == "invoicing.invoice.created");
    }

    [Fact]
    [Trait("requirement", "I1")]
    public async Task A_draft_needs_an_active_seller_with_a_series_and_an_active_customer()
    {
        var f = new Fixture();
        var request = new CreateInvoice(f.Seller.Id, Fixture.CustomerCompany, new DateOnly(2026, 11, 24));
        await RefusedAsync(() => f.Invoicing.CreateAsync(request with { SellerId = Guid.NewGuid() }, CancellationToken.None));
        await RefusedAsync(() => f.Invoicing.CreateAsync(request with { CustomerCompanyId = Guid.NewGuid() }, CancellationToken.None));
        await RefusedAsync(() => f.Invoicing.CreateAsync(request with { IssueDate = null }, CancellationToken.None));
        f.Companies.Rows[Fixture.CustomerCompany] = f.Companies.Rows[Fixture.CustomerCompany] with { Status = "deactivated" };
        await RefusedAsync(() => f.Invoicing.CreateAsync(request, CancellationToken.None));
        f.Companies.Rows[Fixture.CustomerCompany] = f.Companies.Rows[Fixture.CustomerCompany] with { Status = "active" };
        f.Seller.Series.Single().Retire();
        var noSeries = await RefusedAsync(() => f.Invoicing.CreateAsync(request, CancellationToken.None));
        Assert.Equal("Invoicing.Invoice.SellerHasNoSeries", Assert.Single(noSeries.Items).Code);
        f.Seller.Series.Add(new NumberSeries { SellerId = f.Seller.Id, Format = "{counter:00}" });
        f.Seller.Status = MasterStatuses.Deactivated;
        await RefusedAsync(() => f.Invoicing.CreateAsync(request, CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "I1")]
    public async Task A_foreign_currency_needs_a_conversion_rate_and_the_accounting_currency_has_the_rate_one()
    {
        var f = new Fixture();
        var request = new CreateInvoice(f.Seller.Id, Fixture.CustomerCompany, new DateOnly(2026, 11, 24), Currency: "EUR");
        await RefusedAsync(() => f.Invoicing.CreateAsync(request, CancellationToken.None));
        await RefusedAsync(() => f.Invoicing.CreateAsync(request with { ConversionRate = 0m }, CancellationToken.None));
        await RefusedAsync(() => f.Invoicing.CreateAsync(request with { ConversionRate = 24.3350001m }, CancellationToken.None));
        var euro = await f.Invoicing.CreateAsync(request with { ConversionRate = 24.335m }, CancellationToken.None);
        Assert.Equal(24.335m, euro.ConversionRate);
        var local = await f.Invoicing.CreateAsync(request with { Currency = "CZK", ConversionRate = 5m }, CancellationToken.None);
        Assert.Equal(1m, local.ConversionRate);
        await RefusedAsync(() => f.Invoicing.CreateAsync(request with { Currency = "euro", ConversionRate = 1m }, CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "I2")]
    public async Task A_line_has_a_total_from_the_price_and_the_quantity_or_a_typed_total_and_a_position()
    {
        var f = new Fixture();
        var invoice = await f.DraftAsync();
        var priced = await f.Invoicing.AddLineAsync(invoice, new CreateLine(f.Standard.Id, "Goods", 2.5m, 19.99m), CancellationToken.None);
        var typed = await f.Invoicing.AddLineAsync(invoice, new CreateLine(f.Reduced.Id, "Service", LineTotal: 80m), CancellationToken.None);
        Assert.Equal((1, 49.98m, 21m), (priced.Position, priced.LineTotal, priced.TaxRatePercent));
        Assert.Equal((2, 80m, 12m, 1m), (typed.Position, typed.LineTotal, typed.TaxRatePercent, typed.Quantity));
        Assert.Null(typed.UnitPrice);
        await RefusedAsync(() => f.Invoicing.AddLineAsync(invoice, new CreateLine(f.Standard.Id, "No price"), CancellationToken.None));
        await RefusedAsync(() => f.Invoicing.AddLineAsync(invoice, new CreateLine(f.Standard.Id, "Too fine", UnitPrice: 1.005m), CancellationToken.None));
        await RefusedAsync(() => f.Invoicing.AddLineAsync(invoice, new CreateLine(f.Standard.Id, "Zero", 0m, 5m), CancellationToken.None));
        await RefusedAsync(() => f.Invoicing.AddLineAsync(invoice, new CreateLine(Guid.NewGuid(), "Unknown rate", LineTotal: 1m), CancellationToken.None));
        Assert.Equal(2, invoice.Lines.Count);
    }

    [Fact]
    [Trait("requirement", "I2")]
    public async Task A_line_is_changed_and_removed_and_a_typed_total_replaces_the_price()
    {
        var f = new Fixture();
        var invoice = await f.DraftAsync();
        var line = await f.Invoicing.AddLineAsync(invoice, new CreateLine(f.Standard.Id, "Goods", 2m, 10m), CancellationToken.None);
        await f.Invoicing.UpdateLineAsync(invoice, line.Id, PatchOf("""{ "quantity": 3 }"""), CancellationToken.None);
        Assert.Equal(30m, line.LineTotal);
        await RefusedAsync(() => f.Invoicing.UpdateLineAsync(invoice, line.Id, PatchOf("""{ "unitPrice": null }"""), CancellationToken.None));
        Assert.Equal((10m, 30m), (line.UnitPrice, line.LineTotal));
        await f.Invoicing.UpdateLineAsync(invoice, line.Id, PatchOf("""{ "unitPrice": null, "lineTotal": 42 }"""), CancellationToken.None);
        Assert.Equal((42m, null), (line.LineTotal, line.UnitPrice));
        await f.Invoicing.UpdateLineAsync(invoice, line.Id, PatchOf("""{ "lineTotal": 99.5 }"""), CancellationToken.None);
        Assert.Equal((99.5m, null), (line.LineTotal, line.UnitPrice));
        await f.Invoicing.UpdateLineAsync(invoice, line.Id, PatchOf("""{ "taxRateId": "%s" }""".Replace("%s", f.Reduced.Id.ToString(), StringComparison.Ordinal)), CancellationToken.None);
        Assert.Equal(12m, line.TaxRatePercent);
        await RefusedAsync(() => f.Invoicing.UpdateLineAsync(invoice, line.Id, PatchOf("""{ "quantity": 0 }"""), CancellationToken.None));
        await RefusedAsync(() => f.Invoicing.UpdateLineAsync(invoice, line.Id, PatchOf("""{ "narration": "" }"""), CancellationToken.None));
        await f.Invoicing.RemoveLineAsync(invoice, line.Id, CancellationToken.None);
        Assert.Empty(invoice.Lines);
        await Assert.ThrowsAsync<EolentException>(() => f.Invoicing.RemoveLineAsync(invoice, line.Id, CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "I3")]
    public async Task Confirming_takes_the_totals_the_VAT_rows_the_snapshot_and_a_number_from_the_series()
    {
        var f = new Fixture();
        var invoice = await f.DraftAsync();
        await f.Invoicing.AddLineAsync(invoice, new CreateLine(f.Standard.Id, "A", LineTotal: 100m), CancellationToken.None);
        await f.Invoicing.AddLineAsync(invoice, new CreateLine(f.Reduced.Id, "B", LineTotal: 50m), CancellationToken.None);
        await f.Invoicing.ConfirmAsync(invoice, CancellationToken.None);
        Assert.Equal(InvoiceStatuses.Confirmed, invoice.Status);
        Assert.Equal((150m, 177m, 150m, 177m), (invoice.TotalLines, invoice.GrandTotal, invoice.TotalLinesAccounting, invoice.GrandTotalAccounting));
        Assert.Equal([12m, 21m], invoice.VatRows.OrderBy(static r => r.RatePercent).Select(static r => r.RatePercent));
        Assert.Equal("20260001", invoice.DocumentNumber);
        Assert.NotNull(invoice.ConfirmedAt);
        Assert.Equal(SnapshotSources.Confirmation, invoice.SnapshotSource);
        var snapshot = JsonSerializer.Deserialize<InvoiceSnapshot>(invoice.Snapshot!, SnapshotJson)!;
        Assert.Equal(("Seller Ltd", "Customer Ltd", "Brno"), (snapshot.Seller.Name, snapshot.Customer.Name, snapshot.Customer.Address!.City));
        var confirmed = Assert.Single(f.Events.Published, static e => e.Type == "invoicing.invoice.confirmed");
        Assert.Equal(("20260001", 177m, "CZK"), (((InvoiceConfirmedData)confirmed.Data).DocumentNumber, ((InvoiceConfirmedData)confirmed.Data).GrandTotal, ((InvoiceConfirmedData)confirmed.Data).Currency));
    }

    [Fact]
    [Trait("requirement", "N1")]
    [Trait("requirement", "N2")]
    public async Task Numbers_follow_each_other_per_year_and_a_new_year_restarts_the_counter()
    {
        var f = new Fixture();
        var first = await f.ConfirmedAsync(new DateOnly(2026, 11, 24));
        var second = await f.ConfirmedAsync(new DateOnly(2026, 12, 1));
        var next = await f.ConfirmedAsync(new DateOnly(2027, 1, 5));
        Assert.Equal("20260001", first.DocumentNumber);
        Assert.Equal("20260002", second.DocumentNumber);
        Assert.Equal("20270001", next.DocumentNumber);
    }

    [Fact]
    [Trait("requirement", "N1")]
    public async Task A_new_series_retires_the_old_one_and_starts_from_its_first_counter()
    {
        var f = new Fixture();
        await f.ConfirmedAsync();
        var series = await f.SellerService.AddSeriesAsync(f.Seller, new CreateSeries("INV{counter:000}", 100), CancellationToken.None);
        Assert.Equal(SeriesStatuses.Retired, f.Seller.Series.First().Status);
        Assert.Equal(series.Id, f.Seller.ActiveInvoiceSeries!.Id);
        Assert.Equal("INV100", (await f.ConfirmedAsync()).DocumentNumber);

        // The numbers of a format belong to one series for ever: the same format again is refused, even for a retired series.
        var again = await RefusedAsync(() => f.SellerService.AddSeriesAsync(f.Seller, new CreateSeries("INV{counter:000}", 500), CancellationToken.None));
        Assert.Equal("Invoicing.Series.FormatUsed", Assert.Single(again.Items).Code);
        await f.SellerService.AddSeriesAsync(f.Seller, new CreateSeries("B{counter:000}", 7), CancellationToken.None);
        Assert.Equal("B007", (await f.ConfirmedAsync()).DocumentNumber);
        await RefusedAsync(() => f.SellerService.AddSeriesAsync(f.Seller, new CreateSeries("no counter", 1), CancellationToken.None));
        await RefusedAsync(() => f.SellerService.AddSeriesAsync(f.Seller, new CreateSeries("{counter:00}", 0), CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "I3")]
    public async Task An_invoice_without_lines_is_not_confirmed_and_uses_no_number()
    {
        var f = new Fixture();
        var invoice = await f.DraftAsync();
        var refused = await RefusedAsync(() => f.Invoicing.ConfirmAsync(invoice, CancellationToken.None));
        Assert.Equal("Invoicing.Invoice.NoLines", Assert.Single(refused.Items).Code);
        Assert.Equal(InvoiceStatuses.Draft, invoice.Status);
        Assert.Empty(f.Sequences.Rows);
    }

    [Fact]
    [Trait("requirement", "I5")]
    public async Task A_confirmed_invoice_is_final_whatever_is_tried()
    {
        var f = new Fixture();
        var invoice = await f.ConfirmedAsync();
        Task[] attempts =
        [
            f.Invoicing.UpdateAsync(invoice, PatchOf("""{ "note": "x" }"""), CancellationToken.None),
            f.Invoicing.AddLineAsync(invoice, new CreateLine(f.Standard.Id, "late", LineTotal: 1m), CancellationToken.None),
            f.Invoicing.UpdateLineAsync(invoice, invoice.Lines[0].Id, PatchOf("""{ "lineTotal": 1 }"""), CancellationToken.None),
            f.Invoicing.RemoveLineAsync(invoice, invoice.Lines[0].Id, CancellationToken.None),
            f.Invoicing.DeleteDraftAsync(invoice, CancellationToken.None),
            f.Invoicing.ConfirmAsync(invoice, CancellationToken.None),
        ];
        foreach (var attempt in attempts)
        {
            var failure = await Assert.ThrowsAsync<EolentException>(() => attempt);
            Assert.Equal((409, "Invoicing.Invoice.NotDraft"), (failure.Status, failure.Code));
        }

        Assert.Single(f.Sequences.Rows);
        Assert.Equal("20260001", invoice.DocumentNumber);
    }

    [Fact]
    [Trait("requirement", "I4")]
    public async Task The_snapshot_is_the_invoices_own_data_and_does_not_follow_the_company()
    {
        var f = new Fixture();
        var invoice = await f.ConfirmedAsync();
        f.Companies.Rows[Fixture.CustomerCompany] = f.Companies.Rows[Fixture.CustomerCompany] with { Name = "Renamed Ltd" };
        var snapshot = JsonSerializer.Deserialize<InvoiceSnapshot>(invoice.Snapshot!, SnapshotJson)!;
        Assert.Equal("Customer Ltd", snapshot.Customer.Name);
        var info = await f.Invoicing.GetAsync(invoice.Id, CancellationToken.None);
        Assert.Contains("Customer Ltd", info!.Snapshot, StringComparison.Ordinal);
        Assert.DoesNotContain("Renamed", info.Snapshot, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("requirement", "I9")]
    public async Task An_invoice_cannot_be_confirmed_for_a_deactivated_customer_or_a_deactivated_tax_rate_used_for_a_new_line()
    {
        var f = new Fixture();
        var invoice = await f.DraftAsync();
        await f.Invoicing.AddLineAsync(invoice, new CreateLine(f.Standard.Id, "A", LineTotal: 10m), CancellationToken.None);
        f.Companies.Rows[Fixture.CustomerCompany] = f.Companies.Rows[Fixture.CustomerCompany] with { Status = "deactivated" };
        var refused = await RefusedAsync(() => f.Invoicing.ConfirmAsync(invoice, CancellationToken.None));
        Assert.Equal("Invoicing.Invoice.CustomerNotActive", Assert.Single(refused.Items).Code);
        await f.RateService.DeactivateAsync(f.Reduced, CancellationToken.None);
        var line = await RefusedAsync(() => f.Invoicing.AddLineAsync(invoice, new CreateLine(f.Reduced.Id, "B", LineTotal: 10m), CancellationToken.None));
        Assert.Equal("Invoicing.Line.TaxRateNotActive", Assert.Single(line.Items).Code);
    }

    [Fact]
    [Trait("requirement", "T1")]
    public async Task A_tax_rate_has_a_unique_name_a_rate_up_to_a_hundred_with_two_decimals_and_a_valid_period()
    {
        var f = new Fixture();
        var created = await f.RateService.CreateAsync(new CreateTaxRate("Super reduced", 5m, new DateOnly(2025, 1, 1), null), CancellationToken.None);
        Assert.Equal(5m, created.RatePercent);
        var duplicate = await RefusedAsync(() => f.RateService.CreateAsync(new CreateTaxRate("Super reduced", 6m), CancellationToken.None));
        Assert.Equal("Invoicing.TaxRate.NameExists", Assert.Single(duplicate.Items).Code);
        await RefusedAsync(() => f.RateService.CreateAsync(new CreateTaxRate("Too high", 100.01m), CancellationToken.None));
        await RefusedAsync(() => f.RateService.CreateAsync(new CreateTaxRate("Negative", -1m), CancellationToken.None));
        await RefusedAsync(() => f.RateService.CreateAsync(new CreateTaxRate("Fine", 5.123m), CancellationToken.None));
        await RefusedAsync(() => f.RateService.CreateAsync(new CreateTaxRate("Backwards", 5m, new DateOnly(2026, 1, 1), new DateOnly(2025, 1, 1)), CancellationToken.None));
        await f.RateService.UpdateAsync(created, PatchOf("""{ "ratePercent": 6.5 }"""), CancellationToken.None);
        Assert.Equal(6.5m, created.RatePercent);
        await RefusedAsync(() => f.RateService.UpdateAsync(created, PatchOf("""{ "name": "Standard" }"""), CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "T1")]
    public async Task A_line_keeps_the_rate_it_was_written_with_and_a_rate_outside_its_period_is_refused()
    {
        var f = new Fixture();
        var invoice = await f.DraftAsync();
        var line = await f.Invoicing.AddLineAsync(invoice, new CreateLine(f.Standard.Id, "A", LineTotal: 100m), CancellationToken.None);
        await f.RateService.UpdateAsync(f.Standard, PatchOf("""{ "ratePercent": 25 }"""), CancellationToken.None);
        Assert.Equal(21m, line.TaxRatePercent);
        f.Standard.ValidTo = new DateOnly(2026, 6, 30);
        var refused = await RefusedAsync(() => f.Invoicing.AddLineAsync(invoice, new CreateLine(f.Standard.Id, "B", LineTotal: 1m), CancellationToken.None));
        Assert.Equal("Invoicing.Line.TaxRateNotValid", Assert.Single(refused.Items).Code);
    }

    [Fact]
    [Trait("requirement", "S1")]
    public async Task A_company_is_registered_once_as_a_seller_and_must_exist_and_be_active()
    {
        var f = new Fixture();
        var another = Guid.Parse("a3333333-0000-4000-8000-000000000003");
        f.Companies.Rows[another] = f.Companies.Rows[Fixture.CustomerCompany] with { Id = another };
        var seller = await f.SellerService.CreateAsync(new CreateSeller(another, "EUR", null, 30), CancellationToken.None);
        Assert.Equal(("EUR", "EUR", 30), (seller.DefaultCurrency, seller.AccountingCurrency, seller.DefaultPaymentTermDays));
        var again = await RefusedAsync(() => f.SellerService.CreateAsync(new CreateSeller(another, "EUR"), CancellationToken.None));
        Assert.Equal("Invoicing.Seller.AlreadyRegistered", Assert.Single(again.Items).Code);
        await RefusedAsync(() => f.SellerService.CreateAsync(new CreateSeller(Guid.NewGuid(), "EUR"), CancellationToken.None));
        await RefusedAsync(() => f.SellerService.CreateAsync(new CreateSeller(Fixture.CustomerCompany, "euro"), CancellationToken.None));
        await f.SellerService.UpdateAsync(seller, PatchOf("""{ "defaultPaymentTermDays": 7, "accountingCurrency": "CZK" }"""), CancellationToken.None);
        Assert.Equal((7, "CZK"), (seller.DefaultPaymentTermDays, seller.AccountingCurrency));
        await RefusedAsync(() => f.SellerService.UpdateAsync(seller, PatchOf("""{ "defaultCurrency": "x" }"""), CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "S2")]
    public async Task The_first_bank_account_is_the_default_and_the_default_moves_with_two_saves()
    {
        var f = new Fixture();
        var first = await f.SellerService.AddBankAccountAsync(f.Seller, new CreateBankAccount("Main", "cz65 0800 0000 1920 0014 5399", null, null), CancellationToken.None);
        var second = await f.SellerService.AddBankAccountAsync(f.Seller, new CreateBankAccount("Second", null, null, "123/0100"), CancellationToken.None);
        Assert.Equal("CZ6508000000192000145399", first.Iban);
        Assert.True(first.IsDefault);
        Assert.False(second.IsDefault);
        var before = f.Unit.Commits;
        await f.SellerService.MakeDefaultAsync(f.Seller, second.Id, CancellationToken.None);
        Assert.Equal([second.Id], f.Seller.BankAccounts.Where(static a => a.IsDefault).Select(static a => a.Id));
        Assert.Equal(before + 2, f.Unit.Commits);
        await RefusedAsync(() => f.SellerService.AddBankAccountAsync(f.Seller, new CreateBankAccount("Nothing", null, "SWIFT", null), CancellationToken.None));
        await f.SellerService.RemoveBankAccountAsync(f.Seller, second.Id, false, CancellationToken.None);
        Assert.True(first.IsDefault);
        await RefusedAsync(() => f.SellerService.RemoveBankAccountAsync(f.Seller, first.Id, true, CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "I1")]
    public async Task A_bank_account_of_another_seller_is_refused()
    {
        var f = new Fixture();
        var invoice = await f.DraftAsync();
        await RefusedAsync(() => f.Invoicing.UpdateAsync(invoice, PatchOf($$"""{ "bankAccountId": "{{Guid.NewGuid()}}" }"""), CancellationToken.None));
        var account = await f.SellerService.AddBankAccountAsync(f.Seller, new CreateBankAccount("Main", "CZ65", null, null), CancellationToken.None);
        await f.Invoicing.UpdateAsync(invoice, PatchOf($$"""{ "bankAccountId": "{{account.Id}}" }"""), CancellationToken.None);
        Assert.Equal(account.Id, invoice.BankAccountId);
        await f.Invoicing.UpdateAsync(invoice, PatchOf("""{ "bankAccountId": null }"""), CancellationToken.None);
        Assert.Null(invoice.BankAccountId);
    }

    [Fact]
    [Trait("requirement", "I1")]
    public async Task A_draft_is_changed_with_a_patch_and_the_seller_cannot_change()
    {
        var f = new Fixture();
        var invoice = await f.DraftAsync();
        await f.Invoicing.UpdateAsync(invoice, PatchOf("""{ "note": "  Thanks ", "isReverseCharge": true, "dueDate": "2027-01-15", "currency": "EUR", "conversionRate": 25.5 }"""), CancellationToken.None);
        Assert.Equal(("Thanks", true, new DateOnly(2027, 1, 15), "EUR", 25.5m), (invoice.Note, invoice.IsReverseCharge, invoice.DueDate, invoice.Currency, invoice.ConversionRate));
        await RefusedAsync(() => f.Invoicing.UpdateAsync(invoice, PatchOf("""{ "currency": "USD" }"""), CancellationToken.None));
        await RefusedAsync(() => f.Invoicing.UpdateAsync(invoice, PatchOf("""{ "issueDate": null }"""), CancellationToken.None));
        await RefusedAsync(() => f.Invoicing.UpdateAsync(invoice, PatchOf("""{ "dueDate": "tomorrow" }"""), CancellationToken.None));
        await RefusedAsync(() => f.Invoicing.UpdateAsync(invoice, PatchOf("""{ "paymentTermDays": -1 }"""), CancellationToken.None));
        await RefusedAsync(() => f.Invoicing.UpdateAsync(invoice, PatchOf("""{ "paymentTermDays": 30.7 }"""), CancellationToken.None));
        await RefusedAsync(() => f.Invoicing.UpdateAsync(invoice, PatchOf("""{ "paymentTermDays": 99999999999 }"""), CancellationToken.None));
        await RefusedAsync(() => f.SellerService.UpdateAsync(f.Seller, PatchOf("""{ "defaultPaymentTermDays": 99999999999 }"""), CancellationToken.None));
        await RefusedAsync(() => f.SellerService.UpdateAsync(f.Seller, PatchOf("""{ "defaultPaymentTermDays": 1.5 }"""), CancellationToken.None));
        await f.Invoicing.UpdateAsync(invoice, PatchOf("""{ "currency": "CZK" }"""), CancellationToken.None);
        Assert.Equal(1m, invoice.ConversionRate);
    }

    [Fact]
    [Trait("requirement", "I7")]
    public async Task A_preview_gives_the_totals_of_a_draft_and_of_a_confirmed_invoice_and_takes_no_number()
    {
        var f = new Fixture();
        var draft = await f.DraftAsync();
        await f.Invoicing.AddLineAsync(draft, new CreateLine(f.Standard.Id, "A", 3m, 0.5m), CancellationToken.None);
        var preview = InvoiceService.Preview(draft);
        Assert.Equal((1.5m, 1.82m), (preview.TotalLines, preview.GrandTotal));
        Assert.Null(draft.DocumentNumber);
        Assert.Empty(f.Sequences.Rows);
        var confirmed = await f.ConfirmedAsync(total: 200m);
        Assert.Equal(confirmed.GrandTotal, InvoiceService.Preview(confirmed).GrandTotal);
    }

    [Fact]
    [Trait("requirement", "I6")]
    public async Task A_copy_is_a_new_draft_with_todays_dates_the_same_lines_and_no_number()
    {
        var f = new Fixture();
        var original = await f.ConfirmedAsync(new DateOnly(2026, 1, 15), 100m);
        var copy = await f.Invoicing.DuplicateAsync(original, CancellationToken.None);
        Assert.NotEqual(original.Id, copy.Id);
        Assert.Equal(InvoiceStatuses.Draft, copy.Status);
        Assert.Null(copy.DocumentNumber);
        Assert.Equal((new DateOnly(2026, 11, 24), new DateOnly(2026, 10, 31), new DateOnly(2026, 12, 8)), (copy.IssueDate, copy.TaxPointDate, copy.DueDate));
        Assert.Equal(original.Lines.Select(static l => (l.Narration, l.LineTotal, l.TaxRatePercent)), copy.Lines.Select(static l => (l.Narration, l.LineTotal, l.TaxRatePercent)));
        Assert.NotEqual(original.Lines[0].Id, copy.Lines[0].Id);
    }

    [Fact]
    [Trait("requirement", "I5")]
    public async Task A_draft_can_be_deleted_with_its_lines()
    {
        var f = new Fixture();
        var draft = await f.DraftAsync();
        await f.Invoicing.DeleteDraftAsync(draft, CancellationToken.None);
        Assert.Empty(f.Invoices.Rows);
        Assert.Contains(f.Events.Published, static e => e.Type == "invoicing.invoice.deleted");
    }

    [Fact]
    [Trait("requirement", "S1")]
    public async Task A_seller_publishes_deactivated_and_reactivated_once_per_change()
    {
        var f = new Fixture();
        await f.SellerService.DeactivateAsync(f.Seller, CancellationToken.None);
        await f.SellerService.DeactivateAsync(f.Seller, CancellationToken.None);
        Assert.Single(f.Events.Published, static e => e.Type == "invoicing.seller.deactivated");
        await f.SellerService.ReactivateAsync(f.Seller, CancellationToken.None);
        await f.SellerService.ReactivateAsync(f.Seller, CancellationToken.None);
        Assert.Single(f.Events.Published, static e => e.Type == "invoicing.seller.reactivated");
        Assert.All(f.Events.Published.Where(static e => e.Type.StartsWith("invoicing.seller.", StringComparison.Ordinal)), e => Assert.Equal(f.Seller.Id, ((SellerEventData)e.Data).SellerId));
    }

    [Fact]
    [Trait("requirement", "K1")]
    [Trait("requirement", "K2")]
    public async Task The_lookup_returns_confirmed_invoices_only_with_the_totals_the_VAT_rows_and_both_currencies()
    {
        var f = new Fixture();
        var draft = await f.DraftAsync();
        var confirmed = await f.ConfirmedAsync(new DateOnly(2026, 11, 24), 100m);
        Assert.Null(await f.Invoicing.GetAsync(draft.Id, CancellationToken.None));
        var info = await f.Invoicing.GetAsync(confirmed.Id, CancellationToken.None);
        Assert.Equal(("20260001", 121m, "CZK", "CZK"), (info!.DocumentNumber, info.GrandTotal, info.Currency, info.AccountingCurrency));
        Assert.Equal(21m, Assert.Single(info.VatRows).Vat);
        Assert.Single(await f.Invoicing.GetManyAsync([draft.Id, confirmed.Id], CancellationToken.None));
        Assert.Single(await f.Invoicing.SearchAsync("0001", 10, CancellationToken.None));
        Assert.Single(await f.Invoicing.ListByTaxPointAsync(new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 31), 10, null, CancellationToken.None));
        Assert.Empty(await f.Invoicing.ListByTaxPointAsync(new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 30), 10, null, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => f.Invoicing.SearchAsync("x", 201, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => f.Invoicing.ListByTaxPointAsync(new DateOnly(2026, 2, 1), new DateOnly(2026, 1, 1), 10, null, CancellationToken.None));
        Assert.DoesNotContain("legacy", System.Text.Json.JsonSerializer.Serialize(info), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("requirement", "P4")]
    public async Task A_line_keeps_working_after_its_product_is_deactivated_but_the_product_cannot_be_chosen_again()
    {
        var f = new Fixture();
        var unit = await f.Catalog.CreateUnitAsync("pcs", CancellationToken.None);
        var group = await f.Catalog.CreateGroupAsync("Wholesale", CancellationToken.None);
        var product = await f.Catalog.CreateProductAsync("Widget", null, unit.Id, CancellationToken.None);
        var other = await f.Catalog.CreateProductAsync("Gadget", null, unit.Id, CancellationToken.None);
        var list = await f.Catalog.CreatePriceListAsync("2026", group.Id, null, null, CancellationToken.None);
        await f.Catalog.CreatePriceAsync(list.Id, product.Id, null, 10m, CancellationToken.None);
        await f.Catalog.SetSettingsAsync(Fixture.CustomerCompany, group.Id, null, CancellationToken.None);
        var invoice = await f.DraftAsync();
        var line = await f.Invoicing.AddLineAsync(invoice, new CreateLine(f.Standard.Id, "Widgets", 2m, ProductId: product.Id), CancellationToken.None);
        Assert.Equal((10m, 20m), (line.UnitPrice, line.LineTotal));

        await f.Catalog.SetProductActiveAsync(product, false, CancellationToken.None);
        await f.Invoicing.UpdateLineAsync(invoice, line.Id, PatchOf("""{ "narration": "Widgets, renamed", "quantity": 3 }"""), CancellationToken.None);
        Assert.Equal(("Widgets, renamed", 3m), (line.Narration, line.Quantity));
        Assert.Equal((10m, 30m), (line.UnitPrice, line.LineTotal));
        var refused = await RefusedAsync(() => f.Invoicing.AddLineAsync(invoice, new CreateLine(f.Standard.Id, "Again", LineTotal: 1m, ProductId: product.Id), CancellationToken.None));
        Assert.Equal("Invoicing.Line.ProductNotActive", Assert.Single(refused.Items).Code);
        await RefusedAsync(() => f.Invoicing.AddLineAsync(invoice, new CreateLine(f.Standard.Id, "Unknown", LineTotal: 1m, ProductId: Guid.NewGuid()), CancellationToken.None));
        Assert.NotNull(other);
    }

    [Fact]
    [Trait("requirement", "I3a")]
    public async Task The_reverse_charge_flag_changes_no_arithmetic()
    {
        var f = new Fixture();
        var plain = await f.ConfirmedAsync(total: 100m);
        var invoice = await f.DraftAsync();
        await f.Invoicing.UpdateAsync(invoice, PatchOf("""{ "isReverseCharge": true }"""), CancellationToken.None);
        await f.Invoicing.AddLineAsync(invoice, new CreateLine(f.Standard.Id, "Work", LineTotal: 100m), CancellationToken.None);
        await f.Invoicing.ConfirmAsync(invoice, CancellationToken.None);
        Assert.True(invoice.IsReverseCharge);
        Assert.Equal((plain.TotalLines, plain.GrandTotal), (invoice.TotalLines, invoice.GrandTotal));
    }
}
