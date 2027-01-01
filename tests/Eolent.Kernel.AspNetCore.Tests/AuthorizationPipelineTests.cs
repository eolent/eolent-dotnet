using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Tenants;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Eolent.Kernel.AspNetCore.Tests;

/// <summary>The order of the checks of spec/permissions.md section 1 and the access endpoint, through the real pipeline.</summary>
public sealed class AuthorizationPipelineTests
{
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");
    private static readonly Guid Jana = Guid.Parse("11111111-0000-4000-8000-000000000001");
    private static readonly Guid Admin = Guid.Parse("11111111-0000-4000-8000-000000000002");
    private static readonly Guid Operator = Guid.Parse("11111111-0000-4000-8000-000000000003");
    private static readonly Guid Bot = Guid.Parse("22222222-0000-4000-8000-000000000001");

    private sealed class Directory : ITenantDirectory
    {
        public Task<TenantInfo?> FindByIdAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(id == TenantA || id == TenantB ? new TenantInfo(id, id == TenantA ? "acme" : "globex", TenantStatus.Active, id == TenantA ? "Acme Inc." : null) : null);

        public Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(null);
    }

    private sealed class Module : IEolentModule, IProvidesResources
    {
        private const string Manifest = """
            { "manifestVersion": "0.2", "name": "shop", "version": "0.1.0",
              "permissions": [
                { "name": "Shop.Orders", "displayName": "Orders" },
                { "name": "Shop.Orders.Read", "parent": "Shop.Orders" },
                { "name": "Shop.Admin", "scope": "host" } ],
              "features": [{ "name": "Shop.Premium", "valueType": "boolean", "default": false }, { "name": "Shop.Limit", "valueType": "integer", "default": 5 }] }
            """;

        public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(Manifest, "shop", options);

        public void ConfigureServices(IServiceCollection services)
        {
        }

        public IReadOnlyDictionary<string, Eolent.Kernel.Localization.ResourceFile> LoadResources(ModuleManifest manifest, ICollection<string> problems) => new Dictionary<string, Eolent.Kernel.Localization.ResourceFile>();
    }

    private sealed class Tenants : IEolentModule
    {
        private const string Manifest = """
            { "manifestVersion": "0.2", "name": "tenants", "version": "0.1.0",
              "permissions": [
                { "name": "Tenants.Tenants", "scope": "host" },
                { "name": "Tenants.Tenants.Switch", "parent": "Tenants.Tenants", "scope": "host" } ] }
            """;

        public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(Manifest, "tenants", options);

        public void ConfigureServices(IServiceCollection services)
        {
        }
    }

    /// <summary>Stands in for the audit of tenant switches, which these tests do not exercise (the audit module's tests do).</summary>
    private sealed class NoAudit : Eolent.Kernel.Audit.ITenantSwitchAuditor
    {
        public Task RecordAcceptedAsync(Eolent.Kernel.Authorization.Caller host, Guid tenantId, string? operationId, System.Threading.CancellationToken cancellationToken) => Task.CompletedTask;

