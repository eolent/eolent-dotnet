using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Health;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Eolent.Shop.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Eolent.Shop.Domain
{
    /// <summary>A row of the other application's products table; <c>Key</c> is the table's own key.</summary>
    public sealed class Product
    {
        public int Key { get; set; }

        public Guid Id { get; set; }

        public string Name { get; set; } = string.Empty;
    }

    /// <summary>A part of the record in a second table with the same key.</summary>
    public sealed class ProductStock
    {
        public int Key { get; set; }

        public int Count { get; set; }
    }
}

namespace Eolent.Kernel.Data.Contract
{
    /// <summary>
    /// The data layer over tables that another application made and writes (hub ADR 0017 and 0018): only the bound tenant sees them, the identifier is the database's, the version is the database's and is
    /// compared under locks, and the readiness check notices a table that is not as the model says. One derived class per provider runs it, over tables it creates with its own SQL.
    /// </summary>
    public abstract class ImportedTableContract
    {
        private static readonly Guid Bound = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
        private static readonly Guid Other = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");

        private readonly List<string> _logged = [];

        private const string Manifest = """
        { "manifestVersion": "0.2", "name": "shop", "version": "0.1.0", "entities": [ { "name": "Product", "tenancy": "boundTenant" } ] }
        """;

        /// <summary>An empty database of its own.</summary>
        protected abstract string EmptyDatabase(string name);

        protected abstract void UseProvider(DbContextOptionsBuilder builder, string connectionString);

        /// <summary>Maps the version of the row: <c>xmin</c>, or a <c>rowversion</c> column.</summary>
        protected abstract void MapVersion<T>(EntityTypeBuilder<T> builder) where T : class;

        protected abstract string VersionProperty { get; }

        /// <summary>Creates <c>products(product_id, eolent_id, name)</c> and <c>product_stock(product_id, count)</c> as the other application and the adoption would.</summary>
        protected abstract IReadOnlyList<string> Schema { get; }

        /// <summary>
        /// Rules of the other application: a check named <c>product_stock_count</c> that refuses a negative count, and a trigger on <c>products</c> that refuses a name beginning with <c>refused</c> with a message
        /// that holds the name.
        /// </summary>
        protected abstract IReadOnlyList<string> Rules { get; }

        /// <summary>A rule that is checked only at the commit and refuses a count of 13; none where the database has no such thing.</summary>
        protected virtual IReadOnlyList<string> RulesAtCommit => [];

        /// <summary>Statements that make the unique index of <c>eolent_id</c> one that the database marks as not to be used.</summary>
        protected abstract IReadOnlyList<string> BreakIndex { get; }

        /// <summary>A statement that makes a second connection give up soon when it waits for a lock, then changes the stock row.</summary>
        protected abstract string ImpatientStockUpdate { get; }

        internal sealed class ShopContextAccess(DbContextOptions<ShopContextAccess> options, ITenantContext tenant, IModuleCatalog catalog, ImportedTableContract contract) : EolentDbContext(options, tenant, catalog)
        {
            public DbSet<Product> Products => Set<Product>();

            public DbSet<ProductStock> Stock => Set<ProductStock>();

            protected override void OnModelCreating(ModelBuilder modelBuilder)
            {
                base.OnModelCreating(modelBuilder);
                modelBuilder.Entity<Product>(b =>
                {
                    b.ToTable("products", t =>
                    {
                        t.ExcludeFromMigrations();
                        t.HasTrigger("products_refuse");
                    });
                    b.HasKey(p => p.Key);
                    b.Property(p => p.Key).HasColumnName("product_id").ValueGeneratedOnAdd();
                    b.Property(p => p.Id).HasColumnName("eolent_id").IsImportedIdentifier();
                    b.Property(p => p.Name).HasColumnName("name");
                    contract.MapVersion(b);
                });
                modelBuilder.Entity<ProductStock>(b =>
                {
                    b.ToTable("product_stock", t => t.ExcludeFromMigrations());
                    b.HasBoundTenant("shop");
                    b.HasKey(p => p.Key);
                    b.Property(p => p.Key).HasColumnName("product_id").ValueGeneratedNever();
                    b.Property(p => p.Count).HasColumnName("count");
                    contract.MapVersion(b);
                });
            }
        }

        private sealed class Tenants(Guid only) : ITenantDirectory
        {
            public Task<TenantInfo?> FindByIdAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(id == only ? new TenantInfo(id, "shop", TenantStatus.Active) : null);

            public Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(null);
        }

