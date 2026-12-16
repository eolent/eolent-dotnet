using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Eolent.Kernel.Http.Tests;

/// <summary>The credentials and headers the kernel adds to outgoing calls (hub plan docs/plans/outgoing-client-auth.md).</summary>
public sealed class OutgoingCredentialsTests
{
    private const string Key = "key-of-tenant-a-0001";

    private static readonly Guid TenantA = Guid.Parse("0b6c1d3e-0000-4000-8000-00000000000a");
    private static readonly Guid TenantB = Guid.Parse("0b6c1d3e-0000-4000-8000-00000000000b");

    /// <summary>Answers 200 and records the headers of each request it was sent.</summary>
    private sealed class Recorder : HttpMessageHandler
    {
        public ConcurrentQueue<(Uri Uri, Dictionary<string, string> Headers)> Seen { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Seen.Enqueue((request.RequestUri!, request.Headers.ToDictionary(static h => h.Key, static h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase)));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }

        public Dictionary<string, string> Last => Seen.Last().Headers;
    }

    /// <summary>Protects by a visible prefix: enough to prove the kernel reads the plain value.</summary>
    private sealed class PrefixProtector : ISecretProtector
    {
        public string Protect(string purpose, string value) => "protected:" + value;

        public bool TryUnprotect(string purpose, string protectedValue, out string value, out bool needsReencryption)
        {
            needsReencryption = false;
            value = protectedValue.StartsWith("protected:", StringComparison.Ordinal) ? protectedValue["protected:".Length..] : string.Empty;
            return value.Length > 0;
        }
    }

    private sealed class Booking : IEolentModule
    {
        public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(
            """
            { "manifestVersion": "0.2", "name": "booking", "version": "0.1.0", "settings": [
              { "name": "Booking.Supplier.BaseAddress", "valueType": "string", "scope": "tenant", "default": "https://supplier.example.com/octo" },
              { "name": "Booking.Supplier.ApiKey", "valueType": "secret", "scope": "tenant" },
              { "name": "Booking.Supplier.User", "valueType": "string", "scope": "tenant" },
              { "name": "Booking.Supplier.Capabilities", "valueType": "string", "scope": "tenant", "default": "octo/pricing" }
            ] }
            """,
            "booking",
            options);

        public void ConfigureServices(IServiceCollection services)
        {
        }
    }