        public Task RecordRefusedAsync(Eolent.Kernel.Authorization.Caller host, Eolent.Kernel.Audit.NamedTenant named, string? operationId, System.Threading.CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class NoWriter : Eolent.Kernel.Audit.IOutboxWriter
    {
        public Task WriteAsync(IReadOnlyList<Eolent.Kernel.Events.EventEnvelope> envelopes, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class BoundTo(Guid tenant) : IBoundTenantProvider
    {
        public Guid? BoundTenantOf(string moduleName) => tenant;
    }

    private sealed class Stores
    {
        public InMemoryGrantStore Grants { get; } = new();

        public InMemoryFeatureOverrideStore Overrides { get; } = new();
    }

    /// <summary>A resolver whose source of grants is down: resolving the record scope fails with 503, as with an external permission service that does not answer.</summary>
    private sealed class DownScopeResolver : Eolent.Kernel.RecordAccess.IRecordScopeResolver
    {
        public bool AnyOwnedEntity => true;

        public Task<Eolent.Kernel.RecordAccess.RecordScope> ResolveAsync(Caller caller, CancellationToken cancellationToken)
            => throw new Eolent.Kernel.Errors.EolentUnavailableException("The permission service did not answer.", new InvalidOperationException("down"));
    }

    /// <summary>A module whose rows belong to one tenant of the deployment (hub ADR 0017).</summary>
    private sealed class Depot : IEolentModule
    {
        private const string Manifest = """
            { "manifestVersion": "0.2", "name": "depot", "version": "0.1.0",
              "permissions": [ { "name": "Depot.Items" }, { "name": "Depot.Items.Create", "parent": "Depot.Items" } ],
              "entities": [ { "name": "Item", "tenancy": "boundTenant" } ],
              "operations": [
                { "operationId": "depotItemsList", "method": "GET", "path": "/api/v1/items", "permission": "Depot.Items", "entity": "Item" },
                { "operationId": "depotItemsCreate", "method": "POST", "path": "/api/v1/items", "permission": "Depot.Items.Create", "entity": "Item" } ] }
            """;

        public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(Manifest, "depot", options);

        public void ConfigureServices(IServiceCollection services)
        {
        }
    }

    private static async Task<(IHost Host, Stores Stores)> StartAsync(bool scopeSourceDown = false, Guid? depotTenant = null)
    {
        var stores = new Stores();
        var host = new HostBuilder().ConfigureWebHost(web => web
            .UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddLogging();
                services.AddRouting();
                services.AddEolent(b =>
                {
                    b.AddModule(new Tenants()).AddModule(new Module());
                    if (depotTenant is not null)
                    {
                        b.AddModule(new Depot());
                    }
                });
                if (depotTenant is { } bound)
                {
                    services.AddSingleton<IBoundTenantProvider>(new BoundTo(bound));
                }

                services.AddEolentTenancy();
                services.AddEolentAuthorization();
                services.AddEolentPermissionTenantSwitch();
                services.AddScoped<Eolent.Kernel.Audit.ITenantSwitchAuditor, NoAudit>();
                services.AddSingleton<Eolent.Kernel.Audit.IOutboxWriter, NoWriter>();
                services.AddSingleton<ITenantDirectory, Directory>();
                services.AddSingleton<IGrantStore>(stores.Grants);
                services.AddSingleton<IFeatureOverrideStore>(stores.Overrides);
                if (scopeSourceDown)
                {
                    services.AddSingleton<Eolent.Kernel.RecordAccess.IRecordScopeResolver, DownScopeResolver>();
                }
            })
            .Configure(app =>
            {
                app.UseEolentProblemDetails();
                app.Use(async (context, next) =>
                {
                    // A stand-in for authentication: the test says who the caller is with headers.
                    if (context.Request.Headers.TryGetValue("X-Test-Sub", out var sub))
                    {
                        var claims = new List<Claim> { new(EolentClaims.Subject, sub.ToString()) };
                        if (context.Request.Headers.TryGetValue("X-Test-Tenant", out var tenant))
                        {
                            claims.Add(new Claim(EolentClaims.Tenant, tenant.ToString()));
                        }

                        if (context.Request.Headers.TryGetValue("X-Test-Agent-For", out var user))
                        {
                            claims.Add(new Claim(EolentClaims.PrincipalType, "agent"));
                            claims.Add(new Claim(EolentClaims.OnBehalfOf, user.ToString()));
                        }

                        context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
                    }

                    await next(context);
                });
                app.UseRouting();
                app.UseEolentAuthenticationCheck();
                app.UseEolentTenancy();
                app.UseEolentAuthorization();
                app.UseEndpoints(endpoints =>
                {
                    endpoints.MapGet("/api/v1/orders", () => "orders").RequirePermission("Shop.Orders");
                    endpoints.MapGet("/api/v1/owned", () => Eolent.Kernel.RecordAccess.AmbientRecordScope.Current!.SeesAll("shop.Order") ? "all" : "own").RequirePermission("Shop.Orders");
                    endpoints.MapGet("/api/v1/orders/read", () => "read").RequirePermission("Shop.Orders.Read");
                    endpoints.MapGet("/api/v1/premium", () => "premium").RequirePermission("Shop.Orders").RequireFeature("Shop.Premium");
                    endpoints.MapGet("/api/v1/whoami", (ICallerAccessor accessor) => accessor.Current is { } c ? $"{c.Kind}:{c.Id}" : "nobody").WithMetadata(new EolentTenancyAttribute(Tenancy.None));
                    endpoints.MapGet("/api/v1/open", () => "open").WithMetadata(new EolentTenancyAttribute(Tenancy.None));
                    endpoints.MapEolentAccess();
                });
            }));
        return (await host.StartAsync(), stores);
    }

    private static async Task<(HttpResponseMessage Response, JsonElement Body)> Get(IHost host, string url, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        foreach (var (name, value) in headers)
        {
            request.Headers.Add(name, value);
        }

        var response = await host.GetTestClient().SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response, text.StartsWith('{') ? JsonElement.Parse(text) : default);
    }

