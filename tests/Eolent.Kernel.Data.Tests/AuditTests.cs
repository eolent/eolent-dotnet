using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Events;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Eolent.Shop.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Shop.Domain
{
    public enum Tier
    {
        Basic,
        Gold,
    }

    public sealed class Customer : ITenantScoped, ISoftDeletable
    {
        public Guid Id { get; set; } = Guid.CreateVersion7();

        public Guid TenantId { get; set; }

        public string Name { get; set; } = string.Empty;

        public string? Email { get; set; }

        public int? Age { get; set; }

        public Tier Tier { get; set; }

        public string? Password { get; set; }

        public string? InternalNote { get; set; }

        public Dictionary<string, string>? Settings { get; set; }

        public bool IsDeleted { get; set; }

        public DateTimeOffset? DeletedAt { get; set; }

        public Guid? DeletedBy { get; set; }

        [Eolent.Kernel.Audit.AuditIgnore]
        public DateTimeOffset? UpdatedAt { get; set; }
    }

    public sealed class Product
    {
        public Guid Id { get; set; } = Guid.CreateVersion7();

        public string Name { get; set; } = string.Empty;
    }

    public sealed class Numbered : ITenantScoped
    {
        public int Id { get; set; }

        public Guid TenantId { get; set; }

        public string Label { get; set; } = string.Empty;
    }

    /// <summary>A row whose module records its changes itself, as the settings module does for a stored value.</summary>
    public sealed class Flag : ITenantScoped, Eolent.Kernel.Audit.IAuditedByModule
    {
        public Guid Id { get; set; } = Guid.CreateVersion7();

        public Guid TenantId { get; set; }

        public string Name { get; set; } = string.Empty;

        public string? Value { get; set; }
    }

    public sealed class Cache : ITenantScoped
    {
        public Guid Id { get; set; } = Guid.CreateVersion7();

        public Guid TenantId { get; set; }

        public string Value { get; set; } = string.Empty;
    }
}

namespace Eolent.Kernel.Data.Tests
{
    public sealed class AuditTests
    {
        private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
        private static readonly Guid Other = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");
        private static readonly Guid Jana = Guid.Parse("11111111-0000-4000-8000-000000000001");
        private static readonly Guid Bot = Guid.Parse("22222222-0000-4000-8000-000000000001");

        private const string ShopManifest = """
            { "manifestVersion": "0.2", "name": "shop", "version": "0.1.0",
              "entities": [
                { "name": "Customer", "softDelete": true, "sensitiveProperties": ["internalNote"] },
                { "name": "Product", "tenancy": "none" },
                { "name": "Cache", "auditing": false }, { "name": "Numbered" }, { "name": "Flag" } ] }
            """;

        private const string AuditManifest = """
            { "manifestVersion": "0.2", "name": "audit", "version": "0.1.0",
              "entities": [{ "name": "AuditEntry", "auditing": false }, { "name": "HostAuditEntry", "tenancy": "none", "auditing": false }],
              "events": [
                { "name": "audit.entry.recorded", "direction": "publishes", "entity": "AuditEntry" },
                { "name": "audit.host-entry.recorded", "direction": "publishes", "entity": "HostAuditEntry" } ] }
            """;

        private static readonly Lazy<LateApexEarlySpeed.Json.Schema.JsonValidator> Schema = new(static () =>
            new LateApexEarlySpeed.Json.Schema.JsonValidator(typeof(AuditTests).Assembly.GetManifestResourceStream("audit-entry.schema.json")!));

