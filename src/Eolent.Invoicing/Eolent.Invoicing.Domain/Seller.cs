using System;
using System.Collections.Generic;
using System.Linq;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Tenants;

namespace Eolent.Invoicing.Domain;

/// <summary>A selling organisation of the tenant: a Parties company plus the invoicing settings (PRD S1). A seller can issue invoices only while it is active and has an active number series.</summary>
public sealed class Seller : ITenantScoped, IVersioned
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The Parties company. No foreign key: another module owns it (ADR 0009).</summary>
    public Guid CompanyId { get; set; }

    /// <summary>The currency a new invoice starts with, ISO 4217.</summary>
    public string DefaultCurrency { get; set; } = string.Empty;

    /// <summary>The currency the accounting amounts are in, ISO 4217.</summary>
    public string AccountingCurrency { get; set; } = string.Empty;

    /// <summary>The payment term a new invoice starts with, in days.</summary>
    public int DefaultPaymentTermDays { get; set; }

    /// <summary>The print language a new invoice starts with.</summary>
    public string? DefaultPrintLanguage { get; set; }

    /// <summary>See <see cref="MasterStatuses"/>.</summary>
    public string Status { get; set; } = MasterStatuses.Active;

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

    /// <summary>The bank accounts (S2).</summary>
    public List<SellerBankAccount> BankAccounts { get; } = [];

    /// <summary>The number series, retired ones included (N1).</summary>
    public List<NumberSeries> Series { get; } = [];

    /// <summary>Whether the seller is in use.</summary>
    public bool IsActive => Status == MasterStatuses.Active;

    /// <summary>The active invoice series, or null.</summary>
    public NumberSeries? ActiveInvoiceSeries => Series.FirstOrDefault(static s => s.IsActive && s.DocumentType == DocumentTypes.Invoice);
}

/// <summary>A bank account of a seller (PRD S2).</summary>
public sealed class SellerBankAccount : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The seller.</summary>
    public Guid SellerId { get; set; }

    /// <summary>A name for the account.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The IBAN.</summary>
    public string? Iban { get; set; }

    /// <summary>The SWIFT or BIC code.</summary>
    public string? Swift { get; set; }

    /// <summary>The account number in the national form.</summary>
    public string? AccountNumber { get; set; }

    /// <summary>Whether this is the default account of the seller.</summary>
    public bool IsDefault { get; private set; }

    /// <summary><c>true</c> for the default account and null for every other: a unique index over the seller and this column allows at most one default account in both databases.</summary>
    public bool? DefaultMarker { get; private set; }

    /// <summary>When the account was added.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Sets or clears the default flag.</summary>
    public void SetDefault(bool value)
    {
        IsDefault = value;
        DefaultMarker = value ? true : null;
    }
}

/// <summary>The rule a seller's document numbers come from (PRD N1): the format and the first counter. The counters themselves live in the platform's sequence service.</summary>
public sealed class NumberSeries : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The seller.</summary>
    public Guid SellerId { get; set; }

    /// <summary>See <see cref="DocumentTypes"/>.</summary>
    public string DocumentType { get; set; } = DocumentTypes.Invoice;

    /// <summary>The format, see <see cref="NumberFormat"/>.</summary>
    public string Format { get; set; } = string.Empty;

    /// <summary>The first counter of a sequence of this series (of every year, with <c>{yyyy}</c>).</summary>
    public long FirstCounter { get; set; } = 1;

    /// <summary>See <see cref="SeriesStatuses"/>.</summary>
    public string Status { get; private set; } = SeriesStatuses.Active;

    /// <summary><c>true</c> while active, null once retired: a unique index over the seller, the type and this column gives one active series per seller and type.</summary>
    public bool? ActiveMarker { get; private set; } = true;

    /// <summary>When the series was added.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Whether this is the series numbers are taken from.</summary>
    public bool IsActive => Status == SeriesStatuses.Active;

    /// <summary>Retires the series: it keeps its numbers and its counters and gives no new ones.</summary>
    public void Retire()
    {
        Status = SeriesStatuses.Retired;
        ActiveMarker = null;
    }
}

/// <summary>A tax rate (PRD T1). VAT is grouped by the percent, so two rates with the same percent give one VAT row.</summary>
public sealed class TaxRate : ITenantScoped, IVersioned
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The name, unique within the tenant.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The rate in percent, 0 to 100, up to two decimals.</summary>
    public decimal RatePercent { get; set; }

    /// <summary>The first day the rate may be used, or null.</summary>
    public DateOnly? ValidFrom { get; set; }

    /// <summary>The last day the rate may be used, or null.</summary>
    public DateOnly? ValidTo { get; set; }

    /// <summary>Whether this is the standard rate.</summary>
    public bool IsStandard { get; set; }

    /// <summary>See <see cref="MasterStatuses"/>.</summary>
    public string Status { get; set; } = MasterStatuses.Active;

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

    /// <summary>Whether the rate is in use.</summary>
    public bool IsActive => Status == MasterStatuses.Active;
}
