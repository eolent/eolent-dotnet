using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Localization;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Eolent.Localization.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Eolent.Localization.Tests;

public sealed class LocalizationEndpointTests
{
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");

    private sealed class ShopModule : IEolentModule, IProvidesResources
    {
        private const string Manifest = """
            { "manifestVersion": "0.2", "name": "shop", "version": "0.1.0",
              "errors": [{ "code": "Shop.Orders.Empty", "status": 409, "arguments": ["orderId"] }],
              "localization": { "defaultCulture": "en", "resources": ["i18n/en.json", "i18n/cs.json"] } }
            """;

        public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(Manifest, "shop", options);

        public void ConfigureServices(IServiceCollection services)
        {
        }

        public IReadOnlyDictionary<string, ResourceFile> LoadResources(ModuleManifest manifest, ICollection<string> problems)
            => new Dictionary<string, ResourceFile>
            {
                ["i18n/en.json"] = ResourceFile.Parse("i18n/en.json", """{ "Shop.Menu": "Shop", "Shop.Orders.Empty.Title": "Order is empty", "Shop.Orders.Empty.Detail": "Order {orderId} has no lines." }""", problems),
                ["i18n/cs.json"] = ResourceFile.Parse("i18n/cs.json", """{ "Shop.Orders.Empty.Title": "Objednávka je prázdná" }""", problems),
            };
    }

    private sealed class Directory : ITenantDirectory
    {
        public Task<TenantInfo?> FindByIdAsync(Guid id, System.Threading.CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(id == Tenant ? new TenantInfo(Tenant, "acme", TenantStatus.Active) : null);

        public Task<TenantInfo?> FindBySlugAsync(string slug, System.Threading.CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(null);
    }

    private static async Task<IHost> StartAsync(InMemorySettingStore? store = null)
    {
        var host = new HostBuilder().ConfigureWebHost(web => web
            .UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddLogging();
                services.AddRouting();
                services.AddEolent(b =>
                {
                    b.AddModule(new LocalizationModule());
                    b.AddModule(new ShopModule());
                });
                services.AddEolentTenancy();
                services.AddSingleton<ITenantDirectory, Directory>();
                services.AddSingleton<ISettingStore>(store ?? new InMemorySettingStore());
                services.AddEolentSettings();
            })
            .Configure(app =>
            {
                app.UseEolentProblemDetails();
                app.UseRouting();
                app.UseEolentTenancy();
                app.UseEndpoints(endpoints =>
                {
                    endpoints.MapEolentLocalization();
                    endpoints.MapEolentOpenApi();
                });
            }));
        return await host.StartAsync();
    }

