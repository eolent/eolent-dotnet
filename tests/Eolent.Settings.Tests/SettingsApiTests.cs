using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Data;
using Eolent.Kernel.Events;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Eolent.Settings.Api;
using Eolent.Settings.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Eolent.Settings.Tests;

/// <summary>The operations of the settings module through the real pipeline (spec/settings.md sections 2 and 3).</summary>
public sealed class SettingsApiTests : IAsyncLifetime
{
    private const string ApiKey = "Shop.Register.ApiKey";
    private const string Theme = "Shop.Look.Theme";
    private const string Limit = "Shop.Orders.Limit";
    private const string PageSize = "Shop.Lists.PageSize";
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");
    private static readonly Guid Admin = Guid.Parse("11111111-0000-4000-8000-000000000001");
    private static readonly Guid AdminB = Guid.Parse("11111111-0000-4000-8000-000000000002");
    private static readonly Guid Reader = Guid.Parse("22222222-0000-4000-8000-000000000001");
    private static readonly Guid Operator = Guid.Parse("33333333-0000-4000-8000-000000000001");
    private readonly string _keys = Path.Combine(Path.GetTempPath(), "eolent-settings-keys-" + Guid.NewGuid().ToString("N"));
    private readonly string _database = Guid.NewGuid().ToString();
    private readonly BeforeDelete _beforeDelete = new();
    private IHost _host = null!;

    // Runs once, when a removed setting value is about to be saved: what another request does between the read of the row and its removal.
    private sealed class BeforeDelete : SaveChangesInterceptor
    {
        public Func<Task>? Next { get; set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Next is { } next && eventData.Context!.ChangeTracker.Entries().Any(static e => e.State == EntityState.Deleted && e.Entity is SettingValue or HostSettingValue))
            {
                Next = null;
                await next();
            }