        private sealed class ShopContext(DbContextOptions<ShopContext> options, ITenantContext tenant, IModuleCatalog? catalog = null)
            : EolentDbContext(options, tenant, catalog)
        {
            public DbSet<Customer> Customers => Set<Customer>();

            public DbSet<Product> Products => Set<Product>();

            public DbSet<Cache> Caches => Set<Cache>();

            public DbSet<Numbered> Numbers => Set<Numbered>();

            public DbSet<Flag> Flags => Set<Flag>();

            protected override void OnModelCreating(ModelBuilder modelBuilder)
            {
                base.OnModelCreating(modelBuilder);
                modelBuilder.Entity<Customer>().Property(static c => c.Settings).HasConversion(
                    static v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
                    static v => JsonSerializer.Deserialize<Dictionary<string, string>>(v, (JsonSerializerOptions?)null),
                    new Microsoft.EntityFrameworkCore.ChangeTracking.ValueComparer<Dictionary<string, string>?>(
                        static (a, b) => JsonSerializer.Serialize(a, (JsonSerializerOptions?)null) == JsonSerializer.Serialize(b, (JsonSerializerOptions?)null),
                        static v => v == null ? 0 : JsonSerializer.Serialize(v, (JsonSerializerOptions?)null).GetHashCode(StringComparison.Ordinal),
                        static v => v == null ? null : new Dictionary<string, string>(v)));
            }
        }

        private sealed class Json(string json, string name) : IEolentModule
        {
            public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(json, name, options);

            public void ConfigureServices(IServiceCollection services)
            {
            }
        }

        private sealed class Host : IDisposable
        {
            public Host(bool audit = true, Action<AuditOptions>? configure = null, string? database = null)
            {
                var name = database ?? Guid.NewGuid().ToString();
                var services = new ServiceCollection();
                services.AddLogging();
                services.AddEolent(b =>
                {
                    b.AddModule(new Json(ShopManifest, "shop"));
                    b.AddModule(new Json(AuditManifest, "audit"));
                });
                services.AddEolentTenancy();
                services.AddSingleton<ICallerAccessor, AmbientCaller>();
                services.AddEolentData<ShopContext>((_, options) => options.UseInMemoryDatabase(name));
                if (audit)
                {
                    services.AddEolentAudit(configure);
                }

                Provider = services.BuildServiceProvider(validateScopes: true);
            }

            public ServiceProvider Provider { get; }

            public void Dispose() => Provider.Dispose();

            /// <summary>Runs <paramref name="work"/> as <paramref name="context"/> in a tenant, in its own scope, and commits.</summary>
            public async Task CommitAsync(Func<ShopContext, Task> work, EventContext? context = null, Caller? caller = null, Guid? tenant = null)
            {
                using var tenantScope = AmbientTenantContext.Use(tenant ?? Tenant);
                using var eventScope = AmbientEventContext.Use(context ?? new EventContext(tenant ?? Tenant, ActorType.User, Jana));
                using var callerScope = AmbientCaller.Use(caller);
                await using var scope = Provider.CreateAsyncScope();
                await work(scope.ServiceProvider.GetRequiredService<ShopContext>());
                await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
            }

            public async Task<List<EventEnvelope>> EventsAsync()
            {
                await using var scope = Provider.CreateAsyncScope();
                var rows = await scope.ServiceProvider.GetRequiredService<ShopContext>().Outbox.AsNoTracking().OrderBy(r => r.CreatedAt).ToListAsync();
                var events = rows.Select(static r => EventEnvelope.FromJson(r.Json)).ToList();

                // Every entry the tests produce conforms to the schema of the specification (spec/audit-entry.schema.json).
                foreach (var envelope in events)
                {
                    var result = Schema.Value.Validate(envelope.Data.GetRawText());
                    Assert.True(result.IsValid, string.Join("; ", result.ValidationErrors.Select(static e => $"{e.InstanceLocation}: {e.ErrorMessage}")));
                }

                return events;
            }
        }

        private static JsonElement Entry(EventEnvelope envelope) => envelope.Data;

        private static JsonElement Change(JsonElement entry, string path)
            => entry.GetProperty("changes").EnumerateArray().Single(c => c.GetProperty("path").GetString() == path);