    private static async Task<(HttpResponseMessage Response, JsonElement Body)> Get(IHost host, string url, Action<HttpRequestMessage>? configure = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        configure?.Invoke(request);
        var response = await host.GetTestClient().SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response, text.Length == 0 ? default : JsonElement.Parse(text));
    }

    [Fact]
    public async Task The_module_declares_the_setting_and_the_operation_of_the_spec()
    {
        using var host = await StartAsync();

        var manifest = host.Services.GetRequiredService<IModuleCatalog>().Find("localization")!;

        Assert.Equal(["Localization.DefaultCulture", "Localization.ContentLanguages"], manifest.Settings.Select(static s => s.Name));
        Assert.All(manifest.Settings, static setting => Assert.Equal(SettingScope.Tenant, setting.Scope));
        var operation = Assert.Single(manifest.Operations, static o => o.OperationId == "localizationResourcesGet");
        Assert.Equal("/api/v1/localization/resources/{culture}", operation.Path);
        Assert.Equal(Tenancy.None, operation.Tenancy);
        Assert.Null(operation.Permission);
        var languages = Assert.Single(manifest.Operations, static o => o.OperationId == "localizationContentLanguagesGet");
        Assert.Equal(Tenancy.TenantScoped, languages.Tenancy);
        Assert.Null(languages.Permission);
    }

    [Fact]
    public async Task The_messages_of_every_module_and_the_platform_come_back_with_the_headers_of_the_spec()
    {
        using var host = await StartAsync();

        var (response, body) = await Get(host, "/api/v1/localization/resources/cs");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("cs", body.GetProperty("culture").GetString());
        Assert.Equal("cs", Assert.Single(response.Content.Headers.ContentLanguage));
        Assert.Equal("public, max-age=300", response.Headers.CacheControl?.ToString());
        Assert.Matches("^\"[0-9a-f]{32}\"$", response.Headers.ETag?.Tag);
        var messages = body.GetProperty("messages");
        Assert.Equal("Objednávka je prázdná", messages.GetProperty("Shop.Orders.Empty.Title").GetString());

        // A key the Czech file lacks comes from the next step of the fallback, so the client needs no chain of its own.
        Assert.Equal("Shop", messages.GetProperty("Shop.Menu").GetString());
        Assert.Equal("Order {orderId} has no lines.", messages.GetProperty("Shop.Orders.Empty.Detail").GetString());
        Assert.True(messages.TryGetProperty("Eolent.Validation.Title", out _));
    }

    [Fact]
    public async Task The_messages_of_the_platform_come_in_czech_too()
    {
        using var host = await StartAsync();

        var (_, czech) = await Get(host, "/api/v1/localization/resources/cs");
        var (_, english) = await Get(host, "/api/v1/localization/resources/en");

        Assert.Equal("Nenalezeno", czech.GetProperty("messages").GetProperty("Eolent.NotFound.Title").GetString());
        Assert.Equal("Not found", english.GetProperty("messages").GetProperty("Eolent.NotFound.Title").GetString());
    }

    [Fact]
    public async Task A_region_is_served_from_its_language_and_an_unsupported_culture_from_the_default()
    {
        using var host = await StartAsync();

        var (region, regionBody) = await Get(host, "/api/v1/localization/resources/cs-CZ");
        var (unsupported, unsupportedBody) = await Get(host, "/api/v1/localization/resources/sv");

        Assert.Equal("cs", regionBody.GetProperty("culture").GetString());
        Assert.Equal("cs", Assert.Single(region.Content.Headers.ContentLanguage));
        Assert.Equal("en", unsupportedBody.GetProperty("culture").GetString());
        Assert.Equal("en", Assert.Single(unsupported.Content.Headers.ContentLanguage));
        Assert.Equal("Order is empty", unsupportedBody.GetProperty("messages").GetProperty("Shop.Orders.Empty.Title").GetString());
    }

    [Fact]
    public async Task The_deployment_default_culture_setting_decides_the_culture_of_an_unsupported_request()
    {
        var store = new InMemorySettingStore();
        await store.SetAsync("Localization.DefaultCulture", SettingLevel.Global, null, null, JsonSerializer.SerializeToElement("cs"), default);
        using var host = await StartAsync(store);

        var (_, body) = await Get(host, "/api/v1/localization/resources/sv");

        Assert.Equal("cs", body.GetProperty("culture").GetString());
    }

    [Fact]
    public async Task A_deployment_default_without_files_is_not_claimed_as_the_culture_of_the_response()
    {
        var store = new InMemorySettingStore();
        await store.SetAsync("Localization.DefaultCulture", SettingLevel.Global, null, null, JsonSerializer.SerializeToElement("sv"), default);
        using var host = await StartAsync(store);

        var (response, body) = await Get(host, "/api/v1/localization/resources/sv");

        Assert.Equal("en", body.GetProperty("culture").GetString());
        Assert.Equal("en", Assert.Single(response.Content.Headers.ContentLanguage));
    }

    [Theory]
    [InlineData("not_a_tag")]
    [InlineData("a")]
    [InlineData("en-%24")]
    [InlineData("12345678901234567890123456789012345678901234567890")]
    public async Task A_culture_that_is_not_a_tag_is_a_validation_error_for_the_path_parameter(string culture)
    {
        using var host = await StartAsync();

        var (response, body) = await Get(host, "/api/v1/localization/resources/" + culture);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Eolent.Validation", body.GetProperty("code").GetString());
        var item = Assert.Single(body.GetProperty("errors").EnumerateArray());
        Assert.Equal("Eolent.Validation.Invalid", item.GetProperty("code").GetString());
        Assert.Equal("culture", item.GetProperty("parameter").GetString());
    }

    [Fact]
    public async Task An_unchanged_response_is_not_modified_and_each_culture_has_its_own_tag()
    {
        using var host = await StartAsync();
        var (first, _) = await Get(host, "/api/v1/localization/resources/cs");
        var tag = first.Headers.ETag!.Tag;

        var (same, sameBody) = await Get(host, "/api/v1/localization/resources/cs", r => r.Headers.TryAddWithoutValidation("If-None-Match", tag));
        var (weak, _) = await Get(host, "/api/v1/localization/resources/cs", r => r.Headers.TryAddWithoutValidation("If-None-Match", "\"other\", W/" + tag));
        var (listed, _) = await Get(host, "/api/v1/localization/resources/cs", r => r.Headers.TryAddWithoutValidation("If-None-Match", tag + ", \"other\""));
        var (noneOfList, _) = await Get(host, "/api/v1/localization/resources/cs", r => r.Headers.TryAddWithoutValidation("If-None-Match", "\"a\", \"b\", W/\"c\""));
        var (any, _) = await Get(host, "/api/v1/localization/resources/cs", r => r.Headers.TryAddWithoutValidation("If-None-Match", "*"));
        var (stale, _) = await Get(host, "/api/v1/localization/resources/cs", r => r.Headers.TryAddWithoutValidation("If-None-Match", "\"stale\""));
        var (english, _) = await Get(host, "/api/v1/localization/resources/en");

        Assert.Equal(HttpStatusCode.NotModified, same.StatusCode);
        Assert.Equal(JsonValueKind.Undefined, sameBody.ValueKind);
        Assert.Equal(tag, same.Headers.ETag?.Tag);
        Assert.Equal("public, max-age=300", same.Headers.CacheControl?.ToString());
        Assert.Equal(HttpStatusCode.NotModified, weak.StatusCode);
        Assert.Equal(HttpStatusCode.NotModified, listed.StatusCode);
        Assert.Equal(HttpStatusCode.OK, noneOfList.StatusCode);
        Assert.Equal(HttpStatusCode.NotModified, any.StatusCode);
        Assert.Equal(HttpStatusCode.OK, stale.StatusCode);
        Assert.NotEqual(tag, english.Headers.ETag?.Tag);
    }

    [Fact]
    public async Task Accept_language_and_the_tenant_are_ignored()
    {
        using var host = await StartAsync();

        var (_, plain) = await Get(host, "/api/v1/localization/resources/en");
        var (response, body) = await Get(host, "/api/v1/localization/resources/en", r =>
        {
            r.Headers.Add("Accept-Language", "cs");
            r.Headers.Add("X-Eolent-Tenant", Tenant.ToString());
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("en", body.GetProperty("culture").GetString());
        Assert.Equal(plain.GetRawText(), body.GetRawText());
    }

    [Fact]
    public async Task The_public_operation_is_described_without_security_and_with_its_response_schema()
    {
        using var host = await StartAsync();

        var (response, doc) = await Get(host, "/openapi/v1.json");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var operation = doc.GetProperty("paths").GetProperty("/api/v1/localization/resources/{culture}").GetProperty("get");
        Assert.Equal("localizationResourcesGet", operation.GetProperty("operationId").GetString());
        Assert.Equal("none", operation.GetProperty("x-eolent-tenancy").GetString());
        Assert.False(operation.TryGetProperty("security", out _));
        Assert.False(operation.TryGetProperty("x-eolent-permission", out _));
        var schema = operation.GetProperty("responses").GetProperty("200").GetProperty("content").GetProperty("application/json").GetProperty("schema").GetProperty("properties");
        Assert.True(schema.TryGetProperty("culture", out _));
        Assert.True(schema.TryGetProperty("messages", out _));
    }

    [Fact]
    public async Task The_operation_needs_no_tenant_and_no_token()
    {
        using var host = await StartAsync();

        var (response, _) = await Get(host, "/api/v1/localization/resources/en");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}