            return result;
        }
    }

    private sealed class Json(string json, string name) : IEolentModule
    {
        public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(json, name, options);

        public void ConfigureServices(IServiceCollection services)
        {
        }
    }

    private const string ShopManifest = """
        { "manifestVersion": "0.2", "name": "shop", "version": "0.1.0",
          "settings": [
            { "name": "Shop.Register.ApiKey", "valueType": "secret", "scope": "tenant" },
            { "name": "Shop.Look.Theme", "valueType": "string", "scope": "tenant", "default": "light" },
            { "name": "Shop.Orders.Limit", "valueType": "integer", "default": 10 },
            { "name": "Shop.Lists.PageSize", "valueType": "integer", "scope": "user", "default": 25 } ] }
        """;

    private const string AuditManifest = """
        { "manifestVersion": "0.2", "name": "audit", "version": "0.1.0",
          "entities": [{ "name": "AuditEntry", "auditing": false }, { "name": "HostAuditEntry", "tenancy": "none", "auditing": false }],
          "events": [
            { "name": "audit.entry.recorded", "direction": "publishes", "entity": "AuditEntry" },
            { "name": "audit.host-entry.recorded", "direction": "publishes", "entity": "HostAuditEntry" } ] }
        """;

    private sealed class TestContext(DbContextOptions<TestContext> options, ITenantContext tenant, IModuleCatalog? catalog = null, IEnumerable<IModuleModel>? models = null)
        : EolentDbContext(options, tenant, catalog, models);

    private sealed class Directory : ITenantDirectory
    {
        public Task<TenantInfo?> FindByIdAsync(Guid id, CancellationToken cancellationToken)
            => Task.FromResult<TenantInfo?>(id == TenantA || id == TenantB ? new TenantInfo(id, id == TenantA ? "acme" : "globex", TenantStatus.Active) : null);

        public Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(null);
    }

    public async Task InitializeAsync()
    {
        var grants = new InMemoryGrantStore();
        grants.Set(Admin, TenantA, false, "Settings.Settings.Read", "Settings.Settings.Manage");
        grants.Set(AdminB, TenantB, false, "Settings.Settings.Read", "Settings.Settings.Manage");
        grants.Set(Reader, TenantA, false, "Settings.Settings.Read");
        grants.Set(Operator, null, false, "Settings.HostSettings.Read", "Settings.HostSettings.Manage");
        _host = await new HostBuilder().ConfigureWebHost(web => web
            .UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddLogging();
                services.AddRouting();
                services.AddEolent(b =>
                {
                    b.AddModule(new SettingsModule());
                    b.AddModule(new Json(ShopManifest, "shop"));
                    b.AddModule(new Json(AuditManifest, "audit"));
                });
                services.AddEolentTenancy();
                services.AddEolentAuthorization();
                services.AddEolentSettings();
                services.AddEolentDataProtection(new EolentDataProtectionOptions { ApplicationName = "settings-tests", KeysPath = _keys });
                services.AddSingleton<ITenantDirectory, Directory>();
                services.AddSingleton<IGrantStore>(grants);
                services.AddSingleton<IFeatureOverrideStore, InMemoryFeatureOverrideStore>();
                services.AddEolentData<TestContext>((_, options) => options.UseInMemoryDatabase(_database).AddInterceptors(_beforeDelete));
                services.AddEolentAudit();
            })
            .Configure(app =>
            {
                app.UseEolentProblemDetails();
                app.Use(async (context, next) =>
                {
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
                app.UseEndpoints(static endpoints => endpoints.MapEolentSettings());
            }))
            .StartAsync();
    }

    public async Task DisposeAsync()
    {
        _host.Dispose();
        await Task.Yield();
        if (System.IO.Directory.Exists(_keys))
        {
            System.IO.Directory.Delete(_keys, recursive: true);
        }
    }

    private async Task<(HttpStatusCode Status, string Text)> Send(HttpMethod method, string path, Guid sub, Guid? tenant = null, object? body = null, bool host = false)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-Test-Sub", sub.ToString());
        if (!host)
        {
            request.Headers.Add("X-Test-Tenant", (tenant ?? TenantA).ToString());
        }

        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        var response = await _host.GetTestClient().SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static JsonElement Parse(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private static string Item(string name, bool host = false) => (host ? "/api/v1/host-settings/" : "/api/v1/settings/") + name;

    private static string Marker() => "secret-" + Guid.NewGuid().ToString("N");

    [Fact]
    public async Task A_secret_is_never_returned_only_whether_it_is_set_and_when()
    {
        var value = Marker();

        var set = await Send(HttpMethod.Put, Item(ApiKey), Admin, body: new { value });
        var read = await Send(HttpMethod.Get, Item(ApiKey), Reader);
        var list = await Send(HttpMethod.Get, "/api/v1/settings", Reader);

        Assert.Equal(HttpStatusCode.OK, set.Status);
        Assert.DoesNotContain(value, set.Text, StringComparison.Ordinal);
        var item = Parse(read.Text);
        Assert.True(item.GetProperty("isSet").GetBoolean());
        Assert.Equal("secret", item.GetProperty("valueType").GetString());
        Assert.True(item.TryGetProperty("updatedAt", out _));
        Assert.False(item.TryGetProperty("value", out _));
        Assert.DoesNotContain(value, read.Text, StringComparison.Ordinal);
        Assert.Contains(Parse(list.Text).GetProperty("items").EnumerateArray(), static s => s.GetProperty("name").GetString() == ApiKey);
        Assert.DoesNotContain(value, list.Text, StringComparison.Ordinal);

        await using var scope = _host.Services.CreateAsyncScope();
        var row = await scope.ServiceProvider.GetRequiredService<TestContext>().Set<SettingValue>().IgnoreQueryFilters().SingleAsync(v => v.Name == ApiKey);
        Assert.DoesNotContain(value, row.Value, StringComparison.Ordinal);
        using (AmbientTenantContext.Use(TenantA))
        {
            Assert.Equal(value, await scope.ServiceProvider.GetRequiredService<ISettings>().GetAsync<string>(ApiKey, new SettingContext(TenantA)));
        }
    }

    [Fact]
    public async Task Clearing_makes_a_secret_unset_and_an_empty_value_is_refused()
    {
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Put, Item(ApiKey), Admin, body: new { value = Marker() })).Status);

        var empty = await Send(HttpMethod.Put, Item(ApiKey), Admin, body: new { value = "" });
        var still = Parse((await Send(HttpMethod.Get, Item(ApiKey), Admin)).Text).GetProperty("isSet").GetBoolean();
        var clear = await Send(HttpMethod.Delete, Item(ApiKey), Admin);
        var again = await Send(HttpMethod.Delete, Item(ApiKey), Admin);
        var after = Parse((await Send(HttpMethod.Get, Item(ApiKey), Admin)).Text);

        Assert.Equal(HttpStatusCode.BadRequest, empty.Status);
        Assert.Equal("Eolent.Validation", Parse(empty.Text).GetProperty("code").GetString());
        Assert.True(still);
        Assert.Equal(HttpStatusCode.NoContent, clear.Status);
        Assert.Equal(HttpStatusCode.NoContent, again.Status);
        Assert.False(after.GetProperty("isSet").GetBoolean());
        Assert.False(after.TryGetProperty("updatedAt", out _));
    }

    [Theory]
    [InlineData(Theme, false)]
    [InlineData(Limit, true)]
    public async Task Two_clears_of_one_setting_at_once_both_succeed(string name, bool host)
    {
        var caller = host ? Operator : Admin;
        object value = host ? 20 : "dark";
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Put, Item(name, host), caller, body: new { value }, host: host)).Status);
        (HttpStatusCode Status, string Text) other = default;
        _beforeDelete.Next = async () => other = await Send(HttpMethod.Delete, Item(name, host), caller, host: host);

        var clear = await Send(HttpMethod.Delete, Item(name, host), caller, host: host);
        var after = Parse((await Send(HttpMethod.Get, Item(name, host), caller, host: host)).Text);

        Assert.Equal(HttpStatusCode.NoContent, other.Status);
        Assert.Equal((HttpStatusCode.NoContent, string.Empty), clear);
        Assert.False(after.GetProperty("isSet").GetBoolean());
    }

    [Fact]
    public async Task One_tenants_value_is_not_set_for_another()
    {
        var value = Marker();
        await Send(HttpMethod.Put, Item(ApiKey), Admin, body: new { value });
        await Send(HttpMethod.Put, Item(Theme), Admin, body: new { value = "dark" });

        var secret = Parse((await Send(HttpMethod.Get, Item(ApiKey), AdminB, TenantB)).Text);
        var theme = Parse((await Send(HttpMethod.Get, Item(Theme), AdminB, TenantB)).Text);

        Assert.False(secret.GetProperty("isSet").GetBoolean());
        Assert.False(theme.GetProperty("isSet").GetBoolean());
        Assert.Equal("light", theme.GetProperty("value").GetString());
        Assert.Equal("dark", Parse((await Send(HttpMethod.Get, Item(Theme), Admin)).Text).GetProperty("value").GetString());
    }

    [Fact]
    public async Task A_change_is_audited_as_an_update_of_the_setting_and_a_secret_without_its_value()
    {
        var value = Marker();
        await Send(HttpMethod.Put, Item(ApiKey), Admin, body: new { value });
        await Send(HttpMethod.Put, Item(Theme), Admin, body: new { value = "dark" });
        await Send(HttpMethod.Put, Item(Theme), Admin, body: new { value = "blue" });
        await Send(HttpMethod.Delete, Item(Theme), Admin);

        await using var scope = _host.Services.CreateAsyncScope();
        var entries = (await scope.ServiceProvider.GetRequiredService<TestContext>().Outbox.AsNoTracking().OrderBy(static r => r.CreatedAt).ToListAsync())
            .Select(static r => EventEnvelope.FromJson(r.Json).Data).ToList();

        Assert.DoesNotContain(entries, e => e.GetRawText().Contains(value, StringComparison.Ordinal));
        Assert.All(entries, static e => Assert.Equal("update", e.GetProperty("kind").GetString()));
        Assert.All(entries, static e => Assert.Equal("Settings.SettingValue", e.GetProperty("resource").GetProperty("type").GetString()));
        var secret = Assert.Single(entries, static e => e.GetProperty("resource").GetProperty("id").GetString() == ApiKey);
        var change = Assert.Single(secret.GetProperty("changes").EnumerateArray());
        Assert.Equal("/value", change.GetProperty("path").GetString());
        Assert.True(change.GetProperty("redacted").GetBoolean());
        Assert.False(change.TryGetProperty("new", out _));
        var themes = entries.Where(static e => e.GetProperty("resource").GetProperty("id").GetString() == Theme).Select(static e => e.GetProperty("changes")[0]).ToList();
        Assert.Equal(3, themes.Count);
        Assert.Equal("dark", themes[0].GetProperty("new").GetString());
        Assert.Equal("dark", themes[1].GetProperty("old").GetString());
        Assert.Equal("blue", themes[1].GetProperty("new").GetString());
        Assert.Equal("blue", themes[2].GetProperty("old").GetString());
        Assert.False(themes[2].TryGetProperty("new", out _));
    }

    [Fact]
    public async Task The_tenant_list_has_tenant_and_user_settings_with_the_value_that_applies()
    {
        await Send(HttpMethod.Put, Item(Limit, host: true), Operator, body: new { value = 30 }, host: true);

        var items = Parse((await Send(HttpMethod.Get, "/api/v1/settings", Reader)).Text).GetProperty("items").EnumerateArray().ToList();
        var page = items.Single(static s => s.GetProperty("name").GetString() == PageSize);

        Assert.Equal([PageSize, Theme, ApiKey], items.Select(static s => s.GetProperty("name").GetString()).Order(StringComparer.Ordinal));
        Assert.Equal(25, page.GetProperty("value").GetInt64());
        Assert.False(page.GetProperty("isSet").GetBoolean());
        Assert.Equal("user", page.GetProperty("scope").GetString());
    }

    [Theory]
    [InlineData("Shop.Orders.Limit")]
    [InlineData("Shop.Unknown.Setting")]
    public async Task A_global_or_undeclared_setting_is_not_found_on_the_tenant_operations(string name)
    {
        var get = await Send(HttpMethod.Get, Item(name), Admin);
        var put = await Send(HttpMethod.Put, Item(name), Admin, body: new { value = 1 });

        Assert.Equal(HttpStatusCode.NotFound, get.Status);
        Assert.Equal(HttpStatusCode.NotFound, put.Status);
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("", "application/json")]
    [InlineData("{", "application/json")]
    [InlineData("null", "application/json")]
    public async Task An_empty_or_unreadable_body_is_a_400_not_a_500(string body, string? contentType)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, Item(Theme)) { Content = new StringContent(body) };
        request.Content.Headers.ContentType = contentType is null ? null : new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);
        request.Headers.Add("X-Test-Sub", Admin.ToString());
        request.Headers.Add("X-Test-Tenant", TenantA.ToString());

        var response = await _host.GetTestClient().SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Eolent.Validation", Parse(await response.Content.ReadAsStringAsync()).GetProperty("code").GetString());
    }

    [Fact]
    public async Task A_value_of_another_type_or_no_value_is_refused()
    {
        var wrong = await Send(HttpMethod.Put, Item(Theme), Admin, body: new { value = 5 });
        var none = await Send(HttpMethod.Put, Item(Theme), Admin, body: new { });

        Assert.Equal(HttpStatusCode.BadRequest, wrong.Status);
        Assert.Equal(HttpStatusCode.BadRequest, none.Status);
    }

    [Fact]
    public async Task A_reader_cannot_change_and_a_tenant_principal_cannot_use_the_host_operations()
    {
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Put, Item(Theme), Reader, body: new { value = "dark" })).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, "/api/v1/host-settings", Admin)).Status);
    }

    [Fact]
    public async Task A_host_operator_sets_a_global_value_and_reads_every_setting()
    {
        var set = await Send(HttpMethod.Put, Item(Limit, host: true), Operator, body: new { value = 30 }, host: true);
        var list = Parse((await Send(HttpMethod.Get, "/api/v1/host-settings", Operator, host: true)).Text).GetProperty("items").EnumerateArray().ToList();

        Assert.Equal(HttpStatusCode.OK, set.Status);
        Assert.Equal(30, Parse(set.Text).GetProperty("value").GetInt64());
        Assert.Equal(4, list.Count);
        Assert.True(list.Single(static s => s.GetProperty("name").GetString() == Limit).GetProperty("isSet").GetBoolean());
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Delete, Item(Limit, host: true), Operator, host: true)).Status);
        Assert.Equal(10, Parse((await Send(HttpMethod.Get, Item(Limit, host: true), Operator, host: true)).Text).GetProperty("value").GetInt64());
    }
}
