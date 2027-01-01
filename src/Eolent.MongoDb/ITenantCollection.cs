using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using MongoDB.Driver;

namespace Eolent.MongoDb;

/// <summary>The tenant collections of the application's database: the one way a module reaches MongoDB (spec/mongodb.md section 2).</summary>
public interface ITenantCollections
{
    /// <summary>The collection <paramref name="name"/> (begin it with the module's name and an underscore) holding documents of <typeparamref name="TDocument"/>.</summary>
    ITenantCollection<TDocument> Collection<TDocument>(string name)
        where TDocument : class, ITenantDocument;
}

/// <summary>
/// A collection in which every call is limited to the current tenant. Filters, updates and pipelines are written with the driver's builders (<c>Builders&lt;T&gt;</c>);
/// the condition on the tenant is added here. Without a tenant every call throws <see cref="Eolent.Kernel.Tenants.TenantRequiredException"/>; a call that could reach
/// outside the tenant throws <see cref="TenantCollectionRefusedException"/>. It writes no audit entries, has no soft delete and publishes no events.
/// </summary>
/// <typeparam name="TDocument">The document.</typeparam>
[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "It is a collection of MongoDB; the contract calls it the tenant collection.")]
public interface ITenantCollection<TDocument>
    where TDocument : class, ITenantDocument
{
    /// <summary>Inserts a document: sets its tenant and, when it is empty, its id.</summary>
    Task InsertAsync(TDocument document, CancellationToken cancellationToken = default);

    /// <summary>Inserts documents. All are checked before the first is written.</summary>
    Task InsertManyAsync(IEnumerable<TDocument> documents, CancellationToken cancellationToken = default);

    /// <summary>The document with the id, or null.</summary>
    Task<TDocument?> GetAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>The documents that match, all of them when <paramref name="limit"/> is null.</summary>
    Task<IReadOnlyList<TDocument>> FindAsync(FilterDefinition<TDocument>? filter = null, SortDefinition<TDocument>? sort = null, int? skip = null, int? limit = null, CancellationToken cancellationToken = default);

    /// <summary>How many documents match.</summary>
    Task<long> CountAsync(FilterDefinition<TDocument>? filter = null, CancellationToken cancellationToken = default);

    /// <summary>Replaces the document with the same id. False when the tenant has no such document.</summary>
    Task<bool> ReplaceAsync(TDocument document, CancellationToken cancellationToken = default);

    /// <summary>Updates the first document that matches. The number matched.</summary>
    Task<long> UpdateOneAsync(FilterDefinition<TDocument> filter, UpdateDefinition<TDocument> update, CancellationToken cancellationToken = default);

    /// <summary>Updates every document that matches. The number matched.</summary>
    Task<long> UpdateManyAsync(FilterDefinition<TDocument> filter, UpdateDefinition<TDocument> update, CancellationToken cancellationToken = default);

    /// <summary>Deletes the document with the id. False when the tenant has no such document.</summary>
    Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Deletes every document that matches. The number deleted.</summary>
    Task<long> DeleteManyAsync(FilterDefinition<TDocument> filter, CancellationToken cancellationToken = default);

    /// <summary>Runs a pipeline over the tenant's documents. Only the stages of spec/mongodb.md section 2 are allowed.</summary>
    Task<IReadOnlyList<TResult>> AggregateAsync<TResult>(PipelineDefinition<TDocument, TResult> pipeline, CancellationToken cancellationToken = default);

    /// <summary>Creates an index with <c>tenantId</c> as its first key, so a unique index is unique within a tenant.</summary>
    Task CreateIndexAsync(IndexKeysDefinition<TDocument> keys, bool unique = false, string? name = null, CancellationToken cancellationToken = default);
}
