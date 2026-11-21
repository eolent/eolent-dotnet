using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Audit.Api;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Data;
using Eolent.Kernel.Events;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Eolent.Shop.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Eolent.Audit.Tests;

/// <summary>The read operations of the audit log through the real pipeline: permission, tenant isolation, paging, filters, sorting (spec/audit.md section 6).</summary>
public sealed class AuditApiTests : IDisposable
{
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");
    private static readonly Guid Reader = Guid.Parse("11111111-0000-4000-8000-000000000001");
    private static readonly Guid Writer = Guid.Parse("11111111-0000-4000-8000-000000000002");
    private static readonly Guid Outsider = Guid.Parse("11111111-0000-4000-8000-000000000003");

    private const string ShopManifest = """
        { "manifestVersion": "0.2", "name": "shop", "version": "0.1.0",
          "permissions": [{ "name": "Shop.Customers" }, { "name": "Shop.Customers.Create", "parent": "Shop.Customers" }],
          "features": [{ "name": "Shop.Premium", "valueType": "boolean", "default": false }],
          "entities": [{ "name": "Customer" }, { "name": "Region", "tenancy": "none" }, { "name": "Note", "auditing": false }],
          "operations": [
            { "operationId": "shopCustomersCreate", "method": "POST", "path": "/api/v1/customers", "permission": "Shop.Customers.Create", "entity": "Customer" },
            { "operationId": "shopPremiumList", "method": "GET", "path": "/api/v1/premium", "permission": "Shop.Customers.Create", "feature": "Shop.Premium", "entity": "Customer" } ] }
        """;

    private sealed class ShopModule : IEolentModule
    {
        public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(ShopManifest, "shop", options);

        public void ConfigureServices(IServiceCollection services)
        {
        }
    }

    private sealed class TenantsModule : IEolentModule
    {
        private const string Manifest = """
            { "manifestVersion": "0.2", "name": "tenants", "version": "0.1.0",
              "permissions": [{ "name": "Tenants.Tenants", "scope": "host" }, { "name": "Tenants.Tenants.Switch", "parent": "Tenants.Tenants", "scope": "host" }] }
            """;

        public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(Manifest, "tenants", options);

        public void ConfigureServices(IServiceCollection services)
        {
        }
    }

    private sealed class TestContext(DbContextOptions<TestContext> options, ITenantContext tenant, IModuleCatalog? catalog = null, IEnumerable<IModuleModel>? models = null)
        : EolentDbContext(options, tenant, catalog, models)
    {
        public DbSet<Customer> Customers => Set<Customer>();

        public DbSet<Region> Regions => Set<Region>();
    }

    private sealed class Directory : ITenantDirectory
    {
        public Task<TenantInfo?> FindByIdAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(id == TenantA || id == TenantB ? new TenantInfo(id, id == TenantA ? "acme" : "globex", TenantStatus.Active) : null);

        public Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(null);
    }

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private readonly InMemoryGrantStore _grants = new();
    private readonly Clock _clock = new(new DateTimeOffset(2026, 11, 21, 9, 0, 0, TimeSpan.Zero));
    private IHost? _host;

    public void Dispose() => _host?.Dispose();

    private async Task<IHost> StartAsync(Action<IServiceCollection>? configure = null)
    {
        var database = Guid.NewGuid().ToString();
        _grants.Set(Reader, TenantA, false, "Audit.AuditLogs.Read");
        _grants.Set(Outsider, TenantA, false, "Audit.AuditLogs");
        _grants.Set(Writer, TenantA, false, "Shop.Customers.Create");
        _host = await new HostBuilder().ConfigureWebHost(web => web
            .UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddLogging();
                services.AddRouting();
                services.AddEolent(b =>
                {
                    b.AddModule(new AuditModule());
                    b.AddModule(new ShopModule());
                    b.AddModule(new TenantsModule());
                });
                services.AddEolentTenancy();
                services.AddEolentAuthorization();
                services.AddEolentPermissionTenantSwitch();
                services.AddEolentListQueries();
                services.AddSingleton<ITenantDirectory, Directory>();
                services.AddSingleton<IGrantStore>(_grants);
                services.AddSingleton<IFeatureOverrideStore, InMemoryFeatureOverrideStore>();
                services.AddSingleton<TimeProvider>(_clock);
                services.AddEolentData<TestContext>((_, options) => options.UseInMemoryDatabase(database));
                services.AddEolentAudit();
                configure?.Invoke(services);
            })
            .Configure(app =>
            {
                app.UseEolentProblemDetails();
                app.Use(async (context, next) =>
                {
                    if (context.Request.Headers.TryGetValue("X-Test-Sub", out var sub))
                    {
                        var claims = new List<Claim> { new(EolentClaims.Subject, sub.ToString()) };
                        if (context.Request.Headers.TryGetValue("X-Test-Tenant", out var tenantClaim))
                        {
                            claims.Add(new Claim(EolentClaims.Tenant, tenantClaim.ToString()));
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
                    endpoints.MapEolentAudit();
                    endpoints.MapEolentOpenApi(options =>
                    {
                        options.Version = "9.9.9";
                        options.CheckManifests = false; // the test shop endpoints are ad hoc and not in a manifest; the audit module has its own check
                    });
                    endpoints.MapPost("/api/v1/customers", async (HttpContext context) =>
                    {
                        context.RequestServices.GetRequiredService<TestContext>().Customers.Add(new Customer { Name = "Via API" });
                        await context.RequestServices.GetRequiredService<IUnitOfWork>().CommitAsync(context.RequestAborted);
                        return Results.StatusCode(StatusCodes.Status201Created);
                    }).RequirePermission("Shop.Customers.Create").EolentOperation("shop", "shopCustomersCreate", Tenancy.TenantScoped, "Customer").Produces(StatusCodes.Status201Created).Accepts<NewCustomer>("application/json");
                    endpoints.MapGet("/api/v1/ping", () => Results.Json(new { pong = true })).RequireAuthenticatedCaller().EolentOperation("shop", "shopPing", Tenancy.TenantScoped);
                    endpoints.MapGet("/api/v1/rollback", async (HttpContext context) =>
                    {
                        context.RequestServices.GetRequiredService<TestContext>().Customers.Add(new Customer { Name = "Never saved" });
                        await Task.CompletedTask;
                        throw new InvalidOperationException("the mutation failed before the commit");
                    }).RequireAuthenticatedCaller().EolentOperation("shop", "shopRollback", Tenancy.TenantScoped);
                    endpoints.MapPost("/api/v1/customers/{id}/actions/deactivate", async (string id, HttpContext context) =>
                    {
                        context.RequestServices.GetRequiredService<IAuditTrail>().RecordAction("shop", "Customer", id, "deactivate");
                        await context.RequestServices.GetRequiredService<IUnitOfWork>().CommitAsync(context.RequestAborted);
                        return Results.Json(new { done = true });
                    }).RequirePermission("Shop.Customers.Create").EolentOperation("shop", "shopCustomersDeactivate", Tenancy.TenantScoped, "Customer").Produces(StatusCodes.Status200OK);
                    endpoints.MapPost("/api/v1/customers/{id}/actions/explode", async (string id, HttpContext context) =>
                    {
                        context.RequestServices.GetRequiredService<IAuditTrail>().RecordAction("shop", "Customer", id, "explode");
                        await Task.CompletedTask;
                        throw new InvalidOperationException("the action failed before its commit");
                    }).RequirePermission("Shop.Customers.Create").EolentOperation("shop", "shopCustomersExplode", Tenancy.TenantScoped, "Customer").Produces(StatusCodes.Status200OK);
                    endpoints.MapPost("/api/v1/notes/{id}/actions/pin", async (string id, HttpContext context) =>
                    {
                        context.RequestServices.GetRequiredService<IAuditTrail>().RecordAction("shop", "Note", id, "pin");
                        await context.RequestServices.GetRequiredService<IUnitOfWork>().CommitAsync(context.RequestAborted);
                        return Results.Json(new { done = true });
                    }).RequirePermission("Shop.Customers.Create").EolentOperation("shop", "shopNotesPin", Tenancy.TenantScoped, "Note").Produces(StatusCodes.Status200OK);
                    endpoints.MapGet("/api/v1/health", () => Results.Json(new { ok = true })).RequireAuthenticatedCaller().EolentOperation("shop", "shopHealth", Tenancy.None);
                    endpoints.MapGet("/api/v1/premium", () => "premium").RequirePermission("Shop.Customers.Create").RequireFeature("Shop.Premium").EolentOperation("shop", "shopPremiumList", Tenancy.TenantScoped, "Customer");
                });
            })).StartAsync();
        return _host;
    }

