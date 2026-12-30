using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.RecordAccess;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.AspNetCore;

/// <summary>What a module says about the import of one of its entities (hub ADR 0041, spec/import.md). The kernel does the rest.</summary>
/// <typeparam name="TRequest">The body of the create request.</typeparam>
public sealed class ImportAction<TRequest>
    where TRequest : class
{
    /// <summary>The manifest name of the module (<c>shop</c>).</summary>
    public required string Module { get; init; }

    /// <summary>The manifest entity (<c>Order</c>).</summary>
    public required string Entity { get; init; }

    /// <summary>The path of the collection (<c>/api/v1/orders</c>).</summary>
    public required string CollectionPath { get; init; }

    /// <summary>What the operation id starts with (<c>shopOrders</c>): <c>Import</c> follows.</summary>
    public required string OperationPrefix { get; init; }

    /// <summary>The permission of the import (<c>Shop.Orders.Import</c>).</summary>
    public required string ImportPermission { get; init; }

    /// <summary>The permission of the create operation: the caller needs both.</summary>
    public required string CreatePermission { get; init; }

    /// <summary>The validation of the create request; throws <c>EolentValidationException</c>. It also runs for a row that is skipped.</summary>
    public required Action<TRequest> Validate { get; init; }

    /// <summary>The ordinary create use case, with its own commit of the unit of work; returns the id of the new record.</summary>
    public required Func<IServiceProvider, TRequest, CancellationToken, Task<object>> Create { get; init; }

    /// <summary>The unique key of the entity; null for an entity without one, which skips nothing.</summary>
    public ImportKey<TRequest>? Key { get; init; }

    /// <summary>The reference properties that a row may give by name.</summary>
    public IReadOnlyList<ImportReference> References { get; init; } = [];

    /// <summary>Properties of the create request that no read returns (secrets of the record): a row that has one is refused.</summary>
    public IReadOnlyList<string> SecretProperties { get; init; } = [];
}

/// <summary>How the key of a row is read and looked up.</summary>
/// <typeparam name="TRequest">The body of the create request.</typeparam>
public sealed class ImportKey<TRequest>
    where TRequest : class
{
    /// <summary>The property of the row that errors of the key are reported on (<c>number</c>).</summary>
    public required string Property { get; init; }

    /// <summary>The key as the create stores it, or null for a row without one. For a key that is unique within a parent, a tuple of the parent and the key.</summary>
    public required Func<TRequest, object?> Of { get; init; }

    /// <summary>
    /// The id of the record that the caller can see and that has the key of the request, compared as the database compares it, or null. Return null, not <c>Guid.Empty</c>, when there is none.
    /// </summary>
    public required Func<IServiceProvider, TRequest, CancellationToken, Task<object?>> Find { get; init; }
}

/// <summary>A reference property that a row may give as a text: <c>partnerId</c> as <c>partner</c>.</summary>
public sealed class ImportReference
{
    /// <summary>The property of the create request (<c>partnerId</c>); the text property of a row is its name without <c>Id</c>.</summary>
    public required string IdProperty { get; init; }

    /// <summary>
    /// The records the caller can see whose naming property (the linked entity's key if it has one) is one of the texts given, compared trimmed and lower-cased (<c>names.Contains(x.Name.Trim().ToLower())</c>).
    /// Called once per column with all its texts; for <see cref="SelfReference"/> once per row.
    /// </summary>
    public required Func<IServiceProvider, IReadOnlyList<string>, CancellationToken, Task<IReadOnlyList<ImportMatch>>> Find { get; init; }

    /// <summary>The reference is to the imported entity itself: it is resolved row by row, so that a row can name an earlier one.</summary>
    public bool SelfReference { get; init; }

    internal string TextProperty => IdProperty.EndsWith("Id", StringComparison.Ordinal) && IdProperty.Length > 2
        ? IdProperty[..^2]
        : throw new InvalidOperationException($"The reference property \"{IdProperty}\" does not end in Id.");
}

/// <summary>References that every module names the same way.</summary>
public static class ImportReferences
{
    /// <summary>
    /// <c>departmentId</c> of a record owned by a department, which a row may give as <c>department</c>, the name: among the departments the caller may name, as the create does (the caller's own, or all with
    /// <c>WriteAll</c> of <paramref name="entity"/>). Any other name is <c>Eolent.Validation.UnknownValue</c>, and so is every name in an application without <see cref="IDepartmentNames"/>.
    /// </summary>
    /// <param name="entity">The owned entity, <c>module.Entity</c>, as it is given to <see cref="RecordOwnership"/>.</param>
    public static ImportReference Department(string entity)
    {
        ArgumentException.ThrowIfNullOrEmpty(entity);
        return new ImportReference
        {
            IdProperty = "departmentId",
            Find = async (services, names, cancellationToken) =>
            {
                if (AmbientRecordScope.Current is not { } scope || services.GetService<IDepartmentNames>() is not { } departments)
                {
                    return [];
                }

                var found = await departments.FindActiveAsync(names, scope.WritesAll(entity) ? null : scope.DepartmentIds, cancellationToken).ConfigureAwait(false);
                return [.. found.Select(static d => new ImportMatch(d.Name, d.Id))];
            },
        };
    }
}

/// <summary>A record found by name.</summary>
/// <param name="Name">The text it was matched by, as stored.</param>
/// <param name="Id">Its id.</param>
public sealed record ImportMatch(string Name, object Id);

/// <summary>The body of an import.</summary>
/// <param name="DryRun">True checks and writes nothing.</param>
/// <param name="Rows">Objects with the properties of the create request; a reference <c>xId</c> may be given as the text <c>x</c>.</param>
public sealed record ImportRequest(bool DryRun, IReadOnlyList<IReadOnlyDictionary<string, JsonElement>> Rows);

/// <summary>What is wrong with one row.</summary>
/// <param name="Row">The position of the row, from 1.</param>
/// <param name="Field">The property of the row; null when the error is of the row as a whole.</param>
/// <param name="Code">The code that a create of the row would report.</param>
/// <param name="Detail">A message in the language of the request.</param>
public sealed record ImportRowError(
    int Row,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Field,
    string Code,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Detail = null)
{
    [JsonIgnore]
    internal IReadOnlyDictionary<string, object?>? Arguments { get; init; }
}

/// <summary>The answer of an import.</summary>
/// <param name="DryRun">As sent.</param>
/// <param name="WouldCreate">For a check: the rows with no error that are not skipped.</param>
/// <param name="Created">For a create: the records written, 0 when there are errors.</param>
/// <param name="Skipped">The rows left out because their record is there.</param>
/// <param name="Errors">Empty when every row is right.</param>
/// <param name="ErrorsTruncated">True when <paramref name="Errors"/> was cut.</param>
public sealed record ImportResponse(
    bool DryRun,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? WouldCreate,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Created,
    int Skipped,
    IReadOnlyList<ImportRowError> Errors,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ErrorsTruncated = false);
