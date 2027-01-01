using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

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

    /// <summary>The counts of each part of "history".</summary>
    public IReadOnlyList<LoadHistoryResult> History { get; init; } = [];

    /// <summary>The counts of each part of "files".</summary>
    public IReadOnlyList<LoadFileResult> Files { get; init; } = [];

    /// <summary>The rows that were not written.</summary>
    public required IReadOnlyList<LoadRejection> Rejected { get; init; }

    /// <summary>What the run lists of the other rows, each with its code (spec/load.md section 12.3), such as <c>not-updatable</c> or <c>unmatched-user</c>.</summary>
    public required IReadOnlyList<LoadListed> Listed { get; init; }

    /// <summary>The marks of the records this run wrote.</summary>
    public required IReadOnlyList<LoadMarked> Marked { get; init; }

    /// <summary>How many values of the records this run wrote were changed by the rules of values (spec/load.md section 12.1).</summary>
    public required IReadOnlyList<LoadChangedValue> ChangedValues { get; init; }

    /// <summary>The records deleted because their old row is gone (<see cref="LoadRequest.DeleteGone"/>).</summary>
    public required int DeletedGone { get; init; }

    /// <summary>The groups of the merge file that are not merged because some of their rows are not confirmed.</summary>
    public IReadOnlyList<LoadUnconfirmedGroup> UnconfirmedGroups { get; init; } = [];
}

/// <summary>The counts of one entry. <see cref="Read"/> is the sum of the others.</summary>
public sealed class LoadEntryResult
{
    /// <summary>The entity, <c>Module.Entity</c>.</summary>
    public required string Entity { get; init; }

    /// <summary>The name of the entry in legacy identifiers.</summary>
    public required string Table { get; init; }

    /// <summary>The rows read.</summary>
    [JsonInclude]
    public int Read { get; internal set; }

    /// <summary>The records written.</summary>
    [JsonInclude]
    public int Created { get; internal set; }

    /// <summary>The rows that an earlier run loaded and that have not changed.</summary>
    [JsonInclude]
    public int Unchanged { get; internal set; }

    /// <summary>The rows whose record a second run brought up to date.</summary>
    [JsonInclude]
    public int Updated { get; internal set; }

    /// <summary>The rows whose record is kept as it is, because a person changed it or the module has no way to change it.</summary>
    [JsonInclude]
    public int Kept { get; internal set; }

    /// <summary>The rows whose record was deleted or purged in the application; it stays so.</summary>
    [JsonInclude]
    public int Deleted { get; internal set; }

    /// <summary>The rows whose record was erased; they are never loaded again.</summary>
    [JsonInclude]
    public int Erased { get; internal set; }

    /// <summary>The rows merged into the record of another row (spec/load.md section 10).</summary>
    [JsonInclude]
    public int Merged { get; internal set; }

    /// <summary>The rows that were not written.</summary>
    [JsonInclude]
    public int Rejected { get; internal set; }

    /// <summary>The rows that the conditions of the entry leave out.</summary>
    [JsonInclude]
    public int LeftOut { get; internal set; }

    /// <summary>The records that are still here whose old row is no longer there, deleted by this run or kept. Not a part of <see cref="Read"/>.</summary>
    [JsonInclude]
    public int GoneAbsent { get; internal set; }

    /// <summary>The records that are still here whose old row is there and that the conditions of the entry leave out, deleted by this run or kept. Not a part of <see cref="Read"/>.</summary>
    [JsonInclude]
    public int GoneLeftOut { get; internal set; }
}

/// <summary>The counts of the old changes of one part of "history". <see cref="Read"/> is the sum of the others.</summary>
public sealed class LoadHistoryResult
{
    /// <summary>The entity, <c>Module.Entity</c>.</summary>
    public required string Entity { get; init; }

    /// <summary>The table of the changes.</summary>
    public required string From { get; init; }

    /// <summary>The rows read.</summary>
    [JsonInclude]
    public int Read { get; internal set; }

    /// <summary>The audit entries published.</summary>
    [JsonInclude]
    public int Written { get; internal set; }

