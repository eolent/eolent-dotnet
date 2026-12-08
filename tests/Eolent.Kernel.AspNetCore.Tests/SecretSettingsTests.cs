using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Settings;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Eolent.Kernel.AspNetCore.Tests;

/// <summary>Secret settings (spec/settings.md section 2, ADR 0020) over the real Data Protection key ring.</summary>
public sealed class SecretSettingsTests : IDisposable
{
    private const string ApiKey = "Shop.Register.ApiKey";
    private const string Plain = "Shop.Register.Address";
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");
    private readonly string _keys = Path.Combine(Path.GetTempPath(), "eolent-keys-" + Guid.NewGuid().ToString("N"));

    private sealed class Shop : IEolentModule
    {
        public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(
            """
            { "manifestVersion": "0.2", "name": "shop", "version": "0.1.0",
              "settings": [
                { "name": "Shop.Register.ApiKey", "valueType": "secret", "scope": "tenant" },
                { "name": "Shop.Register.Address", "valueType": "string", "scope": "tenant", "default": "https://register.example.com" } ] }
            """,
            "shop",
            options);

        public void ConfigureServices(IServiceCollection services)
        {
        }
    }

    /// <summary>Keeps every line and every exception that was logged.</summary>
    private sealed class Capture : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Enqueue(formatter(state, exception) + " " + exception);

