using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Tenants;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Eolent.Kernel.Tests.Tenants;

public sealed class BoundTenantTests
{
    private static readonly Guid Bound = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid Other = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");
    private static readonly Guid Admin = Guid.Parse("11111111-0000-4000-8000-000000000002");

    private const string Manifest = """
    {
      "manifestVersion": "0.2", "name": "shop", "version": "0.1.0",
      "permissions": [ { "name": "Shop.Products" }, { "name": "Shop.Products.Create", "parent": "Shop.Products" } ],
      "entities": [ { "name": "Product", "tenancy": "boundTenant" } ],
      "operations": [
        { "operationId": "shopProductsList", "method": "GET", "path": "/api/v1/products", "permission": "Shop.Products", "entity": "Product" },
        { "operationId": "shopProductsCreate", "method": "POST", "path": "/api/v1/products", "permission": "Shop.Products.Create", "entity": "Product" }
      ]
    }
    """;

    private sealed class Shop : IEolentModule
    {
        public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(Manifest, "shop", options);

        public void ConfigureServices(IServiceCollection services)
        {
        }
    }

    private static ServiceProvider Host(string? configured, TenancyMode mode = TenancyMode.MultiTenant)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Eolent:BoundTenants:shop"] = configured }).Build());
        services.AddEolent(b => b.AddModule(new Shop()));
        services.AddEolentTenancy(o =>
        {
            o.Mode = mode;
            o.BuiltInTenantId = mode == TenancyMode.SingleTenant ? Bound : null;
        });
        services.AddEolentAuthorization();
        services.AddSingleton<IGrantStore>(new InMemoryGrantStore());
        services.AddEolentBoundTenants();
        return services.BuildServiceProvider();
    }

    private static Task StartAsync(ServiceProvider services)
        => services.GetServices<IHostedService>().Single(s => s.GetType().Name == "BoundTenantStartCheck").StartAsync(CancellationToken.None);

    [Fact]
    public async Task The_setting_names_the_bound_tenant_and_a_single_deployment_has_its_own()
    {
        using var multi = Host(Bound.ToString());
        using var single = Host(null, TenancyMode.SingleTenant);

        Assert.Equal(Bound, multi.GetRequiredService<IBoundTenantProvider>().BoundTenantOf("shop"));
        Assert.Equal(Bound, single.GetRequiredService<IBoundTenantProvider>().BoundTenantOf("shop"));
        await StartAsync(multi);
        await StartAsync(single);
    }

    [Fact]
    public async Task A_multi_deployment_without_the_setting_does_not_start_and_a_wrong_value_is_refused()
    {
        using var missing = Host(null);
        using var wrong = Host("the-shop-tenant");

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(missing));
        Assert.Contains("\"shop\"", refused.Message, StringComparison.Ordinal);
        Assert.Contains("Eolent:BoundTenants:shop", Assert.Throws<InvalidOperationException>(() => wrong.GetRequiredService<IBoundTenantProvider>().BoundTenantOf("shop")).Message, StringComparison.Ordinal);
    }

    // A provider of an application's own, scoped like one that reads a database.
    private sealed class ScopedProvider : IBoundTenantProvider
    {
        public Guid? BoundTenantOf(string moduleName) => Bound;
    }

    [Fact]
    public async Task The_start_up_checks_take_a_provider_that_is_scoped()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddEolent(b => b.AddModule(new Shop()));
        services.AddEolentTenancy();
        services.AddScoped<IBoundTenantProvider, ScopedProvider>();
        services.AddEolentBoundTenants();
        await using var provider = services.BuildServiceProvider(validateScopes: true);

        await provider.GetServices<IHostedService>().Single(s => s.GetType().Name == "BoundTenantStartCheck").StartAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData(PrincipalKind.Host, null, false)]
    [InlineData(PrincipalKind.Host, "bbbbbbbb-0000-4000-8000-000000000002", false)]
    [InlineData(PrincipalKind.Host, "aaaaaaaa-0000-4000-8000-000000000001", true)]
    public async Task A_host_principal_creates_bound_rows_only_while_it_acts_in_the_bound_tenant(PrincipalKind kind, string? actingIn, bool passes)
    {
        using var services = Host(Bound.ToString());
        await using var scope = services.CreateAsyncScope();
        var bound = BoundCreatePermissions.Of(
            scope.ServiceProvider.GetRequiredService<IModuleCatalog>(), scope.ServiceProvider.GetRequiredService<IBoundTenantProvider>(), scope.ServiceProvider.GetRequiredService<ITenantContext>())!;
        using var _ = actingIn is null ? null : AmbientTenantContext.Use(Guid.Parse(actingIn));

        Assert.Equal(!passes, bound.Refuses(new Caller(kind, Admin, null), "Shop.Products.Create"));
        Assert.False(bound.Refuses(new Caller(kind, Admin, null), "Shop.Products"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_create_permission_passes_no_check_outside_the_bound_tenant_and_the_administrator_is_no_exception(bool bound)
    {
        using var services = Host(Bound.ToString());
        var grants = (InMemoryGrantStore)services.GetRequiredService<IGrantStore>();
        var tenant = bound ? Bound : Other;
        grants.Set(Admin, tenant, isTenantAdministrator: true);
        await using var scope = services.CreateAsyncScope();
        var checker = scope.ServiceProvider.GetRequiredService<IPermissionChecker>();
        var caller = new Caller(PrincipalKind.User, Admin, tenant);

        Assert.True(await checker.HasAsync(caller, "Shop.Products", CancellationToken.None));
        Assert.Equal(bound, await checker.HasAsync(caller, "Shop.Products.Create", CancellationToken.None));
        // The grants are unchanged: only the check refuses, and the access endpoint lists what passes.
        var effective = await checker.GetEffectivePermissionsAsync(caller, CancellationToken.None);
        Assert.Contains("Shop.Products.Create", effective);
        Assert.Equal(bound, checker.Usable(caller, effective).Contains("Shop.Products.Create"));
        Assert.Contains("Shop.Products", checker.Usable(caller, effective));
    }
}
