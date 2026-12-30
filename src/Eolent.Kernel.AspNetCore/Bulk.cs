using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Kernel.AspNetCore;

/// <summary>
/// What a module says about deleting, changing and restoring several records of one entity in one request (hub ADR 0051, spec/many-rows.md). Each delegate is the ordinary use case for one record, with its own
/// commit; the kernel runs them all or none.
/// </summary>
public sealed class BulkActions
{
    /// <summary>The manifest name of the module (<c>shop</c>).</summary>
    public required string Module { get; init; }

    /// <summary>The manifest entity (<c>Order</c>).</summary>
    public required string Entity { get; init; }

    /// <summary>The path of the collection (<c>/api/v1/orders</c>).</summary>
    public required string CollectionPath { get; init; }

    /// <summary>What the operation ids start with (<c>shopOrders</c>): <c>DeleteMany</c>, <c>ChangeMany</c> and <c>RestoreMany</c> follow.</summary>
    public required string OperationPrefix { get; init; }

    /// <summary><c>delete-many</c>; null for an entity without a delete.</summary>
    public BulkDelete? Delete { get; init; }

    /// <summary><c>change-many</c>; null for an entity without an update.</summary>
    public BulkChange? Change { get; init; }

    /// <summary><c>restore-many</c>; null for an entity without soft delete.</summary>
    public BulkRestore? Restore { get; init; }
}

/// <summary>The delete of one record.</summary>
public sealed class BulkDelete
{
    /// <summary>The permission of the delete of one record (<c>Shop.Orders.Delete</c>).</summary>
    public required string Permission { get; init; }

    /// <summary>The permission of many (<c>Shop.Orders.DeleteMany</c>): the caller needs both.</summary>
    public required string ManyPermission { get; init; }

    /// <summary>
    /// Deletes the record with the id and commits: <c>404</c> when the caller cannot see it, then <c>412</c> (<c>EolentPreconditions.CheckVersion</c>) when its version is not the one given, then the rules.
    /// Returns the version the deleted record has now, or null when it was removed for good.
    /// </summary>
    public required Func<IServiceProvider, string, string, CancellationToken, Task<string?>> Run { get; init; }
}

/// <summary>The change of one record.</summary>
public sealed class BulkChange
{
    /// <summary>The permission of the update of one record (<c>Shop.Orders.Update</c>).</summary>
    public required string Permission { get; init; }

    /// <summary>The permission of many (<c>Shop.Orders.ChangeMany</c>): the caller needs both.</summary>
    public required string ManyPermission { get; init; }

    /// <summary>The body of the update request: <c>set</c> may carry its properties, except <see cref="Excluded"/>.</summary>
    public required Type Request { get; init; }

    /// <summary>The properties of the update request that <c>set</c> may not carry: unique keys, secrets and lines.</summary>
    public IReadOnlyList<string> Excluded { get; init; } = [];

    /// <summary>
    /// Applies <c>set</c>, a JSON Merge Patch with listed properties only, to the record with the id and commits, checking as <see cref="BulkDelete.Run"/> does. Returns the version the record has now.
    /// </summary>
    public required Func<IServiceProvider, string, string, JsonElement, CancellationToken, Task<string>> Run { get; init; }
}

/// <summary>The restore of one deleted record.</summary>
public sealed class BulkRestore
{
    /// <summary>The permission of the restore of one record (<c>Shop.Orders.Restore</c>).</summary>
    public required string Permission { get; init; }

    /// <summary>The permission of many deletions (<c>Shop.Orders.DeleteMany</c>): the caller needs both.</summary>
    public required string ManyPermission { get; init; }

    /// <summary>Restores the deleted record with the id and commits, checking as <see cref="BulkDelete.Run"/> does. Returns the version the record has now.</summary>
    public required Func<IServiceProvider, string, string, CancellationToken, Task<string>> Run { get; init; }
}

/// <summary>A record of a request or an answer of many rows.</summary>
/// <param name="Id">The id of the record.</param>
/// <param name="Version">The version the person saw, or the one the record has now; none for a record removed for good.</param>
public sealed record BulkItem(
    string Id,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Version);

/// <summary>What is wrong with one record.</summary>
/// <param name="Row">The position in <c>items</c>, from 1.</param>
/// <param name="Id">The id of the record.</param>
/// <param name="Code">The code that the operation for one record would report.</param>
/// <param name="Field">The property of <c>set</c>; null when the error is of the record as a whole.</param>
/// <param name="Detail">A message in the language of the request.</param>
public sealed record BulkRowError(
    int Row,
    string Id,
    string Code,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Field = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Detail = null)
{
    [JsonIgnore]
    internal IReadOnlyDictionary<string, object?>? Arguments { get; init; }
}

/// <summary>The answer of many rows: every record done, or none and every wrong one.</summary>
/// <param name="Changed">The records done: all, or 0 when <paramref name="Errors"/> is not empty.</param>
/// <param name="Items">The records in the order of the request; empty when there are errors.</param>
/// <param name="Errors">Every wrong record.</param>
/// <param name="ErrorsTruncated">True when <paramref name="Errors"/> was cut.</param>
public sealed record BulkResponse(
    int Changed,
    IReadOnlyList<BulkItem> Items,
    IReadOnlyList<BulkRowError> Errors,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ErrorsTruncated = false);
