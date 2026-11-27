using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Billing.Domain;
using Eolent.Kernel.Events;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eolent.Kernel.Data.Contract;

/// <summary>The unit of work and the outbox over a real database provider: a change and its events are saved together and delivered after.</summary>
public abstract class OutboxContract
{
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");

    private const string Manifest = """
        { "manifestVersion": "0.2", "name": "billing", "version": "0.1.0",
          "entities": [{ "name": "Invoice" }, { "name": "Currency", "tenancy": "none" }],
          "events": [{ "name": "billing.invoice.created", "direction": "publishes", "entity": "Invoice" }] }
        """;

    /// <summary>Configures the provider for the database called <paramref name="database"/>, creating the database and its schema when needed.</summary>
    protected abstract void UseProvider(DbContextOptionsBuilder builder, string database);


    private sealed class Module : IEolentModule
    {
        public Eolent.Kernel.Manifests.ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(Manifest, "billing", options);

        public void ConfigureServices(IServiceCollection services)
        {
        }
    }

    private sealed class Recorder : IEventSubscriber
    {
        public List<EventEnvelope> Received { get; } = [];

        public int FailTimes { get; set; }

        public IReadOnlyCollection<string> EventTypes { get; } = ["billing.invoice.created"];

        public Task HandleAsync(EventEnvelope envelope, CancellationToken cancellationToken)
        {
            if (FailTimes > 0)
            {
                FailTimes--;
                throw new InvalidOperationException("subscriber failed");
            }

            Received.Add(envelope);
            return Task.CompletedTask;
        }
    }

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class Host : IDisposable
    {
        public Host(OutboxContract owner, string database)
        {
            Recorder = new Recorder();
            Clock = new Clock(new DateTimeOffset(2026, 11, 20, 9, 0, 0, TimeSpan.Zero));
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddEolent(b => b.AddModule(new Module()));
            services.AddEolentTenancy();
            services.AddSingleton<TimeProvider>(Clock);
            services.AddSingleton<IEventSubscriber>(Recorder);
            services.AddEolentData<BillingContext>((_, options) => owner.UseProvider(options, database));
            Provider = services.BuildServiceProvider(validateScopes: true);
            Dispatcher = new OutboxDispatcher(Provider.GetRequiredService<IServiceScopeFactory>(), new OutboxOptions { BaseRetryDelay = TimeSpan.FromSeconds(10) }, Clock, NullLogger<OutboxDispatcher>.Instance);
        }

        public Recorder Recorder { get; }

        public Clock Clock { get; }

        public ServiceProvider Provider { get; }

        public OutboxDispatcher Dispatcher { get; }

        public void Dispose() => Provider.Dispose();
    }

    private static async Task<Guid> CreateInvoiceAsync(Host host, string number, Guid? id = null)
    {
        using var tenant = AmbientTenantContext.Use(TenantA);
        await using var scope = host.Provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BillingContext>();
        var invoice = new Invoice { Number = number };
        if (id is { } given)
        {
            invoice.Id = given;
        }

        db.Invoices.Add(invoice);
        scope.ServiceProvider.GetRequiredService<IOutbox>().Publish("billing.invoice.created", new { invoice.Number }, invoice.Id.ToString());
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        return invoice.Id;
    }

    private static async Task<List<OutboxRow>> OutboxRowsAsync(Host host)
    {
        await using var scope = host.Provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<BillingContext>().Outbox.AsNoTracking().ToListAsync();
    }

    [Fact]
    public async Task A_commit_saves_the_change_and_its_event_with_the_tenant_of_the_request()
    {
        using var host = new Host(this, Guid.NewGuid().ToString());

        var id = await CreateInvoiceAsync(host, "A-1");

        var row = Assert.Single(await OutboxRowsAsync(host));
        Assert.Equal("billing.invoice.created", row.Type);
        Assert.Equal(TenantA, row.TenantId);
        Assert.Equal(id.ToString(), EventEnvelope.FromJson(row.Json).Subject);
        using (AmbientTenantContext.Use(TenantA))
        {
            await using var scope = host.Provider.CreateAsyncScope();
            Assert.Equal("A-1", (await scope.ServiceProvider.GetRequiredService<BillingContext>().Invoices.SingleAsync()).Number);
        }
    }