        public void Dispose()
        {
        }
    }

    /// <summary>A store whose reads fail, to see what the failure path logs.</summary>
    private sealed class Failing(ISettingStore inner) : ISettingStore
    {
        public bool Fail { get; set; }

        public Task<JsonElement?> GetAsync(string name, SettingLevel level, Guid? tenantId, Guid? userId, CancellationToken cancellationToken)
            => Fail ? throw new InvalidOperationException("the store is down") : inner.GetAsync(name, level, tenantId, userId, cancellationToken);

        public Task<SettingEntry?> GetEntryAsync(string name, SettingLevel level, Guid? tenantId, Guid? userId, CancellationToken cancellationToken)
            => inner.GetEntryAsync(name, level, tenantId, userId, cancellationToken);

        public Task SetAsync(string name, SettingLevel level, Guid? tenantId, Guid? userId, JsonElement value, CancellationToken cancellationToken)
            => inner.SetAsync(name, level, tenantId, userId, value, cancellationToken);

        public Task RemoveAsync(string name, SettingLevel level, Guid? tenantId, Guid? userId, CancellationToken cancellationToken)
            => inner.RemoveAsync(name, level, tenantId, userId, cancellationToken);
    }

    private ServiceProvider Host(ISettingStore store, Capture? capture = null, string? keys = null)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging =>
        {
            logging.SetMinimumLevel(LogLevel.Trace);
            if (capture is not null)
            {
                logging.AddProvider(capture);
            }
        });
        services.AddEolent(b => b.AddModule(new Shop()));
        services.AddSingleton(store);
        services.AddEolentSettings(o => o.FailureBackoff = TimeSpan.Zero);
        services.AddEolentDataProtection(new EolentDataProtectionOptions { ApplicationName = "eolent-tests", KeysPath = keys ?? _keys });
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static string Marker() => "secret-" + Guid.NewGuid().ToString("N");

    [Fact]
    public async Task A_secret_is_stored_protected_and_read_back_in_its_tenant_only()
    {
        var store = new InMemorySettingStore();
        await using var host = Host(store);
        var settings = host.CreateScope().ServiceProvider.GetRequiredService<ISettings>();
        var value = Marker();

        await settings.SetAsync(ApiKey, SettingLevel.Tenant, value, new SettingContext(TenantA));

        var stored = await store.GetAsync(ApiKey, SettingLevel.Tenant, TenantA, null, CancellationToken.None);
        Assert.NotNull(stored);
        Assert.DoesNotContain(value, stored.Value.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(value, await settings.GetAsync<string>(ApiKey, new SettingContext(TenantA)));
        Assert.Equal(value, await settings.GetStringAtLevelAsync(ApiKey, SettingLevel.Tenant, new SettingContext(TenantA)));
        Assert.Equal(string.Empty, await settings.GetAsync<string>(ApiKey, new SettingContext(TenantB)));
    }

    [Fact]
    public async Task The_state_says_whether_it_is_set_and_when_without_the_value()
    {
        await using var host = Host(new InMemorySettingStore());
        var settings = host.CreateScope().ServiceProvider.GetRequiredService<ISettings>();
        var before = DateTimeOffset.UtcNow;

        Assert.Equal(new SettingState(false, null), await settings.GetStateAsync(ApiKey, SettingLevel.Tenant, new SettingContext(TenantA)));
        await settings.SetAsync(ApiKey, SettingLevel.Tenant, Marker(), new SettingContext(TenantA));
        var state = await settings.GetStateAsync(ApiKey, SettingLevel.Tenant, new SettingContext(TenantA));
        await settings.RemoveAsync(ApiKey, SettingLevel.Tenant, new SettingContext(TenantA));

        Assert.True(state.IsSet);
        Assert.NotNull(state.UpdatedAt);
        Assert.True(state.UpdatedAt >= before);
        Assert.False((await settings.GetStateAsync(ApiKey, SettingLevel.Tenant, new SettingContext(TenantA))).IsSet);
    }

    [Theory]
    [InlineData("")]
    [InlineData(5)]
    public async Task An_empty_or_non_text_secret_is_refused_and_keeps_the_value(object value)
    {
        await using var host = Host(new InMemorySettingStore());
        var settings = host.CreateScope().ServiceProvider.GetRequiredService<ISettings>();
        var kept = Marker();
        await settings.SetAsync(ApiKey, SettingLevel.Tenant, kept, new SettingContext(TenantA));

        var error = await Assert.ThrowsAsync<EolentValidationException>(() => settings.SetAsync(ApiKey, SettingLevel.Tenant, value, new SettingContext(TenantA)));

        Assert.Equal("/value", Assert.Single(error.Items).BodyPath);
        Assert.Equal(kept, await settings.GetAsync<string>(ApiKey, new SettingContext(TenantA)));
    }

    [Fact]
    public async Task A_secret_survives_a_new_process_with_the_same_key_ring_and_not_with_another()
    {
        var store = new InMemorySettingStore();
        var value = Marker();
        await using (var first = Host(store))
        {
            await first.CreateScope().ServiceProvider.GetRequiredService<ISettings>().SetAsync(ApiKey, SettingLevel.Tenant, value, new SettingContext(TenantA));
        }

        await using (var second = Host(store))
        {
            Assert.Equal(value, await second.CreateScope().ServiceProvider.GetRequiredService<ISettings>().GetAsync<string>(ApiKey, new SettingContext(TenantA)));
        }

        // Another key ring (a lost one, or a restore without it) cannot read the value: the default applies and the log names the setting, never the value.
        var capture = new Capture();
        var other = Path.Combine(_keys, "other");
        await using var third = Host(store, capture, other);
        Assert.Equal(string.Empty, await third.CreateScope().ServiceProvider.GetRequiredService<ISettings>().GetAsync<string>(ApiKey, new SettingContext(TenantA)));
        Assert.False((await third.CreateScope().ServiceProvider.GetRequiredService<ISettings>().GetStateAsync(ApiKey, SettingLevel.Tenant, new SettingContext(TenantA))).IsSet);
        Assert.Contains(capture.Lines, static l => l.Contains(ApiKey, StringComparison.Ordinal) && l.Contains("cannot be decrypted", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_value_protected_for_one_setting_does_not_read_as_another()
    {
        await using var host = Host(new InMemorySettingStore());
        var protector = host.GetRequiredService<ISecretProtector>();
        var text = protector.Protect(SecretPurposes.Setting(ApiKey), "abc");

        Assert.True(protector.TryUnprotect(SecretPurposes.Setting(ApiKey), text, out var plain, out var again));
        Assert.Equal("abc", plain);
        Assert.False(again);
        Assert.False(protector.TryUnprotect(SecretPurposes.Setting("Shop.Other.ApiKey"), text, out _, out _));
        Assert.False(protector.TryUnprotect(SecretPurposes.Setting(ApiKey), "not-protected", out _, out _));
    }

    [Fact]
    public async Task No_path_writes_the_value_to_a_log()
    {
        var capture = new Capture();
        var store = new Failing(new InMemorySettingStore());
        var value = Marker();
        await using var host = Host(store, capture);
        var settings = host.CreateScope().ServiceProvider.GetRequiredService<ISettings>();

        await settings.SetAsync(ApiKey, SettingLevel.Tenant, value, new SettingContext(TenantA));
        await settings.GetAsync<string>(ApiKey, new SettingContext(TenantA));
        await settings.GetStateAsync(ApiKey, SettingLevel.Tenant, new SettingContext(TenantA));
        await Assert.ThrowsAsync<EolentValidationException>(() => settings.SetAsync(ApiKey, SettingLevel.User, value, new SettingContext(TenantA, Guid.NewGuid())));
        await Assert.ThrowsAsync<InvalidOperationException>(() => settings.GetAsync<int>(ApiKey, new SettingContext(TenantA)));
        store.Fail = true;
        await settings.RemoveAsync(ApiKey, SettingLevel.Tenant, new SettingContext(TenantB));
        await Assert.ThrowsAsync<InvalidOperationException>(() => settings.GetAsync<string>(ApiKey, new SettingContext(TenantB)));

        Assert.NotEmpty(capture.Lines);
        Assert.DoesNotContain(capture.Lines, l => l.Contains(value, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_plain_setting_is_not_protected()
    {
        var store = new InMemorySettingStore();
        await using var host = Host(store);
        var settings = host.CreateScope().ServiceProvider.GetRequiredService<ISettings>();

        await settings.SetAsync(Plain, SettingLevel.Tenant, "https://other.example.com", new SettingContext(TenantA));

        Assert.Equal("https://other.example.com", (await store.GetAsync(Plain, SettingLevel.Tenant, TenantA, null, CancellationToken.None))!.Value.GetString());
    }

    [Fact]
    public async Task A_production_host_that_stores_secrets_needs_a_kept_key_ring()
    {
        static IHost Build(string environment, string? keys)
            => new HostBuilder()
                .UseEnvironment(environment)
                .ConfigureServices(services =>
                {
                    services.AddEolent(b => b.AddModule(new Shop()));
                    var configuration = new ConfigurationBuilder().AddInMemoryCollection(keys is null ? [] : new Dictionary<string, string?> { ["Eolent:DataProtection:KeysPath"] = keys }).Build();
                    services.AddEolentDataProtection(configuration);
                })
                .Build();

        using var production = Build(Environments.Production, null);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => production.StartAsync());
        Assert.Contains("Eolent:DataProtection:KeysPath", error.Message, StringComparison.Ordinal);

        using var kept = Build(Environments.Production, _keys);
        await kept.StartAsync();
        await kept.StopAsync();

        using var development = Build(Environments.Development, null);
        await development.StartAsync();
        await development.StopAsync();
    }

    public void Dispose()
    {
        if (Directory.Exists(_keys))
        {
            Directory.Delete(_keys, recursive: true);
        }
    }
}
