using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Contracts;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Numbering;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Validation;
using Eolent.Parties.Contracts;

namespace Eolent.Invoicing.Application;

/// <summary>What the confirmed event carries (PRD K2): identifiers, the number and the grand total with its currency. No names and no addresses: the snapshot holds those.</summary>
/// <param name="InvoiceId">The invoice.</param>
/// <param name="SellerId">The seller.</param>
/// <param name="CustomerCompanyId">The customer.</param>
/// <param name="DocumentNumber">The document number.</param>
/// <param name="GrandTotal">The grand total in the invoice currency.</param>
/// <param name="Currency">The invoice currency.</param>
public sealed record InvoiceConfirmedData(Guid InvoiceId, Guid SellerId, Guid CustomerCompanyId, string DocumentNumber, decimal GrandTotal, string Currency);

/// <summary>What the other invoice events carry: the identifiers.</summary>
/// <param name="InvoiceId">The invoice.</param>
/// <param name="SellerId">The seller.</param>
public sealed record InvoiceEventData(Guid InvoiceId, Guid SellerId);

/// <summary>A party of an invoice as it was when the invoice was confirmed (PRD I4).</summary>
/// <param name="CompanyId">The Parties company.</param>
/// <param name="Name">The name.</param>
/// <param name="RegistrationNumber">The registration number.</param>
/// <param name="TaxNumber">The tax number.</param>
/// <param name="Country">The country.</param>
/// <param name="Email">The e-mail address.</param>
/// <param name="Address">The primary address.</param>
public sealed record PartySnapshot(Guid CompanyId, string Name, string? RegistrationNumber, string? TaxNumber, string? Country, string? Email, AddressInfo? Address);

/// <summary>The bank account an invoice is paid to, as it was at confirmation.</summary>
/// <param name="Name">The name of the account.</param>
/// <param name="Iban">The IBAN.</param>
/// <param name="Swift">The SWIFT or BIC code.</param>
/// <param name="AccountNumber">The account number.</param>
public sealed record BankSnapshot(string Name, string? Iban, string? Swift, string? AccountNumber);

/// <summary>The seller, the customer and the bank account of an invoice as they were at confirmation.</summary>
/// <param name="Seller">The seller.</param>
/// <param name="Customer">The customer.</param>
/// <param name="Bank">The bank account, or null.</param>
public sealed record InvoiceSnapshot(PartySnapshot Seller, PartySnapshot Customer, BankSnapshot? Bank);

/// <summary>The use cases of invoices (PRD I1 to I10) and the lookup other modules use (K1).</summary>
public sealed class InvoiceService : IInvoiceLookup
{
    /// <summary>The event type of a new draft.</summary>
    public const string Created = "invoicing.invoice.created";

    /// <summary>The event type of a changed draft.</summary>
    public const string Updated = "invoicing.invoice.updated";

    /// <summary>The event type of a confirmed invoice.</summary>
    public const string Confirmed = "invoicing.invoice.confirmed";

    /// <summary>The event type of a deleted draft.</summary>
    public const string Deleted = "invoicing.invoice.deleted";

    private static readonly JsonSerializerOptions SnapshotJson = new(JsonSerializerDefaults.Web);

    private readonly IInvoiceStore _store;
    private readonly ISellerStore _sellers;
    private readonly ITaxRateStore _rates;
    private readonly ICompanyLookup _companies;
    private readonly ISequenceAdmin _sequences;
    private readonly IUnitOfWork _unit;
    private readonly IIdGenerator _ids;
    private readonly TimeProvider _time;
    private readonly IOutbox _outbox;
    private readonly CatalogService _catalog;

