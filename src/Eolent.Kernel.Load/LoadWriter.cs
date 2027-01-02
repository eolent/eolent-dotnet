using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Load;

/// <summary>The record a create of a load is for.</summary>
/// <param name="Id">The derived id of the record. A create takes it from <c>IIdGenerator</c>, which answers it first inside a load, or sets it itself.</param>
/// <param name="LegacyId">The legacy identifier of the old row, for a create that stores it (ADR 0009).</param>
public sealed record LoadRecord(Guid Id, string LegacyId)
{
    private readonly List<(string Rule, string Field)> _marks = [];

    internal IReadOnlySet<string> MayMark { get; init; } = new HashSet<string>();

    internal IReadOnlySet<string> Entities { get; init; } = new HashSet<string>();

    internal IReadOnlySet<string> MayLeaveOut { get; init; } = new HashSet<string>();

    internal IReadOnlyList<(string Rule, string Field)> Marks => _marks;

    internal IReadOnlySet<string> Erased { get; init; } = new HashSet<string>();

    /// <summary>
    /// Whether the reference of <paramref name="field"/> names a record that was erased here, and was resolved to what the erasure left behind (<see cref="LoadWriter.ResolvesErased"/>, spec/load.md section 9.3).
    /// </summary>
    /// <param name="field">The field of the request.</param>
    public bool RefersToErased(string field) => Erased.Contains(field);

    /// <summary>
    /// Says that the record breaks <paramref name="rule"/> and is written all the same (spec/load.md section 5.2). Only a rule that the writer names in <see cref="LoadWriter.MayMark"/> can be passed: for any other
    /// one the row is rejected with that code.
    /// </summary>
    /// <param name="rule">The code a create would report.</param>
    /// <param name="field">The field, when the rule is of one.</param>
    public void Mark(string rule, string? field = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(rule);
        if (!MayMark.Contains(rule))
        {
            throw new LoadRowException(rule, field);
        }

        _marks.Add((rule, field ?? string.Empty));
    }

    /// <summary>
    /// Leaves the row out: nothing is written, the row is counted as left out and listed with <paramref name="code"/>, and a later run asks again (spec/load.md section 5.4). For an old row for which there is nothing to write.
    /// It does not return. Only a code that the writer names in <see cref="LoadWriter.MayLeaveOut"/>, in a create, leaves the row out: else the row is rejected with that code.
    /// </summary>
    /// <param name="code">A code of the writer's module.</param>
    [DoesNotReturn]
    public void LeaveOut(string code)
    {
        ArgumentException.ThrowIfNullOrEmpty(code);
        throw new LoadRowException(code) { LeftOut = MayLeaveOut.Contains(code) };
    }

    /// <summary>
    /// Whether the mapping of this load fills <paramref name="entity"/>. A writer asks it where what is true of its record depends on what else the old system gives: an invoice of a source without payments is not known to be
    /// unpaid.
    /// </summary>
    /// <param name="entity">The entity as a mapping names it, <c>Module.Entity</c>.</param>
    public bool Loads(string entity) => Entities.Contains(entity);

    /// <summary>Names the record by its new id only: the legacy identifier can hold personal data.</summary>
    public override string ToString() => Id.ToString();
}

/// <summary>
/// A field of a request that holds a list (a JSON array of objects, or its text) whose items are kept in another table. <c>load check</c> compares the number of items and the sum of each of <paramref name="Numbers"/> over
/// the records, with what <paramref name="Read"/> finds stored.
/// </summary>
/// <param name="Field">The field of the request (<c>lines</c>).</param>
/// <param name="Numbers">The members of an item that are added up (<c>quantity</c>).</param>
/// <param name="Read">The stored items of the records with these ids, each as the values of <paramref name="Numbers"/>. It reads and writes nothing; it runs for the tenant of the check.</param>
public sealed record LoadPart(
    string Field, IReadOnlyList<string> Numbers,
    Func<IServiceProvider, IReadOnlyList<Guid>, CancellationToken, Task<IReadOnlyDictionary<Guid, IReadOnlyList<IReadOnlyDictionary<string, decimal?>>>>> Read);

