using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Tenants;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Eolent.Kernel.AspNetCore.Tests;

/// <summary>A single deployment through the whole pipeline (spec/tenancy.md section 2a, hub ADR 0017).</summary>
public sealed class SingleModePipelineTests
{
    private static readonly Guid BuiltIn = Guid.Parse("5e1f0f7e-3b0e-4b8c-8f6f-1a2d6f7c9e10");
    private static readonly Guid Other = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");
    private static readonly Guid Jana = Guid.Parse("11111111-0000-4000-8000-000000000001");

    private sealed class Module : IEolentModule
    {
        private const string Manifest = """
            { "manifestVersion": "0.2", "name": "shop", "version": "0.1.0",
              "permissions": [
                { "name": "Shop.Orders", "displayName": "Orders" },
                { "name": "Shop.Admin", "scope": "host" } ] }
            """;

        public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(Manifest, "shop", options);

        public void ConfigureServices(IServiceCollection services)
        {
        }
    }

    private sealed class Tenants : IEolentModule
    {
        private const string Manifest = """
            { "manifestVersion": "0.2", "name": "tenants", "version": "0.1.0", "permissions": [{ "name": "Tenants.Tenants", "scope": "host" }] }
            """;

        public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(Manifest, "tenants", options);

        public void ConfigureServices(IServiceCollection services)
        {
        }
    }

