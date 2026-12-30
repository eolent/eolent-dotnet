using System;
using System.Collections.Generic;

namespace Eolent.Kernel.Load;

/// <summary>What a run did. It holds legacy identifiers, which can be personal data: it is not for a log.</summary>
public sealed class LoadResult
{
    /// <summary>When the snapshot of the old system was taken.</summary>
    public required DateTimeOffset ReadAt { get; init; }

    /// <summary>Whether the user of the old database can write it; a read-only user is recommended.</summary>
    public required bool SourceUserCanWrite { get; init; }

    /// <summary>The counts of each entry, in the order in which they were loaded.</summary>
    public required IReadOnlyList<LoadEntryResult> Entries { get; init; }

    /// <summary>The rows that were not written.</summary>
    public required IReadOnlyList<LoadRejection> Rejected { get; init; }

    /// <summary>The rows that changed since they were loaded and whose record the ordinary create cannot update.</summary>
    public required IReadOnlyList<LoadListed> NotUpdatable { get; init; }
}

/// <summary>The counts of one entry. <see cref="Read"/> is the sum of the others.</summary>
public sealed class LoadEntryResult
{
    /// <summary>The entity, <c>Module.Entity</c>.</summary>
    public required string Entity { get; init; }

    /// <summary>The name of the entry in legacy identifiers.</summary>
    public required string Table { get; init; }

    /// <summary>The rows read.</summary>
    public int Read { get; internal set; }

    /// <summary>The records written.</summary>
    public int Created { get; internal set; }

    /// <summary>The rows that an earlier run loaded and that have not changed.</summary>
    public int Unchanged { get; internal set; }

    /// <summary>The rows that changed since they were loaded; their records are kept.</summary>
    public int Kept { get; internal set; }

    /// <summary>The rows that were not written.</summary>
    public int Rejected { get; internal set; }

    /// <summary>The rows that the conditions of the entry leave out.</summary>
    public int LeftOut { get; internal set; }
}

/// <summary>One row that was not written.</summary>
/// <param name="Entity">The entity.</param>
/// <param name="LegacyId">The old row; null when it has no usable key.</param>
/// <param name="Field">The field, when the reason is of one.</param>
/// <param name="Code">The reason, as a create would report it.</param>
public sealed record LoadRejection(string Entity, string? LegacyId, string? Field, string Code)
{
    /// <summary>Without the legacy identifier, which can be personal data.</summary>
    public override string ToString() => $"{Entity} {Field} {Code}";
}

/// <summary>An old row the run lists.</summary>
/// <param name="Entity">The entity.</param>
/// <param name="LegacyId">The old row.</param>
public sealed record LoadListed(string Entity, string LegacyId)
{
    /// <summary>Without the legacy identifier, which can be personal data.</summary>
    public override string ToString() => Entity;
}
