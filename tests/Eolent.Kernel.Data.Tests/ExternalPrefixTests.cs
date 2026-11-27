using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Events;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Eolent.Kernel.Data.Tests
{
    /// <summary>A module whose manifest is a string; the namespace of the derived class decides its root.</summary>
    internal abstract class JsonModuleBase(string json, string name) : IEolentModule
    {
        public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(json, name, options);

        public void ConfigureServices(IServiceCollection services)
        {
        }
    }

    /// <summary>A module whose class is in a namespace that is not a module layout: it has no derived root.</summary>
    internal sealed class LegacyOnlyModule(string json, string name) : JsonModuleBase(json, name);
}

namespace Acme.Billing.Api
{
    internal sealed class BillingModule(string json) : Eolent.Kernel.Data.Tests.JsonModuleBase(json, "billing");

    internal sealed class RivalModule(string json) : Eolent.Kernel.Data.Tests.JsonModuleBase(json, "rival");
}

namespace Acme.Api
{
    // One segment before the layer name: no derived root.
    internal sealed class WholeAppModule(string json) : Eolent.Kernel.Data.Tests.JsonModuleBase(json, "wholeapp");
}

namespace Eolent.Billing.Api
{
    // Its derived root is Eolent.Billing., the legacy root of a module named billing.
    internal sealed class LedgerModule(string json) : Eolent.Kernel.Data.Tests.JsonModuleBase(json, "ledger");
}

namespace Acme.Billing.Invoices.Api
{
    internal sealed class InvoicesModule(string json) : Eolent.Kernel.Data.Tests.JsonModuleBase(json, "invoices");
}

namespace Eolent.Kernel.Data.Tests.Api
{
    // Its root is Eolent.Kernel.Data.Tests., and the name of this test assembly is that root without the dot: the assembly is the module's, which is what makes a class outside the root "misplaced".
    internal sealed class DataxModule(string json) : JsonModuleBase(json, "datax");
}

namespace Acme.Billing.Domain
{
    public sealed class Invoice : ITenantScoped
    {
        public Guid Id { get; set; } = Guid.CreateVersion7();

        public Guid TenantId { get; set; }

        public string Number { get; set; } = string.Empty;
    }

    public sealed class Item : ITenantScoped
    {
        public Guid Id { get; set; } = Guid.CreateVersion7();

        public Guid TenantId { get; set; }
    }

    /// <summary>Tenant-scoped in the manifest, written without ITenantScoped.</summary>
    public sealed class Receipt
    {
        public Guid Id { get; set; } = Guid.CreateVersion7();
    }
}

namespace Acme.Billing.Invoices.Domain
{
    public sealed class Item : ITenantScoped
    {
        public Guid Id { get; set; } = Guid.CreateVersion7();

        public Guid TenantId { get; set; }
    }
}

namespace MyShop.Domain
{
    /// <summary>The application's own class, named like an entity of a module.</summary>
    public sealed class Invoice : ITenantScoped
    {
        public Guid Id { get; set; } = Guid.CreateVersion7();

        public Guid TenantId { get; set; }

        public string Number { get; set; } = string.Empty;
    }
}

namespace Stray.Domain
{
    /// <summary>Named like an entity of a module, in an assembly of that module, under none of its roots.</summary>
    public sealed class Widget : ITenantScoped
    {
        public Guid Id { get; set; } = Guid.CreateVersion7();

        public Guid TenantId { get; set; }
    }
}

namespace Eolent.Kernel.Data.Tests
{
    public sealed class ExternalPrefixTests
    {
        private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
        private static readonly Guid Jana = Guid.Parse("11111111-0000-4000-8000-000000000001");

        private const string BillingManifest = """
            { "manifestVersion": "0.2", "name": "billing", "version": "0.1.0",
              "entities": [{ "name": "Invoice" }, { "name": "Item" }, { "name": "Receipt" }] }
            """;

        private const string InvoicesManifest = """
            { "manifestVersion": "0.2", "name": "invoices", "version": "0.1.0",
              "entities": [{ "name": "Item" }] }
            """;

        private const string DataxManifest = """
            { "manifestVersion": "0.2", "name": "datax", "version": "0.1.0",
              "entities": [{ "name": "Widget" }, { "name": "Uri" }] }
            """;