        private sealed class ShopModule : IEolentModule
        {
            public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(Manifest, "shop", options);

            public void ConfigureServices(IServiceCollection services)
            {
            }
        }

        private ServiceProvider Services(string connectionString, bool tenantExists = true)
        {
            var services = new ServiceCollection();
            services.AddLogging(b => b.AddProvider(new Capture(_logged)));
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Eolent:BoundTenants:shop"] = Bound.ToString() }).Build());
            services.AddEolent(b => b.AddModule(new ShopModule()));
            services.AddEolentTenancy();
            services.AddSingleton<ITenantDirectory>(new Tenants(tenantExists ? Bound : Other));
            services.AddSingleton(this);
            services.AddEolentData<ShopContextAccess>((_, o) => UseProvider(o, connectionString));
            return services.BuildServiceProvider();
        }

        private async Task<string> CreateAsync()
        {
            var connection = EmptyDatabase("imported_" + Guid.NewGuid().ToString("N"));
            await RunAsync(connection, Schema);
            return connection;
        }

        private async Task RunAsync(string connectionString, IReadOnlyList<string> statements)
        {
            await using var services = Services(connectionString);
            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ShopContextAccess>();
            foreach (var statement in statements)
            {
                await db.Database.ExecuteSqlRawAsync(statement);
            }
        }

        private static async Task<T> InTenantAsync<T>(ServiceProvider services, Guid tenant, Func<ShopContextAccess, Task<T>> work)
        {
            using var _ = AmbientTenantContext.Use(tenant);
            await using var scope = services.CreateAsyncScope();
            return await work(scope.ServiceProvider.GetRequiredService<ShopContextAccess>());
        }

        [Fact]
        public async Task The_other_applications_tables_do_not_stop_the_first_migration_and_the_applications_own_do()
        {
            var connection = await CreateAsync();
            await using (var services = Services(connection))
            {
                // Nothing of the application's is there yet (this context has no migration, so there is nothing to apply either).
                await EolentDatabase.MigrateAsync<ShopContextAccess>(services);
            }

            await RunAsync(connection, ["DROP TABLE IF EXISTS \"__EFMigrationsHistory\"", "CREATE TABLE eolent_outbox (id int)"]);

            await using var again = Services(connection);
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => EolentDatabase.MigrateAsync<ShopContextAccess>(again));
            Assert.Contains("no migration history", failure.Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task A_rule_of_the_other_database_refuses_a_save_and_nothing_is_written()
        {
            var connection = await CreateAsync();
            await RunAsync(connection, Rules);
            await using var services = Services(connection);
            // As generated code saves: one transaction, one table at a time.
            Task<bool> Save(string name, int count) => InScopeAsync(services, Bound, sp => sp.GetRequiredService<IUnitOfWork>().ExecuteInTransactionAsync(async cancellationToken =>
            {
                var db = sp.GetRequiredService<ShopContextAccess>();
                var product = new Product { Name = name };
                db.Products.Add(product);
                await db.SaveChangesAsync(cancellationToken);
                db.Stock.Add(new ProductStock { Key = product.Key, Count = count });
                await db.SaveChangesAsync(cancellationToken);
                return true;
            }, CancellationToken.None));

            var check = await Assert.ThrowsAsync<DatabaseRefusedException>(() => Save("Tea", -1));
            Assert.Equal((409, "Eolent.RefusedByDatabase"), (check.Status, check.Code));
            Assert.Equal("product_stock_count", check.ConstraintName);
            Assert.EndsWith("product_stock", check.TableName, StringComparison.Ordinal);

            var trigger = await Assert.ThrowsAsync<DatabaseRefusedException>(() => Save("refused secret-value", 1));
            Assert.DoesNotContain("secret-value", trigger.ToString(), StringComparison.Ordinal);
            // The library of the database layer must not write the database's message to the log either.
            Assert.DoesNotContain(_logged, line => line.Contains("secret-value", StringComparison.Ordinal));

            if (RulesAtCommit.Count > 0)
            {
                await RunAsync(connection, RulesAtCommit);
                await Assert.ThrowsAsync<DatabaseRefusedException>(() => Save("Coffee", 13));
            }

            Assert.Equal(0, await InTenantAsync(services, Bound, db => db.Products.CountAsync()));
            Assert.True(await Save("Cocoa", 1));
            // A change of a table with a trigger, whose version the database keeps.
            await InTenantAsync(services, Bound, async db =>
            {
                var product = await db.Products.SingleAsync();
                product.Name = "Hot cocoa";
                return await db.SaveChangesAsync();
            });

            if (RulesAtCommit.Count > 0)
            {
                // A deleted row is no longer tracked when the commit is refused.
                Assert.True(await Save("Mate", 7));
                await Assert.ThrowsAsync<DatabaseRefusedException>(() => InScopeAsync(services, Bound, sp => sp.GetRequiredService<IUnitOfWork>().ExecuteInTransactionAsync(async cancellationToken =>
                {
                    var db = sp.GetRequiredService<ShopContextAccess>();
                    db.Remove(await db.Stock.SingleAsync(s => s.Count == 7, cancellationToken));
                    await db.SaveChangesAsync(cancellationToken);
                    return true;
                }, CancellationToken.None)));
                Assert.Equal(1, await InTenantAsync(services, Bound, db => db.Stock.CountAsync(s => s.Count == 7)));
            }
        }

        [Fact]
        public async Task A_table_that_is_not_as_the_model_says_stays_a_fault()
        {
            var connection = await CreateAsync();
            await RunAsync(connection, ["ALTER TABLE products DROP COLUMN name"]);
            await using var services = Services(connection);

            var fault = await Assert.ThrowsAnyAsync<Exception>(() => InTenantAsync(services, Bound, async db =>
            {
                db.Products.Add(new Product { Name = "Tea" });
                return await db.SaveChangesAsync();
            }));

            Assert.IsNotType<DatabaseRefusedException>(fault);
        }

        private static async Task<T> InScopeAsync<T>(ServiceProvider services, Guid tenant, Func<IServiceProvider, Task<T>> work)
        {
            using var _ = AmbientTenantContext.Use(tenant);
            await using var scope = services.CreateAsyncScope();
            return await work(scope.ServiceProvider);
        }

        // Every line of every category, with the exception a logger would print.
        private sealed class Capture(List<string> lines) : ILoggerProvider, ILogger
        {
            public ILogger CreateLogger(string categoryName) => this;

            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel))
                {
                    lock (lines)
                    {
                        lines.Add(formatter(state, exception) + " " + exception);
                    }
                }
            }