/// <summary>
/// A value of the request that the record does not hold itself, such as the address of a company, which is a record of its own. <c>load check</c> reads it for many records at once and compares it like any other value.
/// </summary>
/// <param name="Field">The field of the request (<c>addressCity</c>).</param>
/// <param name="Read">The value stored for each of the records with these ids. A record without an entry has no such value to tell and is not compared; one with an entry of null holds nothing. It reads and writes nothing; it
/// runs for the tenant of the check. The dictionary is never null. Only the first read of a field counts, and a read of a field wins over <see cref="LoadWriter.Stored"/> for it.</param>
public sealed record LoadValueRead(string Field, Func<IServiceProvider, IReadOnlyList<Guid>, CancellationToken, Task<IReadOnlyDictionary<Guid, object?>>> Read);

/// <summary>How a load writes one entity. Registered with <see cref="LoadWriterServiceCollectionExtensions.AddEolentLoadWriter"/>.</summary>
public abstract class LoadWriter
{
    private protected LoadWriter()
    {
    }

    /// <summary>The manifest name of the module (<c>sales</c>).</summary>
    public required string Module { get; init; }

    /// <summary>The manifest entity (<c>Customer</c>).</summary>
    public required string Entity { get; init; }

    /// <summary>The class of the entity in the application's data model, such as <c>typeof(Customer)</c>: the load reads the records it wrote by it.</summary>
    public required Type RecordType { get; init; }

    /// <summary>
    /// The codes of the business rules that this writer lets a load pass, marking the record (<see cref="LoadRecord.Mark"/>). Empty for an ordinary create, which refuses every row that breaks a rule. A writer that
    /// names rules is the module's loading operation: its create leaves out exactly those checks.
    /// </summary>
    public IReadOnlyList<string> MayMark { get; init; } = [];

    /// <summary>The codes of its module by which this writer's create may leave a row out (<see cref="LoadRecord.LeaveOut"/>).</summary>
    public IReadOnlyList<string> MayLeaveOut { get; init; } = [];

    /// <summary>
    /// The reference fields of an issued document that resolve to what an erasure left of the record they name (spec/load.md section 9.3): the document exists as one issued before the erasure does. Any other reference to an erased record rejects the row.
    /// </summary>
    public IReadOnlyList<string> ResolvesErased { get; init; } = [];

    /// <summary>Unique values that the module checks in its code and the application's model does not say. The unique indexes of the model need no rule here.</summary>
    public IReadOnlyList<LoadUniqueRule> Unique { get; init; } = [];

    /// <summary>
    /// How <c>load check</c> reads back a value of the request that the record does not hold in a property of the same name, by the name of the field: <c>deactivated</c> from a status, a name from the printed copy of a
    /// party. It is used where no check of the mapping names the entity (spec/load.md section 12.2); a field without a property and without an entry here is reported as not compared.
    /// </summary>
    public IReadOnlyDictionary<string, Func<object, object?>> Stored { get; init; } = new Dictionary<string, Func<object, object?>>(StringComparer.Ordinal);

    /// <summary>
    /// How the module stores a text that it does not keep as it is given, by the name of the field: a number without its punctuation, an address in lower case. <c>load check</c> applies it to the text of the old row before
    /// it compares it with the record's (spec/load.md section 12.2).
    /// </summary>
    public IReadOnlyDictionary<string, Func<string, string>> AsStored { get; init; } = new Dictionary<string, Func<string, string>>(StringComparer.Ordinal);

    /// <summary>The values of the request that are kept in other tables, such as the lines of a document, which <c>load check</c> reads back and adds up (spec/load.md section 12.2).</summary>
    public IReadOnlyList<LoadPart> Parts { get; init; } = [];

    /// <summary>The values of the request that are read from other tables, which <see cref="Stored"/> cannot do from the record alone (spec/load.md section 12.2).</summary>
    public IReadOnlyList<LoadValueRead> Reads { get; init; } = [];

    /// <summary>For a module that fills a read model from its events: builds it, after the module's entities are loaded (spec/load.md section 6).</summary>
    public Func<IServiceProvider, CancellationToken, Task>? Rebuild { get; init; }

    /// <summary>
    /// The entity's ordinary delete, used for a record whose old row is gone, only with <see cref="LoadRequest.DeleteGone"/>. Without it, or when it refuses, the record is kept and listed.
    /// </summary>
    public Func<IServiceProvider, Guid, CancellationToken, Task>? Delete { get; init; }

    internal abstract bool CanUpdate { get; }