    /// <summary>The changes that an earlier run carried.</summary>
    [JsonInclude]
    public int Unchanged { get; internal set; }

    /// <summary>The changes of a row that has no record here.</summary>
    [JsonInclude]
    public int NotLoaded { get; internal set; }

    /// <summary>The changes of a record that was deleted or purged in the application.</summary>
    [JsonInclude]
    public int Deleted { get; internal set; }

    /// <summary>The changes of an erased record; they are never carried.</summary>
    [JsonInclude]
    public int Erased { get; internal set; }

    /// <summary>The changes older than the retention period.</summary>
    [JsonInclude]
    public int Expired { get; internal set; }

    /// <summary>The changes that could not be read.</summary>
    [JsonInclude]
    public int Rejected { get; internal set; }
}

/// <summary>The counts of one part of "files". <see cref="Read"/> is the sum of the others.</summary>
public sealed class LoadFileResult
{
    /// <summary>The entity, <c>Module.Entity</c>.</summary>
    public required string Entity { get; init; }

    /// <summary>The table of the files.</summary>
    public required string From { get; init; }

    /// <summary>The rows read.</summary>
    [JsonInclude]
    public int Read { get; internal set; }

    /// <summary>The files added.</summary>
    [JsonInclude]
    public int Added { get; internal set; }

    /// <summary>The files that an earlier run added, whether or not a person has removed them since.</summary>
    [JsonInclude]
    public int Unchanged { get; internal set; }

    /// <summary>The rows with no path.</summary>
    [JsonInclude]
    public int NoFile { get; internal set; }

    /// <summary>The rows of a record that is not here.</summary>
    [JsonInclude]
    public int NotLoaded { get; internal set; }

    /// <summary>The rows of a record that was deleted or purged in the application.</summary>
    [JsonInclude]
    public int Deleted { get; internal set; }

    /// <summary>The rows of an erased record.</summary>
    [JsonInclude]
    public int Erased { get; internal set; }

    /// <summary>The files that are not in the folder.</summary>
    [JsonInclude]
    public int Missing { get; internal set; }

    /// <summary>The files that the files module does not take, and paths that leave the folder.</summary>
    [JsonInclude]
    public int Refused { get; internal set; }

    /// <summary>The rows that could not be read.</summary>
    [JsonInclude]
    public int Rejected { get; internal set; }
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
/// <param name="Entity">The entity; for an old user, the table of the old users.</param>
/// <param name="LegacyId">The old row.</param>
/// <param name="Code">Why it is listed.</param>
public sealed record LoadListed(string Entity, string LegacyId, string Code)
{
    /// <summary>For <c>kept</c>: the old row changed too.</summary>
    public bool Conflict { get; init; }

    /// <summary>Without the legacy identifier, which can be personal data.</summary>
    public override string ToString() => $"{Entity} {Code}";
}

/// <summary>A mark on a record that the run wrote.</summary>
/// <param name="Entity">The entity.</param>
/// <param name="LegacyId">The old row.</param>
/// <param name="Id">The record.</param>
/// <param name="Field">The field; empty when the mark is of the whole record.</param>
/// <param name="Code">The rule, or <c>defaulted</c>, <c>no-owner</c> or <c>unresolved</c>.</param>
public sealed record LoadMarked(string Entity, string LegacyId, Guid Id, string Field, string Code)
{
    /// <summary>Without the legacy identifier, which can be personal data.</summary>
    public override string ToString() => $"{Entity} {Id} {Field} {Code}";
}

/// <summary>Values of one field that a rule changed.</summary>
/// <param name="Entity">The entity.</param>
/// <param name="Field">The field.</param>
/// <param name="Rule"><c>trimmed</c>, <c>blank</c> (a text of white space became no value) or <c>rounded</c>.</param>
/// <param name="Count">How many values.</param>
/// <param name="Difference">For <c>rounded</c>, what rounding added in total.</param>
public sealed record LoadChangedValue(string Entity, string Field, string Rule, int Count, decimal Difference);
