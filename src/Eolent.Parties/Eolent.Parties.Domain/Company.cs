using System;
using System.Collections.Generic;
using System.Linq;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Tenants;

namespace Eolent.Parties.Domain;

/// <summary>
/// A legal entity that can be a customer, a seller, a supplier or a partner (PRD C1). The same record type serves both kinds, so every module that points at a "customer" points at a company.
/// Tenant-scoped, so the data layer isolates its rows, and versioned, so a change made against a stale copy fails.
/// </summary>
public sealed class Company : ITenantScoped, IVersioned
{
    /// <summary>The identifier, a UUIDv7 from <c>IIdGenerator</c>.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant the row belongs to; the data layer stamps it and never lets it change.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The kind, see <see cref="CompanyKinds"/>.</summary>
    public string Kind { get; set; } = CompanyKinds.LegalEntity;

    /// <summary>The name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The company registration number, stored without spaces and separators (<see cref="PartyText.Number"/>).</summary>
    public string? RegistrationNumber { get; set; }

    /// <summary>The tax (VAT) number, stored like the registration number.</summary>
    public string? TaxNumber { get; set; }

    /// <summary>The country, ISO 3166-1 alpha-2, upper case. Required when a number is given: a number is unique per country.</summary>
    public string? Country { get; set; }

    /// <summary>The general e-mail address, lower case.</summary>
    public string? Email { get; set; }

    /// <summary>The phone number.</summary>
    public string? Phone { get; set; }

    /// <summary>The preferred language, a BCP 47 tag.</summary>
    public string? Language { get; set; }

    /// <summary>A free note.</summary>
    public string? Note { get; set; }

    /// <summary>The person who is the same human, for a company of kind <see cref="CompanyKinds.NaturalPerson"/> (C4). The link is set when people exist; always null for a legal entity.</summary>
    public Guid? PersonId { get; set; }

    /// <summary>See <see cref="PartyStatuses"/>.</summary>
    public string Status { get; set; } = PartyStatuses.Active;

    /// <summary>When the company was erased (D3), or null.</summary>
    public DateTimeOffset? ErasedAt { get; set; }

    /// <summary>The identifier in the system the record came from, prefixed with the system (G1). Internal: never in the API and never in the lookup results.</summary>
    [AuditIgnore]
    public string? LegacyId { get; set; }

    /// <summary>When the row was created.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>The concurrency token and the version the API shows; the data layer sets it on every change.</summary>
    [AuditIgnore]
    public string Version { get; set; } = string.Empty;

    /// <summary>Bookkeeping that changes with every change: kept out of the change sets of the audit entries.</summary>
    [AuditIgnore]
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>The addresses (C2).</summary>
    public List<CompanyAddress> Addresses { get; } = [];

    /// <summary>Whether the company is erased.</summary>
    public bool IsErased => ErasedAt is not null;

    /// <summary>Whether the company is in use.</summary>
    public bool IsActive => Status == PartyStatuses.Active;

    /// <summary>The address that is primary, or null when the company has none.</summary>
    public CompanyAddress? PrimaryAddress => Addresses.FirstOrDefault(static a => a.IsPrimary);
}

/// <summary>An address of a company (C2).</summary>
public sealed class CompanyAddress : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The company.</summary>
    public Guid CompanyId { get; set; }

    /// <summary>See <see cref="AddressTypes"/>.</summary>
    public string Type { get; set; } = AddressTypes.Other;

    /// <summary>The first line of the street address.</summary>
    public string Line1 { get; set; } = string.Empty;

    /// <summary>The second line.</summary>
    public string? Line2 { get; set; }

    /// <summary>The city.</summary>
    public string City { get; set; } = string.Empty;

    /// <summary>The postal code.</summary>
    public string? PostalCode { get; set; }

    /// <summary>The region.</summary>
    public string? Region { get; set; }

    /// <summary>The country, ISO 3166-1 alpha-2, upper case.</summary>
    public string Country { get; set; } = string.Empty;

    /// <summary>When the address was added: the order in which "the oldest address" is decided.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Whether this is the primary address.</summary>
    public bool IsPrimary { get; private set; }

    /// <summary>
    /// <c>true</c> for the primary address and null for every other. A unique index over the company and this column allows at most one primary address in both databases, without a filtered index
    /// (a null is never equal to another null in a unique index of PostgreSQL, and the SQL Server provider filters the nulls out).
    /// </summary>
    public bool? PrimaryMarker { get; private set; }

    /// <summary>Sets or clears the primary flag.</summary>
    public void SetPrimary(bool primary)
    {
        IsPrimary = primary;
        PrimaryMarker = primary ? true : null;
    }
}
