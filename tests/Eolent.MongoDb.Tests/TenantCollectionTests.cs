using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Eolent.Kernel.Health;
using Eolent.Kernel.Tenants;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;
using Testcontainers.MongoDb;
using Xunit;

namespace Eolent.MongoDb.Tests;

public sealed class Article : ITenantDocument
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public string Title { get; set; } = string.Empty;

    public int Views { get; set; }

    public Guid? Author { get; set; }

    public List<string> Tags { get; set; } = [];
}

public sealed class Elsewhere : ITenantDocument
{
    public Guid Id { get; set; }

    [BsonElement("owner")]
    public Guid TenantId { get; set; }
}

// The one server of the tests that need it; each test takes a collection of its own.
public sealed class MongoFixture : IAsyncLifetime
{
    private readonly MongoDbContainer _container = new MongoDbBuilder("mongo:8.0").Build();
    private ServiceProvider? _services;

    public string ConnectionString => _container.GetConnectionString();

    public IServiceProvider Services => _services!;

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        var services = new ServiceCollection();
        services.AddSingleton<ITenantContext, AmbientTenantContext>();
        services.AddLogging();
        services.AddEolentMongoDb(new MongoDbOptions { ConnectionString = ConnectionString, Database = "content" });
        _services = services.BuildServiceProvider(validateScopes: true);
    }

    public async Task DisposeAsync()
    {
        if (_services is not null)
        {
            await _services.DisposeAsync();
        }

        await _container.DisposeAsync();
    }
}

[Trait("Category", "Database")]
public sealed class TenantCollectionTests(MongoFixture mongo) : IClassFixture<MongoFixture>
{
    private static readonly Guid TenantA = Guid.Parse("018f0000-0000-7000-8000-00000000000a");
    private static readonly Guid TenantB = Guid.Parse("018f0000-0000-7000-8000-00000000000b");

    private static FilterDefinitionBuilder<Article> Filter => Builders<Article>.Filter;

    private static UpdateDefinitionBuilder<Article> Update => Builders<Article>.Update;

    [Fact]
    public async Task The_test_kit_passes_for_a_tenant_collection()
        => await TenantIsolationCheck.RunAsync(mongo.Services, Name(), () => new Article { Title = "kit" });

    [Fact]
    public async Task Another_tenant_reads_changes_and_deletes_nothing()
    {
        await using var scope = mongo.Services.CreateAsyncScope();
        var articles = Collection(scope, Name());
        var author = Guid.CreateVersion7();
        var first = new Article { Title = "first", Views = 1, Author = author, Tags = ["a"] };
        var second = new Article { Title = "second", Views = 2, Tags = ["a", "b"] };
        using (AmbientTenantContext.Use(TenantA))
        {
            await articles.InsertManyAsync([first, second]);
        }

        Assert.Equal(TenantA, first.TenantId);
        Assert.NotEqual(Guid.Empty, first.Id);

        using (AmbientTenantContext.Use(TenantB))
        {
            var every = new[]
            {
                Filter.Empty,
                Filter.Eq(a => a.Id, first.Id),
                Filter.Or(Filter.Eq(a => a.TenantId, TenantA), Filter.Eq(a => a.Title, "first")),
                Filter.Where(a => a.Views > 0),
                new BsonDocument("$nor", new BsonArray { new BsonDocument("title", "none") }),
            };
            foreach (var filter in every)
            {
                Assert.Empty(await articles.FindAsync(filter));
                Assert.Equal(0, await articles.CountAsync(filter));
                Assert.Equal(0, await articles.UpdateOneAsync(filter, Update.Set(a => a.Title, "taken")));
                Assert.Equal(0, await articles.UpdateManyAsync(filter, Update.Inc(a => a.Views, 10)));
                Assert.Equal(0, await articles.DeleteManyAsync(filter));
            }

            Assert.Null(await articles.GetAsync(first.Id));
            Assert.False(await articles.DeleteAsync(first.Id));
            Assert.False(await articles.ReplaceAsync(new Article { Id = first.Id, Title = "taken" }));
            Assert.Empty(await articles.AggregateAsync<Article>(new EmptyPipelineDefinition<Article>().Match(Filter.Eq(a => a.TenantId, TenantA))));
            // A document that says it is A's is not taken over, and one with A's id cannot be inserted beside it.
            await Assert.ThrowsAsync<TenantCollectionRefusedException>(() => articles.InsertAsync(new Article { TenantId = TenantA }));
            await Assert.ThrowsAsync<TenantCollectionRefusedException>(() => articles.ReplaceAsync(first));
            await Assert.ThrowsAsync<MongoWriteException>(() => articles.InsertAsync(new Article { Id = first.Id }));
        }

        using (AmbientTenantContext.Use(TenantA))
        {
            var all = await articles.FindAsync(sort: Builders<Article>.Sort.Ascending(a => a.Views));
            Assert.Equal(["first", "second"], all.Select(a => a.Title));
            Assert.Equal([1, 2], all.Select(a => a.Views));
            Assert.Equal(author, all[0].Author);
            Assert.Equal(first.Id, Assert.Single(await articles.FindAsync(Filter.Eq(a => a.Author, author))).Id);
        }
    }