    /// <summary>Creates the service.</summary>
    public InvoiceService(IInvoiceStore store, ISellerStore sellers, ITaxRateStore rates, ICompanyLookup companies, ISequenceAdmin sequences, IUnitOfWork unit, IIdGenerator ids, TimeProvider time, IOutbox outbox, CatalogService catalog)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(sellers);
        ArgumentNullException.ThrowIfNull(rates);
        ArgumentNullException.ThrowIfNull(companies);
        ArgumentNullException.ThrowIfNull(sequences);
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(catalog);
        _catalog = catalog;
        _store = store;
        _sellers = sellers;
        _rates = rates;
        _companies = companies;
        _sequences = sequences;
        _unit = unit;
        _ids = ids;
        _time = time;
        _outbox = outbox;
    }

    private DateOnly Today => DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime);

    /// <summary>Creates a draft (PRD I1).</summary>
    public async Task<Invoice> CreateAsync(CreateInvoice request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        new CreateInvoiceValidator().Validate(request).ThrowIfInvalid();
        var seller = await RequireSellerAsync(request.SellerId!.Value, cancellationToken).ConfigureAwait(false);
        await RequireCustomerAsync(request.CustomerCompanyId!.Value, cancellationToken).ConfigureAwait(false);
        var issue = request.IssueDate!.Value;
        var term = request.PaymentTermDays ?? seller.DefaultPaymentTermDays;
        var now = _time.GetUtcNow();
        var invoice = new Invoice
        {
            Id = _ids.NewId(),
            SellerId = seller.Id,
            CustomerCompanyId = request.CustomerCompanyId.Value,
            Currency = request.Currency ?? seller.DefaultCurrency,
            IssueDate = issue,
            TaxPointDate = request.TaxPointDate ?? InvoicingRules.LastDayOfPreviousMonth(issue),
            DueDate = request.DueDate ?? issue.AddDays(term),
            PaymentTermDays = term,
            PrintLanguage = request.PrintLanguage ?? seller.DefaultPrintLanguage,
            IsReverseCharge = request.IsReverseCharge,
            Note = PartyNote(request.Note),
            CreatedAt = now,
            UpdatedAt = now,
        };
        invoice.ConversionRate = Rate(invoice.Currency, seller, request.ConversionRate);
        invoice.BankAccountId = CheckBankAccount(seller, request.BankAccountId);
        _store.Add(invoice);
        Publish(Created, invoice);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return invoice;
    }

    /// <summary>One invoice with its lines and VAT rows; <see cref="EolentException.NotFound"/> when there is none.</summary>
    public async Task<Invoice> GetRequiredAsync(Guid id, CancellationToken cancellationToken)
        => await _store.GetAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();

    /// <summary>
    /// Changes a draft with a JSON Merge Patch (PRD I1, I5). The seller cannot change: delete the draft and create another. A confirmed invoice answers with a conflict.
    /// </summary>
    public async Task UpdateAsync(Invoice invoice, Patch patch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        ArgumentNullException.ThrowIfNull(patch);
        RequireDraft(invoice);
        patch.ThrowIfInvalid();
        var seller = await _sellers.GetAsync(invoice.SellerId, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();
        var customer = patch.Has("customerCompanyId") ? patch.Id("customerCompanyId") ?? throw new EolentValidationException([ValidationItem.Required("customerCompanyId")]) : invoice.CustomerCompanyId;
        if (customer != invoice.CustomerCompanyId)
        {
            await RequireCustomerAsync(customer, cancellationToken).ConfigureAwait(false);
        }

        var currency = patch.Apply("currency", invoice.Currency)!;
        if (!InvoicingRules.IsCurrency(currency))
        {
            throw new EolentValidationException([ValidationItem.Invalid("currency")]);
        }

        var issue = patch.Has("issueDate") ? patch.Date("issueDate") ?? throw new EolentValidationException([ValidationItem.Required("issueDate")]) : invoice.IssueDate;
        var taxPoint = patch.Has("taxPointDate") ? patch.Date("taxPointDate") ?? throw new EolentValidationException([ValidationItem.Required("taxPointDate")]) : invoice.TaxPointDate;
        var due = patch.Has("dueDate") ? patch.Date("dueDate") ?? throw new EolentValidationException([ValidationItem.Required("dueDate")]) : invoice.DueDate;
        var term = patch.Has("paymentTermDays") ? patch.WholeNumber("paymentTermDays") : invoice.PaymentTermDays;
        if (term is null or < 0 or > 3650)
        {
            throw new EolentValidationException([ValidationItem.Invalid("paymentTermDays")]);
        }

        var language = patch.Apply("printLanguage", invoice.PrintLanguage);
        if (language?.Length > 10)
        {
            throw new EolentValidationException([ValidationItem.Invalid("printLanguage")]);
        }

        var note = patch.Apply("note", invoice.Note);
        if (note?.Length > 2000)
        {
            throw new EolentValidationException([ValidationItem.Invalid("note")]);
        }

        var bank = patch.Has("bankAccountId") ? CheckBankAccount(seller, patch.Id("bankAccountId")) : invoice.BankAccountId;
        var rate = patch.Has("conversionRate") || currency != invoice.Currency ? Rate(currency, seller, patch.Has("conversionRate") ? patch.Number("conversionRate") : null) : invoice.ConversionRate;
        if (patch.Has("taxPointDate") || patch.Has("issueDate"))
        {
            await CheckRatesValidOnAsync(invoice, taxPoint, cancellationToken).ConfigureAwait(false);
        }

        invoice.CustomerCompanyId = customer;
        invoice.Currency = currency;
        invoice.IssueDate = issue;
        invoice.TaxPointDate = taxPoint;
        invoice.DueDate = due;
        invoice.PaymentTermDays = term.Value;
        invoice.PrintLanguage = string.IsNullOrWhiteSpace(language) ? null : language;
        invoice.IsReverseCharge = patch.Has("isReverseCharge") ? patch.Get("isReverseCharge") == "true" : invoice.IsReverseCharge;
        invoice.BankAccountId = bank;
        invoice.Note = PartyNote(note);
        invoice.ConversionRate = rate;
        await TouchAsync(invoice, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes a draft with its lines. A confirmed invoice is never deleted (PRD I5).</summary>
    public async Task DeleteDraftAsync(Invoice invoice, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        RequireDraft(invoice);
        _store.Remove(invoice);
        Publish(Deleted, invoice);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Adds a line to a draft (PRD I2).</summary>
    public async Task<InvoiceLine> AddLineAsync(Invoice invoice, CreateLine request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        ArgumentNullException.ThrowIfNull(request);
        RequireDraft(invoice);
        new CreateLineValidator().Validate(request).ThrowIfInvalid();
        var rate = await RequireRateAsync(request.TaxRateId!.Value, invoice.TaxPointDate, cancellationToken).ConfigureAwait(false);
        var price = await PriceAsync(invoice, request.ProductId, true, cancellationToken).ConfigureAwait(false);
        if (price is null && request.UnitPrice is null && request.LineTotal is null)
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.Line.PriceRequired", "unitPrice")]);
        }

        var line = new InvoiceLine
        {
            Id = _ids.NewId(),
            InvoiceId = invoice.Id,
            Position = invoice.Lines.Count == 0 ? 1 : invoice.Lines.Max(static l => l.Position) + 1,
            ProductId = request.ProductId,
            Narration = request.Narration!.Trim(),
            Quantity = request.Quantity ?? 1m,
            UnitPrice = price?.UnitPrice ?? request.UnitPrice,
            TaxRateId = rate.Id,
            TaxRatePercent = rate.RatePercent,
            CreatedAt = _time.GetUtcNow(),
        };
        line.LineTotal = line.UnitPrice is { } unitPrice ? InvoiceCalculator.LineTotal(line.Quantity, unitPrice) : request.LineTotal!.Value;
        invoice.Lines.Add(line);
        _store.AddLine(line);
        await TouchAsync(invoice, cancellationToken).ConfigureAwait(false);
        return line;
    }

    /// <summary>Changes a line of a draft with a JSON Merge Patch: the narration, the quantity, the unit price, a typed total, the tax rate (PRD I2).</summary>
    public async Task UpdateLineAsync(Invoice invoice, Guid lineId, Patch patch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        ArgumentNullException.ThrowIfNull(patch);
        RequireDraft(invoice);
        var line = invoice.Lines.SingleOrDefault(l => l.Id == lineId) ?? throw EolentException.NotFound();
        patch.ThrowIfInvalid();
        var narration = patch.Apply("narration", line.Narration);
        var quantity = patch.Has("quantity") ? patch.Number("quantity") : line.Quantity;
        var unitPrice = patch.Has("unitPrice") ? patch.Number("unitPrice") : line.UnitPrice;
        var typedTotal = patch.Has("lineTotal") ? patch.Number("lineTotal") : null;
        var rateId = patch.Has("taxRateId") ? patch.Id("taxRateId") ?? throw new EolentValidationException([ValidationItem.Required("taxRateId")]) : line.TaxRateId;
        var product = patch.Has("productId") ? patch.Id("productId") : line.ProductId;
        if (string.IsNullOrWhiteSpace(narration) || narration.Length > 1000)
        {
            throw new EolentValidationException([ValidationItem.Invalid("narration")]);
        }

        if (quantity is null || quantity == 0m || decimal.Round(quantity.Value, 4) != quantity)
        {
            throw new EolentValidationException([ValidationItem.Invalid("quantity")]);
        }

        if ((unitPrice is { } p && decimal.Round(p, 2) != p) || (typedTotal is { } t && decimal.Round(t, 2) != t))
        {
            throw new EolentValidationException([ValidationItem.Invalid(typedTotal is null ? "unitPrice" : "lineTotal")]);
        }


        // Clearing the price needs a total to take its place (checked before anything is changed, so a refusal leaves the line as it was).
        if (patch.Has("unitPrice") && unitPrice is null && typedTotal is null && line.UnitPrice is not null)
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.Line.TotalRequired", "lineTotal")]);
        }

        var rate = rateId == line.TaxRateId && !patch.Has("taxRateId") ? null : await RequireRateAsync(rateId, invoice.TaxPointDate, cancellationToken).ConfigureAwait(false);
        var previousProduct = line.ProductId;
        line.Narration = narration.Trim();
        line.Quantity = quantity.Value;
        line.ProductId = product;
        if (rate is not null)
        {
            line.TaxRateId = rate.Id;
            line.TaxRatePercent = rate.RatePercent;
        }

        // A typed total replaces the price when the patch gives no price or clears it: the line has no unit price any more.
        if (typedTotal is not null && (!patch.Has("unitPrice") || unitPrice is null))
        {
            line.UnitPrice = null;
            line.LineTotal = typedTotal.Value;
        }
        else
        {
            line.UnitPrice = unitPrice;
            if (unitPrice is { } price)
            {
                line.LineTotal = InvoiceCalculator.LineTotal(line.Quantity, price);
            }
        }

        // A price of a price list wins over what the client sent (PRD P4): the client cannot override it.
        if (await PriceAsync(invoice, line.ProductId, patch.Has("productId") && product != previousProduct, cancellationToken).ConfigureAwait(false) is { } resolved)
        {
            line.UnitPrice = resolved.UnitPrice;
            line.LineTotal = InvoiceCalculator.LineTotal(line.Quantity, resolved.UnitPrice);
        }

        await TouchAsync(invoice, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Removes a line of a draft.</summary>
    public async Task RemoveLineAsync(Invoice invoice, Guid lineId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        RequireDraft(invoice);
        var line = invoice.Lines.SingleOrDefault(l => l.Id == lineId) ?? throw EolentException.NotFound();
        invoice.Lines.Remove(line);
        _store.RemoveLine(line);
        await TouchAsync(invoice, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The totals of the invoice as its lines are now, without saving anything or taking a number (PRD I7).</summary>
    public static InvoiceTotals Preview(Invoice invoice)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        return invoice.Calculate();
    }

    /// <summary>
    /// Confirms a draft (PRD I3, I4): computes the totals and the VAT rows, takes the snapshot of the parties, takes the document number inside the transaction of the save, and freezes the invoice.
    /// The caller has already checked the precondition of the version.
    /// </summary>
    public async Task ConfirmAsync(Invoice invoice, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        RequireDraft(invoice);
        if (invoice.Lines.Count == 0)
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.Invoice.NoLines", "lines")]);
        }

        var seller = await RequireSellerAsync(invoice.SellerId, cancellationToken).ConfigureAwait(false);
        var series = seller.ActiveInvoiceSeries!;
        var customer = await RequireCustomerAsync(invoice.CustomerCompanyId, cancellationToken).ConfigureAwait(false);
        var sellerParty = await _companies.GetAsync(seller.CompanyId, cancellationToken).ConfigureAwait(false) ?? throw new EolentValidationException([new ValidationItem("Invoicing.Invoice.SellerNotFound", "sellerId")]);
        var bank = invoice.BankAccountId is { } bankId ? seller.BankAccounts.SingleOrDefault(a => a.Id == bankId) : null;
        var totals = invoice.Calculate();

        foreach (var old in invoice.VatRows.ToList())
        {
            invoice.VatRows.Remove(old);
            _store.RemoveVatRow(old);
        }

        foreach (var row in totals.Rows)
        {
            var vat = new InvoiceVatRow
            {
                Id = _ids.NewId(),
                InvoiceId = invoice.Id,
                RatePercent = row.RatePercent,
                Base = row.Base,
                Vat = row.Vat,
                Total = row.Total,
                BaseAccounting = row.BaseAccounting,
                VatAccounting = row.VatAccounting,
                TotalAccounting = row.TotalAccounting,
            };
            invoice.VatRows.Add(vat);
            _store.AddVatRow(vat);
        }

        invoice.TotalLines = totals.TotalLines;
        invoice.GrandTotal = totals.GrandTotal;
        invoice.TotalLinesAccounting = totals.TotalLinesAccounting;
        invoice.GrandTotalAccounting = totals.GrandTotalAccounting;
        invoice.Snapshot = JsonSerializer.Serialize(
            new InvoiceSnapshot(Party(sellerParty), Party(customer), bank is null ? null : new BankSnapshot(bank.Name, bank.Iban, bank.Swift, bank.AccountNumber)),
            SnapshotJson);
        invoice.SnapshotSource = SnapshotSources.Confirmation;

        // The sequence of the series (one per year when the format has {yyyy}) is created when it is first needed, in this unit of work; the data layer takes the number inside the save.
        var year = invoice.IssueDate.Year;
        var key = NumberFormat.SequenceKey(seller.Id, series.Id, series.Format, year);
        await _sequences.EnsureAsync(key, series.FirstCounter, cancellationToken).ConfigureAwait(false);
        invoice.RequestNumber(key, series.Format, year);
        invoice.Status = InvoiceStatuses.Confirmed;
        invoice.ConfirmedAt = _time.GetUtcNow();
        invoice.UpdatedAt = invoice.ConfirmedAt.Value;
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);

        // The event is created after the commit has given the invoice its number, in a unit of work of its own: it carries the number (PRD K2). A lost event is possible if the process dies between the two
        // commits, which the open question list of the build records; the outbox of the platform has no hook between "numbered" and "saved".
        _outbox.Publish(Confirmed, new InvoiceConfirmedData(invoice.Id, invoice.SellerId, invoice.CustomerCompanyId, invoice.DocumentNumber!, invoice.GrandTotal.Value, invoice.Currency), invoice.Id.ToString());
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Copies an invoice, confirmed or not, into a new draft (PRD I6): the header with today's dates and the lines, no number.</summary>
    public async Task<Invoice> DuplicateAsync(Invoice source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        var seller = await RequireSellerAsync(source.SellerId, cancellationToken).ConfigureAwait(false);
        await RequireCustomerAsync(source.CustomerCompanyId, cancellationToken).ConfigureAwait(false);
        var now = _time.GetUtcNow();
        var today = Today;
        var copy = new Invoice
        {
            Id = _ids.NewId(),
            SellerId = source.SellerId,
            CustomerCompanyId = source.CustomerCompanyId,
            Currency = source.Currency,
            IssueDate = today,
            TaxPointDate = InvoicingRules.LastDayOfPreviousMonth(today),
            DueDate = today.AddDays(source.PaymentTermDays),
            PaymentTermDays = source.PaymentTermDays,
            PrintLanguage = source.PrintLanguage,
            IsReverseCharge = source.IsReverseCharge,
            BankAccountId = source.BankAccountId is { } bank && seller.BankAccounts.Any(a => a.Id == bank) ? bank : null,
            Note = source.Note,
            ConversionRate = source.ConversionRate,
            CreatedAt = now,
            UpdatedAt = now,
        };
        _store.Add(copy);
        foreach (var line in source.Lines.OrderBy(static l => l.Position))
        {
            var added = new InvoiceLine
            {
                Id = _ids.NewId(),
                InvoiceId = copy.Id,
                Position = line.Position,
                ProductId = line.ProductId,
                Narration = line.Narration,
                Quantity = line.Quantity,
                UnitPrice = line.UnitPrice,
                TaxRateId = line.TaxRateId,
                TaxRatePercent = line.TaxRatePercent,
                LineTotal = line.LineTotal,
                CreatedAt = now,
            };
            copy.Lines.Add(added);
            _store.AddLine(added);
        }

        Publish(Created, copy);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return copy;
    }

    /// <summary>A page of invoices (PRD I10).</summary>
    public Task<InvoicePage> ListAsync(int limit, InvoicePosition? after, InvoiceFilter filter, CancellationToken cancellationToken) => _store.ListAsync(limit, after, filter, cancellationToken);

    /// <summary>How many invoices match.</summary>
    public Task<int> CountAsync(InvoiceFilter filter, CancellationToken cancellationToken) => _store.CountAsync(filter, cancellationToken);

    /// <inheritdoc />
    public async Task<InvoiceInfo?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var found = await GetManyAsync([id], cancellationToken).ConfigureAwait(false);
        return found.Count == 0 ? null : found[0];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<InvoiceInfo>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(ids.Count, IInvoiceLookup.MaxItems);
        return await InfosAsync(await _store.GetConfirmedAsync(ids, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<InvoiceInfo>> SearchAsync(string documentNumber, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(documentNumber);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, IInvoiceLookup.MaxItems);
        return await InfosAsync(await _store.SearchConfirmedAsync(documentNumber, limit, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<InvoiceInfo>> ListByTaxPointAsync(DateOnly firstDay, DateOnly lastDay, int limit, Guid? after, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, IInvoiceLookup.MaxItems);
        if (lastDay < firstDay)
        {
            throw new ArgumentOutOfRangeException(nameof(lastDay), "The range ends before it starts.");
        }

        return await InfosAsync(await _store.ListConfirmedByTaxPointAsync(firstDay, lastDay, limit, after, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<InvoiceInfo>> InfosAsync(IReadOnlyList<Invoice> invoices, CancellationToken cancellationToken)
    {
        var accounting = new Dictionary<Guid, string>();
        foreach (var sellerId in invoices.Select(static i => i.SellerId).Distinct())
        {
            accounting[sellerId] = (await _sellers.GetAsync(sellerId, cancellationToken).ConfigureAwait(false))?.AccountingCurrency ?? string.Empty;
        }

        return
        [
            .. invoices.Select(i => new InvoiceInfo(
                i.Id,
                i.DocumentNumber!,
                i.SellerId,
                i.CustomerCompanyId,
                i.Currency,
                accounting[i.SellerId],
                i.IssueDate,
                i.TaxPointDate,
                i.DueDate,
                i.IsReverseCharge,
                i.ConversionRate,
                i.TotalLines ?? 0m,
                i.GrandTotal ?? 0m,
                i.TotalLinesAccounting ?? 0m,
                i.GrandTotalAccounting ?? 0m,
                [.. i.VatRows.OrderBy(static r => r.RatePercent).Select(static r => new InvoiceVatInfo(r.RatePercent, r.Base, r.Vat, r.Total, r.BaseAccounting, r.VatAccounting, r.TotalAccounting))],
                i.Snapshot ?? string.Empty)),
        ];
    }

    // The price list price of an active product for the invoice's customer on its tax point date (PRD P4); null when the line has no product or no price applies.
    // A product that is deactivated or missing cannot be chosen for a line (<paramref name="chosen"/>); a line that already has one keeps working: it is re-priced only while the product is active.
    private async Task<ResolvedPrice?> PriceAsync(Invoice invoice, Guid? productId, bool chosen, CancellationToken cancellationToken)
    {
        if (productId is not { } id)
        {
            return null;
        }

        var product = await _catalog.FindProductAsync(id, cancellationToken).ConfigureAwait(false);
        if (product is { IsActive: true })
        {
            return await _catalog.ResolveAsync(invoice.CustomerCompanyId, id, invoice.TaxPointDate, invoice.Currency, cancellationToken).ConfigureAwait(false);
        }

        return chosen
            ? throw new EolentValidationException([new ValidationItem(product is null ? "Invoicing.Line.ProductNotFound" : "Invoicing.Line.ProductNotActive", "productId")])
            : null;
    }

    private static PartySnapshot Party(CompanyInfo company) => new(company.Id, company.Name, company.RegistrationNumber, company.TaxNumber, company.Country, company.Email, company.PrimaryAddress);

    private static string? PartyNote(string? note) => string.IsNullOrWhiteSpace(note) ? null : note.Trim();

    private static void RequireDraft(Invoice invoice)
    {
        if (!invoice.IsDraft)
        {
            throw EolentException.Of("Invoicing.Invoice.NotDraft", 409);
        }
    }

    private async Task<Seller> RequireSellerAsync(Guid id, CancellationToken cancellationToken)
    {
        var seller = await _sellers.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (seller is null || !seller.IsActive)
        {
            throw new EolentValidationException([new ValidationItem(seller is null ? "Invoicing.Invoice.SellerNotFound" : "Invoicing.Invoice.SellerNotActive", "sellerId")]);
        }

        if (seller.ActiveInvoiceSeries is null)
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.Invoice.SellerHasNoSeries", "sellerId")]);
        }

        return seller;
    }

    private async Task<CompanyInfo> RequireCustomerAsync(Guid id, CancellationToken cancellationToken)
    {
        var customer = await _companies.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (customer is null || customer.Status != "active")
        {
            throw new EolentValidationException([new ValidationItem(customer is null ? "Invoicing.Invoice.CustomerNotFound" : "Invoicing.Invoice.CustomerNotActive", "customerCompanyId")]);
        }

        return customer;
    }

    private async Task<TaxRate> RequireRateAsync(Guid id, DateOnly taxPointDate, CancellationToken cancellationToken)
    {
        var rate = await _rates.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (rate is null || !rate.IsActive)
        {
            throw new EolentValidationException([new ValidationItem(rate is null ? "Invoicing.Line.TaxRateNotFound" : "Invoicing.Line.TaxRateNotActive", "taxRateId")]);
        }

        if ((rate.ValidFrom is { } from && taxPointDate < from) || (rate.ValidTo is { } to && taxPointDate > to))
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.Line.TaxRateNotValid", "taxRateId")]);
        }

        return rate;
    }

    // A change of the tax point date must keep every line's rate valid on the new day.
    private async Task CheckRatesValidOnAsync(Invoice invoice, DateOnly day, CancellationToken cancellationToken)
    {
        foreach (var id in invoice.Lines.Select(static l => l.TaxRateId).Distinct())
        {
            await RequireRateAsync(id, day, cancellationToken).ConfigureAwait(false);
        }
    }

    private static decimal Rate(string currency, Seller seller, decimal? given)
    {
        if (currency == seller.AccountingCurrency)
        {
            return 1m;
        }

        if (given is not > 0m || decimal.Round(given.Value, 6) != given)
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.Invoice.ConversionRateRequired", "conversionRate")]);
        }

        return given.Value;
    }

    private static Guid? CheckBankAccount(Seller seller, Guid? id)
    {
        if (id is { } account && seller.BankAccounts.All(a => a.Id != account))
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.Invoice.BankAccountNotOfSeller", "bankAccountId")]);
        }

        return id;
    }

    private async Task TouchAsync(Invoice invoice, CancellationToken cancellationToken)
    {
        invoice.UpdatedAt = _time.GetUtcNow();
        Publish(Updated, invoice);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private void Publish(string type, Invoice invoice) => _outbox.Publish(type, new InvoiceEventData(invoice.Id, invoice.SellerId), invoice.Id.ToString());
}
