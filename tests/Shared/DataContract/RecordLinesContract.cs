using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Billing.Domain;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Events;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.RecordAccess;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Billing.Domain
{
    /// <summary>A record with lines and soft delete.</summary>
    public sealed class Basket : ITenantScoped, IVersioned, ISoftDeletable
    {
        public Guid Id { get; set; } = Guid.CreateVersion7();

        public Guid TenantId { get; set; }

        public string Title { get; set; } = string.Empty;

        public string Version { get; set; } = string.Empty;

        public bool IsDeleted { get; set; }

        public DateTimeOffset? DeletedAt { get; set; }

        public Guid? DeletedBy { get; set; }
    }

    public sealed class BasketLine : ITenantScoped, IRecordLine
    {
        public Guid Id { get; set; } = Guid.CreateVersion7();

        public Guid TenantId { get; set; }

        public Guid BasketId { get; set; }

        public int Position { get; set; }

        public string Text { get; set; } = string.Empty;
    }

    /// <summary>A record with lines that belongs to a person and is deleted for good.</summary>
    public sealed class Tray : ITenantScoped, IVersioned, IOwnedByPerson
    {
        public Guid Id { get; set; } = Guid.CreateVersion7();

        public Guid TenantId { get; set; }

        public Guid? OwnerUserId { get; set; }

        public string Version { get; set; } = string.Empty;
    }

    public sealed class TrayLine : ITenantScoped, IRecordLine
    {
        public Guid Id { get; set; } = Guid.CreateVersion7();

        public Guid TenantId { get; set; }

        public Guid TrayId { get; set; }

        public int Position { get; set; }

        public string Text { get; set; } = string.Empty;
    }
}

namespace Eolent.Kernel.Data.Contract
{
    /// <summary>The lines of a record (hub ADR 0046, spec/lines.md) in the data layer: the version of the record, what a caller sees, what goes with a record and the audit entries. One derived class per provider runs it.</summary>
    public abstract class RecordLinesContract
    {
        /// <summary>Configures the provider for the database called <paramref name="database"/>.</summary>
        protected abstract void UseProvider(DbContextOptionsBuilder builder, string database);

        private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
        private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");
        private static readonly Guid Ann = Guid.Parse("00000000-0000-4000-8000-000000000001");
        private static readonly Guid Bob = Guid.Parse("00000000-0000-4000-8000-000000000002");

        private const string Manifest = """
            { "manifestVersion": "0.2", "name": "billing", "version": "0.1.0",
              "permissions": [ { "name": "Billing.Trays.ReadAll", "description": "Read all trays." }, { "name": "Billing.Trays.WriteAll", "description": "Change all trays." } ],
              "entities": [
                { "name": "Basket", "softDelete": true }, { "name": "BasketLine", "linesOf": "Billing.Basket" },
                { "name": "Tray", "recordAccess": { "rule": "person", "readAll": "Billing.Trays.ReadAll", "writeAll": "Billing.Trays.WriteAll" } }, { "name": "TrayLine", "linesOf": "Billing.Tray" } ] }
            """;

        private const string AuditManifest = """
            { "manifestVersion": "0.2", "name": "audit", "version": "0.1.0",
              "entities": [{ "name": "AuditEntry", "auditing": false }, { "name": "HostAuditEntry", "tenancy": "none", "auditing": false }],
              "events": [
                { "name": "audit.entry.recorded", "direction": "publishes", "entity": "AuditEntry" },
                { "name": "audit.host-entry.recorded", "direction": "publishes", "entity": "HostAuditEntry" } ] }
            """;

        private sealed class LinesContext(DbContextOptions<LinesContext> options, ITenantContext tenant, IModuleCatalog catalog) : EolentDbContext(options, tenant, catalog)
        {
            public DbSet<Basket> Baskets => Set<Basket>();

            public DbSet<BasketLine> BasketLines => Set<BasketLine>();

            public DbSet<Tray> Trays => Set<Tray>();

            public DbSet<TrayLine> TrayLines => Set<TrayLine>();
        }

        private sealed class Json(string json, string name) : IEolentModule
        {
            public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(json, name, options);

            public void ConfigureServices(IServiceCollection services)
            {
            }
        }

        private ServiceProvider Host()
        {
            var database = Guid.NewGuid().ToString();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddEolent(b =>
            {
                b.AddModule(new Json(Manifest, "billing"));
                b.AddModule(new Json(AuditManifest, "audit"));
            });
            services.AddEolentTenancy();
            services.AddSingleton<ICallerAccessor, AmbientCaller>();
            services.AddEolentData<LinesContext>((_, options) => UseProvider(options, database));
            services.AddEolentAudit();
            var provider = services.BuildServiceProvider(validateScopes: true);
            using var scope = provider.CreateScope();
            scope.ServiceProvider.GetRequiredService<LinesContext>().Database.EnsureCreated();
            return provider;
        }

