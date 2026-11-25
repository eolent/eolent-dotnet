using System;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Parties.Contracts;

/// <summary>The answer of a lookup by legacy identifier (PRD K3, G2, G3).</summary>
/// <param name="Id">The identifier in this module, or null.</param>
/// <param name="WasErased">True when a record with this legacy identifier was erased: the migration skips and reports it, and never inserts it again.</param>
public sealed record LegacyResolution(Guid? Id, bool WasErased)
{
    /// <summary>Nothing is known about the identifier.</summary>
    public static LegacyResolution NotFound { get; } = new(null, false);
}

/// <summary>
/// The migration-only side of the module (PRD K3, G1 to G3). Every call needs the host permission <c>Parties.Migration.Resolve</c>, which no tenant role can hold: only a host principal that the installation
/// grants a migration role to. It is not reachable over HTTP. Legacy identifiers are text of up to 100 characters, prefixed with the system they came from (<c>erp:1234</c>).
/// </summary>
public interface IPartiesMigration
{
    /// <summary>Finds the record that came from a legacy identifier. <paramref name="entityType"/> is <c>company</c>, <c>person</c>, <c>membership</c> or <c>relationshipName</c>.</summary>
    Task<LegacyResolution> ResolveAsync(string entityType, string legacyId, CancellationToken cancellationToken);

    /// <summary>
    /// Records the legacy identifier of a record. Refused (validation error) when the identifier belongs to another record of the same type, or when a record with this identifier was erased.
    /// Setting the identifier that the record already has changes nothing.
    /// </summary>
    Task AttachLegacyIdAsync(string entityType, Guid id, string legacyId, CancellationToken cancellationToken);
}