    private static (string, string)[] AsUser(Guid user, Guid tenant) => [("X-Test-Sub", user.ToString()), ("X-Test-Tenant", tenant.ToString())];

    [Fact]
    public async Task Authentication_is_checked_before_the_tenant_is_resolved()
    {
        var (host, _) = await StartAsync();
        using (host)
        {
            // No token and no tenant: 401, not 400 TenantRequired.
            var (response, body) = await Get(host, "/api/v1/orders");

            Assert.Equal(401, (int)response.StatusCode);
            Assert.Equal("Eolent.Unauthenticated", body.GetProperty("code").GetString());
        }
    }

    [Fact]
    public async Task A_record_scope_that_cannot_be_resolved_fails_only_the_operation_that_reads_it()
    {
        var (host, stores) = await StartAsync(scopeSourceDown: true);
        using (host)
        {
            stores.Grants.Set(Admin, TenantA, false, "Shop.Orders");

            var (untouched, _) = await Get(host, "/api/v1/orders", AsUser(Admin, TenantA));
            var (reads, readsBody) = await Get(host, "/api/v1/owned", AsUser(Admin, TenantA));

            Assert.Equal(200, (int)untouched.StatusCode);
            Assert.Equal((503, "Eolent.Unavailable"), ((int)reads.StatusCode, readsBody.GetProperty("code").GetString()));
        }
    }

    [Fact]
    public async Task A_caller_without_the_permission_gets_403_forbidden_and_with_it_passes()
    {
        var (host, stores) = await StartAsync();
        using (host)
        {
            var (denied, deniedBody) = await Get(host, "/api/v1/orders", AsUser(Jana, TenantA));
            // A caller with the permission (a different one, so the cached denial of the first does not matter) passes.
            stores.Grants.Set(Admin, TenantA, false, "Shop.Orders");
            var (allowed, _) = await Get(host, "/api/v1/orders", AsUser(Admin, TenantA));

            Assert.Equal(403, (int)denied.StatusCode);
            Assert.Equal("Eolent.Forbidden", deniedBody.GetProperty("code").GetString());
            Assert.Equal(200, (int)allowed.StatusCode);
        }
    }

    [Fact]
    public async Task A_parent_permission_does_not_pass_the_check_for_a_child()
    {
        var (host, stores) = await StartAsync();
        using (host)
        {
            stores.Grants.Set(Jana, TenantA, false, "Shop.Orders");

            var (response, _) = await Get(host, "/api/v1/orders/read", AsUser(Jana, TenantA));

            Assert.Equal(403, (int)response.StatusCode);
        }
    }

