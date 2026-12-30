using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Eolent.Kernel.Data.Tests;

/// <summary>An application's own <see cref="IBoundTenantProvider"/> may be scoped: the filter, the save guard and the start-up check ask it in a scope.</summary>
public sealed class BoundTenantScopeTests
{
    private static readonly Guid Bound = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid Other = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");

    private sealed class Parcel
    {
        public Guid Id { get; set; }
    }

    private sealed class ParcelContext(DbContextOptions<ParcelContext> options, ITenantContext tenant) : EolentDbContext(options, tenant)
    {
        public DbSet<Parcel> Parcels => Set<Parcel>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<Parcel>().HasBoundTenant("depot");
        }
    }

    private sealed class Depot : IEolentModule
    {
        public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(
            """{ "manifestVersion": "0.2", "name": "depot", "version": "0.1.0", "entities": [ { "name": "Parcel", "tenancy": "boundTenant" } ] }""", "depot", options);

        public void ConfigureServices(IServiceCollection services)
        {
        }
    }

    // What the scope knows, as a provider that reads a database would.
    private sealed class Setting
    {
        public Guid Tenant { get; set; } = Bound;
    }

    private sealed class ScopedProvider(Setting setting) : IBoundTenantProvider
    {
        public Guid? BoundTenantOf(string moduleName) => setting.Tenant;
    }

    [Fact]
    public async Task A_scoped_provider_of_the_application_is_asked_in_the_scope_of_the_context()
    {
        var database = "bound_" + Guid.NewGuid().ToString("N");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEolent(b => b.AddModule(new Depot()));
        services.AddEolentTenancy();
        services.AddScoped<Setting>();
        services.AddScoped<IBoundTenantProvider, ScopedProvider>();
        services.AddEolentData<ParcelContext>((_, o) => o.UseInMemoryDatabase(database));
        await using var provider = services.BuildServiceProvider(validateScopes: true);

        await provider.GetServices<IHostedService>().Single(s => s.GetType().Name == "BoundTenantStartCheck").StartAsync(CancellationToken.None);

        using (AmbientTenantContext.Use(Bound))
        {
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ParcelContext>();
            db.Parcels.Add(new Parcel { Id = Guid.NewGuid() });
            await db.SaveChangesAsync();
            Assert.Single(await db.Parcels.ToListAsync());
        }

        // Another scope, another answer: the context follows the provider of its own scope.
        using (AmbientTenantContext.Use(Other))
        {
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ParcelContext>();
            Assert.Empty(await db.Parcels.ToListAsync());
            db.Parcels.Add(new Parcel { Id = Guid.NewGuid() });
            await Assert.ThrowsAsync<EolentException>(() => db.SaveChangesAsync());
            scope.ServiceProvider.GetRequiredService<Setting>().Tenant = Other;
            db.ChangeTracker.Clear();
            Assert.Single(await db.Parcels.ToListAsync());
        }
    }
}