    [Fact]
    public async Task A_tenant_works_with_its_own_documents()
    {
        await using var scope = mongo.Services.CreateAsyncScope();
        var articles = Collection(scope, Name());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var article = new Article { Title = "one", Tags = ["x", "y"] };
        await articles.InsertAsync(article);
        await articles.InsertAsync(new Article { Title = "two", Tags = ["x"] });

        Assert.Equal(1, await articles.UpdateOneAsync(Filter.Eq(a => a.Id, article.Id), Update.Set(a => a.Views, 5)));
        article.Views = 5;
        article.Title = "changed";
        Assert.True(await articles.ReplaceAsync(article));
        Assert.Equal("changed", (await articles.GetAsync(article.Id))!.Title);
        Assert.Equal("two", Assert.Single(await articles.FindAsync(sort: Builders<Article>.Sort.Ascending(a => a.Title), skip: 1, limit: 1)).Title);
        Assert.Empty(await articles.FindAsync(limit: 0));
        var tags = await articles.AggregateAsync(new EmptyPipelineDefinition<Article>().Unwind<Article, Article, BsonDocument>(a => a.Tags).Group(new BsonDocument { { "_id", "$Tags" }, { "n", new BsonDocument("$sum", 1) } }).Sort(new BsonDocument("_id", 1)));
        Assert.Equal([2, 1], tags.Select(t => t["n"].ToInt32()));
        Assert.True(await articles.DeleteAsync(article.Id));
        Assert.Equal(1, await articles.DeleteManyAsync(Filter.Empty));
    }

    [Fact]
    public async Task A_refused_call_changes_nothing()
    {
        await using var scope = mongo.Services.CreateAsyncScope();
        var name = Name();
        var articles = Collection(scope, name);
        using var tenant = AmbientTenantContext.Use(TenantA);
        await articles.InsertAsync(new Article { Title = "kept" });

        await Assert.ThrowsAsync<TenantCollectionRefusedException>(() => articles.UpdateManyAsync(Filter.Empty, Update.Set(a => a.TenantId, TenantB)));
        await Assert.ThrowsAsync<TenantCollectionRefusedException>(() => articles.UpdateManyAsync(Filter.Empty, Update.Rename("Title", "tenantId")));
        await Assert.ThrowsAsync<TenantCollectionRefusedException>(() => articles.UpdateManyAsync(Filter.Empty, Update.Unset(a => a.TenantId)));
        await Assert.ThrowsAsync<TenantCollectionRefusedException>(() => articles.UpdateManyAsync(Filter.Empty, Builders<Article>.Update.Pipeline(new EmptyPipelineDefinition<Article>().AppendStage<Article, Article, Article>("{ $set: { Title: 'x' } }"))));
        await Assert.ThrowsAsync<TenantCollectionRefusedException>(() => articles.FindAsync("""{ "$where": "true" }"""));
        await Assert.ThrowsAsync<TenantCollectionRefusedException>(() => articles.DeleteManyAsync("""{ "$where": "true" }"""));
        await Assert.ThrowsAsync<TenantCollectionRefusedException>(() => articles.AggregateAsync(new EmptyPipelineDefinition<Article>().AppendStage<Article, Article, BsonDocument>("""{ "$unionWith": "other" }""")));
        await Assert.ThrowsAsync<TenantCollectionRefusedException>(() => articles.AggregateAsync(new EmptyPipelineDefinition<Article>().AppendStage<Article, Article, BsonDocument>($$"""{ "$out": "{{name}}_copy" }""")));

        var kept = Assert.Single(await articles.FindAsync());
        Assert.Equal(("kept", TenantA), (kept.Title, kept.TenantId));
    }