    [Fact]
    public async Task The_permission_is_checked_before_the_feature_so_the_answer_does_not_depend_on_the_feature()
    {
        var (host, stores) = await StartAsync();
        using (host)
        {
            stores.Grants.Set(Admin, TenantA, false, "Shop.Orders");

            var (noPermission, noPermissionBody) = await Get(host, "/api/v1/premium", AsUser(Jana, TenantA));
            var (featureOff, featureOffBody) = await Get(host, "/api/v1/premium", AsUser(Admin, TenantA));
            stores.Overrides.Set(TenantA, "Shop.Premium", true);
            var (featureOn, _) = await Get(host, "/api/v1/premium", AsUser(Admin, TenantA));

            Assert.Equal("Eolent.Forbidden", noPermissionBody.GetProperty("code").GetString());
            Assert.Equal((403, "Eolent.FeatureDisabled"), ((int)featureOff.StatusCode, featureOffBody.GetProperty("code").GetString()));
            Assert.Equal(200, (int)featureOn.StatusCode);
            Assert.Equal(403, (int)noPermission.StatusCode);
        }
    }

    [Fact]
    public async Task A_host_principal_without_the_switching_permission_cannot_act_within_a_tenant_and_with_it_can()
    {
        var (host, stores) = await StartAsync();
        using (host)
        {
            stores.Grants.Set(Operator, TenantA, true, "Shop.Orders");
            var (denied, deniedBody) = await Get(host, "/api/v1/open", ("X-Test-Sub", Operator.ToString()), ("X-Eolent-Tenant", TenantA.ToString()));
            stores.Grants.Set(Operator, null, false, "Tenants.Tenants.Switch");
            var other = Guid.Parse("11111111-0000-4000-8000-0000000000aa");
            stores.Grants.Set(other, null, false, "Tenants.Tenants.Switch");
            var (allowed, _) = await Get(host, "/api/v1/open", ("X-Test-Sub", other.ToString()), ("X-Eolent-Tenant", TenantA.ToString()));

            Assert.Equal((403, "Eolent.Forbidden"), ((int)denied.StatusCode, deniedBody.GetProperty("code").GetString()));
            Assert.Equal(200, (int)allowed.StatusCode);
        }
    }

    [Fact]
    public async Task A_tenant_principal_with_a_host_grant_in_the_store_still_cannot_switch_tenants()
    {
        var (host, stores) = await StartAsync();
        using (host)
        {
            stores.Grants.Set(Jana, null, false, "Tenants.Tenants.Switch");

            var (response, body) = await Get(host, "/api/v1/open", ("X-Test-Sub", Jana.ToString()), ("X-Test-Tenant", TenantA.ToString()), ("X-Eolent-Tenant", TenantB.ToString()));

            Assert.Equal(403, (int)response.StatusCode);
            Assert.Equal("Eolent.TenantMismatch", body.GetProperty("code").GetString());
        }
    }

