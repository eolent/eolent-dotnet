using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Idempotency;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Eolent.Kernel.AspNetCore.Tests;

/// <summary>The import operation through the real pipeline (spec/import.md sections 2 and 7): permissions, the request as a whole, the limit, the answer and the description. The engine runs on the database providers.</summary>
public sealed class ImportEndpointTests
{
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid Both = Guid.Parse("11111111-0000-4000-8000-000000000001");
    private static readonly Guid Creator = Guid.Parse("11111111-0000-4000-8000-000000000002");
    private static readonly Guid Importer = Guid.Parse("11111111-0000-4000-8000-000000000003");

    private sealed record OrderBody(string? Number, string? Title);

    private sealed class Directory : ITenantDirectory
    {
        public Task<TenantInfo?> FindByIdAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(id == Tenant ? new TenantInfo(id, "acme", TenantStatus.Active, "Acme") : null);

        public Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(null);
    }

    private sealed class Module(string entity, string permissions) : IEolentModule
    {
        public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(
            $$"""{ "manifestVersion": "0.2", "name": "shop", "version": "0.1.0", "permissions": [ { "name": "Shop.Orders", "displayName": "Orders" }, {{permissions}} ], "entities": [ {{entity}} ] }""", "shop", options);

        public void ConfigureServices(IServiceCollection services)
        {
        }
    }

    private const string Entity = """{ "name": "Order", "import": true }""";
    private const string Permissions = """{ "name": "Shop.Orders.Create", "parent": "Shop.Orders" }, { "name": "Shop.Orders.Import", "parent": "Shop.Orders" }""";

    // Runs a batch as the data layer would, without a database: what is created is only counted.
    private sealed class Unit : IUnitOfWork, IUnitOfWorkBatch
    {
        public List<string?> Created { get; } = [];

        public int Commits { get; set; }

        public Task CommitAsync(CancellationToken cancellationToken)
        {
            Commits++;
            return Task.CompletedTask;
        }

        public Task<T> ExecuteBatchAsync<T>(Func<IUnitOfWorkBatch, CancellationToken, Task<T>> work, Func<T, bool> keep, CancellationToken cancellationToken) => work(this, cancellationToken);

        public Task RunAsync(Func<CancellationToken, Task> item, CancellationToken cancellationToken) => item(cancellationToken);
    }

    private sealed class Trail : IAuditTrail
    {
        public void RecordAction(string moduleName, string entity, string? resourceId, string action)
        {
        }

        public List<(string Module, string Entity, int Count)> Imports { get; } = [];

        public void RecordImport(string moduleName, string entity, int count) => Imports.Add((moduleName, entity, count));
    }

    private sealed class Store : IIdempotencyStore
    {
        public int Finds { get; set; }

        public Task<IdempotencyRecord?> FindAsync(string subject, string key, CancellationToken cancellationToken)
        {
            Finds++;
            return Task.FromResult<IdempotencyRecord?>(null);
        }

        public void Claim(string subject, string key, string requestHash)
        {
        }

        public Task<bool> CompleteAsync(string subject, string key, IdempotencyResponse response, CancellationToken cancellationToken) => Task.FromResult(true);

