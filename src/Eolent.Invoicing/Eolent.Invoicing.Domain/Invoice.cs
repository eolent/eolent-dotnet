using System;
using System.Collections.Generic;
using System.Linq;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Numbering;
using Eolent.Kernel.Tenants;

namespace Eolent.Invoicing.Domain;

/// <summary>
/// A sales invoice (PRD I1 to I11). A draft can be changed; confirming it takes the document number, writes the totals, the VAT rows and the snapshot of the parties, and freezes it. Tenant-scoped, versioned, and numbered by the
/// platform's sequence service inside the transaction that saves it.
/// </summary>
public sealed class Invoice : ITenantScoped, IVersioned, IRequiresNumber
{
    private string? _pendingFormat;
    private int _pendingYear;

    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>See <see cref="DocumentTypes"/>.</summary>
    public string DocumentType { get; set; } = DocumentTypes.Invoice;

    /// <summary>The invoice a credit note corrects. Always null in v1.</summary>
    public Guid? CorrectsInvoiceId { get; set; }

    /// <summary>The seller.</summary>
    public Guid SellerId { get; set; }

    /// <summary>The Parties company that is the customer. No foreign key (ADR 0009).</summary>
    public Guid CustomerCompanyId { get; set; }

    /// <summary>The currency of the amounts, ISO 4217.</summary>
    public string Currency { get; set; } = string.Empty;

    /// <summary>The issue date.</summary>
    public DateOnly IssueDate { get; set; }

    /// <summary>The tax point date: the day the VAT belongs to, and the day a price list is valid on.</summary>
    public DateOnly TaxPointDate { get; set; }

    /// <summary>The due date.</summary>
    public DateOnly DueDate { get; set; }

    /// <summary>The payment term in days.</summary>
    public int PaymentTermDays { get; set; }

    /// <summary>The language of the printed invoice.</summary>
    public string? PrintLanguage { get; set; }

    /// <summary>Whether the VAT is charged by the customer (reverse charge).</summary>
    public bool IsReverseCharge { get; set; }

    /// <summary>The bank account of the seller the invoice is paid to, or null.</summary>
    public Guid? BankAccountId { get; set; }

    /// <summary>A free note.</summary>
    public string? Note { get; set; }

    /// <summary>What one unit of the invoice currency is worth in the accounting currency; 1 when they are the same.</summary>
    public decimal ConversionRate { get; set; } = 1m;

    /// <summary>See <see cref="InvoiceStatuses"/>.</summary>
    public string Status { get; set; } = InvoiceStatuses.Draft;

    /// <summary>The document number, null for a draft (N2).</summary>
    public string? DocumentNumber { get; set; }

    /// <summary>When the invoice was confirmed.</summary>
    public DateTimeOffset? ConfirmedAt { get; set; }

    /// <summary>The sum of the line totals; null for a draft.</summary>
    public decimal? TotalLines { get; set; }

    /// <summary>The grand total; null for a draft.</summary>
    public decimal? GrandTotal { get; set; }

    /// <summary>The sum of the line totals in the accounting currency; null for a draft.</summary>
    public decimal? TotalLinesAccounting { get; set; }

    /// <summary>The grand total in the accounting currency; null for a draft.</summary>
    public decimal? GrandTotalAccounting { get; set; }

    /// <summary>The seller and the customer as they were when the invoice was confirmed, as JSON (PRD I4).</summary>
    [AuditIgnore]
    public string? Snapshot { get; set; }

    /// <summary>See <see cref="SnapshotSources"/>.</summary>
    public string? SnapshotSource { get; set; }

    /// <summary>True for an invoice loaded with its old number (N4): the number did not come from the series.</summary>
    public bool LegacyNumber { get; set; }

    /// <summary>The identifier in the old system (G1). Internal.</summary>
    [AuditIgnore]
    public string? LegacyId { get; set; }

    /// <summary>When the row was created.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>The concurrency token; the data layer sets it on every change.</summary>
    [AuditIgnore]
    public string Version { get; set; } = string.Empty;

    /// <summary>Bookkeeping that changes with every change.</summary>
    [AuditIgnore]
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>The lines.</summary>
    public List<InvoiceLine> Lines { get; } = [];

    /// <summary>The VAT rows of a confirmed invoice.</summary>
    public List<InvoiceVatRow> VatRows { get; } = [];

    /// <inheritdoc />
    public string? NumberSequenceKey { get; private set; }

    /// <summary>Whether the invoice can still be changed.</summary>
    public bool IsDraft => Status == InvoiceStatuses.Draft;

    /// <summary>Computes the totals of the lines as they are now (PRD I3, I7).</summary>
    public InvoiceTotals Calculate() => InvoiceCalculator.Calculate(Lines.Select(static l => (l.LineTotal, l.TaxRatePercent)), ConversionRate);

    /// <summary>
    /// Asks the sequence service for the next number of the seller's series; the data layer takes it inside the transaction of the save and calls <see cref="AssignNumber"/>.
    /// </summary>
    public void RequestNumber(string sequenceKey, string format, int year)
    {
        NumberSequenceKey = sequenceKey;
        _pendingFormat = format;
        _pendingYear = year;
    }

    /// <inheritdoc />
    public void AssignNumber(long counter)
    {
        DocumentNumber = NumberFormat.Render(_pendingFormat ?? throw new InvalidOperationException("No number was requested."), _pendingYear, counter);
        NumberSequenceKey = null;
        _pendingFormat = null;
    }
}

/// <summary>A line of an invoice (PRD I2). The line total is quantity times the unit price rounded; a line may instead carry a typed total and no unit price (the way the old data has it).</summary>
public sealed class InvoiceLine : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The invoice.</summary>
    public Guid InvoiceId { get; set; }

    /// <summary>The place of the line, from 1; unique per invoice.</summary>
    public int Position { get; set; }

    /// <summary>The product, or null.</summary>
    public Guid? ProductId { get; set; }

    /// <summary>What is sold, in words.</summary>
    public string Narration { get; set; } = string.Empty;

    /// <summary>The quantity, up to four decimals.</summary>
    public decimal Quantity { get; set; } = 1m;

    /// <summary>The price of one unit, or null when the total was typed.</summary>
    public decimal? UnitPrice { get; set; }

    /// <summary>The tax rate.</summary>
    public Guid TaxRateId { get; set; }

    /// <summary>The rate in percent at the time the line was written: a later change of the tax rate does not change the line.</summary>
    public decimal TaxRatePercent { get; set; }

    /// <summary>The line total in the invoice currency.</summary>
    public decimal LineTotal { get; set; }

    /// <summary>When the line was added.</summary>
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>One row of the VAT summary of a confirmed invoice (PRD I3): one per rate.</summary>
public sealed class InvoiceVatRow : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The invoice.</summary>
    public Guid InvoiceId { get; set; }

    /// <summary>The rate in percent.</summary>
    public decimal RatePercent { get; set; }

    /// <summary>The base.</summary>
    public decimal Base { get; set; }

    /// <summary>The VAT.</summary>
    public decimal Vat { get; set; }

    /// <summary>Base plus VAT.</summary>
    public decimal Total { get; set; }

    /// <summary>The base in the accounting currency.</summary>
    public decimal BaseAccounting { get; set; }

    /// <summary>The VAT in the accounting currency.</summary>
    public decimal VatAccounting { get; set; }

    /// <summary>Base plus VAT in the accounting currency.</summary>
    public decimal TotalAccounting { get; set; }
}
