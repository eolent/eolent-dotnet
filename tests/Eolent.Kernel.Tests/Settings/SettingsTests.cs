using System;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Localization;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Settings;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Tests.Settings;

public sealed class SettingsTests
{
    private const string Length = "Identity.Password.MinimumLength";
    private const string Culture = "Localization.DefaultCulture";
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");

    private static ServiceProvider Host(ManualTime? time = null, InMemorySettingStore? store = null, bool withLocalization = true)
    {
        var manifests = withLocalization ? new[] { Samples.Json("tenants"), Samples.Json("identity"), Samples.Json("localization") } : new[] { Samples.Json("tenants"), Samples.Json("identity") };
        return TestHost.Build(
            services =>
            {
                services.AddSingleton<ISettingStore>(store ?? new InMemorySettingStore());
                services.AddEolentSettings();
                if (time is not null)
                {
                    services.AddSingleton<TimeProvider>(time);
                }
            },
            manifests);
    }

    [Fact]
    public async Task A_value_that_was_never_set_is_the_manifest_default()
    {
        using var host = Host();
        using var scope = host.CreateScope();
        var settings = scope.ServiceProvider.GetRequiredService<ISettings>();

        Assert.Equal(12, await settings.GetAsync<int>(Length, new SettingContext(TenantA)));
        Assert.Equal(12L, await settings.GetAsync<long>(Length, SettingContext.Global));
    }

    [Fact]
    public async Task The_tenant_value_overrides_the_global_one_and_only_for_that_tenant()
    {
        using var host = Host();
        using var scope = host.CreateScope();
        var settings = scope.ServiceProvider.GetRequiredService<ISettings>();

        await settings.SetAsync(Length, SettingLevel.Global, 10);
        await settings.SetAsync(Length, SettingLevel.Tenant, 16, new SettingContext(TenantA));

        Assert.Equal(16, await settings.GetAsync<int>(Length, new SettingContext(TenantA)));
        Assert.Equal(10, await settings.GetAsync<int>(Length, new SettingContext(TenantB)));
        Assert.Equal(10, await settings.GetAsync<int>(Length, SettingContext.Global));
    }

    [Fact]
    public async Task Removing_a_value_lets_the_next_level_apply_again()
    {
        using var host = Host();
        using var scope = host.CreateScope();
        var settings = scope.ServiceProvider.GetRequiredService<ISettings>();
        await settings.SetAsync(Length, SettingLevel.Tenant, 16, new SettingContext(TenantA));

        await settings.RemoveAsync(Length, SettingLevel.Tenant, new SettingContext(TenantA));

        Assert.Equal(12, await settings.GetAsync<int>(Length, new SettingContext(TenantA)));
        Assert.Null(await settings.GetAtLevelAsync<int>(Length, SettingLevel.Tenant, new SettingContext(TenantA)));
    }

    [Fact]
    public async Task A_level_the_scope_does_not_allow_is_a_validation_error()
    {
        using var host = Host();
        using var scope = host.CreateScope();
        var settings = scope.ServiceProvider.GetRequiredService<ISettings>();

        var user = await Assert.ThrowsAsync<EolentValidationException>(
            () => settings.SetAsync(Length, SettingLevel.User, 16, new SettingContext(TenantA, Guid.NewGuid())));
        Assert.Equal("/level", user.Items[0].BodyPath);

        var noTenant = await Assert.ThrowsAsync<EolentValidationException>(
            () => settings.SetAsync(Length, SettingLevel.Tenant, 16, SettingContext.Global));
        Assert.Equal("/tenantId", noTenant.Items[0].BodyPath);
    }

    [Fact]
    public async Task A_value_of_the_wrong_type_is_rejected_and_a_stored_one_is_ignored()
    {
        var store = new InMemorySettingStore();
        using var host = Host(store: store);
        using var scope = host.CreateScope();
        var settings = scope.ServiceProvider.GetRequiredService<ISettings>();

        await Assert.ThrowsAsync<EolentValidationException>(() => settings.SetAsync(Length, SettingLevel.Global, "long"));
        await Assert.ThrowsAsync<EolentValidationException>(() => settings.SetAsync(Length, SettingLevel.Global, 1.5));

        // A bad value that got into the store some other way never breaks a read: the default applies.
        await store.SetAsync(Length, SettingLevel.Global, null, null, JsonSerializer.SerializeToElement("garbage"), default);
        Assert.Equal(12, await settings.GetAsync<int>(Length, SettingContext.Global));
    }

