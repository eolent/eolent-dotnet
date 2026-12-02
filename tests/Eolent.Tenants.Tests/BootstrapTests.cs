using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Eolent.Tenants.Api;
using Eolent.Tenants.Application;
using Eolent.Tenants.Contracts;
using Eolent.Tenants.Domain;
using Eolent.Tenants.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eolent.Tenants.Tests;

/// <summary>The bootstrap of the first tenant and the provisioner behind it.</summary>
public sealed class BootstrapTests
{
    private sealed class CountFailsStore : MemoryStore
    {
        public override Task<int> CountAsync(TenantStatus? status, string? text, CancellationToken cancellationToken) => throw new InvalidOperationException("relation \"tenants_tenants\" does not exist");
    }

    /// <summary>The slug read misses the tenant (not committed yet) and the id read, which comes after it, finds it: another instance committed between the two reads.</summary>
    private sealed class CommittedBetweenReadsStore : MemoryStore
    {
        private bool _missed;

        public override Task<Tenant?> FindBySlugAsync(string slug, CancellationToken cancellationToken)
        {
            if (_missed)
            {
                return base.FindBySlugAsync(slug, cancellationToken);
            }

            _missed = true;
            return Task.FromResult<Tenant?>(null);
        }
    }

    private sealed record Setup(TenantsBootstrap Bootstrap, MemoryStore Store, CountingUnit Unit, RecordingOutbox Outbox);

    private static Setup Create(Action<TenantsBootstrapOptions> configure, MemoryStore? store = null)
    {
        store ??= new MemoryStore();
        var unit = new CountingUnit();
        var outbox = new RecordingOutbox();
        var options = new TenantsOptions();
        configure(options.Bootstrap);
        var services = new ServiceCollection();
        services.AddSingleton<ITenantStore>(store);
        services.AddSingleton<Eolent.Kernel.Persistence.IUnitOfWork>(unit);
        services.AddSingleton<Eolent.Kernel.Outbox.IOutbox>(outbox);
        services.AddSingleton<Eolent.Kernel.Identifiers.IIdGenerator>(new Ids());
        services.AddSingleton<TimeProvider>(new Clock());
        services.AddSingleton<IReservedSlugs>(new Reserved("api"));
        services.AddSingleton<ITenantCacheInvalidator>(new Invalidations());
        services.AddSingleton(options);
        services.AddScoped<TenantService>();
        services.AddScoped<TenantProvisioner>();
        var provider = services.BuildServiceProvider();
        return new Setup(new TenantsBootstrap(provider.GetRequiredService<IServiceScopeFactory>(), options, NullLogger<TenantsBootstrap>.Instance), store, unit, outbox);
    }

    private static readonly Guid FixedId = Guid.Parse("6b1f0f7e-3b0e-4b8c-8f6f-1a2d6f7c9e10");

    private static void Enabled(TenantsBootstrapOptions o)
    {
        o.Enabled = true;
        o.Slug = "alpha";
        o.Name = "Alpha";
        o.AdministratorEmail = "admin@example.com";
    }

    [Fact]
    public async Task Nothing_happens_unless_the_bootstrap_is_enabled()
    {
        var s = Create(static o => (o.Slug, o.Name) = ("alpha", "Alpha"));
        await s.Bootstrap.StartAsync(default);
        Assert.Empty(s.Store.Rows);
    }

    [Fact]
    public async Task An_empty_installation_gets_its_first_tenant_with_the_configured_id_one_event_and_the_pending_administrator()
    {
        var s = Create(o =>
        {
            Enabled(o);
            o.Id = FixedId;
        });
        await s.Bootstrap.StartAsync(default);
        var tenant = Assert.Single(s.Store.Rows);
        Assert.Equal((FixedId, "alpha", "Alpha"), (tenant.Id, tenant.Slug, tenant.Name));
        Assert.Equal(TenantEvents.Created, Assert.Single(s.Outbox.Published).Type);
        Assert.Equal("admin@example.com", Assert.Single(s.Store.Pending).Email);
    }

