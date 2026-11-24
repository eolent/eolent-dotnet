using System;
using System.Collections.Generic;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Tenants;

namespace Eolent.Parties.Domain;

/// <summary>
/// A name for how a person relates to a company (PRD R1): owner, director, employee, contact, accountant, and whatever a tenant adds. A name that a membership uses is never removed, only deactivated.
/// </summary>
public sealed class RelationshipName : ITenantScoped, IVersioned
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The code, stable and used by other systems (up to 50 characters, lower case letters, digits and dashes).</summary>
    public string Code { get; set; } = string.Empty;

    /// <summary>Whether the name is offered for new memberships. A deactivated name stays on the memberships that use it.</summary>
    public bool IsActive { get; set; } = true;

    /// <summary>The identifier in the system the record came from (G1). Internal.</summary>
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

    /// <summary>The display names, one per language.</summary>
    public List<RelationshipNameText> Texts { get; } = [];
}

/// <summary>The display name of a relationship name in one language.</summary>
public sealed class RelationshipNameText : ITenantScoped
{
    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The relationship name.</summary>
    public Guid RelationshipNameId { get; set; }

    /// <summary>The language, a BCP 47 tag.</summary>
    public string Language { get; set; } = string.Empty;

    /// <summary>The text.</summary>
    public string Text { get; set; } = string.Empty;
}

/// <summary>
/// The link between one person and one company with a relationship name, a period and, optionally, the membership of the same company that this one reports to (PRD M1 to M7).
/// A membership ends, it is not deleted.
/// </summary>
public sealed class Membership : ITenantScoped, IVersioned
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The company.</summary>
    public Guid CompanyId { get; set; }

    /// <summary>The person.</summary>
    public Guid PersonId { get; set; }

    /// <summary>The relationship name.</summary>
    public Guid RelationshipNameId { get; set; }

    /// <summary>The position, free text.</summary>
    public string? Position { get; set; }

    /// <summary>The first day of the membership, a calendar date.</summary>
    public DateOnly ValidFrom { get; set; }

    /// <summary>The last day of the membership, or null while it goes on.</summary>
    public DateOnly? ValidTo { get; set; }

    /// <summary>The membership of the same company that this one reports to, or null for a root of the tree (M3).</summary>
    public Guid? ReportsToMembershipId { get; set; }

    /// <summary>The identifier in the system the record came from (G1). Internal.</summary>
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

    /// <summary>Whether the membership is in force on a day.</summary>
    public bool IsCurrentOn(DateOnly day) => ValidFrom <= day && (ValidTo is null || day <= ValidTo);

    /// <summary>Whether the period of this membership shares a day with the period from <paramref name="from"/> to <paramref name="to"/> (null: no end).</summary>
    public bool Overlaps(DateOnly from, DateOnly? to) => ValidFrom <= (to ?? DateOnly.MaxValue) && from <= (ValidTo ?? DateOnly.MaxValue);
}