    [Fact]
    public async Task Without_a_tenant_every_call_fails()
    {
        await using var scope = mongo.Services.CreateAsyncScope();
        var articles = Collection(scope, Name());
        using var none = AmbientTenantContext.Use(null);
        var calls = new Func<Task>[]
        {
            () => articles.InsertAsync(new Article()),
            () => articles.InsertManyAsync([new Article()]),
            () => articles.GetAsync(Guid.CreateVersion7()),
            () => articles.FindAsync(),
            () => articles.CountAsync(),
            () => articles.ReplaceAsync(new Article { Id = Guid.CreateVersion7() }),
            () => articles.UpdateOneAsync(Filter.Empty, Update.Set(a => a.Views, 1)),
            () => articles.UpdateManyAsync(Filter.Empty, Update.Set(a => a.Views, 1)),
            () => articles.DeleteAsync(Guid.CreateVersion7()),
            () => articles.DeleteManyAsync(Filter.Empty),
            () => articles.AggregateAsync(new EmptyPipelineDefinition<Article>()),
            () => articles.CreateIndexAsync(Builders<Article>.IndexKeys.Ascending(a => a.Title)),
        };
        foreach (var call in calls)
        {
            await Assert.ThrowsAsync<TenantRequiredException>(call);
        }
    }

    [Fact]
    public async Task A_unique_index_is_unique_within_a_tenant()
    {
        await using var scope = mongo.Services.CreateAsyncScope();
        var articles = Collection(scope, Name());
        using (AmbientTenantContext.Use(TenantA))
        {
            await articles.CreateIndexAsync(Builders<Article>.IndexKeys.Ascending(a => a.Title), unique: true);
            await articles.InsertAsync(new Article { Title = "same" });
            await Assert.ThrowsAsync<MongoWriteException>(() => articles.InsertAsync(new Article { Title = "same" }));
        }

        using (AmbientTenantContext.Use(TenantB))
        {
            await articles.InsertAsync(new Article { Title = "same" });
        }
    }

    [Fact]
    public async Task The_stored_document_has_the_tenant_in_the_field_tenantId()
    {
        var name = Name();
        await using var scope = mongo.Services.CreateAsyncScope();
        var article = new Article { Title = "stored" };
        using (AmbientTenantContext.Use(TenantA))
        {
            await Collection(scope, name).InsertAsync(article);
        }

        using var client = new MongoClient(mongo.ConnectionString);
        var stored = await client.GetDatabase("content").GetCollection<BsonDocument>(name).Find(new BsonDocument()).SingleAsync();
        Assert.Equal(BsonBinarySubType.UuidStandard, stored["tenantId"].AsBsonBinaryData.SubType);
        Assert.Equal(TenantA, stored["tenantId"].AsGuid);
        Assert.Equal(article.Id, stored["_id"].AsGuid);
        Assert.False(stored.Contains("TenantId"));
    }

    [Fact]
    public async Task A_type_that_stores_the_tenant_elsewhere_has_no_collection()
    {
        await using var scope = mongo.Services.CreateAsyncScope();
        var collections = scope.ServiceProvider.GetRequiredService<ITenantCollections>();
        Assert.Throws<InvalidOperationException>(() => collections.Collection<Elsewhere>(Name()));
    }

    [Fact]
    public async Task A_running_server_is_ready()
    {
        await using var scope = mongo.Services.CreateAsyncScope();
        Assert.Null(await Assert.Single(scope.ServiceProvider.GetServices<IReadinessCheck>()).CheckAsync(default));
    }

    private static ITenantCollection<Article> Collection(AsyncServiceScope scope, string name)
        => scope.ServiceProvider.GetRequiredService<ITenantCollections>().Collection<Article>(name);

    private static string Name() => "tests_" + Guid.NewGuid().ToString("N");
}