        [Fact]
        public async Task A_created_entity_has_one_entry_with_the_id_of_its_event_and_its_values_in_api_names()
        {
            using var host = new Host();
            Guid id = default;

            await host.CommitAsync(db =>
            {
                var customer = new Customer { Name = "Jana", Email = "jana@example.com", Tier = Tier.Gold };
                id = customer.Id;
                db.Customers.Add(customer);
                return Task.CompletedTask;
            });

            var envelope = Assert.Single(await host.EventsAsync());
            var entry = Entry(envelope);
            Assert.Equal("audit.entry.recorded", envelope.Type);
            Assert.Equal("urn:eolent:module:audit", envelope.Source);
            Assert.Equal(envelope.Id.ToString(), entry.GetProperty("id").GetString());
            Assert.Equal(Tenant.ToString(), entry.GetProperty("tenantId").GetString());
            Assert.Equal("create", entry.GetProperty("kind").GetString());
            Assert.Equal("succeeded", entry.GetProperty("outcome").GetString());
            Assert.Equal("Shop.Customer", entry.GetProperty("resource").GetProperty("type").GetString());
            Assert.Equal(id.ToString(), entry.GetProperty("resource").GetProperty("id").GetString());
            Assert.Equal("user", entry.GetProperty("actor").GetProperty("type").GetString());
            Assert.Equal(Jana.ToString(), entry.GetProperty("actor").GetProperty("id").GetString());
            Assert.False(entry.TryGetProperty("onBehalfOf", out _));
            Assert.Matches("^[0-9a-f]{32}$", entry.GetProperty("traceId").GetString());
            Assert.Equal("Jana", Change(entry, "/name").GetProperty("new").GetString());
            Assert.Equal("Gold", Change(entry, "/tier").GetProperty("new").GetString());
            Assert.False(Change(entry, "/name").TryGetProperty("old", out _));

            // A property with no value is not listed, and the tenant stamp is not a property of the resource.
            var paths = entry.GetProperty("changes").EnumerateArray().Select(c => c.GetProperty("path").GetString()).ToList();
            Assert.DoesNotContain("/age", paths);
            Assert.DoesNotContain("/tenantId", paths);
        }

        [Fact]
        public async Task An_update_lists_exactly_the_changed_properties_and_a_no_op_leaves_no_entry()
        {
            using var host = new Host();
            Guid id = default;
            await host.CommitAsync(db =>
            {
                var customer = new Customer { Name = "Jana", Email = "jana@example.com" };
                id = customer.Id;
                db.Customers.Add(customer);
                return Task.CompletedTask;
            });

            await host.CommitAsync(async db =>
            {
                var customer = await db.Customers.SingleAsync(c => c.Id == id);
                customer.Name = "Jana Novakova";
                customer.Email = null;
                customer.Age = 41;
            });
            await host.CommitAsync(async db =>
            {
                var customer = await db.Customers.SingleAsync(c => c.Id == id);
                customer.Name = "Jana Novakova";
            });

            var events = await host.EventsAsync();
            Assert.Equal(2, events.Count);
            var entry = Entry(events[1]);
            Assert.Equal("update", entry.GetProperty("kind").GetString());
            Assert.Equal(["/age", "/email", "/name"], entry.GetProperty("changes").EnumerateArray().Select(c => c.GetProperty("path").GetString()!).Order(StringComparer.Ordinal).ToArray());
            Assert.Equal("Jana", Change(entry, "/name").GetProperty("old").GetString());
            Assert.Equal("Jana Novakova", Change(entry, "/name").GetProperty("new").GetString());
            Assert.Equal(JsonValueKind.Null, Change(entry, "/email").GetProperty("new").ValueKind);
            Assert.Equal("jana@example.com", Change(entry, "/email").GetProperty("old").GetString());
            Assert.Equal(JsonValueKind.Null, Change(entry, "/age").GetProperty("old").ValueKind);
            Assert.Equal(41, Change(entry, "/age").GetProperty("new").GetInt32());
        }

        [Fact]
        public async Task A_property_marked_to_be_ignored_is_not_in_the_change_set()
        {
            using var host = new Host();
            Guid id = default;
            await host.CommitAsync(db =>
            {
                var customer = new Customer { Name = "Jana", UpdatedAt = DateTimeOffset.UtcNow };
                id = customer.Id;
                db.Customers.Add(customer);
                return Task.CompletedTask;
            });
            await host.CommitAsync(async db =>
            {
                var customer = await db.Customers.SingleAsync(c => c.Id == id);
                customer.Name = "Jana N";
                customer.UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(1);
            });

            var events = await host.EventsAsync();

            Assert.DoesNotContain("/updatedAt", events[0].Data.GetProperty("changes").EnumerateArray().Select(c => c.GetProperty("path").GetString()));
            Assert.Equal(["/name"], events[1].Data.GetProperty("changes").EnumerateArray().Select(c => c.GetProperty("path").GetString()!));
        }

