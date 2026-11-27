using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Localization;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eolent.Kernel.Tests;

internal sealed class JsonModule(string json) : IEolentModule, IProvidesResources
{
    public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(json, "test", options);

    /// <summary>Reads the resource files of the hub examples that the manifest lists, from the copies embedded in the tests.</summary>
    public IReadOnlyDictionary<string, ResourceFile> LoadResources(ModuleManifest manifest, ICollection<string> problems)
    {
        var files = new Dictionary<string, ResourceFile>(StringComparer.Ordinal);
        foreach (var path in manifest.Localization?.Resources ?? [])
        {
            using var stream = ResourceFile.OpenEmbedded(typeof(JsonModule).Assembly, "Resource-" + path);
            if (stream is not null)
            {
                files[path] = ResourceFile.Parse(path, stream, problems);
            }
        }

        return files;
    }

    public void ConfigureServices(IServiceCollection services)
    {
    }
}

/// <summary>A clock the tests move by hand.</summary>
internal sealed class ManualTime(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

internal sealed class InMemoryOutboxStore : IOutboxStore
{
    public sealed class Row
    {
        public required OutboxMessage Message { get; init; }

        public DateTimeOffset DueAt { get; set; }

        public bool Delivered { get; set; }

        public DateTimeOffset? DeliveredAt { get; set; }

        public bool Dead { get; set; }

        public int Attempts { get; set; }

        public string? LastError { get; set; }
    }

    public List<Row> Rows { get; } = [];

    public int FailMarkDelivered { get; set; }

    public int FailPruneAfterCalls { get; set; } = int.MaxValue;

    public void Add(IEnumerable<OutboxMessage> messages)
    {
        Rows.AddRange(messages.Select(m => new Row { Message = m, DueAt = m.CreatedAt }));
    }

    public Task<IReadOnlyList<OutboxMessage>> GetDueAsync(int batchSize, DateTimeOffset now, CancellationToken cancellationToken)
    {
        IReadOnlyList<OutboxMessage> due = [.. Rows.Where(r => !r.Delivered && !r.Dead && r.DueAt <= now).Take(batchSize).Select(r => r.Message with { Attempts = r.Attempts })];
        return Task.FromResult(due);
    }

    public Task MarkDeliveredAsync(Guid id, DateTimeOffset at, CancellationToken cancellationToken)
    {
        if (FailMarkDelivered > 0)
        {
            FailMarkDelivered--;
            throw new InvalidOperationException("store down");
        }

        var row = Rows.Single(r => r.Message.Id == id);
        row.Delivered = true;
        row.DeliveredAt = at;
        return Task.CompletedTask;
    }

    public Task<int> PruneDeliveredAsync(DateTimeOffset deliveredBefore, int batchSize, CancellationToken cancellationToken)
    {
        if (Calls >= FailPruneAfterCalls)
        {
            throw new InvalidOperationException("store down");
        }

        var doomed = Rows.Where(r => !r.Dead && r.Delivered && r.DeliveredAt < deliveredBefore).OrderBy(static r => r.DeliveredAt).Take(batchSize).ToList();
        foreach (var row in doomed)
        {
            Rows.Remove(row);
        }

        Calls++;
        return Task.FromResult(doomed.Count);
    }

    public int Calls { get; private set; }

    public Task MarkFailedAsync(Guid id, string reason, DateTimeOffset retryAt, bool dead, CancellationToken cancellationToken)
    {
        var row = Rows.Single(r => r.Message.Id == id);
        row.Attempts++;
        row.LastError = reason;
        row.DueAt = retryAt;
        row.Dead = dead;
        return Task.CompletedTask;
    }
}

/// <summary>A unit of work over lists, the way the EF unit of work of D6 will work over a database: SaveAsync is the transaction.</summary>
internal sealed class InMemoryUnitOfWork(DomainEventDispatcher domainEvents, IOutbox outbox, TimeProvider time, OutboxSignal? signal, InMemoryOutboxStore store, List<AggregateRoot> tracked)
    : UnitOfWorkBase(domainEvents, outbox, time, signal)
{
    public List<string> Saved { get; } = [];

    public bool FailOnSave { get; set; }

    protected override IEnumerable<IHasDomainEvents> TrackedAggregates() => tracked;

    protected override Task SaveAsync(IReadOnlyList<OutboxMessage> messages, CancellationToken cancellationToken)
    {
        if (FailOnSave)
        {
            throw new InvalidOperationException("database down");
        }

        Saved.Add("changes");
        store.Add(messages);
        return Task.CompletedTask;
    }
}

internal static class TestHost
{
    public static ServiceProvider Build(Action<IServiceCollection>? configure = null, params string[] manifests)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEolent(builder =>
        {
            builder.Events.SchemaBaseUri = new Uri("https://schemas.example.com/events/");
            foreach (var json in manifests)
            {
                builder.AddModule(new JsonModule(json));
            }
        });
        configure?.Invoke(services);
        return services.BuildServiceProvider(validateScopes: true);
    }

    public static ServiceProvider BuildWithPlatformModules(Action<IServiceCollection>? configure = null)
        => Build(configure, Samples.Json("tenants"), Samples.Json("identity"), Samples.Json("audit"));

    public static OutboxDispatcher Dispatcher(IServiceProvider provider, OutboxOptions options, TimeProvider time)
        => new(provider.GetRequiredService<IServiceScopeFactory>(), options, time, NullLogger<OutboxDispatcher>.Instance);
}