    [Fact]
    public async Task The_dispatcher_delivers_a_committed_event_once_and_marks_the_row_delivered()
    {
        using var host = new Host(this, Guid.NewGuid().ToString());
        await CreateInvoiceAsync(host, "A-1");

        var first = await host.Dispatcher.DispatchDueAsync(CancellationToken.None);
        var second = await host.Dispatcher.DispatchDueAsync(CancellationToken.None);

        Assert.Equal(1, first);
        Assert.Equal(0, second);
        Assert.Equal("A-1", Assert.Single(host.Recorder.Received).Data.GetProperty("number").GetString());
        Assert.NotNull(Assert.Single(await OutboxRowsAsync(host)).DeliveredAt);
    }

    [Fact]
    public async Task A_failed_delivery_is_retried_later_with_the_same_event_id()
    {
        using var host = new Host(this, Guid.NewGuid().ToString());
        host.Recorder.FailTimes = 1;
        await CreateInvoiceAsync(host, "A-1");

        await host.Dispatcher.DispatchDueAsync(CancellationToken.None);
        var notYet = await host.Dispatcher.DispatchDueAsync(CancellationToken.None);
        var row = Assert.Single(await OutboxRowsAsync(host));
        Assert.Equal(1, row.Attempts);
        Assert.Contains("subscriber failed", row.LastError, StringComparison.Ordinal);
        host.Clock.Advance(TimeSpan.FromSeconds(11));
        await host.Dispatcher.DispatchDueAsync(CancellationToken.None);

        Assert.Equal(0, notYet);
        Assert.Equal(row.Id, Assert.Single(host.Recorder.Received).Id);
        Assert.NotNull(Assert.Single(await OutboxRowsAsync(host)).DeliveredAt);
    }

    private static async Task<List<Guid>> SeedRowsAsync(Host host, int count)
    {
        for (var i = 0; i < count; i++)
        {
            await CreateInvoiceAsync(host, "P-" + i);
        }

        return [.. (await OutboxRowsAsync(host)).Select(static r => r.Id).Order()];
    }

    private static async Task ChangeRowAsync(Host host, Guid id, Action<OutboxRow> change)
    {
        await using var scope = host.Provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BillingContext>();
        change(await db.Outbox.SingleAsync(r => r.Id == id));
        await db.SaveChangesAsync();
    }

    private static async Task<int> PruneAsync(Host host, DateTimeOffset before, int batchSize)
    {
        await using var scope = host.Provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IOutboxStore>().PruneDeliveredAsync(before, batchSize, CancellationToken.None);
    }

    [Fact]
    public async Task Pruning_deletes_delivered_rows_past_the_limit_and_never_a_waiting_failed_dead_or_recent_one()
    {
        using var host = new Host(this, Guid.NewGuid().ToString());
        var ids = await SeedRowsAsync(host, 6);
        var now = host.Clock.GetUtcNow();
        var limit = now - TimeSpan.FromDays(7);
        await ChangeRowAsync(host, ids[0], r => r.DeliveredAt = now - TimeSpan.FromDays(8));
        await ChangeRowAsync(host, ids[1], r => r.DeliveredAt = now - TimeSpan.FromDays(30));
        await ChangeRowAsync(host, ids[2], r => r.DeliveredAt = now - TimeSpan.FromDays(6));
        // Waiting (never delivered) however old, one that failed twice and waits for its retry, and a dead one.
        await ChangeRowAsync(host, ids[3], r => r.CreatedAt = now - TimeSpan.FromDays(90));
        await ChangeRowAsync(host, ids[4], r => { r.Attempts = 2; r.LastError = "failed"; r.CreatedAt = now - TimeSpan.FromDays(90); });
        await ChangeRowAsync(host, ids[5], r => { r.Dead = true; r.Attempts = 10; r.CreatedAt = now - TimeSpan.FromDays(90); });

        var deleted = await PruneAsync(host, limit, 100);

        Assert.Equal(2, deleted);
        Assert.Equal([ids[2], ids[3], ids[4], ids[5]], (await OutboxRowsAsync(host)).Select(static r => r.Id).Order().ToList());
        Assert.Equal(0, await PruneAsync(host, limit, 100));
    }

