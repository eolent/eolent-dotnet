using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Domain;

namespace Eolent.Invoicing.Application;

/// <summary>The position after which the next page starts: the last item of the previous page.</summary>
/// <param name="CreatedAt">When the last item was created.</param>
/// <param name="Id">Its identifier, which breaks ties.</param>
public sealed record InvoicePosition(DateTimeOffset CreatedAt, Guid Id);

/// <summary>A page of invoices, newest first.</summary>
/// <param name="Items">The items of the page.</param>
/// <param name="HasMore">Whether more items follow.</param>
public sealed record InvoicePage(IReadOnlyList<Invoice> Items, bool HasMore);

/// <summary>What an invoice list is narrowed to.</summary>
/// <param name="SellerId">Only this seller.</param>
/// <param name="CustomerCompanyId">Only this customer.</param>
/// <param name="Status">Only <c>draft</c> or <c>confirmed</c>.</param>
/// <param name="IssuedFrom">Issued on or after.</param>
/// <param name="IssuedTo">Issued on or before.</param>
/// <param name="DocumentNumber">The document number contains this text.</param>
public sealed record InvoiceFilter(Guid? SellerId, Guid? CustomerCompanyId, string? Status, DateOnly? IssuedFrom, DateOnly? IssuedTo, string? DocumentNumber);

/// <summary>The persistence the invoice use cases need.</summary>
public interface IInvoiceStore
{
    /// <summary>One tracked invoice with its lines and VAT rows, or null.</summary>
    Task<Invoice?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The confirmed invoices with these ids, with their lines and VAT rows, not tracked.</summary>
    Task<IReadOnlyList<Invoice>> GetConfirmedAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>The confirmed invoices whose document number contains the text, with their VAT rows, not tracked.</summary>
    Task<IReadOnlyList<Invoice>> SearchConfirmedAsync(string documentNumber, int limit, CancellationToken cancellationToken);

    /// <summary>The confirmed invoices with a tax point date in the range, oldest first (then by id), after the invoice <paramref name="after"/>, with their VAT rows, not tracked.</summary>
    Task<IReadOnlyList<Invoice>> ListConfirmedByTaxPointAsync(DateOnly firstDay, DateOnly lastDay, int limit, Guid? after, CancellationToken cancellationToken);

    /// <summary>A page of invoices, newest first, without lines.</summary>
    Task<InvoicePage> ListAsync(int limit, InvoicePosition? after, InvoiceFilter filter, CancellationToken cancellationToken);

    /// <summary>How many invoices match.</summary>
    Task<int> CountAsync(InvoiceFilter filter, CancellationToken cancellationToken);

    /// <summary>The id of the invoice loaded from the old system with this legacy identifier, or null.</summary>
    Task<Guid?> FindByLegacyIdAsync(string legacyId, CancellationToken cancellationToken);

    /// <summary>Whether the seller has an invoice with this document number (PRD N3).</summary>
    Task<bool> DocumentNumberExistsAsync(Guid sellerId, string documentNumber, CancellationToken cancellationToken);

    /// <summary>The invoices loaded from the old system, by id, after the invoice <paramref name="after"/>, with their lines and VAT rows, not tracked.</summary>
    Task<IReadOnlyList<Invoice>> ListLegacyAsync(int limit, Guid? after, CancellationToken cancellationToken);

    /// <summary>Starts tracking a new invoice.</summary>
    void Add(Invoice invoice);

    /// <summary>Forgets a new invoice that was not saved, with its lines and VAT rows, so that a later commit of the same unit of work does not try to save it again.</summary>
    void Discard(Invoice invoice);

    /// <summary>Starts tracking a new line.</summary>
    void AddLine(InvoiceLine line);

    /// <summary>Stops a line from existing.</summary>
    void RemoveLine(InvoiceLine line);

    /// <summary>Starts tracking a new VAT row.</summary>
    void AddVatRow(InvoiceVatRow row);

    /// <summary>Stops a VAT row from existing.</summary>
    void RemoveVatRow(InvoiceVatRow row);

    /// <summary>Stops a draft and its lines from existing.</summary>
    void Remove(Invoice invoice);
}

/// <summary>The persistence the seller use cases need.</summary>
public interface ISellerStore
{
    /// <summary>One tracked seller with its bank accounts and series, or null.</summary>
    Task<Seller?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The seller registered for this Parties company, or null.</summary>
    Task<Guid?> FindByCompanyAsync(Guid companyId, CancellationToken cancellationToken);

    /// <summary>The sellers of the tenant, with bank accounts and series, not tracked.</summary>
    Task<IReadOnlyList<Seller>> ListAsync(bool includeDeactivated, CancellationToken cancellationToken);

    /// <summary>Starts tracking a new seller.</summary>
    void Add(Seller seller);

    /// <summary>Starts tracking a new bank account.</summary>
    void AddBankAccount(SellerBankAccount account);

    /// <summary>Stops a bank account from existing.</summary>
    void RemoveBankAccount(SellerBankAccount account);

    /// <summary>Starts tracking a new series.</summary>
    void AddSeries(NumberSeries series);
}

/// <summary>The persistence the tax rate use cases need.</summary>
public interface ITaxRateStore
{
    /// <summary>One tracked tax rate, or null.</summary>
    Task<TaxRate?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The tax rates with these ids, not tracked.</summary>
    Task<IReadOnlyList<TaxRate>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>The id of the tax rate with this name, or null.</summary>
    Task<Guid?> FindByNameAsync(string name, CancellationToken cancellationToken);

    /// <summary>The tax rates by name; the deactivated ones only with <paramref name="includeDeactivated"/>.</summary>
    Task<IReadOnlyList<TaxRate>> ListAsync(bool includeDeactivated, CancellationToken cancellationToken);

    /// <summary>Starts tracking a new tax rate.</summary>
    void Add(TaxRate taxRate);
}
