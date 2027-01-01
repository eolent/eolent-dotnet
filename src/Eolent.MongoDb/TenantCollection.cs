using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Tenants;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

namespace Eolent.MongoDb;

internal sealed class TenantCollections(MongoConnection connection, ITenantContext tenant) : ITenantCollections
{
    public ITenantCollection<TDocument> Collection<TDocument>(string name)
        where TDocument : class, ITenantDocument
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        TenantSerialization.Require<TDocument>();
        return new TenantCollection<TDocument>(() => connection.Database.GetCollection<BsonDocument>(name), tenant);
    }
}

// The driver's collection is used as one of BsonDocument, so that every document and condition that is sent is one this class has looked at.
internal sealed class TenantCollection<TDocument>(Func<IMongoCollection<BsonDocument>> collection, ITenantContext tenant) : ITenantCollection<TDocument>
    where TDocument : class, ITenantDocument
{
    private static readonly IBsonSerializer<TDocument> Serializer = BsonSerializer.LookupSerializer<TDocument>();

    private static RenderArgs<TDocument> Args => new(Serializer, BsonSerializer.SerializerRegistry);

    public Task InsertAsync(TDocument document, CancellationToken cancellationToken = default)
    {
        var stored = Prepare(document, Current());
        return collection().InsertOneAsync(stored, cancellationToken: cancellationToken);
    }

    public Task InsertManyAsync(IEnumerable<TDocument> documents, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documents);
        var current = Current();
        var stored = documents.Select(d => Prepare(d, current)).ToList();
        return stored.Count == 0 ? Task.CompletedTask : collection().InsertManyAsync(stored, cancellationToken: cancellationToken);
    }

    public async Task<TDocument?> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var found = await collection().Find(ById(id)).Limit(1).ToListAsync(cancellationToken).ConfigureAwait(false);
        return found.Count == 0 ? null : Read(found[0]);
    }

    public async Task<IReadOnlyList<TDocument>> FindAsync(FilterDefinition<TDocument>? filter = null, SortDefinition<TDocument>? sort = null, int? skip = null, int? limit = null, CancellationToken cancellationToken = default)
    {
        var find = collection().Find(Scoped(filter));
        if (sort is not null)
        {
            var rendered = sort.Render(Args);
            TenantGuard.NoServerCode(rendered);
            find = find.Sort(rendered);
        }

        // The driver takes a limit of 0 as none.
        if (limit is <= 0)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(limit.Value, nameof(limit));
            return [];
        }

        var found = await find.Skip(skip).Limit(limit).ToListAsync(cancellationToken).ConfigureAwait(false);
        return found.ConvertAll(Read);
    }

    public Task<long> CountAsync(FilterDefinition<TDocument>? filter = null, CancellationToken cancellationToken = default)
        => collection().CountDocumentsAsync(Scoped(filter), cancellationToken: cancellationToken);

    public async Task<bool> ReplaceAsync(TDocument document, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.Id == Guid.Empty)
        {
            throw new ArgumentException("A replacement needs the id of the document it replaces.", nameof(document));
        }

        var stored = Prepare(document, Current());
        var result = await collection().ReplaceOneAsync(ById(document.Id), stored, cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.MatchedCount > 0;
    }

    public async Task<long> UpdateOneAsync(FilterDefinition<TDocument> filter, UpdateDefinition<TDocument> update, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var result = await collection().UpdateOneAsync(Scoped(filter), Checked(update), cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.MatchedCount;
    }

    public async Task<long> UpdateManyAsync(FilterDefinition<TDocument> filter, UpdateDefinition<TDocument> update, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var result = await collection().UpdateManyAsync(Scoped(filter), Checked(update), cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.MatchedCount;
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var result = await collection().DeleteOneAsync(ById(id), cancellationToken).ConfigureAwait(false);
        return result.DeletedCount > 0;
    }

    public async Task<long> DeleteManyAsync(FilterDefinition<TDocument> filter, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var result = await collection().DeleteManyAsync(Scoped(filter), cancellationToken).ConfigureAwait(false);
        return result.DeletedCount;
    }

    public async Task<IReadOnlyList<TResult>> AggregateAsync<TResult>(PipelineDefinition<TDocument, TResult> pipeline, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        var own = new BsonDocument("$match", new BsonDocument(TenantSerialization.TenantField, TenantValue(Current())));
        var rendered = pipeline.Render(Args);
        var stages = rendered.Documents.Select(static d => (BsonDocument)d.DeepClone()).ToList();
        TenantGuard.Pipeline(stages);
        stages.Insert(0, own);
        var cursor = await collection().AggregateAsync(new BsonDocumentStagePipelineDefinition<BsonDocument, BsonDocument>(stages), cancellationToken: cancellationToken).ConfigureAwait(false);
        var found = await cursor.ToListAsync(cancellationToken).ConfigureAwait(false);
        return found.ConvertAll(d =>
        {
            using var reader = new MongoDB.Bson.IO.BsonDocumentReader(d);
            return rendered.OutputSerializer.Deserialize(BsonDeserializationContext.CreateRoot(reader));
        });
    }

    public Task CreateIndexAsync(IndexKeysDefinition<TDocument> keys, bool unique = false, string? name = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        Current();
        var all = new BsonDocument(TenantSerialization.TenantField, 1);
        foreach (var key in keys.Render(Args).Where(static k => k.Name != TenantSerialization.TenantField))
        {
            all.Add(key);
        }

        var model = new CreateIndexModel<BsonDocument>(all, new CreateIndexOptions { Unique = unique, Name = name });
        return collection().Indexes.CreateOneAsync(model, cancellationToken: cancellationToken);
    }

    private Guid Current() => tenant.RequireTenantId();

    private static BsonBinaryData TenantValue(Guid id) => new(id, GuidRepresentation.Standard);

    // The tenant's condition and the caller's are two parts of $and, so nothing the caller writes can widen it.
    private BsonDocumentFilterDefinition<BsonDocument> Scoped(FilterDefinition<TDocument>? filter)
    {
        var own = new BsonDocument(TenantSerialization.TenantField, TenantValue(Current()));
        if (filter is null)
        {
            return new BsonDocumentFilterDefinition<BsonDocument>(own);
        }

        var theirs = filter.Render(Args);
        TenantGuard.NoServerCode(theirs);
        return new BsonDocumentFilterDefinition<BsonDocument>(new BsonDocument("$and", new BsonArray { own, theirs }));
    }

    private BsonDocumentFilterDefinition<BsonDocument> ById(Guid id)
        => new(new BsonDocument { { TenantSerialization.TenantField, TenantValue(Current()) }, { "_id", new BsonBinaryData(id, GuidRepresentation.Standard) } });

    private static BsonDocumentUpdateDefinition<BsonDocument> Checked(UpdateDefinition<TDocument> update)
    {
        ArgumentNullException.ThrowIfNull(update);
        var rendered = update.Render(Args);
        TenantGuard.Update(rendered);
        return new BsonDocumentUpdateDefinition<BsonDocument>(rendered.AsBsonDocument);
    }

    private static BsonDocument Prepare(TDocument document, Guid current)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.TenantId != Guid.Empty && document.TenantId != current)
        {
            throw new TenantCollectionRefusedException("The document belongs to another tenant.");
        }

        document.TenantId = current;
        if (document.Id == Guid.Empty)
        {
            document.Id = Guid.CreateVersion7();
        }

        var stored = document.ToBsonDocument(typeof(TDocument));
        // Whatever the class map wrote, these two are ours.
        stored[TenantSerialization.TenantField] = TenantValue(current);
        stored["_id"] = new BsonBinaryData(document.Id, GuidRepresentation.Standard);
        return stored;
    }

    private static TDocument Read(BsonDocument stored) => BsonSerializer.Deserialize<TDocument>(stored);
}