    private static (ServiceProvider Provider, EolentHttpClientTests.Capture Log) Host(Recorder recorder, Action<EolentHttpClientOptions> configure, string environment = "Production")
    {
        var capture = new EolentHttpClientTests.Capture();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(capture));
        services.AddSingleton<IHostEnvironment>(new EolentHttpClientTests.Environment(environment));
        services.AddEolent(b => b.AddModule(new Booking()));
        services.AddSingleton<ISettingStore>(new InMemorySettingStore());
        services.AddSingleton<ISecretProtector, PrefixProtector>();
        services.AddSingleton<ITenantContext, AmbientTenantContext>();
        services.AddEolentSettings();
        services.AddEolentHttpClient<EolentHttpClientTests.IRates, EolentHttpClientTests.Rates>("Booking.Supplier", o =>
        {
            o.BaseAddressSetting = "Booking.Supplier.BaseAddress";
            o.MaxRetries = 0;
            configure(o);
        }).ConfigurePrimaryHttpMessageHandler(() => recorder);
        return (services.BuildServiceProvider(), capture);
    }

    private static async Task SetAsync(ServiceProvider provider, string name, string value, Guid? tenant = null)
    {
        await using var scope = provider.CreateAsyncScope();
        var settings = scope.ServiceProvider.GetRequiredService<ISettings>();
        if (tenant is { } id)
        {
            await settings.SetAsync(name, SettingLevel.Tenant, value, new SettingContext(id, null));
        }
        else
        {
            await settings.SetAsync(name, SettingLevel.Global, value, SettingContext.Global);
        }
    }

    private static async Task GetAsync(ServiceProvider provider, string path, Guid? tenant = null, Action<HttpRequestMessage>? prepare = null)
    {
        using var _ = AmbientTenantContext.Use(tenant);
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        prepare?.Invoke(request);
        using var response = await provider.GetRequiredService<EolentHttpClientTests.IRates>().Http.SendAsync(request);
    }

    [Fact]
    public async Task Bearer_sends_the_key_of_the_tenant_of_the_call_and_a_changed_key_is_used_by_the_next_call()
    {
        var recorder = new Recorder();
        var (provider, _) = Host(recorder, static o => o.Authentication = OutgoingAuthentication.Bearer("Booking.Supplier.ApiKey"));
        await using var _ = provider;
        await SetAsync(provider, "Booking.Supplier.ApiKey", Key, TenantA);
        await SetAsync(provider, "Booking.Supplier.ApiKey", "key-of-tenant-b-0002", TenantB);

        await GetAsync(provider, "products", TenantA);
        Assert.Equal("Bearer " + Key, recorder.Last["Authorization"]);
        await GetAsync(provider, "products", TenantB);
        Assert.Equal("Bearer key-of-tenant-b-0002", recorder.Last["Authorization"]);

        await SetAsync(provider, "Booking.Supplier.ApiKey", "key-of-tenant-a-0003", TenantA);
        await GetAsync(provider, "products", TenantA);
        Assert.Equal("Bearer key-of-tenant-a-0003", recorder.Last["Authorization"]);
        Assert.Equal("https://supplier.example.com/octo/products", recorder.Seen.Last().Uri.ToString());
    }

    [Fact]
    public async Task An_api_key_header_sends_the_value_as_it_is_and_basic_sends_user_and_password()
    {
        var keyed = new Recorder();
        var (first, _) = Host(keyed, static o => o.Authentication = OutgoingAuthentication.ApiKeyHeader("Booking.Supplier.ApiKey", "X-Supplier-Key"));
        await using (first)
        {
            await SetAsync(first, "Booking.Supplier.ApiKey", Key);
            await GetAsync(first, "products");
            Assert.Equal(Key, keyed.Last["X-Supplier-Key"]);
            Assert.False(keyed.Last.ContainsKey("Authorization"));
        }

        var basic = new Recorder();
        var (second, _) = Host(basic, static o => o.Authentication = OutgoingAuthentication.Basic("Booking.Supplier.User", "Booking.Supplier.ApiKey"));
        await using (second)
        {
            await SetAsync(second, "Booking.Supplier.User", "reseller");
            await SetAsync(second, "Booking.Supplier.ApiKey", Key);
            await GetAsync(second, "products");
            Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("reseller:" + Key)), basic.Last["Authorization"]);
        }
    }

    [Fact]
    public async Task A_missing_credential_sends_nothing_and_names_the_setting_but_no_value()
    {
        var recorder = new Recorder();
        var (provider, log) = Host(recorder, static o => o.Authentication = OutgoingAuthentication.Basic("Booking.Supplier.User", "Booking.Supplier.ApiKey"));
        await using var _ = provider;
        await SetAsync(provider, "Booking.Supplier.User", "reseller-user-name");

        var error = await Assert.ThrowsAsync<OutgoingCredentialMissingException>(() => GetAsync(provider, "products"));

        Assert.Empty(recorder.Seen);
        Assert.Equal("Booking.Supplier.ApiKey", error.Setting);
        Assert.Contains("Booking.Supplier.ApiKey", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("reseller-user-name", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(log.Lines, static l => l.Contains("reseller-user-name", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Another_origin_gets_no_credential_and_no_secret_header_but_the_fixed_headers()
    {
        var recorder = new Recorder();
        var (provider, log) = Host(recorder, static o =>
        {
            o.Authentication = OutgoingAuthentication.Bearer("Booking.Supplier.ApiKey");
            o.Headers["Octo-Env"] = "test";
            o.HeaderSettings["X-Secret-Echo"] = "Booking.Supplier.ApiKey";
            o.HeaderSettings["Octo-Capabilities"] = "Booking.Supplier.Capabilities";
        });
        await using var _ = provider;
        await SetAsync(provider, "Booking.Supplier.ApiKey", Key);

        foreach (var other in new[] { "https://elsewhere.example.com/octo/products", "http://supplier.example.com/octo/products", "https://supplier.example.com:8443/octo/products" })
        {
            await GetAsync(provider, other);
            Assert.False(recorder.Last.ContainsKey("Authorization"), other);
            Assert.False(recorder.Last.ContainsKey("X-Secret-Echo"), other);
            Assert.False(recorder.Last.ContainsKey("Octo-Capabilities"), other);
            Assert.Equal("test", recorder.Last["Octo-Env"]);
        }

        Assert.Single(log.Lines, static l => l.Contains("outside its base address", StringComparison.Ordinal));
        Assert.DoesNotContain(log.Lines, static l => l.Contains(Key, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_credential_over_http_is_refused_outside_development_and_sent_in_development()
    {
        var recorder = new Recorder();
        var (production, _) = Host(recorder, static o => o.Authentication = OutgoingAuthentication.Bearer("Booking.Supplier.ApiKey"));
        await using (production)
        {
            await SetAsync(production, "Booking.Supplier.BaseAddress", "http://supplier.example.com/octo");
            await SetAsync(production, "Booking.Supplier.ApiKey", Key);
            await Assert.ThrowsAsync<OutgoingAddressRefusedException>(() => GetAsync(production, "products"));
            Assert.Empty(recorder.Seen);
        }

        var (development, _) = Host(recorder, static o => o.Authentication = OutgoingAuthentication.Bearer("Booking.Supplier.ApiKey"), Environments.Development);
        await using (development)
        {
            await SetAsync(development, "Booking.Supplier.BaseAddress", "http://localhost:5099/octo");
            await SetAsync(development, "Booking.Supplier.ApiKey", Key);
            await GetAsync(development, "products");
            Assert.Equal("Bearer " + Key, recorder.Last["Authorization"]);
        }
    }

    [Fact]
    public async Task Header_settings_and_fixed_headers_are_sent_and_a_header_the_request_carries_wins_without_reading_its_setting()
    {
        var recorder = new Recorder();
        var (provider, _) = Host(recorder, static o =>
        {
            o.Authentication = OutgoingAuthentication.Bearer("Booking.Supplier.ApiKey");
            o.Headers["Octo-Env"] = "test";
            o.HeaderSettings["Octo-Capabilities"] = "Booking.Supplier.Capabilities";
        });
        await using var _ = provider;

        // No key is set yet: a request that brings its own Authorization does not read the setting, so it does not fail.
        await GetAsync(provider, "products", prepare: static r =>
        {
            r.Headers.TryAddWithoutValidation("Authorization", "Bearer own-value");
            r.Headers.TryAddWithoutValidation("Octo-Env", "live");
        });
        Assert.Equal("Bearer own-value", recorder.Last["Authorization"]);
        Assert.Equal("live", recorder.Last["Octo-Env"]);

        await SetAsync(provider, "Booking.Supplier.ApiKey", Key);
        await GetAsync(provider, "products");
        Assert.Equal("octo/pricing", recorder.Last["Octo-Capabilities"]);
        Assert.Equal("test", recorder.Last["Octo-Env"]);
        Assert.Equal("Bearer " + Key, recorder.Last["Authorization"]);
    }

    [Fact]
    public async Task A_tenant_that_sets_the_base_address_gets_only_its_own_credential_never_the_deployments()
    {
        var recorder = new Recorder();
        var (provider, _) = Host(recorder, static o => o.Authentication = OutgoingAuthentication.Bearer("Booking.Supplier.ApiKey"));
        await using var _ = provider;
        await SetAsync(provider, "Booking.Supplier.ApiKey", "deployment-key-0001");
        await SetAsync(provider, "Booking.Supplier.BaseAddress", "https://tenant-host.example.com/octo", TenantA);

        var error = await Assert.ThrowsAsync<OutgoingCredentialMissingException>(() => GetAsync(provider, "products", TenantA));
        Assert.Empty(recorder.Seen);
        Assert.DoesNotContain("deployment-key-0001", error.Message, StringComparison.Ordinal);

        // The deployment's address still gets the deployment's key; the tenant's own key goes to the tenant's address.
        await GetAsync(provider, "products", TenantB);
        Assert.Equal("Bearer deployment-key-0001", recorder.Last["Authorization"]);
        await SetAsync(provider, "Booking.Supplier.ApiKey", Key, TenantA);
        await GetAsync(provider, "products", TenantA);
        Assert.Equal("Bearer " + Key, recorder.Last["Authorization"]);
        Assert.Equal("https://tenant-host.example.com/octo/products", recorder.Seen.Last().Uri.ToString());
    }

    [Fact]
    public async Task A_tenant_address_gets_no_setting_of_the_authentication_from_the_deployment_even_a_plain_one()
    {
        var recorder = new Recorder();
        var (provider, _) = Host(recorder, static o => o.Authentication = OutgoingAuthentication.Basic("Booking.Supplier.User", "Booking.Supplier.ApiKey"));
        await using var _ = provider;
        await SetAsync(provider, "Booking.Supplier.User", "deployment-user");
        await SetAsync(provider, "Booking.Supplier.ApiKey", Key, TenantA);
        await SetAsync(provider, "Booking.Supplier.BaseAddress", "https://tenant-host.example.com/octo", TenantA);

        var error = await Assert.ThrowsAsync<OutgoingCredentialMissingException>(() => GetAsync(provider, "products", TenantA));
        Assert.Equal("Booking.Supplier.User", error.Setting);
        Assert.Empty(recorder.Seen);
    }

    [Fact]
    public async Task A_plain_header_setting_is_a_credential_on_a_tenant_address_and_over_http()
    {
        var recorder = new Recorder();
        var (provider, _) = Host(recorder, static o => o.HeaderSettings["X-Token"] = "Booking.Supplier.User");
        await using var _ = provider;
        await SetAsync(provider, "Booking.Supplier.User", "deployment-token");
        await SetAsync(provider, "Booking.Supplier.BaseAddress", "https://tenant-host.example.com/octo", TenantA);
        await SetAsync(provider, "Booking.Supplier.BaseAddress", "http://plain.example.com/octo", TenantB);

        var tenant = await Assert.ThrowsAsync<OutgoingCredentialMissingException>(() => GetAsync(provider, "products", TenantA));
        Assert.Equal("Booking.Supplier.User", tenant.Setting);
        await SetAsync(provider, "Booking.Supplier.User", "tenant-b-token", TenantB);
        await Assert.ThrowsAsync<OutgoingAddressRefusedException>(() => GetAsync(provider, "products", TenantB));
        Assert.Empty(recorder.Seen);
    }

    [Fact]
    public void A_credential_without_a_base_address_is_refused_when_the_client_is_registered()
    {
        var services = new ServiceCollection();

        Assert.Throws<ArgumentException>(() => services.AddEolentHttpClient<EolentHttpClientTests.IRates, EolentHttpClientTests.Rates>("Bad", static o => o.Authentication = OutgoingAuthentication.Bearer("Booking.Supplier.ApiKey")));
    }
}