        private static async Task<T> InAsync<T>(ServiceProvider host, Func<LinesContext, Task<T>> work, Guid? tenant = null, RecordScope? person = null)
        {
            using var tenantScope = AmbientTenantContext.Use(tenant ?? TenantA);
            using var events = AmbientEventContext.Use(new EventContext(tenant ?? TenantA, ActorType.User, Ann));
            using var records = person is null ? AmbientRecordScope.UseSystem() : AmbientRecordScope.Use(person);
            await using var scope = host.CreateAsyncScope();
            var result = await work(scope.ServiceProvider.GetRequiredService<LinesContext>());
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
            return result;
        }

        private static Task<Basket> BasketAsync(ServiceProvider host, params string[] lines) => InAsync(host, db =>
        {
            var basket = new Basket { Title = "one" };
            db.Baskets.Add(basket);
            db.BasketLines.AddRange(lines.Select((text, i) => new BasketLine { BasketId = basket.Id, Position = i, Text = text }));
            return Task.FromResult(basket);
        });

        private static Task<List<string>> TextsAsync(ServiceProvider host, Guid? tenant = null) => InAsync(host, db => db.BasketLines.OrderBy(static l => l.Position).Select(static l => l.Text).ToListAsync(), tenant);

        private static Task<string> VersionAsync(ServiceProvider host, Guid id) => InAsync(host, db => db.Baskets.AsNoTracking().Where(b => b.Id == id).Select(static b => b.Version).SingleAsync());

        // Each audit entry written since the last call: the resource type, the kind and the type of the parent.
        private static async Task<List<string>> EntriesAsync(ServiceProvider host, HashSet<Guid> seen)
        {
            var rows = await InAsync(host, db => db.Outbox.AsNoTracking().ToListAsync());
            return
            [
                .. rows.Where(r => seen.Add(r.Id)).Select(static r => EventEnvelope.FromJson(r.Json).Data!)
                    .Select(static e => $"{e.GetProperty("resource").GetProperty("type").GetString()} {e.GetProperty("kind").GetString()} {(e.TryGetProperty("parent", out var p) ? p.GetProperty("type").GetString() : "-")}")
                    .Order(StringComparer.Ordinal),
            ];
        }

        [Fact]
        public void The_key_of_a_line_to_its_record_never_cascades()
        {
            // Set by the kernel's convention, which EF's own cascade convention for a required key must not override: a soft delete keeps the lines.
            using var host = Host();
            using var scope = host.CreateScope();
            var model = scope.ServiceProvider.GetRequiredService<LinesContext>().Model;
            foreach (var type in new[] { typeof(BasketLine), typeof(TrayLine) })
            {
                Assert.Equal(DeleteBehavior.NoAction, Assert.Single(model.FindEntityType(type)!.GetForeignKeys()).DeleteBehavior);
            }
        }

        [Fact]
        public async Task Every_change_of_the_lines_is_a_change_of_the_record_with_its_entries()
        {
            await using var host = Host();
            var seen = new HashSet<Guid>();
            var basket = await BasketAsync(host, "a", "b");
            Assert.Equal(["Billing.Basket create -", "Billing.BasketLine create Billing.Basket", "Billing.BasketLine create Billing.Basket"], await EntriesAsync(host, seen));

            // The order alone: the record moves and has its entry, the lines have none.
            var version = await VersionAsync(host, basket.Id);
            await InAsync(host, async db =>
            {
                await db.Baskets.SingleAsync(b => b.Id == basket.Id);
                foreach (var line in await db.BasketLines.ToListAsync())
                {
                    line.Position = 1 - line.Position;
                }

                return 0;
            });
            Assert.NotEqual(version, await VersionAsync(host, basket.Id));
            Assert.Equal(["Billing.Basket update -"], await EntriesAsync(host, seen));
            Assert.Equal(["b", "a"], await TextsAsync(host));

            // One changed, one removed, one added.
            version = await VersionAsync(host, basket.Id);
            await InAsync(host, async db =>
            {
                await db.Baskets.SingleAsync(b => b.Id == basket.Id);
                var lines = await db.BasketLines.OrderBy(static l => l.Position).ToListAsync();
                lines[0].Text = "B";
                db.BasketLines.Remove(lines[1]);
                db.BasketLines.Add(new BasketLine { BasketId = basket.Id, Position = 1, Text = "c" });
                return 0;
            });
            Assert.NotEqual(version, await VersionAsync(host, basket.Id));
            Assert.Equal(["Billing.Basket update -", "Billing.BasketLine create Billing.Basket", "Billing.BasketLine delete Billing.Basket", "Billing.BasketLine update Billing.Basket"], await EntriesAsync(host, seen));
            Assert.Equal(["B", "c"], await TextsAsync(host));
        }

