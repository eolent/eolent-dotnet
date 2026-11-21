using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Audit.Api;
using Eolent.Audit.Domain;
using Eolent.Kernel.Data;
using Eolent.Kernel.Events;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Eolent.Shop.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Eolent.Audit.Tests;

public sealed class AuditModuleTests
{
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");
    private static readonly Guid Jana = Guid.Parse("11111111-0000-4000-8000-000000000001");

    private const string ShopManifest = """
        { "manifestVersion": "0.2", "name": "shop", "version": "0.1.0",
          "entities": [{ "name": "Customer" }, { "name": "Region", "tenancy": "none" }] }
        """;

    private sealed class ShopModule : IEolentModule
    {
        public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(ShopManifest, "shop", options);

        public void ConfigureServices(IServiceCollection services)
        {
        }
    }

    private sealed class TestContext(DbContextOptions<TestContext> options, ITenantContext tenant, IModuleCatalog? catalog = null, IEnumerable<IModuleModel>? models = null)
        : EolentDbContext(options, tenant, catalog, models)
    {
        public DbSet<Customer> Customers => Set<Customer>();

        public DbSet<Region> Regions => Set<Region>();
    }

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class Captured : ILoggerProvider
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Sink(this);

        public void Dispose()
        {
        }

        private sealed class Sink(Captured owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => owner.Entries.Add((logLevel, formatter(state, exception)));
        }
    }

    private sealed class Host : IDisposable
    {
        public Host()
        {
            Clock = new Clock(new DateTimeOffset(2026, 11, 21, 9, 0, 0, TimeSpan.Zero));
            Logs = new Captured();
            var database = Guid.NewGuid().ToString();
            var services = new ServiceCollection();
            services.AddLogging(b => b.AddProvider(Logs));
            services.AddEolent(b =>
            {
                b.AddModule(new AuditModule());
                b.AddModule(new ShopModule());
            });
            services.AddEolentTenancy();
            services.AddSingleton<TimeProvider>(Clock);
            services.AddEolentData<TestContext>((_, options) => options.UseInMemoryDatabase(database));
            services.AddEolentAudit();
            Provider = services.BuildServiceProvider(validateScopes: true);
            Dispatcher = new OutboxDispatcher(Provider.GetRequiredService<IServiceScopeFactory>(), new OutboxOptions { MaxAttempts = 3, BaseRetryDelay = TimeSpan.FromSeconds(10) }, Clock, Provider.GetRequiredService<ILogger<OutboxDispatcher>>());
        }

        public Clock Clock { get; }

        public Captured Logs { get; }

        public ServiceProvider Provider { get; }

        public OutboxDispatcher Dispatcher { get; }

        public void Dispose() => Provider.Dispose();

        public async Task ChangeAsync(Func<TestContext, Task> work, Guid tenant)
        {
            using var tenantScope = AmbientTenantContext.Use(tenant);
            using var eventScope = AmbientEventContext.Use(new EventContext(tenant, ActorType.User, Jana));
            await using var scope = Provider.CreateAsyncScope();
            await work(scope.ServiceProvider.GetRequiredService<TestContext>());
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        }

        public async Task<List<AuditEntry>> EntriesAsync(Guid tenant)
        {
            using var tenantScope = AmbientTenantContext.Use(tenant);
            await using var scope = Provider.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<TestContext>().Set<AuditEntry>().AsNoTracking().OrderBy(e => e.OccurredAt).ToListAsync();
        }

        public async Task<List<HostAuditEntry>> HostEntriesAsync()
        {
            await using var scope = Provider.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<TestContext>().Set<HostAuditEntry>().AsNoTracking().ToListAsync();
        }

        public async Task<List<OutboxRow>> OutboxAsync()
        {
            await using var scope = Provider.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<TestContext>().Outbox.AsNoTracking().ToListAsync();
        }
    }

    [Fact]
    public async Task A_change_ends_up_in_the_log_of_its_tenant_after_delivery_and_in_no_other()
    {
        using var host = new Host();
        Guid id = default;
        await host.ChangeAsync(
            db =>
            {
                var customer = new Customer { Name = "Jana" };
                id = customer.Id;
                db.Customers.Add(customer);
                return Task.CompletedTask;
            },
            TenantA);
        Assert.Empty(await host.EntriesAsync(TenantA));

        await host.Dispatcher.DispatchDueAsync(CancellationToken.None);

        var entry = Assert.Single(await host.EntriesAsync(TenantA));
        Assert.Equal(TenantA, entry.TenantId);
        Assert.Equal("create", entry.Kind);
        Assert.Equal("succeeded", entry.Outcome);
        Assert.Equal("user", entry.ActorType);
        Assert.Equal(Jana, entry.ActorId);
        Assert.Equal("Shop.Customer", entry.ResourceType);
        Assert.Equal(id.ToString(), entry.ResourceId);
        Assert.Matches("^[0-9a-f]{32}$", entry.TraceId);
        Assert.Equal("Jana", JsonDocument.Parse(entry.Json).RootElement.GetProperty("changes")[1].GetProperty("new").GetString());
        Assert.Empty(await host.EntriesAsync(TenantB));
        Assert.Empty(await host.HostEntriesAsync());
        Assert.All(await host.OutboxAsync(), static r => Assert.NotNull(r.DeliveredAt));
    }

    [Fact]
    public async Task A_host_entry_goes_to_the_host_store_only()
    {
        using var host = new Host();
        await host.ChangeAsync(
            db =>
            {
                db.Regions.Add(new Region { Name = "EU" });
                return Task.CompletedTask;
            },
            TenantA);

        await host.Dispatcher.DispatchDueAsync(CancellationToken.None);

        var entry = Assert.Single(await host.HostEntriesAsync());
        Assert.Equal("Shop.Region", entry.ResourceType);
        Assert.Empty(await host.EntriesAsync(TenantA));
    }

    [Fact]
    public async Task A_redelivered_event_does_not_create_a_second_entry()
    {
        using var host = new Host();
        await host.ChangeAsync(
            db =>
            {
                db.Customers.Add(new Customer { Name = "Jana" });
                return Task.CompletedTask;
            },
            TenantA);
        await host.Dispatcher.DispatchDueAsync(CancellationToken.None);
        var row = Assert.Single(await host.OutboxAsync());
        var envelope = EventEnvelope.FromJson(row.Json);

        // The same event delivered again, as at-least-once delivery may do.
        using var tenant = AmbientTenantContext.Use(TenantA);
        await using var scope = host.Provider.CreateAsyncScope();
        var consumer = scope.ServiceProvider.GetServices<IEventSubscriber>().Single(static s => s.EventTypes.Contains("audit.entry.recorded"));
        await consumer.HandleAsync(envelope, CancellationToken.None);
        await consumer.HandleAsync(envelope, CancellationToken.None);

        Assert.Single(await host.EntriesAsync(TenantA));
        Assert.Equal(envelope.Id, (await host.EntriesAsync(TenantA)).Single().Id);
    }

    [Theory]
    [InlineData("tenant")]
    [InlineData("id")]
    [InlineData("garbage")]
    [InlineData("hostWithTenant")]
    [InlineData("badChanges")]
    [InlineData("unknownProperty")]
    [InlineData("longResourceId")]
    public async Task An_event_that_is_not_a_valid_entry_for_its_envelope_is_refused_retried_and_kept_as_dead(string fault)
    {
        using var host = new Host();
        await host.ChangeAsync(
            db =>
            {
                db.Customers.Add(new Customer { Name = "Jana" });
                return Task.CompletedTask;
            },
            TenantA);
        var good = EventEnvelope.FromJson(Assert.Single(await host.OutboxAsync()).Json);

        // Replace the stored event with a damaged one, as a faulty publisher or a tampered row would produce.
        await using (var scope = host.Provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestContext>();
            var row = await db.Outbox.SingleAsync();
            var json = JsonSerializer.SerializeToNode(JsonSerializer.Deserialize<JsonElement>(row.Json))!.AsObject();
            var data = json["data"]!.AsObject();
            switch (fault)
            {
                case "tenant":
                    data["tenantId"] = TenantB.ToString();
                    break;
                case "id":
                    data["id"] = Guid.NewGuid().ToString();
                    break;
                case "garbage":
                    data.Remove("actor");
                    break;
                case "badChanges":
                    data["changes"] = "not an array";
                    break;
                case "longResourceId":
                    data["resource"]!["id"] = new string('x', 201);
                    break;
                case "unknownProperty":
                    data["surprise"] = true;
                    break;
                default:
                    json["type"] = "audit.host-entry.recorded";
                    break;
            }

            row.Json = json.ToJsonString();
            await db.SaveChangesAsync();
        }

        for (var round = 0; round < 3; round++)
        {
            await host.Dispatcher.DispatchDueAsync(CancellationToken.None);
            host.Clock.Advance(TimeSpan.FromMinutes(5));
        }

        var dead = Assert.Single(await host.OutboxAsync());
        Assert.True(dead.Dead);
        Assert.Null(dead.DeliveredAt);
        Assert.Contains(host.Logs.Entries, static e => e.Level == LogLevel.Error && e.Message.Contains("kept as dead", StringComparison.Ordinal));
        Assert.Empty(await host.EntriesAsync(TenantA));
        Assert.Empty(await host.EntriesAsync(TenantB));
        Assert.Empty(await host.HostEntriesAsync());
        Assert.NotEqual(Guid.Empty, good.Id);
    }

    [Fact]
    public async Task An_entry_whose_id_is_already_in_another_tenants_log_is_retried_and_kept_as_dead_not_ignored()
    {
        using var host = new Host();
        await host.ChangeAsync(
            db =>
            {
                db.Customers.Add(new Customer { Name = "Jana" });
                return Task.CompletedTask;
            },
            TenantA);
        await host.Dispatcher.DispatchDueAsync(CancellationToken.None);

        // The same event id arrives again, but for tenant B: not a redelivery of tenant A's entry, so it must not be dropped as a duplicate. The delivered row is turned into that event.
        await using (var scope = host.Provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestContext>();
            var row = await db.Outbox.SingleAsync();
            row.Json = row.Json.Replace(TenantA.ToString(), TenantB.ToString(), StringComparison.OrdinalIgnoreCase);
            row.TenantId = TenantB;
            row.DeliveredAt = null;
            await db.SaveChangesAsync();
        }

        for (var round = 0; round < 3; round++)
        {
            await host.Dispatcher.DispatchDueAsync(CancellationToken.None);
            host.Clock.Advance(TimeSpan.FromMinutes(5));
        }

        var dead = Assert.Single(await host.OutboxAsync());
        Assert.True(dead.Dead);
        Assert.Null(dead.DeliveredAt);
        Assert.Equal(3, dead.Attempts);
        Assert.Contains(host.Logs.Entries, static e => e.Level == LogLevel.Error && e.Message.Contains("kept as dead", StringComparison.Ordinal));
        Assert.Empty(await host.EntriesAsync(TenantB));
        Assert.Equal(TenantA, Assert.Single(await host.EntriesAsync(TenantA)).TenantId);
    }

    [Fact]
    public async Task A_written_entry_cannot_be_changed_or_deleted()
    {
        using var host = new Host();
        await host.ChangeAsync(
            db =>
            {
                db.Customers.Add(new Customer { Name = "Jana" });
                return Task.CompletedTask;
            },
            TenantA);
        await host.Dispatcher.DispatchDueAsync(CancellationToken.None);

        using var tenant = AmbientTenantContext.Use(TenantA);
        await using var scope = host.Provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TestContext>();
        var entry = await db.Set<AuditEntry>().SingleAsync();

        entry.Kind = "delete";
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        db.ChangeTracker.Clear();
        db.Set<AuditEntry>().Remove(await db.Set<AuditEntry>().SingleAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public void The_module_declares_the_audit_events_and_permission_of_the_specification()
    {
        using var host = new Host();

        var manifest = host.Provider.GetRequiredService<IModuleCatalog>().Find("audit")!;

        Assert.Contains(manifest.Events, static e => e.Name == "audit.entry.recorded" && e.Direction == EventDirection.Publishes);
        Assert.Contains(manifest.Events, static e => e.Name == "audit.host-entry.recorded" && e.Direction == EventDirection.Subscribes);
        Assert.Contains(manifest.Permissions, static p => p.Name == "Audit.AuditLogs.Read");
        Assert.All(manifest.Entities, static e => Assert.False(e.Auditing));
    }
}
