using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Invoicing.Contracts;

/// <summary>One row of the VAT summary of an issued invoice.</summary>
/// <param name="RatePercent">The rate in percent.</param>
/// <param name="Base">The base in the invoice currency.</param>
/// <param name="Vat">The VAT in the invoice currency.</param>
/// <param name="Total">Base plus VAT.</param>
/// <param name="BaseAccounting">The base in the accounting currency.</param>
/// <param name="VatAccounting">The VAT in the accounting currency.</param>
/// <param name="TotalAccounting">Base plus VAT in the accounting currency.</param>
public sealed record InvoiceVatInfo(decimal RatePercent, decimal Base, decimal Vat, decimal Total, decimal BaseAccounting, decimal VatAccounting, decimal TotalAccounting);

/// <summary>
/// A confirmed invoice as another module sees it (PRD K1): what tax reporting and cash planning need. The parties are the <see cref="Snapshot"/> taken at confirmation, not the live Parties records. The legacy identifier is never part of it.
/// </summary>
/// <param name="Id">The identifier.</param>
/// <param name="DocumentNumber">The document number, also the variable symbol.</param>
/// <param name="SellerId">The seller.</param>
/// <param name="CustomerCompanyId">The Parties company that is the customer.</param>
/// <param name="Currency">The currency of the amounts.</param>
/// <param name="AccountingCurrency">The accounting currency of the seller.</param>
/// <param name="IssueDate">The issue date.</param>
/// <param name="TaxPointDate">The tax point date.</param>
/// <param name="DueDate">The due date.</param>
/// <param name="IsReverseCharge">Whether the customer accounts for the VAT.</param>
/// <param name="ConversionRate">The rate to the accounting currency.</param>
/// <param name="TotalLines">The sum of the lines.</param>
/// <param name="GrandTotal">The grand total.</param>
/// <param name="TotalLinesAccounting">The sum of the lines in the accounting currency.</param>
/// <param name="GrandTotalAccounting">The grand total in the accounting currency.</param>
/// <param name="VatRows">The VAT per rate.</param>
/// <param name="Snapshot">The seller and the customer as they were at confirmation, as JSON.</param>
public sealed record InvoiceInfo(
    Guid Id,
    string DocumentNumber,
    Guid SellerId,
    Guid CustomerCompanyId,
    string Currency,
    string AccountingCurrency,
    DateOnly IssueDate,
    DateOnly TaxPointDate,
    DateOnly DueDate,
    bool IsReverseCharge,
    decimal ConversionRate,
    decimal TotalLines,
    decimal GrandTotal,
    decimal TotalLinesAccounting,
    decimal GrandTotalAccounting,
    IReadOnlyList<InvoiceVatInfo> VatRows,
    string Snapshot);

/// <summary>The lookups other modules use for issued invoices (ADR 0009, rule 2; PRD K1). A draft is never returned.</summary>
public interface IInvoiceLookup
{
    /// <summary>The most ids <see cref="GetManyAsync"/> accepts and the most items a call returns.</summary>
    public const int MaxItems = 200;

    /// <summary>One confirmed invoice by id, or null when the current tenant has none (a draft counts as none).</summary>
    Task<InvoiceInfo?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The confirmed invoices with these ids (at most <see cref="MaxItems"/>).</summary>
    Task<IReadOnlyList<InvoiceInfo>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>The confirmed invoices whose document number contains the text, at most <paramref name="limit"/> (1 to <see cref="MaxItems"/>).</summary>
    Task<IReadOnlyList<InvoiceInfo>> SearchAsync(string documentNumber, int limit, CancellationToken cancellationToken);

    /// <summary>The confirmed invoices whose tax point date is in the range, oldest first, at most <paramref name="limit"/> (1 to <see cref="MaxItems"/>), after the invoice <paramref name="after"/> when given (the last id of the previous page).</summary>
    Task<IReadOnlyList<InvoiceInfo>> ListByTaxPointAsync(DateOnly firstDay, DateOnly lastDay, int limit, Guid? after, CancellationToken cancellationToken);
}