        [Fact]
        public async Task A_line_is_written_only_with_its_record_and_a_stale_record_writes_no_line()
        {
            await using var host = Host();
            var basket = await BasketAsync(host, "a");

            var alone = await Assert.ThrowsAsync<InvalidOperationException>(() => InAsync(host, async db =>
            {
                (await db.BasketLines.SingleAsync()).Text = "alone";
                return 0;
            }));
            Assert.Contains("Load the record first", alone.Message, StringComparison.Ordinal);

            // Somebody else changes a line after this request read the record.
            await Assert.ThrowsAsync<ConcurrencyConflictException>(() => InAsync(host, async db =>
            {
                await db.Baskets.SingleAsync(b => b.Id == basket.Id);
                var line = await db.BasketLines.SingleAsync();
                await InAsync(host, async other =>
                {
                    await other.Baskets.SingleAsync(b => b.Id == basket.Id);
                    (await other.BasketLines.SingleAsync()).Text = "theirs";
                    return 0;
                });
                line.Text = "mine";
                return 0;
            }));
        }

        [Fact]
        public async Task Lines_are_seen_only_where_their_record_is()
        {
            await using var host = Host();
            var basket = await BasketAsync(host, "a");
            Assert.Empty(await TextsAsync(host, TenantB));

            // A soft delete hides the lines and keeps them; a restore brings them back.
            await InAsync(host, async db =>
            {
                db.Baskets.Remove(await db.Baskets.SingleAsync(b => b.Id == basket.Id));
                return 0;
            });
            Assert.Empty(await TextsAsync(host));
            await InAsync(host, async db =>
            {
                var deleted = await db.Deleted<Basket>().SingleAsync();
                deleted.IsDeleted = false;
                return 0;
            });
            Assert.Equal(["a"], await TextsAsync(host));

            var ann = new RecordScope(Ann, [], new HashSet<string>(), new HashSet<string>());
            var bob = new RecordScope(Bob, [], new HashSet<string>(), new HashSet<string>());
            await InAsync(host, db =>
            {
                var tray = new Tray();
                db.Trays.Add(tray);
                db.TrayLines.Add(new TrayLine { TrayId = tray.Id, Text = "ann's" });
                return Task.FromResult(0);
            }, person: ann);
            Assert.Equal(1, await InAsync(host, db => db.TrayLines.CountAsync(), person: ann));
            Assert.Equal(0, await InAsync(host, db => db.TrayLines.CountAsync(), person: bob));

            // Seeing all the records is not writing them: the lines follow the record.
            var reader = new RecordScope(Bob, [], new HashSet<string> { "billing.Tray" }, new HashSet<string>());
            await Assert.ThrowsAsync<EolentException>(() => InAsync(host, async db =>
            {
                await db.Trays.SingleAsync();
                (await db.TrayLines.SingleAsync()).Text = "bob's";
                return 0;
            }, person: reader));
        }

        [Fact]
        public async Task The_lines_of_a_record_that_goes_for_good_go_with_it()
        {
            await using var host = Host();
            var seen = new HashSet<Guid>();
            await InAsync(host, db =>
            {
                var tray = new Tray { OwnerUserId = Ann };
                db.Trays.Add(tray);
                db.TrayLines.AddRange(new TrayLine { TrayId = tray.Id, Text = "a" }, new TrayLine { TrayId = tray.Id, Position = 1, Text = "b" });
                return Task.FromResult(0);
            });
            var basket = await BasketAsync(host, "a");
            await EntriesAsync(host, seen);

            await InAsync(host, async db =>
            {
                db.Trays.Remove(await db.Trays.SingleAsync());
                return 0;
            });
            Assert.Equal(0, await InAsync(host, db => db.TrayLines.IgnoreQueryFilters().CountAsync()));
            Assert.Equal(["Billing.Tray delete -", "Billing.TrayLine delete Billing.Tray", "Billing.TrayLine delete Billing.Tray"], await EntriesAsync(host, seen));

            // A soft delete touches no line; the purge takes them, without entries of their own.
            await InAsync(host, async db =>
            {
                db.Baskets.Remove(await db.Baskets.SingleAsync(b => b.Id == basket.Id));
                return 0;
            });
            Assert.Equal(1, await InAsync(host, db => db.BasketLines.IgnoreQueryFilters().CountAsync()));
            Assert.Equal(["Billing.Basket delete -"], await EntriesAsync(host, seen));
            using (AmbientTenantContext.Use(TenantA))
            using (AmbientEventContext.Use(new EventContext(TenantA, ActorType.User, Ann)))
            using (AmbientRecordScope.UseSystem())
            {
                await using var scope = host.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<SoftDeleteOperations<LinesContext>>().PurgeAsync<Basket>(basket.Id, CancellationToken.None);
            }

            Assert.Equal(0, await InAsync(host, db => db.BasketLines.IgnoreQueryFilters().CountAsync()));
            Assert.Equal(["Billing.Basket delete -"], await EntriesAsync(host, seen));
        }
    }
}
