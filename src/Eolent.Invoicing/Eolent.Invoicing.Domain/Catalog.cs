using System;
using System.Collections.Generic;
using System.Linq;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Tenants;

namespace Eolent.Invoicing.Domain;

/// <summary>A unit of measurement (PRD U1).</summary>
public sealed class Unit : ITenantScoped, IVersioned
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The name, unique within the tenant.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>See <see cref="MasterStatuses"/>.</summary>
    public string Status { get; set; } = MasterStatuses.Active;

    /// <summary>The identifier in the old system (G1). Internal.</summary>
    [AuditIgnore]
    public string? LegacyId { get; set; }

    /// <summary>When the row was created.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>The concurrency token.</summary>
    [AuditIgnore]
    public string Version { get; set; } = string.Empty;

    /// <summary>Bookkeeping that changes with every change.</summary>
    [AuditIgnore]
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>Whether the unit is in use.</summary>
    public bool IsActive => Status == MasterStatuses.Active;
}

/// <summary>A product (PRD P1).</summary>
public sealed class Product : ITenantScoped, IVersioned
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The SKU, unique within the tenant when given.</summary>
    public string? Sku { get; set; }

    /// <summary>The unit, an active one.</summary>
    public Guid UnitId { get; set; }

    /// <summary>See <see cref="MasterStatuses"/>.</summary>
    public string Status { get; set; } = MasterStatuses.Active;

    /// <summary>The identifier in the old system (G1). Internal.</summary>
    [AuditIgnore]
    public string? LegacyId { get; set; }

    /// <summary>When the row was created.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>The concurrency token.</summary>
    [AuditIgnore]
    public string Version { get; set; } = string.Empty;

    /// <summary>Bookkeeping that changes with every change.</summary>
    [AuditIgnore]
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>Whether the product is in use.</summary>
    public bool IsActive => Status == MasterStatuses.Active;
}

/// <summary>A customer group (PRD C2): customers are priced by the price lists of their group.</summary>
public sealed class CustomerGroup : ITenantScoped, IVersioned
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The name, unique within the tenant.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>See <see cref="MasterStatuses"/>.</summary>
    public string Status { get; set; } = MasterStatuses.Active;

    /// <summary>The identifier in the old system (G1). Internal.</summary>
    [AuditIgnore]
    public string? LegacyId { get; set; }

    /// <summary>When the row was created.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>The concurrency token.</summary>
    [AuditIgnore]
    public string Version { get; set; } = string.Empty;

    /// <summary>Bookkeeping that changes with every change.</summary>
    [AuditIgnore]
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>Whether the group is in use.</summary>
    public bool IsActive => Status == MasterStatuses.Active;
}

/// <summary>What invoicing keeps about a customer (PRD C1): the group and the e-mail the invoices go to.</summary>
public sealed class CustomerSettings : ITenantScoped, IVersioned
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The Parties company that is the customer. No foreign key (ADR 0009). Unique within the tenant.</summary>
    public Guid CustomerCompanyId { get; set; }

    /// <summary>The group, or null.</summary>
    public Guid? CustomerGroupId { get; set; }

    /// <summary>The e-mail the invoices go to, up to 320 characters.</summary>
    [AuditIgnore]
    public string? InvoicingEmail { get; set; }

    /// <summary>When the row was created.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>The concurrency token.</summary>
    [AuditIgnore]
    public string Version { get; set; } = string.Empty;

    /// <summary>Bookkeeping that changes with every change.</summary>
    [AuditIgnore]
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>A price list of a customer group, valid for a period (PRD P2).</summary>
public sealed class PriceList : ITenantScoped, IVersioned
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The group the list is for.</summary>
    public Guid CustomerGroupId { get; set; }

    /// <summary>The first day the list is valid, or null for no start.</summary>
    public DateOnly? ValidFrom { get; set; }

    /// <summary>The last day the list is valid, or null for no end.</summary>
    public DateOnly? ValidTo { get; set; }

    /// <summary>See <see cref="MasterStatuses"/>.</summary>
    public string Status { get; set; } = MasterStatuses.Active;

    /// <summary>The identifier in the old system (G1). Internal.</summary>
    [AuditIgnore]
    public string? LegacyId { get; set; }

    /// <summary>When the row was created.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>The concurrency token.</summary>
    [AuditIgnore]
    public string Version { get; set; } = string.Empty;

    /// <summary>Bookkeeping that changes with every change.</summary>
    [AuditIgnore]
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>Whether the list is in use.</summary>
    public bool IsActive => Status == MasterStatuses.Active;

    /// <summary>Whether the list is valid on a day: an open end is open.</summary>
    public bool IsValidOn(DateOnly day) => (ValidFrom is null || ValidFrom <= day) && (ValidTo is null || day <= ValidTo);
}

