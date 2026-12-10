using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Data;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Eolent.Settings.Api;
using Eolent.Settings.Application;
using Eolent.Settings.Domain;
using Eolent.Settings.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eolent.Settings.DataContract;

/// <summary>
/// The settings store on a real database (spec/settings.md, ADR 0020, plan docs/plans/integrations-i3.md): values per level and per tenant, the time of the last change, a secret stored only as
/// protected text, and the re-encryption of values whose key is no longer the current one.
/// </summary>
public abstract class SettingsDataContract
{
    private const string ApiKey = "Probe.Register.ApiKey";
    private const string Theme = "Probe.Look.Theme";
    private const string PageSize = "Probe.Lists.PageSize";
    private const string Limit = "Probe.Orders.Limit";
    private const string LegacyPurpose = "Probe.Legacy";
    private static readonly SecretColumn ProbeColumn = new("probe", "ProbeRecord", "Password", "probe_records", "Id", true, [LegacyPurpose]);
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-0000000000a1");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-4000-8000-0000000000b2");

    /// <summary>Configures the provider for the database called <paramref name="database"/>, creating the database and its schema when the provider needs it.</summary>
    protected abstract void UseProvider(DbContextOptionsBuilder builder, string database);

    [Fact]
    public async Task Values_are_kept_per_level_and_per_tenant_with_the_time_of_their_change()
    {
        await using var host = Instance(Guid.NewGuid().ToString());
        var user = Guid.CreateVersion7();

        await SetAsync(host, Theme, SettingLevel.Tenant, "dark", new SettingContext(TenantA));
        await SetAsync(host, PageSize, SettingLevel.User, 50, new SettingContext(TenantA, user));
        await SetAsync(host, PageSize, SettingLevel.Tenant, 40, new SettingContext(TenantA));
        await SetAsync(host, Limit, SettingLevel.Global, 7, SettingContext.Global);
        await SetAsync(host, Theme, SettingLevel.Tenant, "blue", new SettingContext(TenantA));

        await using var scope = host.CreateAsyncScope();
        var settings = scope.ServiceProvider.GetRequiredService<ISettings>();
        Assert.Equal("blue", await settings.GetAsync<string>(Theme, new SettingContext(TenantA)));
        Assert.Equal("light", await settings.GetAsync<string>(Theme, new SettingContext(TenantB)));
        Assert.Equal(50, await settings.GetAsync<int>(PageSize, new SettingContext(TenantA, user)));
        Assert.Equal(40, await settings.GetAsync<int>(PageSize, new SettingContext(TenantA, Guid.CreateVersion7())));
        Assert.Equal(7, await settings.GetAsync<int>(Limit, new SettingContext(TenantB)));
        var state = await settings.GetStateAsync(Theme, SettingLevel.Tenant, new SettingContext(TenantA));
        Assert.True(state.IsSet);
        Assert.NotNull(state.UpdatedAt);
        Assert.False((await settings.GetStateAsync(Theme, SettingLevel.Tenant, new SettingContext(TenantB))).IsSet);

        await settings.RemoveAsync(Theme, SettingLevel.Tenant, new SettingContext(TenantA));
        await settings.RemoveAsync(Theme, SettingLevel.Tenant, new SettingContext(TenantA));
        Assert.Equal("light", await scope.ServiceProvider.GetRequiredService<ISettings>().GetAsync<string>(Theme, new SettingContext(TenantA)));
    }

    [Fact]
    public async Task A_secret_is_stored_only_as_protected_text()
    {
        await using var host = Instance(Guid.NewGuid().ToString());
        var value = "secret-" + Guid.NewGuid().ToString("N");

        await SetAsync(host, ApiKey, SettingLevel.Tenant, value, new SettingContext(TenantA));

        await using var scope = host.CreateAsyncScope();
        var rows = await scope.ServiceProvider.GetRequiredService<EolentDbContext>().Set<SettingValue>().IgnoreQueryFilters().Where(static v => v.Name == ApiKey).ToListAsync();
        var row = Assert.Single(rows);
        Assert.Equal(TenantA, row.TenantId);
        Assert.DoesNotContain(value, row.Value, StringComparison.Ordinal);
        Assert.Equal(value, await scope.ServiceProvider.GetRequiredService<ISettings>().GetAsync<string>(ApiKey, new SettingContext(TenantA)));
        Assert.Equal(string.Empty, await scope.ServiceProvider.GetRequiredService<ISettings>().GetAsync<string>(ApiKey, new SettingContext(TenantB)));
    }

    [Fact]
    public async Task Values_written_with_an_old_key_are_written_again_with_the_current_one()
    {
        var protector = new VersionedProtector();
        await using var host = Instance(Guid.NewGuid().ToString(), protector);
        await SetAsync(host, ApiKey, SettingLevel.Tenant, "a-value", new SettingContext(TenantA));
        await SetAsync(host, ApiKey, SettingLevel.Tenant, "b-value", new SettingContext(TenantB));
        protector.Version = 2;

        foreach (var tenant in new[] { TenantA, TenantB })
        {
            using var ambient = AmbientTenantContext.Use(tenant);
            await using var scope = host.CreateAsyncScope();
            var result = await scope.ServiceProvider.GetRequiredService<ISecretReencryption>().ReencryptAsync(host: false, 100, CancellationToken.None);
            Assert.Equal(new ReencryptionResult(1, 0, false), result);
        }

        await using var check = host.CreateAsyncScope();
        var rows = await check.ServiceProvider.GetRequiredService<EolentDbContext>().Set<SettingValue>().IgnoreQueryFilters().Where(static v => v.Name == ApiKey).ToListAsync();
        Assert.All(rows, static r => Assert.Contains("v2:", r.Value, StringComparison.Ordinal));
        Assert.Equal("b-value", await check.ServiceProvider.GetRequiredService<ISettings>().GetAsync<string>(ApiKey, new SettingContext(TenantB)));
        using (AmbientTenantContext.Use(TenantA))
        {
            Assert.Equal(new ReencryptionResult(0, 0, false), await check.ServiceProvider.GetRequiredService<ISecretReencryption>().ReencryptAsync(host: false, 100, CancellationToken.None));
        }
    }

    [Fact]
    public async Task Registered_secret_columns_are_written_again_after_the_settings()
    {
        var protector = new VersionedProtector();
        await using var host = Instance(Guid.NewGuid().ToString(), protector);
        var mine = new[] { Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7() };
        var legacy = Guid.CreateVersion7();
        var theirs = Guid.CreateVersion7();
        var damaged = Guid.CreateVersion7();
        await AddRecordsAsync(host, TenantA, [.. mine.Select(id => (id, protector.Protect(ProbeColumn.PurposeFor(id), "value-" + id)))]);
        await AddRecordsAsync(host, TenantA, [(legacy, protector.Protect(LegacyPurpose, "old-value")), (damaged, protector.Protect("Elsewhere", "x"))]);
        await AddRecordsAsync(host, TenantB, [(theirs, protector.Protect(ProbeColumn.PurposeFor(theirs), "theirs"))]);
        protector.Version = 2;

        using (AmbientTenantContext.Use(TenantA))
        {
            await using var scope = host.CreateAsyncScope();
            var service = scope.ServiceProvider.GetRequiredService<ISecretReencryption>();
            // A batch of two pages through all five rows of the tenant: four rewritten, one that no purpose reads.
            Assert.Equal(new ReencryptionResult(4, 1, false), await service.ReencryptColumnsAsync(host: false, 2, CancellationToken.None));
            Assert.Equal(new ReencryptionResult(0, 1, false), await service.ReencryptColumnsAsync(host: false, 2, CancellationToken.None));
            Assert.Equal(new ReencryptionResult(0, 0, false), await service.ReencryptColumnsAsync(host: true, 2, CancellationToken.None));
        }

        var rows = await RecordsAsync(host);
        Assert.All(rows.Where(r => mine.Contains(r.Id) || r.Id == legacy), r => Assert.StartsWith("v2:" + ProbeColumn.PurposeFor(r.Id) + ":", r.Password, StringComparison.Ordinal));
        // The other tenant's row waits for its own run, and what nothing reads is left as it was.
        Assert.StartsWith("v1:", rows.Single(r => r.Id == theirs).Password, StringComparison.Ordinal);
        Assert.StartsWith("v1:Elsewhere:", rows.Single(r => r.Id == damaged).Password, StringComparison.Ordinal);

        using (AmbientTenantContext.Use(TenantB))
        {
            await using var scope = host.CreateAsyncScope();
            var job = new ReencryptSecretsJob(scope.ServiceProvider.GetRequiredService<ISecretReencryption>());
            await job.RunAsync(new JobContext(ReencryptSecretsJob.TenantJob, Guid.CreateVersion7(), TenantB, DateTimeOffset.UtcNow, JobTrigger.Schedule, 1, 1), CancellationToken.None);
        }

        Assert.StartsWith("v2:", (await RecordsAsync(host)).Single(r => r.Id == theirs).Password, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_column_that_cannot_be_walked_does_not_keep_the_others_on_their_old_key()
    {
        var protector = new VersionedProtector();
        await using var host = Instance(Guid.NewGuid().ToString(), protector);
        var id = Guid.CreateVersion7();
        await AddRecordsAsync(host, TenantA, [(id, protector.Protect(ProbeColumn.PurposeFor(id), "value"))]);
        protector.Version = 2;

        using var tenant = AmbientTenantContext.Use(TenantA);
        await using var scope = host.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var wrong = ProbeColumn with { Entity = "Missing", Table = "no_such_table" };
        var reencryption = new EfSecretReencryption(services.GetRequiredService<EolentDbContext>(), services.GetRequiredService<IModuleCatalog>(), protector, [wrong, ProbeColumn], services.GetRequiredService<RecordSecret>());

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => reencryption.ReencryptColumnsAsync(host: false, 100, CancellationToken.None));

        Assert.Contains("probe.Missing.Password", failure.Message, StringComparison.Ordinal);
        Assert.StartsWith("v2:", (await RecordsAsync(host)).Single(r => r.Id == id).Password, StringComparison.Ordinal);
    }

    private static async Task AddRecordsAsync(ServiceProvider host, Guid tenant, IReadOnlyList<(Guid Id, string Password)> records)
    {
        using var ambient = AmbientTenantContext.Use(tenant);
        await using var scope = host.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<EolentDbContext>();
        context.AddRange(records.Select(static r => new ProbeRecord { Id = r.Id, Password = r.Password }));
        await context.SaveChangesAsync();
    }

    private static async Task<List<ProbeRecord>> RecordsAsync(ServiceProvider host)
    {
        await using var scope = host.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<EolentDbContext>().Set<ProbeRecord>().IgnoreQueryFilters().AsNoTracking().ToListAsync();
    }

    private static async Task SetAsync(ServiceProvider host, string name, SettingLevel level, object value, SettingContext context)
    {
        using var ambient = AmbientTenantContext.Use(context.TenantId);
        await using var scope = host.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ISettings>().SetAsync(name, level, value, context);
    }

    private ServiceProvider Instance(string database, ISecretProtector? protector = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddEolent(b => b.AddModule(new SettingsModule()).AddModule(new ProbeModule()));
        services.AddEolentTenancy();
        services.AddEolentData<SettingsContractContext>((_, o) => UseProvider(o, database));
        services.AddEolentSettings();
        services.AddSingleton<IModuleModel, ProbeModel>();
        services.AddEolentSecretColumn(ProbeColumn);
        services.AddEolentDataProtection(new EolentDataProtectionOptions { ApplicationName = "settings-contract", KeysPath = Path.Combine(Path.GetTempPath(), "eolent-settings-contract-" + database) });
        if (protector is not null)
        {
            services.Replace(ServiceDescriptor.Singleton(protector));
        }

        return services.BuildServiceProvider();
    }

    /// <summary>A module's table with a secret column, for the registry; the database fixtures add <see cref="ProbeModel"/> to the schema.</summary>
    public sealed class ProbeRecord : ITenantScoped
    {
        public Guid Id { get; set; }

        public Guid TenantId { get; set; }

        public string Password { get; set; } = string.Empty;
    }

    /// <summary>Maps <see cref="ProbeRecord"/>.</summary>
    public sealed class ProbeModel : IModuleModel
    {
        /// <inheritdoc />
        public void Configure(ModelBuilder modelBuilder) => modelBuilder.Entity<ProbeRecord>(static e =>
        {
            e.ToTable("probe_records");
            e.HasKey(static r => r.Id);
        });
    }

    private sealed class SettingsContractContext(DbContextOptions<SettingsContractContext> options, ITenantContext tenant, IEnumerable<IModuleModel> models)
        : EolentDbContext(options, tenant, null, models);

    // A protector whose "key" is a version number, so a test can make every stored value old.
    private sealed class VersionedProtector : ISecretProtector
    {
        public int Version { get; set; } = 1;

        public string Protect(string purpose, string value) => $"v{Version}:{purpose}:{new string(value.Reverse().ToArray())}";

        public bool TryUnprotect(string purpose, string protectedValue, out string value, out bool needsReencryption)
        {
            var parts = protectedValue.Split(':', 2);
            value = string.Empty;
            needsReencryption = false;
            if (parts.Length != 2 || !parts[1].StartsWith(purpose + ":", StringComparison.Ordinal))
            {
                return false;
            }

            value = new string(parts[1][(purpose.Length + 1)..].Reverse().ToArray());
            needsReencryption = parts[0] != "v" + Version;
            return true;
        }
    }

    private sealed class ProbeModule : IEolentModule
    {
        public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(
            """
            { "manifestVersion": "0.2", "name": "probe", "version": "0.1.0",
              "settings": [
                { "name": "Probe.Register.ApiKey", "valueType": "secret", "scope": "tenant" },
                { "name": "Probe.Look.Theme", "valueType": "string", "scope": "tenant", "default": "light" },
                { "name": "Probe.Lists.PageSize", "valueType": "integer", "scope": "user", "default": 25 },
                { "name": "Probe.Orders.Limit", "valueType": "integer", "default": 10 } ] }
            """,
            "probe",
            options);

        public void ConfigureServices(IServiceCollection services)
        {
        }
    }
}
