using System;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Health;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Eolent.MongoDb;

/// <summary>Adds MongoDB to a host.</summary>
public static class EolentMongoDbServiceCollectionExtensions
{
    /// <summary>
    /// Adds <see cref="ITenantCollections"/> and the readiness check of the connection (spec/mongodb.md), with the settings of <paramref name="configuration"/>
    /// (<see cref="MongoDbOptions.Section"/>). The tenant context is the kernel's. The server is not contacted here: the application starts while MongoDB is down.
    /// </summary>
    public static IServiceCollection AddEolentMongoDb(this IServiceCollection services, IConfiguration configuration)
        => services.AddEolentMongoDb(MongoDbOptions.From(configuration));

    /// <summary>Adds MongoDB with <paramref name="options"/>.</summary>
    public static IServiceCollection AddEolentMongoDb(this IServiceCollection services, MongoDbOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        TenantSerialization.Register();
        var url = options.Url();
        services.TryAddSingleton(options);
        services.TryAddSingleton(_ => new MongoConnection(url, options.Database));
        services.TryAddScoped<ITenantCollections, TenantCollections>();
        services.AddSingleton<IReadinessCheck, MongoDbReadinessCheck>();
        services.AddHostedService(provider => new MongoDbTlsCheck(url, provider.GetRequiredService<IHostEnvironment>()));
        return services;
    }
}

// The one client of the application. It is not public and nothing hands it out.
internal sealed class MongoConnection(MongoUrl url, string database) : IDisposable
{
    private readonly object _gate = new();
    private MongoClient? _client;

    // Made at the first use; a failure (the DNS of a mongodb+srv address) is not kept, the next use tries again.
    public IMongoDatabase Database
    {
        get
        {
            lock (_gate)
            {
                _client ??= new MongoClient(MongoClientSettings.FromUrl(url));
                return _client.GetDatabase(database);
            }
        }
    }

    public void Dispose() => _client?.Dispose();
}

// Outside Development the connection is encrypted and the server's certificate is checked (spec/mongodb.md section 1).
internal sealed class MongoDbTlsCheck(MongoUrl url, IHostEnvironment environment) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
        => (!url.UseTls || url.AllowInsecureTls) && !environment.IsDevelopment()
            ? throw new InvalidOperationException("MongoDB without TLS, or with tlsInsecure, is for Development only: add tls=true to " + MongoDbOptions.Section + ":ConnectionString.")
            : Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

internal sealed partial class MongoDbReadinessCheck(MongoConnection connection, ILogger<MongoDbReadinessCheck> logger) : IReadinessCheck
{
    // Shorter than the time the health endpoint gives all checks, so that the answer names MongoDB.
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    public async Task<string?> CheckAsync(CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(Timeout);
        try
        {
            // The first use may wait for the DNS, so it is not waited for past the time given.
            var database = await Task.Run(() => connection.Database, limit.Token).WaitAsync(limit.Token).ConfigureAwait(false);
            await database.RunCommandAsync((Command<BsonDocument>)new BsonDocument("ping", 1), cancellationToken: limit.Token).ConfigureAwait(false);
            return null;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // The kind only: a message of the driver may name servers and users.
            Failed(logger, exception.GetType().Name);
            return ReadinessReasons.MongoDbUnreachable;
        }
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "MongoDB does not answer the readiness check ({Kind}).")]
    private static partial void Failed(ILogger logger, string kind);
}