/// <summary>The price of one unit of a product in a price list (PRD P3).</summary>
public sealed class ProductPrice : ITenantScoped, IVersioned
{
    /// <summary>The key a price without a currency has: any currency. A column key keeps one price per product, list and currency on both databases.</summary>
    public const string AnyCurrency = "*";

    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The price list.</summary>
    public Guid PriceListId { get; set; }

    /// <summary>The product.</summary>
    public Guid ProductId { get; set; }

    /// <summary>The currency the price is in; null for any currency.</summary>
    public string? Currency { get; private set; }

    /// <summary>The currency, or <see cref="AnyCurrency"/>: what the unique index is built on.</summary>
    public string CurrencyKey { get; private set; } = AnyCurrency;

    /// <summary>The price of one unit, not negative.</summary>
    public decimal UnitPrice { get; set; }

    /// <summary>The identifier in the old system (G1). Internal.</summary>
    [AuditIgnore]
    public string? LegacyId { get; set; }

    /// <summary>When the row was created.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>The concurrency token.</summary>
    [AuditIgnore]
    public string Version { get; set; } = string.Empty;

    /// <summary>Bookkeeping that changes with every change.</summary>
    [AuditIgnore]
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>Sets the currency of the price (null for any currency) and the key built from it.</summary>
    public void SetCurrency(string? currency)
    {
        Currency = currency;
        CurrencyKey = currency ?? AnyCurrency;
    }
}

/// <summary>A price found for a product on an invoice (PRD P4, P5).</summary>
/// <param name="PriceId">The price.</param>
/// <param name="PriceListId">The price list it comes from.</param>
/// <param name="UnitPrice">The price of one unit.</param>
public sealed record ResolvedPrice(Guid PriceId, Guid PriceListId, decimal UnitPrice);

/// <summary>The price resolution of PRD P4: pure, so every tie-break is a test.</summary>
public static class PriceResolver
{
    /// <summary>
    /// The price that applies to a product for a customer group on a day in a currency, or null. Only prices of active price lists of the group that are valid on the day count, and a price with a currency counts
    /// only for that currency. A price whose currency equals the invoice's wins over a price for any currency; then the list with the latest valid-from (an open start is the oldest); then the price created last (by creation time, then by id).
    /// </summary>
    public static ResolvedPrice? Resolve(IEnumerable<(ProductPrice Price, PriceList List)> candidates, Guid groupId, DateOnly day, string currency)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(currency);
        var best = candidates
            .Where(c => c.List.IsActive && c.List.CustomerGroupId == groupId && c.List.IsValidOn(day) && (c.Price.Currency is null || c.Price.Currency == currency))
            .OrderByDescending(static c => c.Price.Currency is null ? 0 : 1)
            .ThenByDescending(static c => c.List.ValidFrom ?? DateOnly.MinValue)
            .ThenByDescending(static c => c.Price.CreatedAt)
            .ThenByDescending(static c => c.Price.Id)
            .FirstOrDefault();
        return best.Price is null ? null : new ResolvedPrice(best.Price.Id, best.List.Id, best.Price.UnitPrice);
    }
}
