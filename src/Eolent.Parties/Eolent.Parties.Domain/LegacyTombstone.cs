using System;
using Eolent.Kernel.Tenants;

namespace Eolent.Parties.Domain;

/// <summary>
/// What is left of a legacy identifier when its record was erased (PRD D3, G3): a keyed hash (HMAC with an installation secret), never the identifier itself, because legacy keys are often sequential and a
/// plain hash could be reversed by trying them all. A migration checks it so that an erased record is skipped and reported, never inserted again.
/// </summary>
public sealed class LegacyTombstone : ITenantScoped
{
    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>What was erased: <c>company</c>, <c>person</c>, <c>membership</c> or <c>relationshipName</c>.</summary>
    public string EntityType { get; set; } = string.Empty;

    /// <summary>The HMAC of the legacy key.</summary>
    public string KeyHash { get; set; } = string.Empty;

    /// <summary>When the record was erased.</summary>
    public DateTimeOffset ErasedAt { get; set; }
}

/// <summary>The entity types a legacy identifier can belong to.</summary>
public static class LegacyEntityTypes
{
    /// <summary>A company.</summary>
    public const string Company = "company";

    /// <summary>A person.</summary>
    public const string Person = "person";

    /// <summary>A membership.</summary>
    public const string Membership = "membership";

    /// <summary>A relationship name.</summary>
    public const string RelationshipName = "relationshipName";

    /// <summary>All types.</summary>
    public static System.Collections.Generic.IReadOnlyList<string> All { get; } = [Company, Person, Membership, RelationshipName];
}