    internal abstract Task UpdateAsync(IServiceProvider services, object request, LoadRecord record, CancellationToken cancellationToken);

    // The fields of the request, by the names they have in the API.
    internal abstract JsonTypeInfo Request { get; }

    internal abstract object Bind(JsonObject values);

    // What the writer says about a request before the create, for a plan.
    internal virtual void Look(object request)
    {
    }

    internal abstract Task<Guid> CreateAsync(IServiceProvider services, object request, LoadRecord record, CancellationToken cancellationToken);
}

/// <summary>A module without a loading operation is loaded by its ordinary create (spec/load.md section 5.4).</summary>
/// <typeparam name="TRequest">The body of the create request; a mapping names its properties.</typeparam>
public sealed class LoadWriter<TRequest> : LoadWriter
    where TRequest : class
{
    private static readonly JsonSerializerOptions Options = CreateOptions();

    /// <summary>The ordinary create use case; returns the id of the new record.</summary>
    public required Func<IServiceProvider, TRequest, LoadRecord, CancellationToken, Task<Guid>> Create { get; init; }

    /// <summary>
    /// The module's change of a loaded record, for a second run whose old row changed (spec/load.md section 9.2), and for a field of <c>later</c>. It sets the record <see cref="LoadRecord.Id"/> to what the request says,
    /// and marks like the create. Without it a changed row is listed as <c>not-updatable</c>.
    /// </summary>
    public Func<IServiceProvider, TRequest, LoadRecord, CancellationToken, Task>? Update { get; init; }

    internal override bool CanUpdate => Update is not null;

    /// <summary>The validation of the create request, when the use case does not do it itself.</summary>
    public Action<TRequest>? Validate { get; init; }

    internal override JsonTypeInfo Request => Options.GetTypeInfo(typeof(TRequest));

    internal override object Bind(JsonObject values) => values.Deserialize<TRequest>(Options)!;

    internal override void Look(object request) => Validate?.Invoke((TRequest)request);

    internal override Task UpdateAsync(IServiceProvider services, object request, LoadRecord record, CancellationToken cancellationToken)
    {
        Validate?.Invoke((TRequest)request);
        return Update!(services, (TRequest)request, record, cancellationToken);
    }

    internal override Task<Guid> CreateAsync(IServiceProvider services, object request, LoadRecord record, CancellationToken cancellationToken)
    {
        Validate?.Invoke((TRequest)request);
        return Create(services, (TRequest)request, record, cancellationToken);
    }

    private static JsonSerializerOptions CreateOptions()
    {
        // Nothing is filled in silently: an empty value for a property that cannot be empty fails the row.
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            RespectNullableAnnotations = true,
            RespectRequiredConstructorParameters = true,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        };
        options.Converters.Add(new JsonStringEnumConverter());
        options.MakeReadOnly();
        return options;
    }
}

internal sealed record LoadSeriesKey(string Entity, string Field, Func<int?, string> Key);

internal sealed record LoadTransform(string Name, Func<object?, object?> Apply);

/// <summary>Registers what a load program writes with.</summary>
public static class LoadWriterServiceCollectionExtensions
{
    /// <summary>Registers how the load writes one entity.</summary>
    public static IServiceCollection AddEolentLoadWriter(this IServiceCollection services, LoadWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        return services.AddSingleton(writer);
    }

    /// <summary>
    /// Says which gap-free series the numbers of a field belong to, for a field that a series of a mapping names (spec/load.md section 9.5). <paramref name="key"/> is given the year of the number, or null when the
    /// shape has none, and returns the key the module uses for that series. Fields that share a series give the same key.
    /// </summary>
    public static IServiceCollection AddEolentLoadSeries(this IServiceCollection services, string entity, string field, Func<int?, string> key)
    {
        ArgumentException.ThrowIfNullOrEmpty(entity);
        ArgumentException.ThrowIfNullOrEmpty(field);
        ArgumentNullException.ThrowIfNull(key);
        return services.AddSingleton(new LoadSeriesKey(entity, field, key));
    }

    /// <summary>Registers a function that a field of a mapping names with <c>transform</c>, for what no rule of the mapping says. It is given the old value, and must give the same answer for it in every run.</summary>
    public static IServiceCollection AddEolentLoadTransform(this IServiceCollection services, string name, Func<object?, object?> transform)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(transform);
        return services.AddSingleton(new LoadTransform(name, transform));
    }
}