    [Fact]
    public async Task Pruning_removes_one_batch_at_a_time_oldest_delivery_first()
    {
        using var host = new Host(this, Guid.NewGuid().ToString());
        var ids = await SeedRowsAsync(host, 5);
        var now = host.Clock.GetUtcNow();
        for (var i = 0; i < ids.Count; i++)
        {
            var age = TimeSpan.FromDays(20 - i);
            await ChangeRowAsync(host, ids[i], r => r.DeliveredAt = now - age);
        }

        var limit = now - TimeSpan.FromDays(7);

        Assert.Equal(2, await PruneAsync(host, limit, 2));
        // The two oldest deliveries went (ids[0] 20 days, ids[1] 19 days).
        Assert.Equal([ids[2], ids[3], ids[4]], (await OutboxRowsAsync(host)).Select(static r => r.Id).Order().ToList());
        Assert.Equal(2, await PruneAsync(host, limit, 2));
        Assert.Equal(1, await PruneAsync(host, limit, 2));
        Assert.Equal(0, await PruneAsync(host, limit, 2));
        Assert.Empty(await OutboxRowsAsync(host));
    }

    /// <summary>Two prunes at once over a database with real statements (the in-memory provider has no set-based delete and no isolation, so only the real providers run this).</summary>
    protected async Task TwoInstancesPruneEveryRowOnceAsync()
    {
        using var host = new Host(this, Guid.NewGuid().ToString());
        var ids = await SeedRowsAsync(host, 12);
        var now = host.Clock.GetUtcNow();
        foreach (var id in ids)
        {
            await ChangeRowAsync(host, id, r => r.DeliveredAt = now - TimeSpan.FromDays(10));
        }

        var counts = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() => PruneAsync(host, now - TimeSpan.FromDays(7), 12))));

        // Every row is deleted by exactly one statement, so the counts add up to the rows there were, however the two interleaved.
        Assert.Equal(12, counts.Sum());
        Assert.Empty(await OutboxRowsAsync(host));
    }

    [Fact]
    public async Task The_pruner_runs_over_the_real_store_until_a_short_batch_and_logs_nothing_when_there_is_nothing()
    {
        using var host = new Host(this, Guid.NewGuid().ToString());
        var ids = await SeedRowsAsync(host, 5);
        var now = host.Clock.GetUtcNow();
        foreach (var id in ids.Take(4))
        {
            await ChangeRowAsync(host, id, r => r.DeliveredAt = now - TimeSpan.FromDays(10));
        }

        var pruner = new OutboxPruner(host.Provider.GetRequiredService<IServiceScopeFactory>(), new OutboxOptions { PruneBatchSize = 3 }, host.Clock, NullLogger<OutboxPruner>.Instance);

        Assert.Equal(4, await pruner.PruneAsync(CancellationToken.None));
        Assert.Equal(ids[4], Assert.Single(await OutboxRowsAsync(host)).Id);
        Assert.Equal(0, await pruner.PruneAsync(CancellationToken.None));
    }

    /// <summary>Runs a commit that the database rejects (the same key twice) and checks that neither the change nor its event was saved. Needs a provider with transactions.</summary>
    protected async Task RejectedCommitSavesNothingAsync()
    {
        using var host = new Host(this, Guid.NewGuid().ToString());
        var id = await CreateInvoiceAsync(host, "A-1");

        var failure = await Rejects.SaveAsync(() => CreateInvoiceAsync(host, "A-2", id));

        // The failure is the database's own key violation, not a problem of the test set-up.
        Assert.NotNull(failure.InnerException);

        Assert.Single(await OutboxRowsAsync(host));
        using (AmbientTenantContext.Use(TenantA))
        {
            await using var scope = host.Provider.CreateAsyncScope();
            Assert.Equal("A-1", (await scope.ServiceProvider.GetRequiredService<BillingContext>().Invoices.SingleAsync()).Number);
        }
    }
}