    private static async Task<IHost> StartAsync(bool single = true, bool withTenantsModule = false)
    {
        var grants = new InMemoryGrantStore();
        grants.Set(Jana, BuiltIn, false, "Shop.Orders");
        var host = new HostBuilder().ConfigureWebHost(web => web
            .UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddLogging();
                services.AddRouting();
                services.AddEolent(b =>
                {
                    if (withTenantsModule)
                    {
                        b.AddModule(new Tenants());
                    }

                    b.AddModule(new Module());
                });
                services.AddEolentTenancy(o =>
                {
                    if (single)
                    {
                        o.Mode = TenancyMode.SingleTenant;
                        o.BuiltInTenantId = BuiltIn;
                        o.BuiltInTenantName = "Acme";
                    }
                });
                if (!single)
                {
                    services.AddSingleton<ITenantDirectory>(new BuiltInTenantDirectory(new TenancyOptions { Mode = TenancyMode.SingleTenant, BuiltInTenantId = BuiltIn }));
                }

                services.AddEolentAuthorization();
                services.AddSingleton<IGrantStore>(grants);
                services.AddSingleton<IFeatureOverrideStore>(new InMemoryFeatureOverrideStore());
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
                    endpoints.MapGet("/api/v1/orders", () => "orders").RequirePermission("Shop.Orders").EolentOperation("shop", "shopOrdersList", Tenancy.TenantScoped);
                    endpoints.MapGet("/api/v1/admin", () => "admin").RequirePermission("Shop.Admin").EolentOperation("shop", "shopAdminGet", Tenancy.None);
                    endpoints.MapGet("/api/v1/whoami", (ICallerAccessor accessor) => accessor.Current is { } c ? $"{c.Kind}:{c.TenantId}" : "nobody").EolentOperation("shop", "shopWhoamiGet", Tenancy.TenantScoped);
                    endpoints.MapGet("/api/v1/public", () => "public").EolentOperation("shop", "shopPublicGet", Tenancy.None);
                    endpoints.MapEolentAccess("shop");
                    endpoints.MapEolentOpenApi(o => o.CheckManifests = false);
                });
            }));
        return await host.StartAsync();
    }

    private static async Task<(int Status, JsonElement Body, string Text)> Get(IHost host, string url, Guid? sub = null, Guid? tenantClaim = null, string? tenantHeader = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (sub is { } s)
        {
            request.Headers.Add("X-Test-Sub", s.ToString());
        }

        if (tenantClaim is { } t)
        {
            request.Headers.Add("X-Test-Tenant", t.ToString());
        }

        if (tenantHeader is not null)
        {
            request.Headers.Add(TenantResolver.HeaderName, tenantHeader);
        }

        var response = await host.GetTestClient().SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return ((int)response.StatusCode, text.StartsWith('{') ? JsonElement.Parse(text) : default, text);
    }

    [Fact]
    public async Task A_token_without_tenant_id_is_a_user_of_the_built_in_tenant()
    {
        using var host = await StartAsync();

        var orders = await Get(host, "/api/v1/orders", Jana);
        var whoami = await Get(host, "/api/v1/whoami", Jana);
        var access = await Get(host, "/api/v1/me/access", Jana);

        Assert.Equal(200, orders.Status);
        Assert.Equal($"User:{BuiltIn}", whoami.Text);
        Assert.Equal(200, access.Status);
        Assert.Equal(BuiltIn, access.Body.GetProperty("tenantId").GetGuid());
        Assert.Equal("Acme", access.Body.GetProperty("tenantName").GetString());
        Assert.Equal("single", access.Body.GetProperty("tenancy").GetString());
        Assert.Contains("Shop.Orders", access.Body.GetProperty("permissions").EnumerateArray().Select(p => p.GetString()));
    }

    [Fact]
    public async Task A_token_naming_the_built_in_tenant_works_and_one_naming_another_tenant_is_refused_with_401()
    {
        using var host = await StartAsync();

        Assert.Equal(200, (await Get(host, "/api/v1/orders", Jana, BuiltIn)).Status);
        foreach (var url in new[] { "/api/v1/orders", "/api/v1/me/access" })
        {
            var refused = await Get(host, url, Jana, Other);
            Assert.Equal(401, refused.Status);
            Assert.Equal("Eolent.Unauthenticated", refused.Body.GetProperty("code").GetString());
        }
    }

    [Fact]
    public async Task A_token_naming_another_tenant_is_ignored_on_an_operation_that_needs_no_caller()
    {
        using var host = await StartAsync();

        Assert.Equal(200, (await Get(host, "/api/v1/public", Jana, Other)).Status);
        Assert.Equal(200, (await Get(host, "/api/v1/public", Jana, BuiltIn)).Status);
    }

    [Theory]
    [InlineData("bbbbbbbb-0000-4000-8000-000000000002")]
    [InlineData("not-a-tenant-id")]
    public async Task The_tenant_header_changes_nothing(string header)
    {
        using var host = await StartAsync();

        var access = await Get(host, "/api/v1/me/access", Jana, tenantHeader: header);

        Assert.Equal(200, access.Status);
        Assert.Equal(BuiltIn, access.Body.GetProperty("tenantId").GetGuid());
    }

    [Fact]
    public async Task A_host_only_operation_is_neither_served_nor_described()
    {
        using var host = await StartAsync();

        var admin = await Get(host, "/api/v1/admin", Jana);
        var description = await Get(host, "/openapi/v1.json");

        Assert.Equal(404, admin.Status);
        Assert.Equal("Eolent.NotFound", admin.Body.GetProperty("code").GetString());
        var paths = description.Body.GetProperty("paths");
        Assert.False(paths.TryGetProperty("/api/v1/admin", out _), "a host-only operation must not be described in a single deployment");
        Assert.True(paths.TryGetProperty("/api/v1/orders", out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_description_written_to_a_file_has_the_operations_the_host_serves(bool singleTenant)
    {
        // What a host's --openapi=<file> writes (eolent web sync types the web client from it) must be what /openapi/v1.json serves.
        using var host = await StartAsync(singleTenant);
        var sources = host.Services.GetRequiredService<Microsoft.AspNetCore.Routing.EndpointDataSource>();

        var file = OpenApiDocument.Build([sources], new OpenApiOptions(), OpenApiDocument.ServedOperations(host.Services));
        var served = await Get(host, "/openapi/v1.json");

        Assert.Equal(singleTenant, OpenApiDocument.ServedOperations(host.Services) is not null);
        Assert.Equal(
            served.Body.GetProperty("paths").EnumerateObject().Select(static p => p.Name).Order(StringComparer.Ordinal),
            file["paths"]!.AsObject().Select(static p => p.Key).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_multi_deployment_says_multi_and_still_describes_its_host_only_operations()
    {
        using var host = await StartAsync(single: false);

        var access = await Get(host, "/api/v1/me/access", Jana, BuiltIn);
        var description = await Get(host, "/openapi/v1.json");

        Assert.Equal("multi", access.Body.GetProperty("tenancy").GetString());
        Assert.True(description.Body.GetProperty("paths").TryGetProperty("/api/v1/admin", out _));
    }

    [Fact]
    public async Task The_tenants_module_is_refused_in_a_single_deployment()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(withTenantsModule: true));

        Assert.Contains("remove the tenants module", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_caller_of_a_token_without_tenant_id_depends_on_the_mode()
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(EolentClaims.Subject, Jana.ToString())], "test"));
        var single = new TenancyOptions { Mode = TenancyMode.SingleTenant, BuiltInTenantId = BuiltIn };
        var foreign = new ClaimsPrincipal(new ClaimsIdentity([new Claim(EolentClaims.Subject, Jana.ToString()), new Claim(EolentClaims.Tenant, Other.ToString())], "test"));

        Assert.Equal(new Caller(PrincipalKind.User, Jana, BuiltIn), ClaimsCaller.From(user, null, single));
        Assert.Equal(PrincipalKind.Host, ClaimsCaller.From(user, null)?.Kind);
        Assert.Null(ClaimsCaller.From(foreign, null, single));
    }

    [Fact]
    public void An_agent_without_tenant_id_acts_in_the_built_in_tenant_and_still_needs_on_behalf_of()
    {
        var single = new TenancyOptions { Mode = TenancyMode.SingleTenant, BuiltInTenantId = BuiltIn };
        var bot = Guid.Parse("22222222-0000-4000-8000-000000000001");
        var agent = new ClaimsPrincipal(new ClaimsIdentity([new Claim(EolentClaims.Subject, bot.ToString()), new Claim(EolentClaims.PrincipalType, "agent"), new Claim(EolentClaims.OnBehalfOf, Jana.ToString())], "test"));
        var alone = new ClaimsPrincipal(new ClaimsIdentity([new Claim(EolentClaims.Subject, bot.ToString()), new Claim(EolentClaims.PrincipalType, "agent")], "test"));

        Assert.Equal(new Caller(PrincipalKind.Agent, bot, BuiltIn, Jana), ClaimsCaller.From(agent, null, single));
        Assert.Null(ClaimsCaller.From(alone, null, single));
    }
}