        [Fact]
        public async Task Secrets_are_recorded_as_changed_without_values_on_create_and_update()
        {
            using var host = new Host();
            Guid id = default;
            await host.CommitAsync(db =>
            {
                var customer = new Customer { Name = "Jana", Password = "hunter2", InternalNote = "vip" };
                id = customer.Id;
                db.Customers.Add(customer);
                return Task.CompletedTask;
            });
            await host.CommitAsync(async db =>
            {
                var customer = await db.Customers.SingleAsync(c => c.Id == id);
                customer.Password = "hunter3";
                customer.InternalNote = "gold";
            });

            foreach (var envelope in await host.EventsAsync())
            {
                var entry = Entry(envelope);
                foreach (var path in new[] { "/password", "/internalNote" })
                {
                    var change = Change(entry, path);
                    Assert.True(change.GetProperty("redacted").GetBoolean());
                    Assert.False(change.TryGetProperty("old", out _));
                    Assert.False(change.TryGetProperty("new", out _));
                }

                Assert.DoesNotContain("hunter", envelope.Data.GetRawText(), StringComparison.Ordinal);
                Assert.DoesNotContain("vip", envelope.Data.GetRawText(), StringComparison.Ordinal);
            }
        }

        [Fact]
        public async Task A_json_value_that_holds_a_secret_key_is_recorded_as_changed_without_values_and_does_not_fail_the_save()
        {
            using var host = new Host();
            await host.CommitAsync(db =>
            {
                db.Customers.Add(new Customer { Name = "Jana", Settings = new Dictionary<string, string> { ["theme"] = "dark", ["apiToken"] = "tok-123" } });
                return Task.CompletedTask;
            });
            await host.CommitAsync(db =>
            {
                db.Customers.Add(new Customer { Name = "Eva", Settings = new Dictionary<string, string> { ["theme"] = "dark" } });
                return Task.CompletedTask;
            });

            var events = await host.EventsAsync();

            var secret = Change(Entry(events[0]), "/settings");
            Assert.True(secret.GetProperty("redacted").GetBoolean());
            Assert.False(secret.TryGetProperty("new", out _));
            Assert.DoesNotContain("tok-123", events[0].Data.GetRawText(), StringComparison.Ordinal);
            Assert.Equal("dark", Change(Entry(events[1]), "/settings").GetProperty("new").GetProperty("theme").GetString());
        }

        [Fact]
        public async Task A_row_audited_by_its_module_gets_only_the_entry_the_module_records()
        {
            using var host = new Host();
            using (AmbientTenantContext.Use(Tenant))
            using (AmbientEventContext.Use(new EventContext(Tenant, ActorType.User, Jana)))
            {
                await using var scope = host.Provider.CreateAsyncScope();
                scope.ServiceProvider.GetRequiredService<ShopContext>().Flags.Add(new Flag { Name = "Shop.Dark", Value = "secret-value" });
                scope.ServiceProvider.GetRequiredService<IAuditTrail>().RecordUpdate("shop", "Flag", "Shop.Dark", [AuditChange.Secret("/value")]);
                await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
            }

            var entry = Entry(Assert.Single(await host.EventsAsync()));

            Assert.Equal("update", entry.GetProperty("kind").GetString());
            Assert.Equal("Shop.Flag", entry.GetProperty("resource").GetProperty("type").GetString());
            Assert.Equal("Shop.Dark", entry.GetProperty("resource").GetProperty("id").GetString());
            var change = Change(entry, "/value");
            Assert.True(change.GetProperty("redacted").GetBoolean());
            Assert.DoesNotContain("secret-value", entry.GetRawText(), StringComparison.Ordinal);
        }

