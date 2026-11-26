using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Validation;
using Eolent.Parties.Contracts;

namespace Eolent.Invoicing.Application;

/// <summary>What the events of a seller carry: the seller and the Parties company it is.</summary>
/// <param name="SellerId">The seller.</param>
/// <param name="CompanyId">The Parties company that is the seller.</param>
public sealed record SellerEventData(Guid SellerId, Guid CompanyId);

/// <summary>The use cases of sellers, their bank accounts and their number series (PRD S1, S2, N1).</summary>
public sealed class SellerService
{
    /// <summary>The event type of a deactivated seller (ADR 0009: a seller's id is handed out in an issued invoice's result).</summary>
    public const string Deactivated = "invoicing.seller.deactivated";

    /// <summary>The event type of a seller that came back.</summary>
    public const string Reactivated = "invoicing.seller.reactivated";

    private readonly ISellerStore _store;
    private readonly ICompanyLookup _companies;
    private readonly IUnitOfWork _unit;
    private readonly IIdGenerator _ids;
    private readonly TimeProvider _time;
    private readonly IOutbox _outbox;

    /// <summary>Creates the service.</summary>
    public SellerService(ISellerStore store, ICompanyLookup companies, IUnitOfWork unit, IIdGenerator ids, TimeProvider time, IOutbox outbox)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(companies);
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(outbox);
        _store = store;
        _companies = companies;
        _unit = unit;
        _ids = ids;
        _time = time;
        _outbox = outbox;
    }

    /// <summary>Registers a Parties company as a seller. The company must exist and be active, and be registered once.</summary>
    public async Task<Seller> CreateAsync(CreateSeller request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        new CreateSellerValidator().Validate(request).ThrowIfInvalid();
        var company = await _companies.GetAsync(request.CompanyId!.Value, cancellationToken).ConfigureAwait(false);
        if (company is null || company.Status != "active")
        {
            throw new EolentValidationException([new ValidationItem(company is null ? "Invoicing.Seller.CompanyNotFound" : "Invoicing.Seller.CompanyNotActive", "companyId")]);
        }

        if (await _store.FindByCompanyAsync(company.Id, cancellationToken).ConfigureAwait(false) is { } existing)
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.Seller.AlreadyRegistered", "companyId", null, new Dictionary<string, object?> { ["existingId"] = existing })]);
        }

        var now = _time.GetUtcNow();
        var seller = new Seller
        {
            Id = _ids.NewId(),
            CompanyId = company.Id,
            DefaultCurrency = request.DefaultCurrency!,
            AccountingCurrency = request.AccountingCurrency ?? request.DefaultCurrency!,
            DefaultPaymentTermDays = request.DefaultPaymentTermDays ?? 0,
            DefaultPrintLanguage = request.DefaultPrintLanguage,
            CreatedAt = now,
            UpdatedAt = now,
        };
        _store.Add(seller);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return seller;
    }

    /// <summary>One seller with its bank accounts and series; <see cref="EolentException.NotFound"/> when there is none.</summary>
    public async Task<Seller> GetRequiredAsync(Guid id, CancellationToken cancellationToken)
        => await _store.GetAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();

    /// <summary>The sellers of the tenant.</summary>
    public Task<IReadOnlyList<Seller>> ListAsync(bool includeDeactivated, CancellationToken cancellationToken) => _store.ListAsync(includeDeactivated, cancellationToken);

    /// <summary>Changes the defaults of a seller with a JSON Merge Patch. The caller has already checked the precondition of the version.</summary>
    public async Task UpdateAsync(Seller seller, Patch patch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(seller);
        ArgumentNullException.ThrowIfNull(patch);
        patch.ThrowIfInvalid();
        var currency = patch.Apply("defaultCurrency", seller.DefaultCurrency);
        var accounting = patch.Apply("accountingCurrency", seller.AccountingCurrency);
        var term = patch.Has("defaultPaymentTermDays") ? patch.WholeNumber("defaultPaymentTermDays") : seller.DefaultPaymentTermDays;
        var language = patch.Apply("defaultPrintLanguage", seller.DefaultPrintLanguage);
        if (!InvoicingRules.IsCurrency(currency) || !InvoicingRules.IsCurrency(accounting))
        {
            throw new EolentValidationException([ValidationItem.Invalid(InvoicingRules.IsCurrency(currency) ? "accountingCurrency" : "defaultCurrency")]);
        }

        if (term is null or < 0 or > 3650 || language?.Length > 10)
        {
            throw new EolentValidationException([ValidationItem.Invalid(term is null or < 0 or > 3650 ? "defaultPaymentTermDays" : "defaultPrintLanguage")]);
        }

        (seller.DefaultCurrency, seller.AccountingCurrency, seller.DefaultPaymentTermDays, seller.DefaultPrintLanguage) = (currency!, accounting!, term.Value, string.IsNullOrWhiteSpace(language) ? null : language);
        seller.UpdatedAt = _time.GetUtcNow();
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deactivates a seller: it cannot be chosen for a new invoice; its invoices stay.</summary>
    public async Task DeactivateAsync(Seller seller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(seller);
        if (seller.IsActive)
        {
            seller.Status = MasterStatuses.Deactivated;
            seller.UpdatedAt = _time.GetUtcNow();
            Publish(Deactivated, seller);
            await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Reactivates a seller.</summary>
    public async Task ReactivateAsync(Seller seller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(seller);
        if (!seller.IsActive)
        {
            seller.Status = MasterStatuses.Active;
            seller.UpdatedAt = _time.GetUtcNow();
            Publish(Reactivated, seller);
            await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Adds a bank account (S2). The first account is the default; a later one only when asked, and then it replaces the default.</summary>
    public async Task<SellerBankAccount> AddBankAccountAsync(Seller seller, CreateBankAccount request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(seller);
        ArgumentNullException.ThrowIfNull(request);
        new CreateBankAccountValidator().Validate(request).ThrowIfInvalid();
        var now = _time.GetUtcNow();
        var account = new SellerBankAccount
        {
            Id = _ids.NewId(),
            SellerId = seller.Id,
            Name = request.Name!.Trim(),
            Iban = string.IsNullOrWhiteSpace(request.Iban) ? null : request.Iban.Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant(),
            Swift = string.IsNullOrWhiteSpace(request.Swift) ? null : request.Swift.Trim().ToUpperInvariant(),
            AccountNumber = string.IsNullOrWhiteSpace(request.AccountNumber) ? null : request.AccountNumber.Trim(),
            CreatedAt = now,
        };
        var makeDefault = seller.BankAccounts.Count == 0 || request.IsDefault;
        await ClearDefaultAsync(seller, makeDefault, cancellationToken).ConfigureAwait(false);
        account.SetDefault(makeDefault);
        seller.BankAccounts.Add(account);
        _store.AddBankAccount(account);
        await Touch(seller, cancellationToken).ConfigureAwait(false);
        return account;
    }

    /// <summary>Makes a bank account the default one.</summary>
    public async Task MakeDefaultAsync(Seller seller, Guid accountId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(seller);
        var account = seller.BankAccounts.SingleOrDefault(a => a.Id == accountId) ?? throw EolentException.NotFound();
        if (account.IsDefault)
        {
            return;
        }

        await ClearDefaultAsync(seller, true, cancellationToken).ConfigureAwait(false);
        account.SetDefault(true);
        await Touch(seller, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Removes a bank account that no invoice uses. The caller says whether one does (the store of invoices knows); a used account is refused, because an issued invoice names it.
    /// When the default account is removed, the oldest remaining one becomes the default.
    /// </summary>
    public async Task RemoveBankAccountAsync(Seller seller, Guid accountId, bool usedByInvoices, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(seller);
        var account = seller.BankAccounts.SingleOrDefault(a => a.Id == accountId) ?? throw EolentException.NotFound();
        if (usedByInvoices)
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.Seller.BankAccountInUse", "accountId")]);
        }

        var wasDefault = account.IsDefault;
        seller.BankAccounts.Remove(account);
        _store.RemoveBankAccount(account);
        if (wasDefault && seller.BankAccounts.Count > 0)
        {
            // The removal is saved first: the promoted account takes the flag only when the old row is gone.
            await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
            seller.BankAccounts.OrderBy(static a => a.CreatedAt).ThenBy(static a => a.Id).First().SetDefault(true);
        }

        await Touch(seller, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Starts a number series for a seller (N1) and retires the one that is active. The old series keeps its counters and the numbers it gave out. The retirement is saved before the new series, because the unique index
    /// that gives one active series per seller is checked per statement.
    /// </summary>
    public async Task<NumberSeries> AddSeriesAsync(Seller seller, CreateSeries request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(seller);
        ArgumentNullException.ThrowIfNull(request);
        new CreateSeriesValidator().Validate(request).ThrowIfInvalid();

        // The numbers of a format belong to one series for ever: a second series of the same seller with the same format would start its own counter and reissue numbers, which the unique number forbids (PRD N3).
        if (seller.Series.Any(s => s.DocumentType == DocumentTypes.Invoice && s.Format == request.Format))
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.Series.FormatUsed", "format")]);
        }

        if (seller.ActiveInvoiceSeries is { } current)
        {
            current.Retire();
            await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        var series = new NumberSeries { Id = _ids.NewId(), SellerId = seller.Id, DocumentType = DocumentTypes.Invoice, Format = request.Format!, FirstCounter = request.FirstCounter!.Value, CreatedAt = _time.GetUtcNow() };
        seller.Series.Add(series);
        _store.AddSeries(series);
        await Touch(seller, cancellationToken).ConfigureAwait(false);
        return series;
    }

    private async Task ClearDefaultAsync(Seller seller, bool needed, CancellationToken cancellationToken)
    {
        if (needed && seller.BankAccounts.FirstOrDefault(static a => a.IsDefault) is { } current)
        {
            current.SetDefault(false);
            await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task Touch(Seller seller, CancellationToken cancellationToken)
    {
        seller.UpdatedAt = _time.GetUtcNow();
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private void Publish(string type, Seller seller) => _outbox.Publish(type, new SellerEventData(seller.Id, seller.CompanyId), seller.Id.ToString());
}