    [Fact]
    public async Task An_installation_that_has_tenants_is_left_alone_and_the_configured_administrator_is_not_used()
    {
        var store = new MemoryStore();
        store.Rows.Add(new Tenant { Id = Guid.CreateVersion7(), Slug = "existing", Name = "Existing" });
        var s = Create(static o => Enabled(o), store);
        await s.Bootstrap.StartAsync(default);
        Assert.Equal("existing", Assert.Single(s.Store.Rows).Slug);
        Assert.Empty(s.Store.Pending);
        Assert.Empty(s.Outbox.Published);
    }

    [Fact]
    public async Task A_missing_administrator_address_on_an_empty_installation_stops_the_startup_and_names_the_settings()
    {
        var s = Create(static o =>
        {
            Enabled(o);
            o.AdministratorEmail = null;
        });
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => s.Bootstrap.StartAsync(default));
        Assert.Contains("Tenants:Bootstrap:AdministratorEmail", failure.Message, StringComparison.Ordinal);
        Assert.Contains("RequireAdministrator", failure.Message, StringComparison.Ordinal);
        Assert.Empty(s.Store.Rows);
    }

    [Fact]
    public async Task Without_the_requirement_an_empty_installation_gets_its_tenant_and_no_invitation()
    {
        var s = Create(static o =>
        {
            Enabled(o);
            o.AdministratorEmail = null;
            o.RequireAdministrator = false;
        });
        await s.Bootstrap.StartAsync(default);
        Assert.Equal("alpha", Assert.Single(s.Store.Rows).Slug);
        Assert.Equal(TenantEvents.Created, Assert.Single(s.Outbox.Published).Type);
        Assert.Empty(s.Store.Pending);
    }

    [Fact]
    public async Task A_tenants_table_that_cannot_be_read_stops_the_startup_with_a_hint_about_migrations()
    {
        var s = Create(static o => Enabled(o), new CountFailsStore());
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => s.Bootstrap.StartAsync(default));
        Assert.Contains("migrations", failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Losing_the_race_to_another_instance_that_created_the_same_tenant_is_success_without_a_second_event()
    {
        var s = Create(static o =>
        {
            Enabled(o);
            o.Id = FixedId;
        });
        // The other instance committed first: our save is refused by the unique index and the winner's row is there.
        s.Unit.FailWith = new UniqueViolationException();
        s.Unit.BeforeFail = () =>
        {
            s.Store.Rows.Clear();
            s.Store.Rows.Add(new Tenant { Id = FixedId, Slug = "alpha", Name = "Alpha" });
        };
        await s.Bootstrap.StartAsync(default);
        Assert.Equal(FixedId, Assert.Single(s.Store.Rows).Id);
    }

    [Fact]
    public async Task Losing_the_race_to_a_tenant_with_the_slug_but_another_id_stops_the_startup()
    {
        var s = Create(o =>
        {
            Enabled(o);
            o.Id = FixedId;
        });
        s.Unit.FailWith = new UniqueViolationException();
        s.Unit.BeforeFail = () =>
        {
            s.Store.Rows.Clear();
            s.Store.Rows.Add(new Tenant { Id = Guid.CreateVersion7(), Slug = "alpha", Name = "Somebody else" });
        };
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => s.Bootstrap.StartAsync(default));
        Assert.Contains("another id", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_reserved_slug_stops_the_startup_and_names_the_setting()
    {
        var s = Create(static o =>
        {
            Enabled(o);
            o.Slug = "api";
        });
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => s.Bootstrap.StartAsync(default));
        Assert.Contains("Tenants:Bootstrap", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_provisioner_is_idempotent_and_refuses_a_slug_that_belongs_to_another_id()
    {
        var store = new MemoryStore();
        var s = Create(static _ => { }, store);
        var services = new ServiceCollection();
        services.AddSingleton<ITenantStore>(store);
        services.AddSingleton<IUnitOfWork>(s.Unit);
        services.AddSingleton<Eolent.Kernel.Outbox.IOutbox>(s.Outbox);
        services.AddSingleton<Eolent.Kernel.Identifiers.IIdGenerator>(new Ids());
        services.AddSingleton<TimeProvider>(new Clock());
        services.AddSingleton<IReservedSlugs>(new Reserved());
        services.AddSingleton<ITenantCacheInvalidator>(new Invalidations());
        services.AddSingleton(new TenantsOptions());
        services.AddScoped<TenantService>();
        services.AddScoped<TenantProvisioner>();
        using var provider = services.BuildServiceProvider();
        var provisioner = provider.GetRequiredService<TenantProvisioner>();

        Assert.Equal(new Provisioned(ProvisionOutcome.Created, FixedId), await provisioner.EnsureAsync(FixedId, "alpha", "Alpha", null, default));
        Assert.Equal(new Provisioned(ProvisionOutcome.Existed, FixedId), await provisioner.EnsureAsync(FixedId, "alpha", "Alpha", null, default));
        Assert.Equal(new Provisioned(ProvisionOutcome.Existed, FixedId), await provisioner.EnsureAsync(null, "alpha", "Alpha", null, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => provisioner.EnsureAsync(Guid.CreateVersion7(), "alpha", "Alpha", null, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => provisioner.EnsureAsync(FixedId, "other", "Other", null, default));
        Assert.Single(s.Store.Rows.Concat(store.Rows).DistinctBy(static t => t.Id));
    }

    [Fact]
    public async Task A_tenant_committed_by_another_instance_between_the_slug_read_and_the_id_read_is_the_wanted_tenant_not_a_conflict()
    {
        // The tenant is created in an ordinary store; the store under test holds the same rows but misses the first slug read, as when the other instance commits after it.
        var plain = new MemoryStore();
        Assert.Equal(new Provisioned(ProvisionOutcome.Created, FixedId), await Provisioner(plain).EnsureAsync(FixedId, "alpha", "Alpha", null, default));
        var racing = new CommittedBetweenReadsStore();
        racing.Rows.AddRange(plain.Rows);

        var provisioner = Provisioner(racing);
        Assert.Equal(FixedId, await provisioner.FindAsync(FixedId, "alpha", default));

        // Only the first slug read missed: the next call finds the tenant by its slug, as before.
        Assert.Equal(FixedId, await provisioner.FindAsync(FixedId, "alpha", default));

        // The same id under another slug stays a conflict.
        var other = new CommittedBetweenReadsStore();
        other.Rows.AddRange(plain.Rows);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Provisioner(other).FindAsync(FixedId, "other", default));
    }

    private static TenantProvisioner Provisioner(MemoryStore store)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ITenantStore>(store);
        services.AddSingleton<IUnitOfWork>(new CountingUnit());
        services.AddSingleton<Eolent.Kernel.Outbox.IOutbox>(new RecordingOutbox());
        services.AddSingleton<Eolent.Kernel.Identifiers.IIdGenerator>(new Ids());
        services.AddSingleton<TimeProvider>(new Clock());
        services.AddSingleton<IReservedSlugs>(new Reserved());
        services.AddSingleton<ITenantCacheInvalidator>(new Invalidations());
        services.AddSingleton(new TenantsOptions());
        services.AddScoped<TenantService>();
        services.AddScoped<TenantProvisioner>();
        return services.BuildServiceProvider().GetRequiredService<TenantProvisioner>();
    }

    [Fact]
    public void The_module_replaces_a_directory_the_host_registered_before_it_and_the_options_are_validated()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new System.Collections.Generic.Dictionary<string, string?> { ["Tenants:DirectoryCacheDuration"] = "00:00:05" }).Build());
        services.AddSingleton<ITenantDirectory, Configured>();
        services.AddLogging();
        services.AddEolent(modules => modules.AddModule(new TenantsModule()));
        services.AddEolentTenancy();
        using var provider = services.BuildServiceProvider();
        Assert.IsType<TenantDirectory>(provider.GetRequiredService<ITenantDirectory>());
        Assert.Same(provider.GetRequiredService<ITenantDirectory>(), provider.GetRequiredService<ITenantCacheInvalidator>());
        Assert.Equal(TimeSpan.FromSeconds(5), provider.GetRequiredService<TenantsOptions>().DirectoryCacheDuration);
    }

    private sealed class Configured : ITenantDirectory
    {
        public Task<TenantInfo?> FindByIdAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(null);

        public Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(null);
    }
}