        [Fact]
        public async Task A_create_recorded_by_hand_is_one_create_entry_under_the_given_identifier()
        {
            using var host = new Host();
            using (AmbientTenantContext.Use(Tenant))
            using (AmbientEventContext.Use(new EventContext(Tenant, ActorType.User, Jana)))
            {
                await using var scope = host.Provider.CreateAsyncScope();
                scope.ServiceProvider.GetRequiredService<IAuditTrail>().RecordCreate("shop", "Flag", "Shop.Dark", [AuditChange.Secret("/value")]);
                await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
            }

            var entry = Entry(Assert.Single(await host.EventsAsync()));

            Assert.Equal("create", entry.GetProperty("kind").GetString());
            Assert.Equal("Shop.Dark", entry.GetProperty("resource").GetProperty("id").GetString());
        }

        [Fact]
        public async Task Soft_delete_restore_and_hard_delete_are_recorded_by_kind()
        {
            using var host = new Host();
            Guid id = default;
            await host.CommitAsync(db =>
            {
                var customer = new Customer { Name = "Jana" };
                id = customer.Id;
                db.Customers.Add(customer);
                return Task.CompletedTask;
            });
            await host.CommitAsync(async db => (await db.Customers.SingleAsync(c => c.Id == id)).IsDeleted = true);
            await host.CommitAsync(async db => (await db.IncludingDeleted<Customer>().SingleAsync(c => c.Id == id)).IsDeleted = false);
            await host.CommitAsync(async db => db.Customers.Remove(await db.Customers.SingleAsync(c => c.Id == id)));

            var kinds = (await host.EventsAsync()).Select(e => Entry(e).GetProperty("kind").GetString()).ToList();

            Assert.Equal(["create", "delete", "restore", "delete"], kinds);
            Assert.All((await host.EventsAsync()).Skip(1), e => Assert.False(Entry(e).TryGetProperty("changes", out _)));
        }

        [Fact]
        public async Task A_tracked_remove_is_a_soft_delete_and_a_purge_is_a_delete_with_the_action_purge()
        {
            using var host = new Host();
            Guid id = default;
            await host.CommitAsync(db =>
            {
                var customer = new Customer { Name = "Jana" };
                id = customer.Id;
                db.Customers.Add(customer);
                return Task.CompletedTask;
            });
            await host.CommitAsync(async db => db.Customers.Remove(await db.Customers.SingleAsync(c => c.Id == id)));
            await host.CommitAsync(async db =>
            {
                Assert.Empty(await db.Customers.ToListAsync());
                var row = await db.Deleted<Customer>().SingleAsync(c => c.Id == id);
                Assert.True(row.IsDeleted);
                Assert.NotNull(row.DeletedAt);
                Assert.Null(row.DeletedBy);
            });
            using (SoftDelete.Purging())
            {
                await host.CommitAsync(async db => db.Customers.Remove(await db.Deleted<Customer>().SingleAsync(c => c.Id == id)));
            }

            var entries = (await host.EventsAsync()).Select(Entry).ToList();

            Assert.Equal(["create", "delete", "delete"], entries.Select(e => e.GetProperty("kind").GetString()));
            Assert.False(entries[1].TryGetProperty("action", out _));
            Assert.Equal("purge", entries[2].GetProperty("action").GetString());
        }

        [Fact]
        public async Task A_soft_delete_does_not_list_the_deletion_stamps_as_changes()
        {
            using var host = new Host();
            Guid id = default;
            await host.CommitAsync(db =>
            {
                var customer = new Customer { Name = "Jana" };
                id = customer.Id;
                db.Customers.Add(customer);
                return Task.CompletedTask;
            });
            await host.CommitAsync(async db => db.Customers.Remove(await db.Customers.SingleAsync(c => c.Id == id)));

            var deletion = Entry((await host.EventsAsync())[1]);

            Assert.Equal("delete", deletion.GetProperty("kind").GetString());
            Assert.False(deletion.TryGetProperty("changes", out _));
        }

