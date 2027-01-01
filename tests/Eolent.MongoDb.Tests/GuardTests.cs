using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Health;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using Xunit;

namespace Eolent.MongoDb.Tests;

public sealed class GuardTests
{
    [Theory]
    [InlineData("""{ "$set": { "tenantId": 1 } }""")]
    [InlineData("""{ "$set": { "tenantId.x": 1 } }""")]
    [InlineData("""{ "$unset": { "tenantId": "" } }""")]
    [InlineData("""{ "$rename": { "tenantId": "was" } }""")]
    [InlineData("""{ "$rename": { "title": "tenantId" } }""")]
    [InlineData("""{ "title": "a replacement" }""")]
    [InlineData("""{ }""")]
    public void An_update_that_touches_the_tenant_or_is_no_update_is_refused(string update)
        => Assert.Throws<TenantCollectionRefusedException>(() => TenantGuard.Update(BsonDocument.Parse(update)));

    [Fact]
    public void A_pipeline_update_is_refused()
        => Assert.Throws<TenantCollectionRefusedException>(() => TenantGuard.Update(new BsonArray { new BsonDocument("$set", new BsonDocument("a", 1)) }));

    [Fact]
    public void An_update_of_other_fields_passes()
        => TenantGuard.Update(BsonDocument.Parse("""{ "$set": { "title": "x", "tenantIdentity": 1 }, "$inc": { "views": 1 } }"""));

    [Theory]
    [InlineData("""{ "$lookup": { "from": "other", "localField": "a", "foreignField": "b", "as": "c" } }""")]
    [InlineData("""{ "$unionWith": "other" }""")]
    [InlineData("""{ "$out": "other" }""")]
    [InlineData("""{ "$merge": "other" }""")]
    [InlineData("""{ "$graphLookup": { } }""")]
    [InlineData("""{ "$documents": [] }""")]
    [InlineData("""{ "$geoNear": { } }""")]
    [InlineData("""{ "$facet": { "a": [ { "$unionWith": "other" } ] } }""")]
    [InlineData("""{ "$facet": { "a": [ { "$facet": { "b": [ { "$out": "other" } ] } } ] } }""")]
    [InlineData("""{ "$addFields": { "x": { "$function": { "body": "function() {}", "args": [], "lang": "js" } } } }""")]
    [InlineData("""{ "$group": { "_id": null, "x": { "$accumulator": { } } } }""")]
    [InlineData("""{ "$match": { "$or": [ { "$where": "true" } ] } }""")]
    public void A_stage_that_could_leave_the_tenant_is_refused(string stage)
        => Assert.Throws<TenantCollectionRefusedException>(() => TenantGuard.Pipeline([BsonDocument.Parse(stage)]));

    [Fact]
    public void Stages_over_the_tenants_documents_pass()
        => TenantGuard.Pipeline([BsonDocument.Parse("""{ "$match": { "a": 1 } }"""), BsonDocument.Parse("""{ "$facet": { "n": [ { "$count": "n" } ] } }""")]);

    [Theory]
    [InlineData("", "content")]
    [InlineData("mongodb://localhost", "")]
    [InlineData("nonsense://user:s3cret-word@host", "content")]
    public void A_configuration_that_is_missing_or_unreadable_does_not_start_and_does_not_quote_the_connection_string(string connectionString, string database)
    {
        var exception = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddEolentMongoDb(new MongoDbOptions { ConnectionString = connectionString, Database = database }));
        Assert.DoesNotContain("s3cret-word", exception.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("mongodb://db.example.com", false)]
    [InlineData("mongodb://db.example.com/?tls=true&tlsInsecure=true", false)]
    [InlineData("mongodb://db.example.com/?tls=true", true)]
    [InlineData("mongodb+srv://db.example.com", true)]
    public async Task Outside_development_the_connection_is_encrypted(string connectionString, bool starts)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IHostEnvironment>(new Environment { EnvironmentName = Environments.Production });
        services.AddEolentMongoDb(new MongoDbOptions { ConnectionString = connectionString, Database = "content" });
        await using var provider = services.BuildServiceProvider();
        foreach (var hosted in provider.GetServices<IHostedService>())
        {
            if (starts)
            {
                await hosted.StartAsync(CancellationToken.None);
            }
            else
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => hosted.StartAsync(CancellationToken.None));
            }
        }
    }

    [Fact]
    public async Task A_server_that_does_not_answer_makes_the_host_not_ready_and_no_more()
    {
        var log = new List<string>();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(new Collected(log)));
        services.AddEolentMongoDb(new MongoDbOptions { ConnectionString = "mongodb://user:s3cret-word@127.0.0.1:1/?serverSelectionTimeoutMS=500", Database = "content" });
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        var reason = await Assert.Single(scope.ServiceProvider.GetServices<IReadinessCheck>()).CheckAsync(CancellationToken.None);

        Assert.Equal(ReadinessReasons.MongoDbUnreachable, reason);
        Assert.Contains(ReadinessReasons.MongoDbUnreachable, ReadinessReasons.All);
        Assert.DoesNotContain(log, line => line.Contains("s3cret-word", StringComparison.Ordinal) || line.Contains("127.0.0.1", StringComparison.Ordinal));
    }

    private sealed class Environment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;

        public string ApplicationName { get; set; } = "test";

        public string ContentRootPath { get; set; } = ".";

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class Collected(List<string> lines) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (lines)
            {
                lines.Add(formatter(state, exception) + exception);
            }
        }

        public void Dispose()
        {
        }
    }
}