        private const string AuditManifest = """
            { "manifestVersion": "0.2", "name": "audit", "version": "0.1.0",
              "entities": [{ "name": "AuditEntry", "auditing": false }, { "name": "HostAuditEntry", "tenancy": "none", "auditing": false }],
              "events": [
                { "name": "audit.entry.recorded", "direction": "publishes", "entity": "AuditEntry" },
                { "name": "audit.host-entry.recorded", "direction": "publishes", "entity": "HostAuditEntry" } ] }
            """;

        private sealed class AcmeContext(DbContextOptions<AcmeContext> options, ITenantContext tenant, IModuleCatalog? catalog = null)
            : EolentDbContext(options, tenant, catalog)
        {
            public DbSet<Acme.Billing.Domain.Invoice> Invoices => Set<Acme.Billing.Domain.Invoice>();

            public DbSet<MyShop.Domain.Invoice> OwnInvoices => Set<MyShop.Domain.Invoice>();
        }

        private sealed class ReceiptContext(DbContextOptions<ReceiptContext> options, ITenantContext tenant, IModuleCatalog catalog)
            : EolentDbContext(options, tenant, catalog)
        {
            public DbSet<Acme.Billing.Domain.Receipt> Receipts => Set<Acme.Billing.Domain.Receipt>();
        }

        private sealed class StrayContext(DbContextOptions<StrayContext> options, ITenantContext tenant, IModuleCatalog catalog)
            : EolentDbContext(options, tenant, catalog)
        {
            public DbSet<Stray.Domain.Widget> Widgets => Set<Stray.Domain.Widget>();
        }

        private sealed class Capture : ILoggerProvider
        {
            public List<string> Lines { get; } = [];

            public ILogger CreateLogger(string categoryName) => new Sink(Lines);

            public void Dispose()
            {
            }

            private sealed class Sink(List<string> lines) : ILogger
            {
                public IDisposable? BeginScope<TState>(TState state)
                    where TState : notnull => null;

                public bool IsEnabled(LogLevel logLevel) => true;

                public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                    => lines.Add(formatter(state, exception));
            }
        }

        private static IModuleCatalog Catalog(params IEolentModule[] modules)
        {
            var services = new ServiceCollection();
            services.AddEolent(b =>
            {
                foreach (var module in modules)
                {
                    b.AddModule(module);
                }
            });
            return services.BuildServiceProvider().GetRequiredService<IModuleCatalog>();
        }

        private static DbContextOptions<T> Options<T>()
            where T : DbContext => new DbContextOptionsBuilder<T>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

        [Fact]
        public void A_module_class_in_a_layer_namespace_has_that_namespace_as_its_root_and_the_legacy_root_still_counts()
        {
            var catalog = Catalog(new Acme.Billing.Api.BillingModule(BillingManifest));

            Assert.Equal("Acme.Billing.", catalog.RootOf("billing"));
            Assert.Equal(["Acme.Billing.", "Eolent.Billing."], ModuleNamespaces.RootsOf(catalog, catalog.Find("billing")!));
            Assert.Equal("billing", ModuleNamespaces.ModuleOf(catalog, "Acme.Billing.Domain")!.Name);
            Assert.Equal("billing", ModuleNamespaces.ModuleOf(catalog, "Eolent.Billing.Domain")!.Name);
        }

        [Fact]
        public void A_module_class_in_another_namespace_shape_has_no_derived_root_and_keeps_the_legacy_one()
        {
            var catalog = Catalog(new LegacyOnlyModule(BillingManifest, "billing"));

            Assert.Equal("Eolent.Billing.", catalog.RootOf("billing"));
            Assert.Equal(["Eolent.Billing."], ModuleNamespaces.RootsOf(catalog, catalog.Find("billing")!));
            Assert.NotNull(ModuleNamespaces.Find(catalog, typeof(Eolent.Billing.Domain.Invoice)));
            Assert.Null(ModuleNamespaces.DerivedRoot(typeof(LegacyOnlyModule)));
            Assert.Equal("Acme.Billing.", ModuleNamespaces.DerivedRoot(typeof(Acme.Billing.Api.BillingModule)));
        }

        [Fact]
        public void Two_modules_with_the_same_namespace_root_stop_the_application_from_starting()
        {
            const string rival = """{ "manifestVersion": "0.2", "name": "rival", "version": "0.1.0", "entities": [{ "name": "Invoice" }] }""";

            var exception = Assert.Throws<ManifestException>(() => Catalog(new Acme.Billing.Api.BillingModule(BillingManifest), new Acme.Billing.Api.RivalModule(rival)));

            var problem = Assert.Single(exception.Problems);
            Assert.Contains("\"billing\" and \"rival\"", problem, StringComparison.Ordinal);
            Assert.Contains("Acme.Billing.", problem, StringComparison.Ordinal);
        }