        [Fact]
        public async Task A_soft_delete_with_other_changes_in_the_same_save_keeps_both()
        {
            using var host = new Host();
            Guid id = default;
            await host.CommitAsync(db =>
            {
                var customer = new Customer { Name = "Jana" };
                id = customer.Id;
                db.Customers.Add(customer);
                return Task.CompletedTask;
            });
            await host.CommitAsync(async db =>
            {
                var customer = await db.Customers.SingleAsync(c => c.Id == id);
                customer.IsDeleted = true;
                customer.Name = "Jana (left)";
            });

            var events = (await host.EventsAsync()).Skip(1).Select(Entry).OrderBy(static e => e.GetProperty("kind").GetString(), StringComparer.Ordinal).ToList();

            // Both entries come from one save, so their order is not part of the contract.
            Assert.Equal(["delete", "update"], events.Select(e => e.GetProperty("kind").GetString()).Order(StringComparer.Ordinal));
            Assert.Equal("Jana (left)", Change(events[1], "/name").GetProperty("new").GetString());
            Assert.DoesNotContain("/isDeleted", events[1].GetProperty("changes").EnumerateArray().Select(c => c.GetProperty("path").GetString()));
        }

        [Fact]
        public async Task An_entity_that_is_not_tenant_scoped_goes_to_the_host_event_and_one_with_auditing_off_to_none()
        {
            using var host = new Host();

            await host.CommitAsync(
                db =>
                {
                    db.Products.Add(new Product { Name = "Kettle" });
                    return Task.CompletedTask;
                },
                new EventContext(null, ActorType.User, Jana),
                tenant: Tenant);
            await host.CommitAsync(db =>
            {
                db.Caches.Add(new Cache { Value = "x" });
                return Task.CompletedTask;
            });

            var envelope = Assert.Single(await host.EventsAsync());
            Assert.Equal("audit.host-entry.recorded", envelope.Type);
            Assert.Null(envelope.TenantId);
            Assert.Equal(JsonValueKind.Null, Entry(envelope).GetProperty("tenantId").ValueKind);
            Assert.Equal("Shop.Product", Entry(envelope).GetProperty("resource").GetProperty("type").GetString());
        }

        [Fact]
        public async Task An_agent_names_the_user_it_acted_for_and_a_host_principal_is_marked_host()
        {
            using var host = new Host();
            await host.CommitAsync(
                db =>
                {
                    db.Customers.Add(new Customer { Name = "A" });
                    return Task.CompletedTask;
                },
                new EventContext(Tenant, ActorType.Agent, Bot, Jana));
            await host.CommitAsync(
                db =>
                {
                    db.Customers.Add(new Customer { Name = "B" });
                    return Task.CompletedTask;
                },
                caller: new Caller(PrincipalKind.Host, Jana, Tenant));
            await host.CommitAsync(
                db =>
                {
                    db.Customers.Add(new Customer { Name = "C" });
                    return Task.CompletedTask;
                },
                EventContext.System with { TenantId = Tenant });

            var events = (await host.EventsAsync()).Select(Entry).ToList();

            Assert.Equal("agent", events[0].GetProperty("actor").GetProperty("type").GetString());
            Assert.Equal(Bot.ToString(), events[0].GetProperty("actor").GetProperty("id").GetString());
            Assert.Equal("user", events[0].GetProperty("onBehalfOf").GetProperty("type").GetString());
            Assert.Equal(Jana.ToString(), events[0].GetProperty("onBehalfOf").GetProperty("id").GetString());
            Assert.Equal("host", events[1].GetProperty("actor").GetProperty("level").GetString());
            Assert.Equal("system", events[2].GetProperty("actor").GetProperty("type").GetString());
            Assert.False(events[2].GetProperty("actor").TryGetProperty("id", out _));
        }

        [Fact]
        public async Task A_change_set_over_the_cap_is_cut_and_says_so()
        {
            using var host = new Host(configure: o => o.MaxChanges = 2);

            await host.CommitAsync(db =>
            {
                db.Customers.Add(new Customer { Name = "Jana", Email = "j@example.com", Age = 1 });
                return Task.CompletedTask;
            });

            var entry = Entry(Assert.Single(await host.EventsAsync()));
            Assert.Equal(2, entry.GetProperty("changes").GetArrayLength());
            Assert.True(entry.GetProperty("changesTruncated").GetBoolean());
        }