            public void Dispose()
            {
            }
        }

        [Fact]
        public async Task Only_the_bound_tenant_sees_and_writes_the_rows()
        {
            var connection = await CreateAsync();
            await using var services = Services(connection);
            var id = await InTenantAsync(services, Bound, async db =>
            {
                var product = new Product { Name = "Tea" };
                db.Products.Add(product);
                await db.SaveChangesAsync();
                // The database gave both the key and the identifier; neither was written.
                Assert.NotEqual(Guid.Empty, product.Id);
                Assert.True(product.Key > 0);
                return product.Id;
            });

            Assert.Equal("Tea", await InTenantAsync(services, Bound, db => db.Products.Where(p => p.Id == id).Select(p => p.Name).SingleAsync()));
            Assert.Empty(await InTenantAsync(services, Other, db => db.Products.ToListAsync()));
            Assert.False(await InTenantAsync(services, Other, db => db.Products.AnyAsync(p => p.Id == id)));
            var refused = await Assert.ThrowsAsync<EolentException>(() => InTenantAsync(services, Other, async db =>
            {
                db.Products.Add(new Product { Name = "Not theirs" });
                return await db.SaveChangesAsync();
            }));
            Assert.Equal(403, refused.Status);
            await Assert.ThrowsAsync<EolentException>(() => InTenantAsync(services, Other, async db =>
            {
                db.Stock.Add(new ProductStock { Key = 1, Count = 1 });
                return await db.SaveChangesAsync();
            }));
            Assert.Equal(1, await InTenantAsync(services, Bound, db => db.Products.CountAsync()));
            await using var scope = services.CreateAsyncScope();
            await Assert.ThrowsAnyAsync<Exception>(() => scope.ServiceProvider.GetRequiredService<ShopContextAccess>().Products.ToListAsync());
        }

        [Fact]
        public async Task The_version_follows_every_table_of_the_record_and_is_compared_under_locks()
        {
            var connection = await CreateAsync();
            await using var services = Services(connection);
            await InTenantAsync(services, Bound, async db =>
            {
                var product = new Product { Name = "Tea" };
                db.Products.Add(product);
                await db.SaveChangesAsync();

                async Task<string> VersionAsync()
                {
                    var root = await db.Products.Where(p => p.Key == product.Key).Select(p => EF.Property<object>(p, VersionProperty)).SingleAsync();
                    var part = await db.Stock.Where(p => p.Key == product.Key).Select(p => EF.Property<object>(p, VersionProperty)).SingleOrDefaultAsync();
                    return RowVersions.Combine(root, part);
                }

                var alone = await VersionAsync();
                await Assert.ThrowsAsync<InvalidOperationException>(() => db.LockAsync([new ImportedRow(typeof(Product), product.Key)], CancellationToken.None));
                // The other application adds the part, then changes it: each is a new version of the record.
                await RunAsync(connection, [$"INSERT INTO product_stock (product_id, count) VALUES ({product.Key}, 1)"]);
                var withPart = await VersionAsync();
                Assert.NotEqual(alone, withPart);
                await RunAsync(connection, ["UPDATE product_stock SET count = 2"]);
                var changed = await VersionAsync();
                Assert.NotEqual(withPart, changed);

                // With the provider's retries on, a transaction of one's own runs inside its execution strategy (a generated change uses the unit of work).
                await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
                {
                    await using var transaction = await db.Database.BeginTransactionAsync();
                    await db.LockAsync([new ImportedRow(typeof(Product), product.Key), new ImportedRow(typeof(ProductStock), product.Key)], CancellationToken.None);
                    Assert.Equal(changed, await VersionAsync());
                    await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(connection, [ImpatientStockUpdate]));
                    await transaction.RollbackAsync();
                });

                await RunAsync(connection, [ImpatientStockUpdate]);
                Assert.NotEqual(changed, await VersionAsync());
                return 0;
            });
        }

        [Fact]
        public async Task A_record_written_in_steps_in_one_transaction_is_all_or_nothing()
        {
            var connection = await CreateAsync();
            await using var services = Services(connection);
            using var _ = AmbientTenantContext.Use(Bound);
            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ShopContextAccess>();
            var unit = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();

            Task<int> WriteAsync(bool fail) => unit.ExecuteInTransactionAsync(
                async cancellationToken =>
                {
                    var product = new Product { Name = "Tea" };
                    db.Products.Add(product);
                    await unit.CommitAsync(cancellationToken);
                    // The identifier is the database's and is known before the transaction ends.
                    Assert.NotEqual(Guid.Empty, product.Id);
                    db.Stock.Add(new ProductStock { Key = product.Key, Count = 1 });
                    await unit.CommitAsync(cancellationToken);
                    return fail ? throw new InvalidOperationException("the second step failed") : product.Key;
                },
                CancellationToken.None);

            await Assert.ThrowsAsync<InvalidOperationException>(() => WriteAsync(fail: true));
            db.ChangeTracker.Clear();
            Assert.Equal(0, await db.Products.CountAsync());
            Assert.Equal(0, await db.Stock.CountAsync());

            var key = await WriteAsync(fail: false);
            Assert.Equal(key, (await db.Stock.SingleAsync()).Key);
        }

        [Fact]
        public async Task The_readiness_check_names_what_is_not_as_the_model_says()
        {
            Assert.Null(await ReadyAsync([]));
            Assert.Equal(ReadinessReasons.NotReady, await ReadyAsync(["ALTER TABLE products DROP COLUMN name"]));
            Assert.Equal(ReadinessReasons.NotReady, await ReadyAsync(["DROP TABLE product_stock"]));
            Assert.Equal(ReadinessReasons.NotReady, await ReadyAsync(["INSERT INTO products (name, eolent_id) VALUES ('x', NULL)"]));
            Assert.Equal(ReadinessReasons.NotReady, await ReadyAsync(BreakIndex));
            // A column of the other application is none of our business.
            Assert.Null(await ReadyAsync(["ALTER TABLE products ADD extra int"]));
            // The bound tenant has to exist, when something knows which tenants there are.
            Assert.Equal(ReadinessReasons.NotReady, await ReadyAsync([], tenantExists: false));
        }

        private async Task<string?> ReadyAsync(IReadOnlyList<string> change, bool tenantExists = true)
        {
            var connection = await CreateAsync();
            foreach (var statement in change)
            {
                try
                {
                    await RunAsync(connection, [statement]);
                }
                catch (DbException) when (statement.Contains("CONCURRENTLY", StringComparison.Ordinal))
                {
                    // PostgreSQL leaves an invalid index behind when building it fails.
                }
            }

            await using var services = Services(connection, tenantExists);
            await using var scope = services.CreateAsyncScope();
            return await Assert.Single(scope.ServiceProvider.GetServices<IReadinessCheck>()).CheckAsync(CancellationToken.None);
        }
    }
}