        [Fact]
        public void A_derived_root_that_is_the_legacy_root_of_another_module_stops_the_application_from_starting()
        {
            const string ledger = """{ "manifestVersion": "0.2", "name": "ledger", "version": "0.1.0", "entities": [{ "name": "Entry" }] }""";

            var exception = Assert.Throws<ManifestException>(() => Catalog(new LegacyOnlyModule(BillingManifest, "billing"), new Eolent.Billing.Api.LedgerModule(ledger)));

            var problem = Assert.Single(exception.Problems);
            Assert.Contains("\"billing\" and \"ledger\"", problem, StringComparison.Ordinal);
            Assert.Contains("Eolent.Billing.", problem, StringComparison.Ordinal);
        }

        [Fact]
        public void A_module_class_directly_below_a_one_segment_prefix_has_no_derived_root()
        {
            // Acme.Api would give the root "Acme.", a prefix of every namespace of the application.
            Assert.Null(ModuleNamespaces.DerivedRoot(typeof(Acme.Api.WholeAppModule)));
            Assert.Null(ModuleNamespaces.DerivedRoot(typeof(Eolent.Kernel.Data.Tests.JsonModuleBase)));
        }

        [Fact]
        public void Nested_roots_go_to_the_longest_and_a_same_named_entity_goes_to_the_module_of_its_root()
        {
            var catalog = Catalog(new Acme.Billing.Api.BillingModule(BillingManifest), new Acme.Billing.Invoices.Api.InvoicesModule(InvoicesManifest));

            Assert.Equal("billing", ModuleNamespaces.Find(catalog, typeof(Acme.Billing.Domain.Item))!.Value.Module.Name);
            Assert.Equal("invoices", ModuleNamespaces.Find(catalog, typeof(Acme.Billing.Invoices.Domain.Item))!.Value.Module.Name);
            Assert.Equal("invoices", ModuleNamespaces.ModuleOf(catalog, "Acme.Billing.Invoices.Domain")!.Name);
            Assert.Null(ModuleNamespaces.Find(catalog, typeof(MyShop.Domain.Invoice)));
        }

        [Fact]
        public async Task A_module_outside_the_Eolent_namespace_is_audited_and_the_application_own_class_of_the_same_name_is_not()
        {
            var name = Guid.NewGuid().ToString();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddEolent(b =>
            {
                b.AddModule(new Acme.Billing.Api.BillingModule(BillingManifest));
                b.AddModule(new LegacyOnlyModule(AuditManifest, "audit"));
            });
            services.AddEolentTenancy();
            services.AddSingleton<ICallerAccessor, AmbientCaller>();
            services.AddEolentData<AcmeContext>((_, options) => options.UseInMemoryDatabase(name));
            services.AddEolentAudit();
            using var provider = services.BuildServiceProvider(validateScopes: true);
            using var tenantScope = AmbientTenantContext.Use(Tenant);
            using var eventScope = AmbientEventContext.Use(new EventContext(Tenant, ActorType.User, Jana));

            async Task CommitAsync(Func<AcmeContext, Task> work)
            {
                await using var scope = provider.CreateAsyncScope();
                await work(scope.ServiceProvider.GetRequiredService<AcmeContext>());
                await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
            }

            var invoice = new Acme.Billing.Domain.Invoice { Number = "1" };
            await CommitAsync(db =>
            {
                db.Invoices.Add(invoice);
                db.OwnInvoices.Add(new MyShop.Domain.Invoice { Number = "own" });
                return Task.CompletedTask;
            });
            await CommitAsync(async db => (await db.Invoices.SingleAsync(i => i.Id == invoice.Id)).Number = "2");
            await CommitAsync(async db => db.Invoices.Remove(await db.Invoices.SingleAsync(i => i.Id == invoice.Id)));

            await using var read = provider.CreateAsyncScope();
            var rows = await read.ServiceProvider.GetRequiredService<AcmeContext>().Outbox.AsNoTracking().OrderBy(r => r.CreatedAt).ToListAsync();
            var entries = rows.Select(static r => EventEnvelope.FromJson(r.Json)).Where(static e => e.Type == "audit.entry.recorded").Select(static e => e.Data).ToList();

            Assert.Equal(["create", "update", "delete"], entries.Select(static e => e.GetProperty("kind").GetString()));
            Assert.All(entries, static e => Assert.Equal("Billing.Invoice", e.GetProperty("resource").GetProperty("type").GetString()));
            Assert.Equal("2", entries[1].GetProperty("changes").EnumerateArray().Single(static c => c.GetProperty("path").GetString() == "/number").GetProperty("new").GetString());
            Assert.Equal(1, await read.ServiceProvider.GetRequiredService<AcmeContext>().OwnInvoices.CountAsync());
        }

