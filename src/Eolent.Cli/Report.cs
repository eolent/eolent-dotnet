using System.Collections.Generic;

namespace Eolent.Cli;

/// <summary>One thing a command did, or would do with <c>--dry-run</c>.</summary>
/// <param name="Action">What it is: <c>run</c> (a command line), <c>edit</c> (a change to a file) or <c>check</c>.</param>
/// <param name="Target">The command line or the file.</param>
/// <param name="Status"><c>done</c>, <c>planned</c> (dry run), <c>skipped</c> (already so: the command is idempotent) or <c>failed</c>.</param>
/// <param name="Detail">A short explanation, for a skipped or failed step.</param>
public sealed record ReportStep(string Action, string Target, string Status, string? Detail = null);

/// <summary>What a command reports: readable as text, or as one JSON document with <c>--json</c>.</summary>
/// <param name="Command">The command line as the user wrote it, without the options.</param>
/// <param name="Ok">Whether every step succeeded.</param>
/// <param name="DryRun">Whether nothing was changed.</param>
/// <param name="Steps">The steps in order.</param>
/// <param name="Error">The reason for a failure, with what to do next.</param>
/// <param name="Next">What the user does next (a command line), when the command leaves something to do.</param>
public sealed record Report(string Command, bool Ok, bool DryRun, IReadOnlyList<ReportStep> Steps, string? Error, IReadOnlyList<string>? Next = null)
{
    /// <summary>What a command found out that a program reads by name (a deployment's <c>step</c>, <c>failureCode</c>, <c>logTail</c> and <c>address</c>); absent when there is none.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, string>? Data { get; init; }
}