    // Changes one minute apart as the writer, in the tenant, then delivers all audit events.
    private async Task SeedAsync(IHost host, Guid tenant, int count, string prefix)
    {
        for (var i = 0; i < count; i++)
        {
            using var tenantScope = AmbientTenantContext.Use(tenant);
            using var eventScope = AmbientEventContext.Use(new EventContext(tenant, ActorType.User, i % 2 == 0 ? Writer : Reader));
            await using var scope = host.Services.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<TestContext>().Customers.Add(new Customer { Name = prefix + i });
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
            _clock.Advance(TimeSpan.FromMinutes(1));
        }

        var dispatcher = new OutboxDispatcher(host.Services.GetRequiredService<IServiceScopeFactory>(), new OutboxOptions(), _clock, host.Services.GetRequiredService<Microsoft.Extensions.Logging.ILogger<OutboxDispatcher>>());
        await dispatcher.DispatchDueAsync(CancellationToken.None);
    }

    private static async Task<(HttpResponseMessage Response, JsonElement Body)> Send(IHost host, HttpMethod method, string url, Guid sub, Guid? tenant = null)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Add("X-Test-Sub", sub.ToString());
        request.Headers.Add("X-Test-Tenant", (tenant ?? TenantA).ToString());
        var response = await host.GetTestClient().SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    // A host principal: no tenant claim, the tenant named by header.
    private static async Task<(HttpResponseMessage Response, JsonElement Body)> SendAsHost(IHost host, string url, Guid sub, Guid? tenant)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("X-Test-Sub", sub.ToString());
        if (tenant is { } named)
        {
            request.Headers.Add("X-Eolent-Tenant", named.ToString());
        }