        [Fact]
        public async Task Without_audit_registered_nothing_is_audited()
        {
            using var host = new Host(audit: false);

            await host.CommitAsync(db =>
            {
                db.Customers.Add(new Customer { Name = "Jana" });
                return Task.CompletedTask;
            });

            Assert.Empty(await host.EventsAsync());
        }

        [Fact]
        public async Task An_audited_change_without_the_audit_module_fails_the_commit_and_saves_nothing()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddEolent(b => b.AddModule(new Json(ShopManifest, "shop")));
            services.AddEolentTenancy();
            services.AddEolentData<ShopContext>((_, options) => options.UseInMemoryDatabase(Guid.NewGuid().ToString()));
            services.AddEolentAudit();
            await using var provider = services.BuildServiceProvider(validateScopes: true);

            using var tenant = AmbientTenantContext.Use(Tenant);
            using var actor = AmbientEventContext.Use(new EventContext(Tenant, ActorType.User, Jana));
            await using var scope = provider.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<ShopContext>().Customers.Add(new Customer { Name = "Jana" });

            await Assert.ThrowsAsync<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None));
            Assert.Empty(await scope.ServiceProvider.GetRequiredService<ShopContext>().Customers.IgnoreQueryFilters().ToListAsync());
        }

        [Fact]
        public async Task A_key_the_database_generates_gives_an_entry_without_a_resource_id()
        {
            using var host = new Host();

            await host.CommitAsync(db =>
            {
                var number = new Numbered { Label = "first" };
                db.Numbers.Add(number);

                // A relational provider gives a key the database generates a temporary value until the row is saved; the in-memory provider generates at once, so mark it the same way.
                db.Entry(number).Property(static n => n.Id).IsTemporary = true;
                return Task.CompletedTask;
            });

            var entry = Entry(Assert.Single(await host.EventsAsync()));
            Assert.Equal("Shop.Numbered", entry.GetProperty("resource").GetProperty("type").GetString());
            Assert.False(entry.GetProperty("resource").TryGetProperty("id", out var idValue), idValue.ToString());

            // The placeholder is not stated as the created value either.
            Assert.Equal(["/label"], entry.GetProperty("changes").EnumerateArray().Select(c => c.GetProperty("path").GetString()!));
        }

        [Fact]
        public async Task Failures_of_tenancy_surface_as_the_exceptions_of_the_data_layer()
        {
            using var host = new Host();

            // No tenant established while the save is attempted.
            await using (var scope = host.Provider.CreateAsyncScope())
            {
                scope.ServiceProvider.GetRequiredService<ShopContext>().Customers.Add(new Customer { Name = "Jana", TenantId = Other });
                using var eventScope = AmbientEventContext.Use(new EventContext(Tenant, ActorType.User, Jana));
                await Assert.ThrowsAsync<TenantRequiredException>(() => scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None));
            }

            // A row that names another tenant than the current one is refused with a message about the row, and nothing is saved.
            using var tenant = AmbientTenantContext.Use(Tenant);
            using var actor = AmbientEventContext.Use(new EventContext(Tenant, ActorType.User, Jana));
            await using var other = host.Provider.CreateAsyncScope();
            other.ServiceProvider.GetRequiredService<ShopContext>().Customers.Add(new Customer { Name = "Jana", TenantId = Other });
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => other.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None));
            Assert.Contains("not to the current tenant", error.Message, StringComparison.Ordinal);
            Assert.Empty(await host.EventsAsync());
        }

        [Theory]
        [InlineData("passwordHash", false)]
        [InlineData("contentHash", false)]
        [InlineData("apiToken", true)]
        public void Events_keep_the_rule_of_the_specification_without_hash(string name, bool secret)
            => Assert.Equal(secret, AuditRedaction.IsSpecSecret(name, []));

        [Theory]
        [InlineData("apiToken", true)]
        [InlineData("PasswordHash", true)]
        [InlineData("passwordSalt", false)]
        [InlineData("userPassword", true)]
        [InlineData("clientSecret", true)]
        [InlineData("PrivateKey", true)]
        [InlineData("name", false)]
        public void The_secret_name_rule_matches_the_end_of_the_name_without_case(string name, bool secret)
            => Assert.Equal(secret, AuditRedaction.IsSecret(name, []));
    }
}
