using System;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Tenants;

namespace Eolent.Parties.Domain;

/// <summary>
/// A real human being, kept once (PRD P1). A person is not owned by a company: the same person can be linked to many companies through memberships. Tenant-scoped and versioned like a company.
/// </summary>
public sealed class Person : ITenantScoped, IVersioned
{
    /// <summary>The identifier, a UUIDv7 from <c>IIdGenerator</c>.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant the row belongs to; the data layer stamps it and never lets it change.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The first name.</summary>
    public string FirstName { get; set; } = string.Empty;

    /// <summary>The last name.</summary>
    public string LastName { get; set; } = string.Empty;

    /// <summary>A title, for example "Ing.".</summary>
    public string? Title { get; set; }

    /// <summary>The e-mail address, lower case. Unique within the tenant when given (P3).</summary>
    public string? Email { get; set; }

    /// <summary>The phone number.</summary>
    public string? Phone { get; set; }

    /// <summary>The preferred language, a BCP 47 tag.</summary>
    public string? Language { get; set; }

    /// <summary>A free note.</summary>
    public string? Note { get; set; }

    /// <summary>The normalised full name (<see cref="PartyText.NameKey"/>): what the namesake checks compare. For an erased person it holds the record's own placeholder, so it never matches another.</summary>
    [AuditIgnore]
    public string NameKey { get; set; } = string.Empty;

    /// <summary>See <see cref="PartyStatuses"/>.</summary>
    public string Status { get; set; } = PartyStatuses.Active;

    /// <summary>When the person was erased (D3), or null.</summary>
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

    /// <summary>Whether the person is erased.</summary>
    public bool IsErased => ErasedAt is not null;

    /// <summary>Whether the person is in use.</summary>
    public bool IsActive => Status == PartyStatuses.Active;
}

/// <summary>
/// Two people whom a user confirmed to be different humans although they share a name (PRD P3). A pair is stored in both directions, so no ordering of identifiers is needed (it differs between databases)
/// and a lookup by either person finds it. Written only under the permission <c>Parties.People.ConfirmDistinct</c>, and audited like any entity: the audit entry says who confirmed it and when.
/// </summary>
public sealed class PersonDistinctPair : ITenantScoped
{
    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>One person of the pair.</summary>
    public Guid PersonAId { get; set; }

    /// <summary>The other person.</summary>
    public Guid PersonBId { get; set; }

    /// <summary>The user who confirmed it (no foreign key: users belong to another module).</summary>
    public Guid ConfirmedBy { get; set; }

    /// <summary>When it was confirmed.</summary>
    public DateTimeOffset ConfirmedAt { get; set; }
}