    [Fact]
    public async Task A_stored_number_outside_the_int_range_is_ignored_when_read_as_int()
    {
        var store = new InMemorySettingStore();
        using var host = Host(store: store);
        using var scope = host.CreateScope();
        var settings = scope.ServiceProvider.GetRequiredService<ISettings>();
        await store.SetAsync(Length, SettingLevel.Global, null, null, JsonSerializer.SerializeToElement(5_000_000_000L), default);

        Assert.Equal(12, await settings.GetAsync<int>(Length, SettingContext.Global));
        Assert.Equal(5_000_000_000L, await settings.GetAsync<long>(Length, SettingContext.Global));
        Assert.Null(await settings.GetAtLevelAsync<int>(Length, SettingLevel.Global, SettingContext.Global));
    }

    [Fact]
    public async Task An_expired_entry_of_another_tenant_is_swept()
    {
        var time = new ManualTime(new DateTimeOffset(2026, 11, 21, 8, 0, 0, TimeSpan.Zero));
        var store = new InMemorySettingStore();
        using var host = Host(time, store);
        using var scope = host.CreateScope();
        var settings = scope.ServiceProvider.GetRequiredService<ISettings>();
        var cache = host.GetRequiredService<SettingCache>();

        await settings.GetAsync<int>(Length, new SettingContext(TenantA));
        // A tenant setting reads two levels: tenant and global.
        Assert.Equal(2, cache.Count);
        time.Advance(TimeSpan.FromMinutes(2));
        await settings.GetAsync<int>(Length, new SettingContext(TenantB));

        Assert.Equal(2, cache.Count);
    }

    [Fact]
    public void Adding_settings_without_a_store_fails_at_startup()
    {
        var services = new ServiceCollection();

        Assert.Throws<InvalidOperationException>(() => services.AddEolentSettings());
    }

    private sealed class CountingFailingStore : ISettingStore
    {
        public int Calls { get; private set; }

        public Task<JsonElement?> GetAsync(string name, SettingLevel level, Guid? tenantId, Guid? userId, System.Threading.CancellationToken cancellationToken)
        {
            Calls++;
            throw new TimeoutException("down");
        }

        public Task SetAsync(string name, SettingLevel level, Guid? tenantId, Guid? userId, JsonElement value, System.Threading.CancellationToken cancellationToken) => Task.CompletedTask;

