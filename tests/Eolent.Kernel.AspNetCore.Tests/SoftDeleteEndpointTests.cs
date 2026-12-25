using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Tenants;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Eolent.Kernel.AspNetCore.Tests;

/// <summary>The restore and purge operations and <c>filter[deleted]</c> through the real pipeline (spec/soft-delete.md sections 4 and 5).</summary>
public sealed class SoftDeleteEndpointTests
{
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid Restorer = Guid.Parse("11111111-0000-4000-8000-000000000001");
    private static readonly Guid Purger = Guid.Parse("11111111-0000-4000-8000-000000000002");
    private static readonly Guid Plain = Guid.Parse("11111111-0000-4000-8000-000000000003");
    private const string Live = "11111111-1111-4111-8111-111111111111";
    private const string DeletedId = "22222222-2222-4222-8222-222222222222";

    private sealed record Order(string Id, string Name);

    private sealed class Directory : ITenantDirectory
    {
        public Task<TenantInfo?> FindByIdAsync(Guid id, System.Threading.CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(id == Tenant ? new TenantInfo(id, "acme", TenantStatus.Active, "Acme") : null);

        public Task<TenantInfo?> FindBySlugAsync(string slug, System.Threading.CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(null);
    }

    private sealed class Module : IEolentModule
    {
        private const string Manifest = """
            { "manifestVersion": "0.2", "name": "shop", "version": "0.1.0",
              "permissions": [
                { "name": "Shop.Orders", "displayName": "Orders" },
                { "name": "Shop.Orders.Read", "parent": "Shop.Orders" },
                { "name": "Shop.Orders.Restore", "parent": "Shop.Orders" },
                { "name": "Shop.Orders.Purge", "parent": "Shop.Orders" } ],
              "entities": [{ "name": "Order", "softDelete": true }] }
            """;

        public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(Manifest, "shop", options);

        public void ConfigureServices(IServiceCollection services)
        {
        }
    }

    private sealed class Calls
    {
        public List<string> Log { get; } = [];
    }

    private static async Task<IHost> StartAsync(Calls calls)
    {
        var grants = new InMemoryGrantStore();
        grants.Set(Restorer, Tenant, false, "Shop.Orders.Read", "Shop.Orders.Restore");
        grants.Set(Purger, Tenant, false, "Shop.Orders.Read", "Shop.Orders.Purge");
        grants.Set(Plain, Tenant, false, "Shop.Orders.Read");
        var host = new HostBuilder().ConfigureWebHost(web => web
            .UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddLogging();
                services.AddRouting();
                services.AddEolent(b => b.AddModule(new Module()));
                services.AddEolentTenancy();
                services.AddEolentAuthorization();
                services.AddSingleton<ITenantDirectory, Directory>();
                services.AddSingleton<IGrantStore>(grants);
                services.AddSingleton<IFeatureOverrideStore, InMemoryFeatureOverrideStore>();
            })
            .Configure(app =>
            {
                app.UseEolentProblemDetails();
                app.Use(async (context, next) =>
                {
                    if (context.Request.Headers.TryGetValue("X-Test-Sub", out var sub))
                    {
                        context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(EolentClaims.Subject, sub.ToString()), new Claim(EolentClaims.Tenant, Tenant.ToString())], "test"));
                    }

                    await next(context);
                });
                app.UseRouting();
                app.UseEolentAuthenticationCheck();
                app.UseEolentTenancy();
                app.UseEolentAuthorization();
                app.UseEndpoints(endpoints =>
                {
                    endpoints.MapSoftDeleteActions(new SoftDeleteActions<Order>
                    {
                        Module = "shop",
                        Entity = "Order",
                        RecordPath = "/api/v1/orders/{orderId}",
                        OperationPrefix = "shopOrders",
                        RestorePermission = "Shop.Orders.Restore",
                        PurgePermission = "Shop.Orders.Purge",
                        Restore = (_, id) =>
                        {
                            calls.Log.Add("restore " + id);
                            return id == DeletedId ? Task.FromResult(new Order(id, "back")) : throw EolentException.NotFound();
                        },
                        Purge = (_, id) =>
                        {
                            calls.Log.Add("purge " + id);
                            return id == DeletedId ? Task.CompletedTask : throw EolentException.NotFound();
                        },
                    });
                    var spec = new ListQuerySpec { Filterable = [SoftDeleteEndpoints.DeletedFilter], DefaultSort = new ListSort("name", false), Sortable = ["name"] };
                    endpoints.MapGet("/api/v1/orders", (Func<HttpContext, Task<IResult>>)(async http =>
                    {
                        var request = ListQueryParser.Parse(http.Request, spec);
                        return Results.Ok(new { deleted = await SoftDeleteEndpoints.RequestsDeletedAsync(http, request, "Shop.Orders.Restore", "Shop.Orders.Purge") });
                    })).RequirePermission("Shop.Orders.Read");
                });
            }));
        return await host.StartAsync();
    }

    private static async Task<(int Status, JsonElement Body)> SendAsync(IHost host, HttpMethod method, string url, Guid? user)
    {
        using var request = new HttpRequestMessage(method, url);
        if (user is { } id)
        {
            request.Headers.Add("X-Test-Sub", id.ToString());
        }

        var response = await host.GetTestClient().SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return ((int)response.StatusCode, text.StartsWith('{') ? JsonElement.Parse(text) : default);
    }

    [Fact]
    public async Task Restore_needs_its_permission_answers_the_record_and_is_404_for_a_record_that_is_not_deleted()
    {
        var calls = new Calls();
        using var host = await StartAsync(calls);

        Assert.Equal(403, (await SendAsync(host, HttpMethod.Post, $"/api/v1/orders/{DeletedId}/actions/restore", Purger)).Status);
        Assert.Empty(calls.Log);
        var (status, body) = await SendAsync(host, HttpMethod.Post, $"/api/v1/orders/{DeletedId}/actions/restore", Restorer);
        Assert.Equal(200, status);
        Assert.Equal("back", body.GetProperty("name").GetString());
        Assert.Equal(404, (await SendAsync(host, HttpMethod.Post, $"/api/v1/orders/{Live}/actions/restore", Restorer)).Status);
    }

    [Fact]
    public async Task Purge_needs_its_permission_answers_204_and_a_restorer_cannot_purge()
    {
        var calls = new Calls();
        using var host = await StartAsync(calls);

        Assert.Equal(403, (await SendAsync(host, HttpMethod.Post, $"/api/v1/orders/{DeletedId}/actions/purge", Restorer)).Status);
        Assert.Equal(204, (await SendAsync(host, HttpMethod.Post, $"/api/v1/orders/{DeletedId}/actions/purge", Purger)).Status);
        Assert.Equal(404, (await SendAsync(host, HttpMethod.Post, $"/api/v1/orders/{Live}/actions/purge", Purger)).Status);
        Assert.Equal([$"purge {DeletedId}", $"purge {Live}"], calls.Log);
    }

    [Fact]
    public async Task The_deleted_list_needs_restore_or_purge()
    {
        using var host = await StartAsync(new Calls());

        Assert.Equal(403, (await SendAsync(host, HttpMethod.Get, "/api/v1/orders?filter[deleted]=true", Plain)).Status);
        Assert.True((await SendAsync(host, HttpMethod.Get, "/api/v1/orders?filter[deleted]=true", Restorer)).Body.GetProperty("deleted").GetBoolean());
        Assert.True((await SendAsync(host, HttpMethod.Get, "/api/v1/orders?filter%5Bdeleted%5D=TRUE", Purger)).Body.GetProperty("deleted").GetBoolean());
    }

    [Fact]
    public async Task Deleted_false_is_the_same_as_no_filter_and_any_other_value_is_400()
    {
        using var host = await StartAsync(new Calls());

        Assert.False((await SendAsync(host, HttpMethod.Get, "/api/v1/orders?filter[deleted]=false", Plain)).Body.GetProperty("deleted").GetBoolean());
        Assert.False((await SendAsync(host, HttpMethod.Get, "/api/v1/orders", Plain)).Body.GetProperty("deleted").GetBoolean());
        Assert.Equal(400, (await SendAsync(host, HttpMethod.Get, "/api/v1/orders?filter[deleted]=maybe", Plain)).Status);
    }
}
