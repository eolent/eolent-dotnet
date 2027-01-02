using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Eolent.Kernel.Load;

/// <summary>
/// The report of a check (spec/load.md section 12.3): what was loaded, and whether the old and the new data agree. It holds personal data: keep it where only the person who runs the load can read it, and out of
/// version control.
/// </summary>
public sealed class LoadReport
{
    /// <summary>The version of the shape of the report.</summary>
    public string ReportVersion { get; init; } = "1";

    /// <summary><c>passed</c> or <c>failed</c>.</summary>
    public required string Verdict { get; init; }

    /// <summary>
    /// What the verdict rests on that the check cannot see: the new data is read in many statements, so it is one state only when nothing was written meanwhile. Every report says it.
    /// </summary>
    public string HoldsIf { get; init; } = "The new data was read in many statements: this result holds only if nobody wrote in the application while the check ran.";

    /// <summary>Always true: the report names old rows and shows values of records.</summary>
    public bool PersonalData { get; init; } = true;

    /// <summary>The tenant.</summary>
    public required Guid TenantId { get; init; }

    /// <summary>The version of the application that was loaded into.</summary>
    public required string ApplicationVersion { get; init; }

    /// <summary>The SHA-256 of the mapping file of the run.</summary>
    public required string MappingFingerprint { get; init; }

    /// <summary>The SHA-256 of the mapping file of the check, when it is another one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CheckedMappingFingerprint { get; init; }

    /// <summary>The old system, and when the run read it.</summary>
    public required LoadReportSource Source { get; init; }

    /// <summary>Whether the user of the source can write it; a load is better given one that only reads.</summary>
    public required bool SourceUserCanWrite { get; init; }

    /// <summary>The counts of each entry.</summary>
    public required IReadOnlyList<LoadReportCounts> Counts { get; init; }

    /// <summary>The checks, group by group.</summary>
    public required IReadOnlyList<LoadReportSum> Sums { get; init; }

    /// <summary>The entities that no check names: of their data only the rows and the numbers named here were compared.</summary>
    public required IReadOnlyList<LoadReportNotCompared> NotCompared { get; init; }

    /// <summary>The rows that were not loaded.</summary>
    public required IReadOnlyList<LoadReportRow> Rejected { get; init; }

    /// <summary>The records that were loaded with a mark.</summary>
    public required IReadOnlyList<LoadReportMark> Marked { get; init; }

    /// <summary>The rows that were merged into another.</summary>
    public required IReadOnlyList<LoadReportMerged> Merged { get; init; }

    /// <summary>The records that were changed both here and in the old system.</summary>
    public required IReadOnlyList<LoadReportConflict> Conflicts { get; init; }

    /// <summary>Everything else that is listed.</summary>
    public required IReadOnlyList<LoadReportListed> Listed { get; init; }

    /// <summary>The values that rules changed.</summary>
    public required IReadOnlyList<LoadChangedValue> ChangedValues { get; init; }

    /// <summary>The records of the checked entities that no load made; the checks do not count them.</summary>
    public required IReadOnlyList<LoadReportUnloaded> Unloaded { get; init; }

    /// <summary>Records side by side, old and new: for each entity the 20 with the smallest ids.</summary>
    public required IReadOnlyList<LoadReportSample> Samples { get; init; }

    /// <summary>The report as the JSON file holds it.</summary>
    public string ToJson() => JsonSerializer.Serialize(this, Options);

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>Without any value or identifier of an old record.</summary>
    public override string ToString() => $"load report: {Verdict}";
}

/// <summary>The old system of a report.</summary>
public sealed record LoadReportSource(string Name, DateTimeOffset ReadAt);

/// <summary>
/// The counts of one entry; <c>Read</c> is the sum of the counts before <c>GoneAbsent</c>. The last two count records that are still here, or that the run deleted, whose old row is gone: not there any more, or
/// there and left out by the entry.
/// </summary>
public sealed record LoadReportCounts(string Entity, string Table, int Read, int Created, int Updated, int Unchanged, int Kept, int Merged, int Rejected, int LeftOut, int Deleted, int Erased, int GoneAbsent, int GoneLeftOut);

/// <summary>
/// One group of one check. The numbers are decimals written as text; the difference is new minus old. <c>Merged</c> is the part of the difference that comes from merged rows: the old amounts of rows that have no
/// record of their own, with a minus.
/// </summary>
public sealed record LoadReportSum(string Check, string? Group, string Source, string Target, string Difference, bool Accepted, string? Reason = null, string? Expected = null, string Merged = "0");

/// <summary>The rows of a field that were not compared because the module could not tell what the record holds.</summary>
public sealed record LoadReportSkipped(string Field, int Rows);

/// <summary>
/// An entity that no check names (spec/load.md section 12.2): the fields whose sums were compared all the same, those whose values were compared record by record, and those that were not compared at all.
/// </summary>
public sealed record LoadReportNotCompared(string Entity, IReadOnlyList<string> Summed, IReadOnlyList<string> Values, IReadOnlyList<string> Uncompared)
{
    /// <summary>For each field of which the writer could not tell the value of a record, the number of rows skipped so.</summary>
    public IReadOnlyList<LoadReportSkipped> Skipped { get; init; } = [];

    // What a person is told of it.
    internal string Said
        => $"No check compares {Entity}: that its old rows have records was compared"
            + (Summed.Count == 0 ? "" : $", the sums of {string.Join(", ", Summed)}")
            + (Values.Count == 0 ? "" : $", and record by record the values of {string.Join(", ", Values)} where the old row has one")
            + (Uncompared.Count == 0 ? "." : $". Not compared: {string.Join(", ", Uncompared)}.")
            + (Skipped.Count == 0 ? "" : $" Rows skipped because the value could not be told: {string.Join(", ", Skipped.Select(static s => FormattableString.Invariant($"{s.Field} {s.Rows}")))}.");
}

/// <summary>A row that was not loaded.</summary>
public sealed record LoadReportRow(string Entity, string LegacyId, string? Field, string Code, bool Accepted, string? Reason = null);

/// <summary>A mark on a loaded record.</summary>
public sealed record LoadReportMark(string Entity, string LegacyId, Guid Id, string Field, string Code);

/// <summary>A row merged into the one that survived.</summary>
public sealed record LoadReportMerged(string Entity, string LegacyId, string Into);

/// <summary>A record changed here and in the old system.</summary>
public sealed record LoadReportConflict(string Entity, string LegacyId, bool Accepted, string? Reason = null);

/// <summary>Another thing the run or the check lists; <c>Field</c> where it is of one value, as for <c>value-differs</c>.</summary>
public sealed record LoadReportListed(string Entity, string LegacyId, string Code, [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Field = null);

/// <summary>Records of an entity that no load made.</summary>
public sealed record LoadReportUnloaded(string Entity, int Count);

/// <summary>One record side by side.</summary>
public sealed record LoadReportSample(string Entity, string LegacyId, Guid Id, IReadOnlyDictionary<string, string?> Old, IReadOnlyDictionary<string, string?> New);