        var response = await host.GetTestClient().SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    // The entry of a refused switch is written after the response has been sent, so a test waits for it to reach the outbox.
    private static async Task WaitForOutboxAsync(IHost host, int count)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            await using var scope = host.Services.CreateAsyncScope();
            if (await scope.ServiceProvider.GetRequiredService<TestContext>().Outbox.CountAsync() >= count)
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.Fail($"The outbox did not get {count} events.");
    }

    private async Task DispatchAsync(IHost host)
    {
        var dispatcher = new OutboxDispatcher(host.Services.GetRequiredService<IServiceScopeFactory>(), new OutboxOptions(), _clock, host.Services.GetRequiredService<Microsoft.Extensions.Logging.ILogger<OutboxDispatcher>>());
        await dispatcher.DispatchDueAsync(CancellationToken.None);
    }

    private static async Task<(HttpResponseMessage Response, JsonElement Body)> Get(IHost host, string url, Guid? sub = null, Guid? tenant = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (sub is { } caller)
        {
            request.Headers.Add("X-Test-Sub", caller.ToString());
            request.Headers.Add("X-Test-Tenant", (tenant ?? TenantA).ToString());
        }

        var response = await host.GetTestClient().SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    private static List<string> Ids(JsonElement body) => [.. body.GetProperty("items").EnumerateArray().Select(static i => i.GetProperty("id").GetString()!)];

    [Fact]
    public async Task A_caller_without_the_permission_is_refused_and_one_without_a_token_is_unauthenticated()
    {
        var host = await StartAsync();
        await SeedAsync(host, TenantA, 1, "a");

        var (anonymous, _) = await Get(host, "/api/v1/audit-logs");
        var (denied, deniedBody) = await Get(host, "/api/v1/audit-logs", Outsider);
        var (allowed, _) = await Get(host, "/api/v1/audit-logs", Reader);

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal("Eolent.Forbidden", deniedBody.GetProperty("code").GetString());

        // Error responses are never cached either: the problem writer sets no-store for every one.
        Assert.True(denied.Headers.CacheControl is { NoStore: true });
        Assert.True(anonymous.Headers.CacheControl is { NoStore: true });
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.True(allowed.Headers.CacheControl is { NoStore: true, Private: true });
    }

    [Fact]
    public async Task The_list_is_newest_first_and_pages_without_gaps_or_repeats_by_cursor()
    {
        var host = await StartAsync();
        await SeedAsync(host, TenantA, 5, "a");

        var all = Ids((await Get(host, "/api/v1/audit-logs?limit=200", Reader)).Body);
        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var (response, body) = await Get(host, "/api/v1/audit-logs?limit=2" + (cursor is null ? string.Empty : "&cursor=" + Uri.EscapeDataString(cursor)), Reader);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            seen.AddRange(Ids(body));
            cursor = body.GetProperty("nextCursor").ValueKind == JsonValueKind.Null ? null : body.GetProperty("nextCursor").GetString();
            pages++;
        }
        while (cursor is not null && pages < 10);

        Assert.Equal(5, all.Count);
        Assert.Equal(all, seen);
        Assert.Equal(3, pages);
        var (_, ascending) = await Get(host, "/api/v1/audit-logs?sort=occurredAt", Reader);
        Assert.Equal(Enumerable.Reverse(all), Ids(ascending));
        var times = (await Get(host, "/api/v1/audit-logs", Reader)).Body.GetProperty("items").EnumerateArray().Select(static i => i.GetProperty("occurredAt").GetDateTimeOffset()).ToList();
        Assert.Equal(times.OrderByDescending(static t => t), times);
    }

    [Fact]
    public async Task The_total_is_there_only_when_asked_for()
    {
        var host = await StartAsync();
        await SeedAsync(host, TenantA, 3, "a");

        var (_, without) = await Get(host, "/api/v1/audit-logs?limit=1", Reader);
        var (_, with) = await Get(host, "/api/v1/audit-logs?limit=1&includeTotal=true", Reader);

        Assert.False(without.TryGetProperty("totalCount", out _));
        Assert.Equal(3, with.GetProperty("totalCount").GetInt32());
        Assert.Single(with.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task Filters_select_entries_and_a_list_of_values_means_any_of()
    {
        var host = await StartAsync();
        await SeedAsync(host, TenantA, 4, "a");
        var all = (await Get(host, "/api/v1/audit-logs?sort=occurredAt", Reader)).Body.GetProperty("items").EnumerateArray().ToList();

        var (_, byActor) = await Get(host, $"/api/v1/audit-logs?filter[actor.id]={Writer}", Reader);
        var (_, anyOf) = await Get(host, $"/api/v1/audit-logs?filter[actor.id]={Writer},{Reader}", Reader);
        var (_, none) = await Get(host, "/api/v1/audit-logs?filter[kind]=delete", Reader);
        var (_, kind) = await Get(host, "/api/v1/audit-logs?filter[kind]=create&filter[outcome]=succeeded&filter[actor.type]=user", Reader);
        var second = all[1].GetProperty("occurredAt").GetString()!;
        var third = all[2].GetProperty("occurredAt").GetString()!;
        var (_, range) = await Get(host, $"/api/v1/audit-logs?filter[occurredAt][gte]={Uri.EscapeDataString(second)}&filter[occurredAt][lt]={Uri.EscapeDataString(third)}", Reader);
        var (_, resource) = await Get(host, $"/api/v1/audit-logs?filter[resource.type]=Shop.Customer&filter[resource.id]={all[0].GetProperty("resource").GetProperty("id").GetString()}", Reader);
        var (_, trace) = await Get(host, $"/api/v1/audit-logs?filter[traceId]={all[3].GetProperty("traceId").GetString()}", Reader);

        Assert.Equal(2, Ids(byActor).Count);
        Assert.Equal(4, Ids(anyOf).Count);
        Assert.Empty(Ids(none));
        Assert.Equal(4, Ids(kind).Count);
        Assert.Equal([all[1].GetProperty("id").GetString()!], Ids(range));
        Assert.Equal([all[0].GetProperty("id").GetString()!], Ids(resource));
        Assert.Contains(all[3].GetProperty("id").GetString(), Ids(trace));
    }

    [Theory]
    [InlineData("filter[nothing]=1", "filter[nothing]")]
    [InlineData("filter[kind][gte]=a", "filter[kind][gte]")]
    [InlineData("filter[actor.id]=not-a-guid", "filter[actor.id]")]
    [InlineData("filter[occurredAt][gte]=yesterday", "filter[occurredAt][gte]")]
    [InlineData("filter[occurredAt][between]=2026-01-01", "filter[occurredAt][between]")]
    [InlineData("filter[occurredAt]=2026-11-21T09:00:00Z", "filter[occurredAt]")]
    [InlineData("sort=kind", "sort")]
    [InlineData("sort=-occurredAt,occurredAt", "sort")]
    [InlineData("limit=0", "limit")]
    [InlineData("limit=201", "limit")]
    [InlineData("limit=abc", "limit")]
    [InlineData("includeTotal=maybe", "includeTotal")]
    [InlineData("q=text", "q")]
    [InlineData("cursor=garbage", "cursor")]
    public async Task A_parameter_the_operation_does_not_support_is_a_validation_error_not_ignored(string query, string parameter)
    {
        var host = await StartAsync();
        await SeedAsync(host, TenantA, 1, "a");

        var (response, body) = await Get(host, "/api/v1/audit-logs?" + query, Reader);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Eolent.Validation", body.GetProperty("code").GetString());
        Assert.Contains(body.GetProperty("errors").EnumerateArray(), item => item.GetProperty("parameter").GetString() == parameter);
    }

    [Theory]
    [InlineData("filter[nothing]=1", "Eolent.Validation.UnknownValue", "filter[nothing]")]
    [InlineData("filter[kind][gte]=a", "Eolent.Validation.UnknownValue", "filter[kind][gte]")]
    [InlineData("sort=kind", "Eolent.Validation.UnknownValue", "sort")]
    [InlineData("limit=0", "Eolent.Validation.OutOfRange", "limit")]
    [InlineData("limit=201", "Eolent.Validation.OutOfRange", "limit")]
    [InlineData("limit=99999999999", "Eolent.Validation.OutOfRange", "limit")]
    [InlineData("limit=abc", "Eolent.Validation.Invalid", "limit")]
    [InlineData("filter[actor.id]=nope", "Eolent.Validation.Invalid", "filter[actor.id]")]
    public async Task The_validation_item_says_what_is_wrong_with_the_parameter(string query, string code, string parameter)
    {
        var host = await StartAsync();

        var (_, body) = await Get(host, "/api/v1/audit-logs?" + query, Reader);

        Assert.Contains(body.GetProperty("errors").EnumerateArray(), item => item.GetProperty("code").GetString() == code && item.GetProperty("parameter").GetString() == parameter);
    }

    [Fact]
    public async Task A_cursor_cannot_be_used_with_another_order()
    {
        var host = await StartAsync();
        await SeedAsync(host, TenantA, 3, "a");
        var (_, first) = await Get(host, "/api/v1/audit-logs?limit=1", Reader);
        var cursor = Uri.EscapeDataString(first.GetProperty("nextCursor").GetString()!);

        var (changed, body) = await Get(host, $"/api/v1/audit-logs?limit=1&sort=occurredAt&cursor={cursor}", Reader);

        Assert.Equal(HttpStatusCode.BadRequest, changed.StatusCode);
        Assert.Contains(body.GetProperty("errors").EnumerateArray(), static item => item.GetProperty("parameter").GetString() == "cursor");
    }

    [Fact]
    public async Task A_cursor_cannot_be_used_with_other_filters()
    {
        var host = await StartAsync();
        await SeedAsync(host, TenantA, 4, "a");
        var (_, first) = await Get(host, "/api/v1/audit-logs?limit=1&filter[kind]=create", Reader);
        var cursor = Uri.EscapeDataString(first.GetProperty("nextCursor").GetString()!);

        var (same, _) = await Get(host, $"/api/v1/audit-logs?limit=1&filter[kind]=create&cursor={cursor}", Reader);
        var (other, body) = await Get(host, $"/api/v1/audit-logs?limit=1&filter[kind]=update&cursor={cursor}", Reader);
        var (none, _) = await Get(host, $"/api/v1/audit-logs?limit=1&cursor={cursor}", Reader);

        Assert.Equal(HttpStatusCode.OK, same.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, other.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, none.StatusCode);
        Assert.Contains(body.GetProperty("errors").EnumerateArray(), static item => item.GetProperty("parameter").GetString() == "cursor");
    }

    [Fact]
    public async Task Only_the_current_tenants_entries_are_visible_including_under_filters_and_by_id()
    {
        var host = await StartAsync();
        await SeedAsync(host, TenantA, 2, "a");
        await SeedAsync(host, TenantB, 3, "b");
        _grants.Set(Reader, TenantB, false, "Audit.AuditLogs.Read");

        var (_, listA) = await Get(host, "/api/v1/audit-logs?includeTotal=true", Reader, TenantA);
        var (_, listB) = await Get(host, "/api/v1/audit-logs?includeTotal=true", Reader, TenantB);
        var (_, filtered) = await Get(host, $"/api/v1/audit-logs?filter[kind]=create&filter[actor.id]={Writer},{Reader}&includeTotal=true", Reader, TenantA);
        var idOfB = Ids(listB)[0];
        var (foreign, foreignBody) = await Get(host, "/api/v1/audit-logs/" + idOfB, Reader, TenantA);
        var (missing, missingBody) = await Get(host, "/api/v1/audit-logs/" + Guid.NewGuid(), Reader, TenantA);
        var (notAGuid, _) = await Get(host, "/api/v1/audit-logs/nope", Reader, TenantA);
        var (own, ownBody) = await Get(host, "/api/v1/audit-logs/" + Ids(listA)[0], Reader, TenantA);

        Assert.Equal(2, listA.GetProperty("totalCount").GetInt32());
        Assert.Equal(3, listB.GetProperty("totalCount").GetInt32());
        Assert.Equal(2, filtered.GetProperty("totalCount").GetInt32());
        Assert.Empty(Ids(listA).Intersect(Ids(listB)));
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, notAGuid.StatusCode);

        // The response for another tenant's entry is the response for one that does not exist, down to the code and title.
        Assert.Equal(missingBody.GetProperty("code").GetString(), foreignBody.GetProperty("code").GetString());
        Assert.Equal(missingBody.GetProperty("title").GetString(), foreignBody.GetProperty("title").GetString());
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        Assert.Equal(Ids(listA)[0], ownBody.GetProperty("id").GetString());
        Assert.Equal(TenantA.ToString(), ownBody.GetProperty("tenantId").GetString());
    }

    [Fact]
    public async Task The_log_has_no_operation_that_creates_changes_or_deletes_an_entry()
    {
        var host = await StartAsync();
        await SeedAsync(host, TenantA, 1, "a");
        var id = Ids((await Get(host, "/api/v1/audit-logs", Reader)).Body)[0];

        foreach (var method in new[] { HttpMethod.Post, HttpMethod.Put, HttpMethod.Patch, HttpMethod.Delete })
        {
            foreach (var url in new[] { "/api/v1/audit-logs", "/api/v1/audit-logs/" + id })
            {
                using var request = new HttpRequestMessage(method, url);
                request.Headers.Add("X-Test-Sub", Reader.ToString());
                request.Headers.Add("X-Test-Tenant", TenantA.ToString());
                var response = await host.GetTestClient().SendAsync(request);
                Assert.True(response.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotFound, $"{method} {url} gave {(int)response.StatusCode}");
            }
        }

        Assert.Single(Ids((await Get(host, "/api/v1/audit-logs", Reader)).Body));
    }

    [Fact]
    public async Task The_manifest_declares_exactly_the_two_read_operations()
    {
        var host = await StartAsync();

        var manifest = host.Services.GetRequiredService<IModuleCatalog>().Find("audit")!;

        Assert.Equal(["auditAuditLogsGet", "auditAuditLogsList"], manifest.Operations.Select(static o => o.OperationId).Order(StringComparer.Ordinal));
        Assert.All(manifest.Operations, static o =>
        {
            Assert.Equal("GET", o.Method);
            Assert.Equal("Audit.AuditLogs.Read", o.Permission);
            Assert.Equal(Tenancy.TenantScoped, o.Tenancy);
        });
    }

    private sealed record NewCustomer(string? Name);

    private sealed class FailingWriter : IOutboxWriter
    {
        public Task WriteAsync(IReadOnlyList<EventEnvelope> envelopes, CancellationToken cancellationToken) => throw new InvalidOperationException("the database is down");
    }

    [Fact]
    public async Task A_change_made_through_the_api_has_the_caller_as_actor_and_the_operation()
    {
        var host = await StartAsync();

        var (created, _) = await Send(host, HttpMethod.Post, "/api/v1/customers", Writer);
        await DispatchAsync(host);

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var (_, list) = await Get(host, "/api/v1/audit-logs", Reader);
        var entry = list.GetProperty("items").EnumerateArray().Single(static e => e.GetProperty("kind").GetString() == "create");
        Assert.Equal("user", entry.GetProperty("actor").GetProperty("type").GetString());
        Assert.Equal(Writer.ToString(), entry.GetProperty("actor").GetProperty("id").GetString());
        Assert.Equal("shopCustomersCreate", entry.GetProperty("operation").GetString());
    }

    [Fact]
    public async Task A_refused_request_leaves_a_denied_entry_with_the_kind_of_the_operation_and_the_same_response()
    {
        var host = await StartAsync();

        var (readDenied, readBody) = await Send(host, HttpMethod.Get, "/api/v1/audit-logs", Outsider);
        var (createDenied, _) = await Send(host, HttpMethod.Post, "/api/v1/customers", Reader);
        var (featureOff, featureBody) = await Send(host, HttpMethod.Get, "/api/v1/premium", Writer);
        await DispatchAsync(host);

        Assert.Equal(HttpStatusCode.Forbidden, readDenied.StatusCode);
        Assert.Equal("Eolent.Forbidden", readBody.GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, createDenied.StatusCode);
        Assert.Equal("Eolent.FeatureDisabled", featureBody.GetProperty("code").GetString());
        var (_, list) = await Get(host, "/api/v1/audit-logs?filter[outcome]=denied&sort=occurredAt", Reader);
        var entries = list.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(3, entries.Count);
        Assert.All(entries, e => Assert.Equal(TenantA.ToString(), e.GetProperty("tenantId").GetString()));
        Assert.All(entries, e => Assert.False(e.GetProperty("resource").TryGetProperty("id", out _)));
        var read = entries.Single(e => e.GetProperty("operation").GetString() == "auditAuditLogsList");
        Assert.Equal("read", read.GetProperty("kind").GetString());
        Assert.Equal(Outsider.ToString(), read.GetProperty("actor").GetProperty("id").GetString());
        Assert.Equal("Audit.AuditEntry", read.GetProperty("resource").GetProperty("type").GetString());
        var create = entries.Single(e => e.GetProperty("operation").GetString() == "shopCustomersCreate");
        Assert.Equal("create", create.GetProperty("kind").GetString());
        Assert.Equal(Reader.ToString(), create.GetProperty("actor").GetProperty("id").GetString());
        Assert.Equal("Shop.Customer", create.GetProperty("resource").GetProperty("type").GetString());
        Assert.Equal("read", entries.Single(e => e.GetProperty("operation").GetString() == "shopPremiumList").GetProperty("kind").GetString());
    }

    [Fact]
    public async Task A_denied_attempt_whose_entry_cannot_be_written_still_gets_the_ordinary_response()
    {
        var host = await StartAsync(services => services.AddSingleton<IOutboxWriter, FailingWriter>());

        var (response, body) = await Send(host, HttpMethod.Get, "/api/v1/audit-logs", Outsider);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("Eolent.Forbidden", body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task A_summary_of_a_window_in_one_tenant_is_filed_under_that_tenant_even_when_the_closing_attempt_is_in_another()
    {
        var host = await StartAsync();
        _grants.Set(Reader, TenantB, false, "Audit.AuditLogs.Read");
        for (var i = 0; i < 33; i++)
        {
            await Send(host, HttpMethod.Post, "/api/v1/customers", Reader, TenantA);
        }

        _clock.Advance(TimeSpan.FromSeconds(61));
        await Send(host, HttpMethod.Post, "/api/v1/customers", Reader, TenantB);
        await DispatchAsync(host);

        var (_, a) = await Get(host, "/api/v1/audit-logs?filter[outcome]=denied&includeTotal=true&limit=200", Reader, TenantA);
        var (_, b) = await Get(host, "/api/v1/audit-logs?filter[outcome]=denied&includeTotal=true&limit=200", Reader, TenantB);
        Assert.Equal(31, a.GetProperty("totalCount").GetInt32());
        var summary = a.GetProperty("items").EnumerateArray().Single(static e => e.TryGetProperty("suppressed", out _));
        Assert.Equal(3, summary.GetProperty("suppressed").GetInt32());
        Assert.Equal(TenantA.ToString(), summary.GetProperty("tenantId").GetString());

        // Tenant B sees only its own attempt; and nothing was refused by the consumer for a tenant that does not match (all outbox rows are delivered).
        Assert.Equal(1, b.GetProperty("totalCount").GetInt32());
        Assert.Equal(TenantB.ToString(), b.GetProperty("items")[0].GetProperty("tenantId").GetString());
        await using var scope = host.Services.CreateAsyncScope();
        Assert.All(await scope.ServiceProvider.GetRequiredService<TestContext>().Outbox.AsNoTracking().ToListAsync(), static r => Assert.NotNull(r.DeliveredAt));
    }

    [Fact]
    public async Task A_refusal_is_still_the_refusal_when_the_recorder_cannot_even_be_built()
    {
        var host = await StartAsync(services => services.AddScoped<Eolent.Kernel.Audit.IDeniedAuditRecorder>(static _ => throw new InvalidOperationException("a dependency is missing")));

        var (response, body) = await Send(host, HttpMethod.Get, "/api/v1/audit-logs", Outsider);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("Eolent.Forbidden", body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Denied_attempts_over_the_limit_are_counted_and_summarised_when_the_window_has_ended()
    {
        var host = await StartAsync();
        for (var i = 0; i < 35; i++)
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(host, HttpMethod.Post, "/api/v1/customers", Reader)).Response.StatusCode);
        }

        await DispatchAsync(host);
        var (_, within) = await Get(host, "/api/v1/audit-logs?filter[outcome]=denied&includeTotal=true&limit=1", Reader);
        Assert.Equal(30, within.GetProperty("totalCount").GetInt32());

        // The window ends; the next attempt of the actor closes it with one summary and starts a new window.
        _clock.Advance(TimeSpan.FromSeconds(61));
        await Send(host, HttpMethod.Post, "/api/v1/customers", Reader);
        await DispatchAsync(host);

        var (_, after) = await Get(host, "/api/v1/audit-logs?filter[outcome]=denied&includeTotal=true&limit=200", Reader);
        Assert.Equal(32, after.GetProperty("totalCount").GetInt32());
        var summary = after.GetProperty("items").EnumerateArray().Single(static e => e.TryGetProperty("suppressed", out _));
        Assert.Equal(5, summary.GetProperty("suppressed").GetInt32());
        Assert.Equal("denied", summary.GetProperty("outcome").GetString());
        Assert.Equal("create", summary.GetProperty("kind").GetString());
        Assert.Equal("shopCustomersCreate", summary.GetProperty("operation").GetString());
        Assert.Equal(TenantA.ToString(), summary.GetProperty("tenantId").GetString());
        Assert.False(summary.TryGetProperty("resource", out _));
        Assert.Equal(Reader.ToString(), summary.GetProperty("actor").GetProperty("id").GetString());
    }

    private static readonly Guid Operator = Guid.Parse("33333333-0000-4000-8000-000000000001");
    private static readonly Guid Intruder = Guid.Parse("33333333-0000-4000-8000-000000000002");

    private static List<JsonElement> Switches(JsonElement list) => [.. list.GetProperty("items").EnumerateArray().Where(static e => e.GetProperty("kind").GetString() == "tenantSwitch")];

    [Fact]
    public async Task A_host_principal_acting_in_a_tenant_leaves_a_tenant_switch_entry_for_a_read_and_a_tenant_principal_does_not()
    {
        var host = await StartAsync();
        _grants.Set(Operator, null, false, "Tenants.Tenants.Switch");

        var (switched, _) = await SendAsHost(host, "/api/v1/ping", Operator, TenantA);
        var (own, _) = await Send(host, HttpMethod.Get, "/api/v1/ping", Reader);
        var (none, _) = await SendAsHost(host, "/api/v1/health", Operator, null);
        await DispatchAsync(host);

        Assert.Equal(HttpStatusCode.OK, switched.StatusCode);
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        Assert.Equal(HttpStatusCode.OK, none.StatusCode);
        var (_, list) = await Get(host, "/api/v1/audit-logs?limit=200", Reader);
        var entry = Assert.Single(Switches(list));
        Assert.Equal("succeeded", entry.GetProperty("outcome").GetString());
        Assert.Equal("host", entry.GetProperty("actor").GetProperty("level").GetString());
        Assert.Equal(Operator.ToString(), entry.GetProperty("actor").GetProperty("id").GetString());
        Assert.Equal(TenantA.ToString(), entry.GetProperty("tenantId").GetString());
        Assert.Equal("shopPing", entry.GetProperty("operation").GetString());
        Assert.False(entry.TryGetProperty("resource", out _));
    }

    [Fact]
    public async Task A_host_mutation_that_fails_leaves_its_switch_entry_and_no_ordinary_entry()
    {
        var host = await StartAsync();
        _grants.Set(Operator, null, false, "Tenants.Tenants.Switch");

        var (response, _) = await SendAsHost(host, "/api/v1/rollback", Operator, TenantA);
        await DispatchAsync(host);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        var (_, list) = await Get(host, "/api/v1/audit-logs?limit=200", Reader);
        var entry = Assert.Single(list.GetProperty("items").EnumerateArray());
        Assert.Equal("tenantSwitch", entry.GetProperty("kind").GetString());
        Assert.Equal("shopRollback", entry.GetProperty("operation").GetString());
    }

    [Fact]
    public async Task A_host_switch_that_cannot_be_recorded_fails_the_request_with_503_and_the_handler_does_not_run()
    {
        var host = await StartAsync(services => services.AddSingleton<IOutboxWriter, FailingWriter>());
        _grants.Set(Operator, null, false, "Tenants.Tenants.Switch");

        var (response, body) = await SendAsHost(host, "/api/v1/ping", Operator, TenantA);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("Eolent.Unavailable", body.GetProperty("code").GetString());

        // A tenant principal's request is not a switch: it is served although the writer is down.
        var (own, _) = await Send(host, HttpMethod.Get, "/api/v1/ping", Reader);
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
    }

    [Fact]
    public async Task A_refused_switch_is_answered_alike_for_a_tenant_that_exists_and_one_that_does_not_and_is_recorded_afterwards()
    {
        var host = await StartAsync();
        var missing = Guid.Parse("cccccccc-0000-4000-8000-00000000000c");

        var (existing, existingBody) = await SendAsHost(host, "/api/v1/ping", Intruder, TenantA);
        var (absent, absentBody) = await SendAsHost(host, "/api/v1/ping", Intruder, missing);
        var (none, noneBody) = await SendAsHost(host, "/api/v1/health", Intruder, TenantA);
        await WaitForOutboxAsync(host, 3);
        await DispatchAsync(host);

        Assert.Equal(HttpStatusCode.Forbidden, existing.StatusCode);
        Assert.Equal(existing.StatusCode, absent.StatusCode);
        Assert.Equal(existing.StatusCode, none.StatusCode);
        Assert.Equal(existingBody.GetProperty("code").GetString(), absentBody.GetProperty("code").GetString());
        Assert.Equal(existingBody.GetProperty("title").GetString(), absentBody.GetProperty("title").GetString());
        Assert.Equal("Eolent.Forbidden", noneBody.GetProperty("code").GetString());

        // The named tenant's administrators see that a host principal tried and was refused; the attempt on a tenant that does not exist is in the host store, which no tenant reads.
        var (_, list) = await Get(host, "/api/v1/audit-logs?limit=200", Reader);
        var refused = Switches(list);
        Assert.Equal(2, refused.Count);
        Assert.All(refused, e =>
        {
            Assert.Equal("denied", e.GetProperty("outcome").GetString());
            Assert.Equal("host", e.GetProperty("actor").GetProperty("level").GetString());
            Assert.Equal(Intruder.ToString(), e.GetProperty("actor").GetProperty("id").GetString());
            Assert.Equal(TenantA.ToString(), e.GetProperty("tenantId").GetString());
        });
        await using var scope = host.Services.CreateAsyncScope();
        var hostEntry = Assert.Single(await scope.ServiceProvider.GetRequiredService<TestContext>().Set<Eolent.Audit.Domain.HostAuditEntry>().AsNoTracking().ToListAsync());
        Assert.Equal("tenantSwitch", hostEntry.Kind);
        Assert.DoesNotContain(missing.ToString(), hostEntry.Json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_entry_of_a_refused_switch_is_recorded_even_when_the_tenant_directory_lives_in_the_request_scope()
    {
        var host = await StartAsync(services => services.AddScoped<ITenantDirectory, Directory>());

        var (response, _) = await SendAsHost(host, "/api/v1/ping", Intruder, TenantA);
        await WaitForOutboxAsync(host, 1);
        await DispatchAsync(host);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var (_, list) = await Get(host, "/api/v1/audit-logs?limit=200", Reader);
        Assert.Single(Switches(list));
    }

    [Fact]
    public async Task A_refused_switch_is_answered_when_the_auditor_cannot_even_be_built_after_the_response()
    {
        var host = await StartAsync(services => services.AddScoped<Eolent.Kernel.Audit.ITenantSwitchAuditor>(static _ => throw new InvalidOperationException("a dependency is missing")));

        var (response, body) = await SendAsHost(host, "/api/v1/ping", Intruder, TenantA);
        await Task.Delay(200);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("Eolent.Forbidden", body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task A_refused_switch_whose_entry_cannot_be_written_is_still_answered_as_without_auditing()
    {
        var host = await StartAsync(services => services.AddSingleton<IOutboxWriter, FailingWriter>());

        var (response, body) = await SendAsHost(host, "/api/v1/ping", Intruder, TenantA);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("Eolent.Forbidden", body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task A_custom_action_leaves_an_action_entry_that_is_committed_with_the_action_and_a_failed_action_leaves_none()
    {
        var host = await StartAsync();
        var customer = Guid.Parse("44444444-0000-4000-8000-000000000001");

        var (done, _) = await Send(host, HttpMethod.Post, $"/api/v1/customers/{customer}/actions/deactivate", Writer);
        var (failed, _) = await Send(host, HttpMethod.Post, $"/api/v1/customers/{customer}/actions/explode", Writer);
        var (note, _) = await Send(host, HttpMethod.Post, $"/api/v1/notes/{customer}/actions/pin", Writer);
        await DispatchAsync(host);

        Assert.Equal(HttpStatusCode.OK, done.StatusCode);
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Equal(HttpStatusCode.OK, note.StatusCode);
        var (_, list) = await Get(host, "/api/v1/audit-logs?limit=200", Reader);
        var entry = Assert.Single(list.GetProperty("items").EnumerateArray());
        Assert.Equal("action", entry.GetProperty("kind").GetString());
        Assert.Equal("deactivate", entry.GetProperty("action").GetString());
        Assert.Equal("succeeded", entry.GetProperty("outcome").GetString());
        Assert.Equal("shopCustomersDeactivate", entry.GetProperty("operation").GetString());
        Assert.Equal("Shop.Customer", entry.GetProperty("resource").GetProperty("type").GetString());
        Assert.Equal(customer.ToString(), entry.GetProperty("resource").GetProperty("id").GetString());
        Assert.Equal(Writer.ToString(), entry.GetProperty("actor").GetProperty("id").GetString());
        Assert.False(entry.TryGetProperty("changes", out _));

        // Neither the failed action nor the unaudited entity ever reached the outbox: the one event is the one that was delivered.
        await using var scope = host.Services.CreateAsyncScope();
        Assert.Single(await scope.ServiceProvider.GetRequiredService<TestContext>().Outbox.AsNoTracking().ToListAsync());
    }

    [Theory]
    [InlineData("shop", "Customer", "bad name")]
    [InlineData("shop", "Customer", "drop/table")]
    [InlineData("shop", "Nothing", "ok")]
    [InlineData("nothing", "Customer", "ok")]
    public async Task An_action_that_names_nothing_real_is_refused_when_it_is_recorded(string module, string entity, string action)
    {
        var host = await StartAsync();
        using var tenant = AmbientTenantContext.Use(TenantA);
        await using var scope = host.Services.CreateAsyncScope();

        Assert.Throws<ArgumentException>(() => scope.ServiceProvider.GetRequiredService<IAuditTrail>().RecordAction(module, entity, "1", action));
    }

    [Fact]
    public async Task A_tenant_scoped_action_without_a_tenant_fails_cleanly_and_a_long_resource_id_is_left_out_of_the_entry()
    {
        var host = await StartAsync();

        await using (var scope = host.Services.CreateAsyncScope())
        {
            Assert.Throws<TenantRequiredException>(() => scope.ServiceProvider.GetRequiredService<IAuditTrail>().RecordAction("shop", "Customer", "1", "deactivate"));
        }

        using var tenant = AmbientTenantContext.Use(TenantA);
        using var actor = AmbientEventContext.Use(new EventContext(TenantA, ActorType.User, Writer));
        await using var own = host.Services.CreateAsyncScope();
        own.ServiceProvider.GetRequiredService<IAuditTrail>().RecordAction("shop", "Customer", new string('x', 300), "deactivate");

        var pending = Assert.Single(own.ServiceProvider.GetRequiredService<IOutbox>().Pending);
        Assert.False(pending.Data.GetProperty("resource").TryGetProperty("id", out _));
        Assert.Equal("Shop.Customer", pending.Data.GetProperty("resource").GetProperty("type").GetString());
    }

    [Fact]
    public async Task The_description_is_served_publicly_and_describes_the_audit_operations_as_the_profile_says()
    {
        var host = await StartAsync();

        var (response, doc) = await Get(host, "/openapi/v1.json");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("3.1.0", doc.GetProperty("openapi").GetString());
        Assert.Equal("9.9.9", doc.GetProperty("info").GetProperty("version").GetString());
        var list = doc.GetProperty("paths").GetProperty("/api/v1/audit-logs").GetProperty("get");
        Assert.Equal("auditAuditLogsList", list.GetProperty("operationId").GetString());
        Assert.Equal(["audit"], list.GetProperty("tags").EnumerateArray().Select(static t => t.GetString()!));
        Assert.Equal("Audit.AuditLogs.Read", list.GetProperty("x-eolent-permission").GetString());
        Assert.Equal("tenantScoped", list.GetProperty("x-eolent-tenancy").GetString());
        Assert.True(list.GetProperty("security")[0].TryGetProperty("bearerAuth", out _));
        Assert.Equal(["limit", "cursor", "sort", "includeTotal"], list.GetProperty("parameters").EnumerateArray().Select(static p => p.GetProperty("name").GetString()!));
        Assert.Equal(["occurredAt"], list.GetProperty("x-eolent-sortable").EnumerateArray().Select(static p => p.GetString()!));
        Assert.Contains("actor.id", list.GetProperty("x-eolent-filterable").EnumerateArray().Select(static p => p.GetString()));
        Assert.False(list.GetProperty("x-eolent-searchable").GetBoolean());
        Assert.Equal("#/components/schemas/Problem", list.GetProperty("responses").GetProperty("403").GetProperty("content").GetProperty("application/problem+json").GetProperty("schema").GetProperty("$ref").GetString());
        var get = doc.GetProperty("paths").GetProperty("/api/v1/audit-logs/{id}").GetProperty("get");
        Assert.Equal("id", get.GetProperty("parameters")[0].GetProperty("name").GetString());
        Assert.True(get.GetProperty("responses").TryGetProperty("404", out _));
        Assert.True(get.GetProperty("responses").GetProperty("200").GetProperty("content").GetProperty("application/json").GetProperty("schema").GetProperty("properties").TryGetProperty("occurredAt", out _));
        Assert.True(list.GetProperty("responses").GetProperty("200").GetProperty("content").GetProperty("application/json").GetProperty("schema").GetProperty("properties").TryGetProperty("nextCursor", out _));
        var created = doc.GetProperty("paths").GetProperty("/api/v1/customers").GetProperty("post").GetProperty("responses");
        Assert.True(created.TryGetProperty("201", out _));
        var body = doc.GetProperty("paths").GetProperty("/api/v1/customers").GetProperty("post").GetProperty("requestBody");
        Assert.True(body.GetProperty("required").GetBoolean());
        Assert.True(body.GetProperty("content").GetProperty("application/json").GetProperty("schema").GetProperty("properties").TryGetProperty("name", out _));
        Assert.False(created.TryGetProperty("200", out _));
        Assert.Equal("http", doc.GetProperty("components").GetProperty("securitySchemes").GetProperty("bearerAuth").GetProperty("type").GetString());
        Assert.False(doc.GetProperty("paths").TryGetProperty("/openapi/v1.json", out _));
    }

    [Fact]
    public async Task Every_operation_has_a_unique_id_a_module_tag_and_a_tenancy_and_a_public_one_has_no_security()
    {
        var host = await StartAsync();

        var (_, doc) = await Get(host, "/openapi/v1.json");

        var operations = doc.GetProperty("paths").EnumerateObject().SelectMany(static p => p.Value.EnumerateObject().Select(static m => m.Value)).ToList();
        Assert.Equal(operations.Count, operations.Select(static o => o.GetProperty("operationId").GetString()).Distinct().Count());
        Assert.All(operations, static o =>
        {
            Assert.Single(o.GetProperty("tags").EnumerateArray());
            Assert.True(o.GetProperty("x-eolent-tenancy").GetString() is "tenantScoped" or "none");
        });
        var health = operations.Single(static o => o.GetProperty("operationId").GetString() == "shopHealth");
        Assert.Equal("none", health.GetProperty("x-eolent-tenancy").GetString());
        var feature = operations.Single(static o => o.GetProperty("operationId").GetString() == "shopPremiumList");
        Assert.Equal("Shop.Premium", feature.GetProperty("x-eolent-feature").GetString());
    }
}