        public Task RemoveAsync(string name, SettingLevel level, Guid? tenantId, Guid? userId, System.Threading.CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public async Task After_a_store_failure_reads_fail_fast_until_the_back_off_has_passed()
    {
        var time = new ManualTime(new DateTimeOffset(2026, 11, 21, 8, 0, 0, TimeSpan.Zero));
        var store = new CountingFailingStore();
        using var host = TestHost.Build(
            services =>
            {
                services.AddSingleton<ISettingStore>(store);
                services.AddEolentSettings();
                services.AddSingleton<TimeProvider>(time);
            },
            Samples.Json("tenants"),
            Samples.Json("identity"));
        using var scope = host.CreateScope();
        var settings = scope.ServiceProvider.GetRequiredService<ISettings>();

        await Assert.ThrowsAsync<TimeoutException>(() => settings.GetAsync<int>(Length, new SettingContext(TenantA)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => settings.GetAsync<int>(Length, new SettingContext(TenantB)));
        Assert.Equal(1, store.Calls);

        time.Advance(TimeSpan.FromSeconds(6));
        await Assert.ThrowsAsync<TimeoutException>(() => settings.GetAsync<int>(Length, new SettingContext(TenantA)));
        Assert.Equal(2, store.Calls);
    }

    [Fact]
    public async Task An_undeclared_name_or_a_wrong_requested_type_throws()
    {
        using var host = Host();
        using var scope = host.CreateScope();
        var settings = scope.ServiceProvider.GetRequiredService<ISettings>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => settings.GetAsync<int>("Nothing.Declared", SettingContext.Global));
        await Assert.ThrowsAsync<InvalidOperationException>(() => settings.GetAsync<string>(Length, SettingContext.Global));
    }

    [Fact]
    public async Task Reads_are_cached_until_the_time_passes_or_this_instance_writes()
    {
        var time = new ManualTime(new DateTimeOffset(2026, 11, 21, 8, 0, 0, TimeSpan.Zero));
        var store = new InMemorySettingStore();
        using var host = Host(time, store);
        using var scope = host.CreateScope();
        var settings = scope.ServiceProvider.GetRequiredService<ISettings>();
        var tenant = new SettingContext(TenantA);

        Assert.Equal(12, await settings.GetAsync<int>(Length, tenant));

        // Another instance writes directly to the store: this one still serves the cached value until it expires.
        await store.SetAsync(Length, SettingLevel.Tenant, TenantA, null, JsonSerializer.SerializeToElement(20), default);
        Assert.Equal(12, await settings.GetAsync<int>(Length, tenant));
        time.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal(20, await settings.GetAsync<int>(Length, tenant));

        // A write through ISettings is visible at once.
        await settings.SetAsync(Length, SettingLevel.Tenant, 24, tenant);
        Assert.Equal(24, await settings.GetAsync<int>(Length, tenant));
    }

    [Fact]
    public async Task The_default_culture_comes_from_the_setting_for_the_tenant_and_the_deployment()
    {
        using var host = Host();
        using var scope = host.CreateScope();
        var settings = scope.ServiceProvider.GetRequiredService<ISettings>();
        var factory = scope.ServiceProvider.GetRequiredService<LocalizationContextFactory>();

        var before = await factory.CreateAsync(null, TenantA, default);
        Assert.Equal("en", before.DeploymentDefaultCulture);
        Assert.Null(before.TenantDefaultCulture);

        await settings.SetAsync(Culture, SettingLevel.Global, "de");
        await settings.SetAsync(Culture, SettingLevel.Tenant, "cs", new SettingContext(TenantA));

        var tenantA = await factory.CreateAsync(null, TenantA, default);
        var tenantB = await factory.CreateAsync(null, TenantB, default);
        var none = await factory.CreateAsync(null, default);

        Assert.Equal("cs", tenantA.TenantDefaultCulture);
        Assert.Equal("de", tenantA.DeploymentDefaultCulture);
        Assert.Null(tenantB.TenantDefaultCulture);
        Assert.Equal("de", tenantB.DeploymentDefaultCulture);
        Assert.Equal("de", none.DeploymentDefaultCulture);
    }

    [Fact]
    public async Task A_default_culture_that_is_not_a_tag_is_ignored()
    {
        var store = new InMemorySettingStore();
        using var host = Host(store: store);
        using var scope = host.CreateScope();
        var factory = scope.ServiceProvider.GetRequiredService<LocalizationContextFactory>();
        await store.SetAsync(Culture, SettingLevel.Global, null, null, JsonSerializer.SerializeToElement("not a tag!"), default);
        await store.SetAsync(Culture, SettingLevel.Tenant, TenantA, null, JsonSerializer.SerializeToElement("%%"), default);

        var context = await factory.CreateAsync(null, TenantA, default);

        Assert.Null(context.TenantDefaultCulture);
        Assert.Equal("en", context.DeploymentDefaultCulture);
    }

    [Fact]
    public async Task Without_the_localization_module_the_deployment_default_is_en()
    {
        using var host = Host(withLocalization: false);
        using var scope = host.CreateScope();
        var factory = scope.ServiceProvider.GetRequiredService<LocalizationContextFactory>();

        var context = await factory.CreateAsync(null, TenantA, default);

        Assert.Null(context.TenantDefaultCulture);
        Assert.Equal("en", context.DeploymentDefaultCulture);
    }
}