        public Task ReleaseAsync(string subject, string key, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private static async Task<IHost> StartAsync(Unit unit, Store? store = null, int? maxRows = null, long? maxBytes = null, Trail? trail = null, bool auditLog = true)
    {
        var grants = new InMemoryGrantStore();
        grants.Set(Both, Tenant, false, "Shop.Orders.Create", "Shop.Orders.Import");
        grants.Set(Creator, Tenant, false, "Shop.Orders.Create");
        grants.Set(Importer, Tenant, false, "Shop.Orders.Import");
        var host = new HostBuilder()
            .ConfigureAppConfiguration(c => c.AddInMemoryCollection(new Dictionary<string, string?> { ["Eolent:Import:MaxRows"] = maxRows?.ToString(System.Globalization.CultureInfo.InvariantCulture) }))
            .ConfigureWebHost(web => (maxBytes is null ? web.UseTestServer() : web.UseKestrel(k => k.Limits.MaxRequestBodySize = maxBytes).UseUrls("http://127.0.0.1:0"))
            .ConfigureServices(services =>
            {
                services.AddLogging();
                services.AddRouting();
                services.AddEolent(b => b.AddModule(new Module(Entity, Permissions)));
                services.AddEolentTenancy();
                services.AddEolentAuthorization();
                services.AddSingleton<ITenantDirectory, Directory>();
                services.AddSingleton<IGrantStore>(grants);
                services.AddSingleton<IFeatureOverrideStore, InMemoryFeatureOverrideStore>();
                services.AddSingleton<IUnitOfWork>(unit);
                if (auditLog)
                {
                    services.AddSingleton<IAuditTrail>(trail ?? new Trail());
                }

                services.AddSingleton<IIdempotencyStore>(store ?? new Store());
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
                app.UseEndpoints(endpoints => endpoints.MapImport(new ImportAction<OrderBody>
                {
                    Module = "shop",
                    Entity = "Order",
                    CollectionPath = "/api/v1/orders",
                    OperationPrefix = "shopOrders",
                    ImportPermission = "Shop.Orders.Import",
                    CreatePermission = "Shop.Orders.Create",
                    Validate = static body =>
                    {
                        if (body.Title is null)
                        {
                            throw new EolentValidationException([ValidationItem.Required("/title")]);
                        }
                    },
                    Create = (_, body, _) =>
                    {
                        unit.Created.Add(body.Number);
                        return Task.FromResult<object>(Guid.NewGuid());
                    },
                }));
            }));
        return await host.StartAsync();
    }

    private static async Task<(int Status, JsonElement Body)> SendAsync(IHost host, Guid user, string body, string? key = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/orders/actions/import") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("X-Test-Sub", user.ToString());
        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        var response = await host.GetTestClient().SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return ((int)response.StatusCode, text.StartsWith('{') ? JsonElement.Parse(text) : default);
    }

    [Fact]
    public async Task An_import_is_recorded_in_the_audit_log_with_the_number_of_records_and_a_check_is_not()
    {
        var unit = new Unit();
        var trail = new Trail();
        using var host = await StartAsync(unit, trail: trail);

        await SendAsync(host, Both, """{ "dryRun": true, "rows": [ { "title": "A" }, { "title": "B" } ] }""");
        Assert.Empty(trail.Imports);
        var (status, body) = await SendAsync(host, Both, """{ "dryRun": false, "rows": [ { "title": "A" }, { "title": "B" } ] }""");

        Assert.Equal((200, 2), (status, body.GetProperty("created").GetInt32()));
        Assert.Equal([("shop", "Order", 2)], trail.Imports);
    }

    [Fact]
    public async Task An_application_without_the_audit_log_imports_too()
    {
        var unit = new Unit();
        using var host = await StartAsync(unit, auditLog: false);

        var (status, body) = await SendAsync(host, Both, """{ "dryRun": false, "rows": [ { "number": "1", "title": "A" } ] }""");

        Assert.Equal((200, 1), (status, body.GetProperty("created").GetInt32()));
        Assert.Equal(["1"], unit.Created);
        Assert.Equal(1, unit.Commits);
    }

    [Fact]
    public async Task It_needs_both_permissions_before_the_body_is_looked_at()
    {
        var unit = new Unit();
        using var host = await StartAsync(unit);

        foreach (var user in new[] { Creator, Importer })
        {
            var (status, body) = await SendAsync(host, user, "not a body");
            Assert.Equal((403, "Eolent.Forbidden"), (status, body.GetProperty("code").GetString()));
        }

        Assert.Empty(unit.Created);
    }

    [Theory]
    [InlineData("""{ "rows": [ {} ] }""", "Eolent.Validation.Required", "/dryRun")]
    [InlineData("""{ "dryRun": "yes", "rows": [ {} ] }""", "Eolent.Validation.Invalid", "/dryRun")]
    [InlineData("""{ "dryRun": true }""", "Eolent.Validation.Required", "/rows")]
    [InlineData("""{ "dryRun": true, "rows": {} }""", "Eolent.Validation.Invalid", "/rows")]
    [InlineData("""{ "dryRun": true, "rows": [] }""", "Eolent.Validation.Required", "/rows")]
    [InlineData("""{ "dryRun": true, "rows": [ {}, 1 ] }""", "Eolent.Validation.Invalid", "/rows/1")]
    [InlineData("""{ "dryRun": false, "rows": [ {}, {}, {} ] }""", "Eolent.Validation.OutOfRange", "/rows")]
    [InlineData("""[ 1 ]""", "Eolent.Validation.Malformed", null)]
    public async Task A_request_that_is_wrong_as_a_whole_is_400(string request, string code, string? path)
    {
        var unit = new Unit();
        using var host = await StartAsync(unit, maxRows: 2);

        var (status, body) = await SendAsync(host, Both, request);

        Assert.Equal((400, "Eolent.Validation"), (status, body.GetProperty("code").GetString()));
        var item = Assert.Single(body.GetProperty("errors").EnumerateArray().ToList());
        Assert.Equal((code, path), (item.GetProperty("code").GetString(), item.TryGetProperty("pointer", out var at) ? at.GetString() : null));
        Assert.Empty(unit.Created);
    }

    [Fact]
    public async Task A_body_over_the_limit_of_the_web_server_is_413()
    {
        // The test server has no limit of its own, so this one runs on Kestrel.
        var unit = new Unit();
        using var host = await StartAsync(unit, maxBytes: 200);
        using var client = new HttpClient { BaseAddress = new Uri(host.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.Single()) };
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/orders/actions/import")
        {
            Content = new StringContent("{ \"dryRun\": false, \"rows\": [ { \"title\": \"" + new string('a', 300) + "\" } ] }", Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-Test-Sub", Both.ToString());

        using var response = await client.SendAsync(request);

        Assert.Equal(413, (int)response.StatusCode);
        Assert.Equal("Eolent.PayloadTooLarge", JsonElement.Parse(await response.Content.ReadAsStringAsync()).GetProperty("code").GetString());
        Assert.Empty(unit.Created);
    }

    [Fact]
    public async Task A_wrong_row_is_200_with_a_localized_error_and_the_counts_of_the_kind_of_request()
    {
        using var host = await StartAsync(new Unit());

        var (status, check) = await SendAsync(host, Both, """{ "dryRun": true, "rows": [ { "title": "a" }, { "number": "2" } ] }""");
        Assert.Equal(200, status);
        Assert.True(check.GetProperty("dryRun").GetBoolean());
        Assert.Equal(1, check.GetProperty("wouldCreate").GetInt32());
        Assert.False(check.TryGetProperty("created", out _));
        Assert.False(check.TryGetProperty("errorsTruncated", out _));
        var error = Assert.Single(check.GetProperty("errors").EnumerateArray().ToList());
        Assert.Equal((2, "title", "Eolent.Validation.Required", "A value is required."), (error.GetProperty("row").GetInt32(), error.GetProperty("field").GetString(), error.GetProperty("code").GetString(), error.GetProperty("detail").GetString()));

        var (_, done) = await SendAsync(host, Both, """{ "dryRun": false, "rows": [ { "title": "a" } ] }""");
        Assert.Equal(1, done.GetProperty("created").GetInt32());
        Assert.False(done.TryGetProperty("wouldCreate", out _));
    }

    [Fact]
    public async Task A_check_ignores_the_idempotency_key()
    {
        var store = new Store();
        using var host = await StartAsync(new Unit(), store);

        Assert.Equal(200, (await SendAsync(host, Both, """{ "dryRun": true, "rows": [ { "title": "a" } ] }""", key: "not a valid key")).Status);
        Assert.Equal(0, store.Finds);
        Assert.Equal(200, (await SendAsync(host, Both, """{ "dryRun": false, "rows": [ { "title": "a" } ] }""", key: "k1")).Status);
        Assert.Equal(1, store.Finds);
    }

    [Fact]
    public async Task The_description_names_the_import_permission_and_the_answer()
    {
        using var host = await StartAsync(new Unit());

        var description = OpenApiDocument.Build(host.Services.GetServices<EndpointDataSource>(), new OpenApiOptions());

        var operation = description["paths"]!["/api/v1/orders/actions/import"]!["post"]!;
        Assert.Equal("shopOrdersImport", operation["operationId"]!.GetValue<string>());
        Assert.Equal("Shop.Orders.Import", operation["x-eolent-permission"]!.GetValue<string>());
        var request = operation["requestBody"]!["content"]!["application/json"]!["schema"]!["properties"]!;
        Assert.NotNull(request["dryRun"]);
        Assert.NotNull(request["rows"]);
        var answer = operation["responses"]!["200"]!["content"]!["application/json"]!["schema"]!["properties"]!;
        Assert.NotNull(answer["wouldCreate"]);
        Assert.NotNull(operation["responses"]!["413"]);
    }

    [Theory]
    [InlineData("""{ "name": "Order" }""", Permissions)]
    [InlineData(Entity, """{ "name": "Shop.Orders.Create", "parent": "Shop.Orders" }""")]
    [InlineData(Entity, """{ "name": "Shop.Orders.Import", "parent": "Shop.Orders", "scope": "host" }""")]
    public async Task A_host_cannot_map_an_import_that_the_manifest_does_not_declare(string entity, string permissions)
    {
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            using var host = await new HostBuilder().ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddEolent(b => b.AddModule(new Module(entity, permissions)));
                })
                .Configure(app =>
                {
                    app.UseRouting();
                    app.UseEndpoints(endpoints => endpoints.MapImport(new ImportAction<OrderBody>
                    {
                        Module = "shop",
                        Entity = "Order",
                        CollectionPath = "/api/v1/orders",
                        OperationPrefix = "shopOrders",
                        ImportPermission = "Shop.Orders.Import",
                        CreatePermission = "Shop.Orders.Create",
                        Validate = static _ => { },
                        Create = static (_, _, _) => Task.FromResult<object>(1),
                    }));
                })).StartAsync();
        });
    }

    [Fact]
    public async Task An_application_with_no_module_maps_an_import_to_read_its_endpoints()
    {
        using var host = await new HostBuilder().ConfigureWebHost(web => web
            .UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddEolent(static _ => { });
            })
            .Configure(app =>
            {
                app.UseRouting();
                app.UseEndpoints(endpoints => endpoints.MapImport(new ImportAction<OrderBody>
                {
                    Module = "shop",
                    Entity = "Order",
                    CollectionPath = "/api/v1/orders",
                    OperationPrefix = "shopOrders",
                    ImportPermission = "Shop.Orders.Import",
                    CreatePermission = "Shop.Orders.Create",
                    Validate = static _ => { },
                    Create = static (_, _, _) => Task.FromResult<object>(1),
                }));
            })).StartAsync();
    }
}
