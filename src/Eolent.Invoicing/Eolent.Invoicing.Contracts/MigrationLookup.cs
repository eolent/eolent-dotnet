using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Invoicing.Contracts;

/// <summary>One line of an invoice of the old system (PRD G2): the typed total is the stored one, with the quantity and the rate it had.</summary>
/// <param name="Position">The place of the line, from 1.</param>
/// <param name="Narration">What was sold.</param>
/// <param name="Quantity">The quantity.</param>
/// <param name="LineTotal">The stored total of the line.</param>
/// <param name="TaxRateId">The tax rate in this module (a loaded one).</param>
/// <param name="TaxRatePercent">The rate in percent the line was taxed at.</param>
public sealed record LegacyLine(int Position, string Narration, decimal Quantity, decimal LineTotal, Guid TaxRateId, decimal TaxRatePercent);

/// <summary>One row of the VAT summary the old system stored (PRD G3): kept as it is.</summary>
/// <param name="RatePercent">The rate.</param>
/// <param name="Base">The stored base.</param>
/// <param name="Vat">The stored VAT.</param>
/// <param name="BaseAccounting">The stored base in the accounting currency.</param>
/// <param name="VatAccounting">The stored VAT in the accounting currency.</param>
public sealed record LegacyVatRow(decimal RatePercent, decimal Base, decimal Vat, decimal BaseAccounting, decimal VatAccounting);

/// <summary>A confirmed invoice of the old system, to be loaded as it is (PRD G2 to G4): its number, its stored totals and VAT rows are kept; nothing is recomputed.</summary>
/// <param name="LegacyId">The identifier in the old system, prefixed with the system.</param>
/// <param name="SellerId">The seller in this module (a loaded one).</param>
/// <param name="CustomerCompanyId">The Parties company that is the customer (a loaded one).</param>
/// <param name="DocumentNumber">The old document number, as text.</param>
/// <param name="Currency">The currency.</param>
/// <param name="IssueDate">The issue date.</param>
/// <param name="TaxPointDate">The tax point date.</param>
/// <param name="DueDate">The due date.</param>
/// <param name="PaymentTermDays">The payment term.</param>
/// <param name="ConversionRate">The rate to the accounting currency.</param>
/// <param name="IsReverseCharge">Whether the customer accounted for the VAT.</param>
/// <param name="PrintLanguage">The print language.</param>
/// <param name="TotalLines">The stored total of the lines.</param>
/// <param name="GrandTotal">The stored grand total.</param>
/// <param name="TotalLinesAccounting">The stored total of the lines in the accounting currency.</param>
/// <param name="GrandTotalAccounting">The stored grand total in the accounting currency.</param>
/// <param name="Lines">The lines.</param>
/// <param name="VatRows">The stored VAT rows.</param>
public sealed record LegacyInvoice(
    string LegacyId,
    Guid SellerId,
    Guid CustomerCompanyId,
    string DocumentNumber,
    string Currency,
    DateOnly IssueDate,
    DateOnly TaxPointDate,
    DateOnly DueDate,
    int PaymentTermDays,
    decimal ConversionRate,
    bool IsReverseCharge,
    string? PrintLanguage,
    decimal TotalLines,
    decimal GrandTotal,
    decimal TotalLinesAccounting,
    decimal GrandTotalAccounting,
    IReadOnlyList<LegacyLine> Lines,
    IReadOnlyList<LegacyVatRow> VatRows);

/// <summary>An invoice whose stored figures differ from the recomputation by the rules of PRD I3 by more than one smallest unit (PRD G3).</summary>
/// <param name="InvoiceId">The invoice.</param>
/// <param name="DocumentNumber">Its document number.</param>
/// <param name="Field">What differs: <c>totalLines</c>, <c>grandTotal</c>, or <c>vat:&lt;rate&gt;</c> (a rate with no stored row has a stored VAT of nothing).</param>
/// <param name="Stored">The stored figure.</param>
/// <param name="Recomputed">The recomputed figure.</param>
public sealed record MigrationDifference(Guid InvoiceId, string DocumentNumber, string Field, decimal Stored, decimal Recomputed);

/// <summary>One page of the check: the differences of the invoices scanned, and where the next page starts.</summary>
/// <param name="Items">The differences found in this page (an invoice without any is not listed, so the list can be empty while more pages follow).</param>
/// <param name="NextAfter">The last invoice scanned when the page was full: pass it as <c>after</c> to continue; null when the scan reached the end.</param>
public sealed record MigrationDifferencePage(IReadOnlyList<MigrationDifference> Items, Guid? NextAfter);

/// <summary>
/// The migration-only side of the module (PRD G1 to G4). Every call needs the host permission <c>Invoicing.Migration.Resolve</c>, which no tenant role can hold. It is not reachable over HTTP.
/// </summary>
public interface IInvoicingMigration
{
    /// <summary>Loads a confirmed invoice of the old system; loading it again (the same legacy identifier) answers the invoice that was loaded and changes nothing.</summary>
    Task<Guid> ImportInvoiceAsync(LegacyInvoice invoice, CancellationToken cancellationToken);

    /// <summary>The loaded invoice that has this legacy identifier, or null.</summary>
    Task<Guid?> ResolveInvoiceAsync(string legacyId, CancellationToken cancellationToken);

    /// <summary>
    /// The differences of the loaded invoices whose stored figures differ from the recomputation by more than one smallest unit: <paramref name="limit"/> invoices are scanned from <paramref name="after"/>.
    /// The page names where to continue (<see cref="MigrationDifferencePage.NextAfter"/>), so a page without differences is not the end.
    /// </summary>
    Task<MigrationDifferencePage> FindDifferencesAsync(int limit, Guid? after, CancellationToken cancellationToken);
}