        [Fact]
        public void The_manifest_check_runs_for_a_module_outside_the_Eolent_namespace()
        {
            var catalog = Catalog(new Acme.Billing.Api.BillingModule(BillingManifest));
            using var db = new ReceiptContext(Options<ReceiptContext>(), new AmbientTenantContext(), catalog);

            var exception = Assert.Throws<ManifestException>(() => db.Model);

            Assert.Contains("Acme.Billing.Domain.Receipt", Assert.Single(exception.Problems), StringComparison.Ordinal);
            Assert.Contains("does not implement ITenantScoped", exception.Problems[0], StringComparison.Ordinal);
        }

        [Fact]
        public void A_class_of_a_module_assembly_named_like_its_entity_but_under_no_root_stops_the_model_from_building()
        {
            var catalog = Catalog(new Eolent.Kernel.Data.Tests.Api.DataxModule(DataxManifest));
            using var db = new StrayContext(Options<StrayContext>(), new AmbientTenantContext(), catalog);

            var exception = Assert.Throws<ManifestException>(() => db.Model);

            var problem = Assert.Single(exception.Problems);
            Assert.Contains("Stray.Domain.Widget", problem, StringComparison.Ordinal);
            Assert.Contains("\"datax\"", problem, StringComparison.Ordinal);
            Assert.Contains("Eolent.Kernel.Data.Tests.", problem, StringComparison.Ordinal);
        }

        [Fact]
        public void A_class_of_the_application_or_of_another_assembly_is_never_refused_by_name()
        {
            var catalog = Catalog(new Eolent.Kernel.Data.Tests.Api.DataxModule(DataxManifest));

            // MyShop.Domain.Invoice is in this assembly but no module has an entity of that name here; System.Uri is in another assembly and the manifest has an entity "Uri".
            Assert.Empty(ModuleNamespaces.Misplaced(catalog, [typeof(MyShop.Domain.Invoice), typeof(Uri)]));
            Assert.Single(ModuleNamespaces.Misplaced(catalog, [typeof(Stray.Domain.Widget)]));
        }

        [Fact]
        public void An_application_class_named_like_an_entity_of_a_module_with_another_root_is_not_refused()
        {
            // The module has an entity "Invoice" under Acme.Billing.; the class is in this assembly, which is not that module's (its name does not start with Acme.Billing).
            var catalog = Catalog(new Acme.Billing.Api.BillingModule(BillingManifest));

            Assert.Empty(ModuleNamespaces.Misplaced(catalog, [typeof(MyShop.Domain.Invoice)]));
        }

        [Fact]
        public async Task The_start_says_which_modules_are_audited_under_a_root_other_than_the_legacy_one()
        {
            var capture = new Capture();
            var services = new ServiceCollection();
            services.AddLogging(b => b.AddProvider(capture));
            services.AddEolent(b =>
            {
                b.AddModule(new Acme.Billing.Api.BillingModule(BillingManifest));
                b.AddModule(new LegacyOnlyModule(AuditManifest, "audit"));
            });
            services.AddEolentTenancy();
            services.AddSingleton<ICallerAccessor, AmbientCaller>();
            services.AddEolentData<AcmeContext>((_, options) => options.UseInMemoryDatabase(Guid.NewGuid().ToString()));
            services.AddEolentAudit();
            services.AddEolentAudit();
            using var provider = services.BuildServiceProvider();

            foreach (var service in provider.GetServices<IHostedService>())
            {
                await service.StartAsync(CancellationToken.None);
            }

            var line = Assert.Single(capture.Lines, static l => l.Contains("namespace root", StringComparison.Ordinal));
            Assert.Contains("billing", line, StringComparison.Ordinal);
            Assert.Contains("Acme.Billing.", line, StringComparison.Ordinal);
        }
    }
}
