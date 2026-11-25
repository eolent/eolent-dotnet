using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Persistence;
using Eolent.Parties.Contracts;
using Eolent.Parties.Domain;

namespace Eolent.Parties.Application;

/// <summary>Persistence of the legacy identifiers.</summary>
public interface ILegacyStore
{
    /// <summary>The id of the record of this type that has this legacy identifier, or null.</summary>
    Task<Guid?> FindAsync(string entityType, string legacyId, CancellationToken cancellationToken);

    /// <summary>The legacy identifier a record has now: null for none, <see cref="RecordMissing"/> when the record does not exist.</summary>
    Task<string?> GetAsync(string entityType, Guid id, CancellationToken cancellationToken);

    /// <summary>Sets the legacy identifier of an existing record; the unit of work saves it.</summary>
    Task SetAsync(string entityType, Guid id, string legacyId, CancellationToken cancellationToken);

    /// <summary>The value <see cref="GetAsync"/> returns for a record that does not exist.</summary>
    public const string RecordMissing = "\u0000missing";

    /// <summary>The value <see cref="GetAsync"/> returns for a record that was erased (D3): it takes no legacy identifier any more.</summary>
    public const string RecordErased = "\u0000erased";
}

/// <summary>Lets only a host principal with <c>Parties.Migration.Resolve</c> use the migration side (PRD K3).</summary>
public interface IMigrationGuard
{
    /// <summary>Throws <c>403 Eolent.Forbidden</c> unless the caller may use the migration lookup.</summary>
    Task RequireAsync(CancellationToken cancellationToken);
}

/// <summary>The migration-only lookup and the attaching of legacy identifiers (PRD K3, G1 to G3).</summary>
public sealed class MigrationService : IPartiesMigration
{
    /// <summary>The longest legacy identifier.</summary>
    public const int MaxLength = 100;

    private readonly ILegacyStore _legacy;
    private readonly IErasureStore _erasure;
    private readonly ILegacyKeyHasher _hasher;
    private readonly IMigrationGuard _guard;
    private readonly IUnitOfWork _unit;

    /// <summary>Creates the service.</summary>
    public MigrationService(ILegacyStore legacy, IErasureStore erasure, ILegacyKeyHasher hasher, IMigrationGuard guard, IUnitOfWork unit)
    {
        ArgumentNullException.ThrowIfNull(legacy);
        ArgumentNullException.ThrowIfNull(erasure);
        ArgumentNullException.ThrowIfNull(hasher);
        ArgumentNullException.ThrowIfNull(guard);
        ArgumentNullException.ThrowIfNull(unit);
        _legacy = legacy;
        _erasure = erasure;
        _hasher = hasher;
        _guard = guard;
        _unit = unit;
    }

    /// <inheritdoc />
    public async Task<LegacyResolution> ResolveAsync(string entityType, string legacyId, CancellationToken cancellationToken)
    {
        await _guard.RequireAsync(cancellationToken).ConfigureAwait(false);
        Check(entityType, legacyId);
        if (await _legacy.FindAsync(entityType, legacyId, cancellationToken).ConfigureAwait(false) is { } id)
        {
            return new LegacyResolution(id, false);
        }

        return await _erasure.HasTombstoneAsync(entityType, _hasher.Hash(entityType, legacyId), cancellationToken).ConfigureAwait(false) ? new LegacyResolution(null, true) : LegacyResolution.NotFound;
    }

    /// <inheritdoc />
    public async Task AttachLegacyIdAsync(string entityType, Guid id, string legacyId, CancellationToken cancellationToken)
    {
        await _guard.RequireAsync(cancellationToken).ConfigureAwait(false);
        Check(entityType, legacyId);
        var current = await _legacy.GetAsync(entityType, id, cancellationToken).ConfigureAwait(false);
        if (current == ILegacyStore.RecordMissing)
        {
            throw EolentException.NotFound();
        }

        if (current == ILegacyStore.RecordErased)
        {
            throw new EolentValidationException([new ValidationItem("Parties.Legacy.RecordErased", "id")]);
        }

        if (current == legacyId)
        {
            return;
        }

        if (await _legacy.FindAsync(entityType, legacyId, cancellationToken).ConfigureAwait(false) is { } other && other != id)
        {
            throw new EolentValidationException([new ValidationItem("Parties.Legacy.InUse", "legacyId", null, new System.Collections.Generic.Dictionary<string, object?> { ["existingId"] = other })]);
        }

        if (await _erasure.HasTombstoneAsync(entityType, _hasher.Hash(entityType, legacyId), cancellationToken).ConfigureAwait(false))
        {
            throw new EolentValidationException([new ValidationItem("Parties.Legacy.Erased", "legacyId")]);
        }

        await _legacy.SetAsync(entityType, id, legacyId, cancellationToken).ConfigureAwait(false);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void Check(string entityType, string legacyId)
    {
        ArgumentNullException.ThrowIfNull(entityType);
        ArgumentNullException.ThrowIfNull(legacyId);
        if (!LegacyEntityTypes.All.Contains(entityType) || legacyId.Length is 0 or > MaxLength || string.IsNullOrWhiteSpace(legacyId) || legacyId.Any(char.IsControl))
        {
            throw new EolentValidationException([ValidationItem.Invalid("legacyId")]);
        }
    }
}