    [Fact]
    public async Task The_access_endpoint_returns_the_tenant_sorted_permissions_and_every_feature_and_is_never_cached()
    {
        var (host, stores) = await StartAsync();
        using (host)
        {
            stores.Grants.Set(Jana, TenantA, false, "Shop.Orders.Read", "Shop.Orders");
            stores.Overrides.Set(TenantA, "Shop.Limit", 9);

            var (response, body) = await Get(host, "/api/v1/me/access", AsUser(Jana, TenantA));

            Assert.Equal(200, (int)response.StatusCode);
            Assert.True(response.Headers.CacheControl?.Private);
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.Equal(TenantA.ToString(), body.GetProperty("tenantId").GetString());
            Assert.Equal(Jana.ToString(), body.GetProperty("userId").GetString());
            Assert.Equal("Acme Inc.", body.GetProperty("tenantName").GetString());
            Assert.Equal(["Shop.Orders", "Shop.Orders.Read"], body.GetProperty("permissions").EnumerateArray().Select(static p => p.GetString()));
            Assert.False(body.GetProperty("features").GetProperty("Shop.Premium").GetBoolean());
            Assert.Equal(9, body.GetProperty("features").GetProperty("Shop.Limit").GetInt32());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_access_endpoint_leaves_out_the_create_of_a_bound_tenant_entity_outside_its_tenant(bool inBoundTenant)
    {
        var tenant = inBoundTenant ? TenantA : TenantB;
        var (host, stores) = await StartAsync(depotTenant: TenantA);
        using (host)
        {
            stores.Grants.Set(Admin, tenant, isTenantAdministrator: true);

            var (response, body) = await Get(host, "/api/v1/me/access", AsUser(Admin, tenant));

            Assert.Equal(200, (int)response.StatusCode);
            var permissions = body.GetProperty("permissions").EnumerateArray().Select(static p => p.GetString()).ToList();
            Assert.Contains("Depot.Items", permissions);
            Assert.Equal(inBoundTenant, permissions.Contains("Depot.Items.Create"));
        }
    }

    [Fact]
    public async Task The_access_endpoint_leaves_the_tenant_name_out_when_the_directory_knows_none()
    {
        var (host, stores) = await StartAsync();
        using (host)
        {
            stores.Grants.Set(Jana, TenantB, false, "Shop.Orders.Read");

            var (response, body) = await Get(host, "/api/v1/me/access", AsUser(Jana, TenantB));

            Assert.Equal(200, (int)response.StatusCode);
            Assert.Equal(TenantB.ToString(), body.GetProperty("tenantId").GetString());
            Assert.False(body.TryGetProperty("tenantName", out _));
        }
    }

    [Fact]
    public async Task The_access_endpoint_names_the_user_an_agent_acts_for_and_leaves_the_user_id_out_for_a_host_principal()
    {
        var (host, stores) = await StartAsync();
        using (host)
        {
            stores.Grants.Set(Admin, TenantA, false, "Shop.Orders");
            stores.Grants.Set(Operator, null, false, "Tenants.Tenants.Switch");
            var (_, agent) = await Get(host, "/api/v1/me/access", ("X-Test-Sub", Bot.ToString()), ("X-Test-Tenant", TenantA.ToString()), ("X-Test-Agent-For", Admin.ToString()));
            var (hostResponse, hostBody) = await Get(host, "/api/v1/me/access", ("X-Test-Sub", Operator.ToString()), ("X-Eolent-Tenant", TenantA.ToString()));

            Assert.Equal(Admin.ToString(), agent.GetProperty("userId").GetString());
            Assert.Equal(200, (int)hostResponse.StatusCode);
            Assert.False(hostBody.TryGetProperty("userId", out _));
        }
    }

    [Fact]
    public async Task The_access_endpoint_needs_a_caller_and_a_tenant()
    {
        var (host, _) = await StartAsync();
        using (host)
        {
            var (anonymous, _) = await Get(host, "/api/v1/me/access");
            var (hostNoTenant, body) = await Get(host, "/api/v1/me/access", ("X-Test-Sub", Operator.ToString()));

            Assert.Equal(401, (int)anonymous.StatusCode);
            Assert.Equal((400, "Eolent.TenantRequired"), ((int)hostNoTenant.StatusCode, body.GetProperty("code").GetString()));
        }
    }

    [Fact]
    public async Task An_agent_passes_only_what_the_user_holds_and_was_granted_to_the_agent()
    {
        var (host, stores) = await StartAsync();
        using (host)
        {
            stores.Grants.Set(Admin, TenantA, true);
            stores.Grants.Set(Bot, TenantA, false, "Shop.Orders.Read");

            var (ok, _) = await Get(host, "/api/v1/orders/read", ("X-Test-Sub", Bot.ToString()), ("X-Test-Tenant", TenantA.ToString()), ("X-Test-Agent-For", Admin.ToString()));
            var (denied, _) = await Get(host, "/api/v1/orders", ("X-Test-Sub", Bot.ToString()), ("X-Test-Tenant", TenantA.ToString()), ("X-Test-Agent-For", Admin.ToString()));

            Assert.Equal(200, (int)ok.StatusCode);
            Assert.Equal(403, (int)denied.StatusCode);
        }
    }

    [Fact]
    public async Task A_token_with_a_malformed_tenant_claim_is_unauthenticated_never_a_host_principal()
    {
        var (host, stores) = await StartAsync();
        using (host)
        {
            stores.Grants.Set(Jana, null, false, "Tenants.Tenants.Switch");

            var (response, body) = await Get(host, "/api/v1/open", ("X-Test-Sub", Jana.ToString()), ("X-Test-Tenant", "not-a-guid"), ("X-Eolent-Tenant", TenantA.ToString()));
            var (guarded, _) = await Get(host, "/api/v1/orders", ("X-Test-Sub", Jana.ToString()), ("X-Test-Tenant", "not-a-guid"));

            // The tenant resolution reads the same claim and rejects it first; the authorization layer never reads it as a host principal either.
            Assert.Equal(401, (int)response.StatusCode);
            Assert.Equal("Eolent.Unauthenticated", body.GetProperty("code").GetString());
            Assert.Equal(401, (int)guarded.StatusCode);
        }
    }

    [Fact]
    public async Task The_caller_accessor_gives_the_endpoint_the_caller_of_the_request()
    {
        var (host, _) = await StartAsync();
        using (host)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/whoami");
            request.Headers.Add("X-Test-Sub", Jana.ToString());
            request.Headers.Add("X-Test-Tenant", TenantA.ToString());
            using var anonymous = new HttpRequestMessage(HttpMethod.Get, "/api/v1/whoami");

            var named = await (await host.GetTestClient().SendAsync(request)).Content.ReadAsStringAsync();
            var nobody = await (await host.GetTestClient().SendAsync(anonymous)).Content.ReadAsStringAsync();

            Assert.Equal($"User:{Jana}", named);
            Assert.Equal("nobody", nobody);
        }
    }

    [Fact]
    public void UseEolentAuthorization_without_the_services_or_the_stores_is_refused_at_startup()
    {
        var bare = new ServiceCollection();
        bare.AddLogging();
        bare.AddRouting();
        bare.AddEolent(_ => { });
        using var bareProvider = bare.BuildServiceProvider();
        var noAuthorization = new Microsoft.AspNetCore.Builder.ApplicationBuilder(bareProvider);

        var noStores = new ServiceCollection();
        noStores.AddLogging();
        noStores.AddEolent(_ => { });
        noStores.AddEolentAuthorization();
        using var noStoresProvider = noStores.BuildServiceProvider();
        var withoutStores = new Microsoft.AspNetCore.Builder.ApplicationBuilder(noStoresProvider);

        Assert.Contains("AddEolentAuthorization", Assert.Throws<InvalidOperationException>(() => noAuthorization.UseEolentAuthorization()).Message, StringComparison.Ordinal);
        Assert.Contains("IGrantStore", Assert.Throws<InvalidOperationException>(() => withoutStores.UseEolentAuthorization()).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_access_endpoint_still_answers_when_the_authorization_middleware_is_not_in_the_pipeline()
    {
        var stores = new Stores();
        using var host = await new HostBuilder().ConfigureWebHost(web => web
            .UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddLogging();
                services.AddRouting();
                services.AddEolent(b => b.AddModule(new Tenants()).AddModule(new Module()));
                services.AddEolentTenancy();
                services.AddEolentAuthorization();
                services.AddSingleton<ITenantDirectory, Directory>();
                services.AddSingleton<IGrantStore>(stores.Grants);
                services.AddSingleton<IFeatureOverrideStore>(stores.Overrides);
            })
            .Configure(app =>
            {
                app.UseEolentProblemDetails();
                app.Use((context, next) =>
                {
                    context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(EolentClaims.Subject, Jana.ToString()), new Claim(EolentClaims.Tenant, TenantA.ToString())], "test"));
                    return next(context);
                });
                app.UseRouting();
                app.UseEolentTenancy();
                app.UseEndpoints(endpoints => endpoints.MapEolentAccess());
            })).StartAsync();
        stores.Grants.Set(Jana, TenantA, false, "Shop.Orders");

        var response = await host.GetTestClient().GetAsync("/api/v1/me/access");

        Assert.Equal(200, (int)response.StatusCode);
    }

    [Fact]
    public async Task An_operation_with_a_requirement_is_never_served_when_the_authorization_middleware_is_missing_from_the_pipeline()
    {
        var stores = new Stores();
        var handlerRan = false;
        using var host = await new HostBuilder().ConfigureWebHost(web => web
            .UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddLogging();
                services.AddRouting();
                services.AddEolent(b => b.AddModule(new Tenants()).AddModule(new Module()));
                services.AddEolentTenancy();
                services.AddEolentAuthorization();
                services.AddSingleton<ITenantDirectory, Directory>();
                services.AddSingleton<IGrantStore>(stores.Grants);
                services.AddSingleton<IFeatureOverrideStore>(stores.Overrides);
            })
            .Configure(app =>
            {
                app.UseEolentProblemDetails();
                app.Use((context, next) =>
                {
                    context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(EolentClaims.Subject, Jana.ToString()), new Claim(EolentClaims.Tenant, TenantA.ToString())], "test"));
                    return next(context);
                });
                app.UseRouting();
                app.UseEolentAuthenticationCheck();
                app.UseEolentTenancy();

                // The host forgot app.UseEolentAuthorization().
                app.UseEndpoints(endpoints => endpoints.MapGet("/api/v1/orders", () =>
                {
                    handlerRan = true;
                    return "secret orders";
                }).RequirePermission("Shop.Orders"));
            })).StartAsync();

        var response = await host.GetTestClient().GetAsync("/api/v1/orders");
        var text = await response.Content.ReadAsStringAsync();

        Assert.Equal(500, (int)response.StatusCode);
        Assert.False(handlerRan);
        Assert.DoesNotContain("secret", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_feature_gate_on_a_tenancy_none_operation_is_refused_when_the_endpoint_is_built()
    {
        var exception = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            using var host = await new HostBuilder().ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(services =>
                {
                    services.AddLogging();
                    services.AddRouting();
                })
                .Configure(app =>
                {
                    app.UseRouting();
                    app.UseEndpoints(endpoints => endpoints.MapGet("/x", () => "x").WithMetadata(new EolentTenancyAttribute(Tenancy.None)).RequireFeature("Shop.Premium"));
                })).StartAsync();
            await host.GetTestClient().GetAsync("/x");
        });

        Assert.Contains("tenantScoped", exception.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_authenticated_only_operation_is_never_served_to_an_anonymous_caller_even_without_any_eolent_security_middleware()
    {
        var handlerRan = false;
        using var host = await new HostBuilder().ConfigureWebHost(web => web
            .UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddLogging();
                services.AddRouting();
                services.AddEolent(_ => { });
            })
            .Configure(app =>
            {
                app.UseEolentProblemDetails();
                app.UseRouting();
                app.UseEndpoints(endpoints => endpoints.MapGet("/me", () =>
                {
                    handlerRan = true;
                    return "mine";
                }).RequireAuthenticatedCaller());
            })).StartAsync();

        var response = await host.GetTestClient().GetAsync("/me");

        Assert.Equal(401, (int)response.StatusCode);
        Assert.False(handlerRan);
    }
}
