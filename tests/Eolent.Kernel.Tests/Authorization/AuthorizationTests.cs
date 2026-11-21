using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Modules;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Tests.Authorization;

public sealed class AuthorizationTests
{
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");
    private static readonly Guid Jana = Guid.Parse("11111111-0000-4000-8000-000000000001");
    private static readonly Guid Admin = Guid.Parse("11111111-0000-4000-8000-000000000002");
    private static readonly Guid Operator = Guid.Parse("11111111-0000-4000-8000-000000000003");
    private static readonly Guid Bot = Guid.Parse("22222222-0000-4000-8000-000000000001");

    private sealed class Fixture : IDisposable
    {
        public Fixture(Action<AuthorizationOptions>? configure = null, TimeProvider? time = null)
        {
            Grants = new InMemoryGrantStore();
            Overrides = new InMemoryFeatureOverrideStore();
            Provider = TestHost.BuildWithPlatformModules(services =>
            {
                services.AddEolentAuthorization(configure);
                services.AddSingleton<IGrantStore>(Grants);
                services.AddSingleton<IFeatureOverrideStore>(Overrides);
                if (time is not null)
                {
                    services.AddSingleton(time);
                }
            });
            Scope = Provider.CreateScope();
            Checker = Scope.ServiceProvider.GetRequiredService<IPermissionChecker>();
            Features = Scope.ServiceProvider.GetRequiredService<IFeatureChecker>();
            Catalog = Provider.GetRequiredService<IPermissionCatalog>();
        }

        public InMemoryGrantStore Grants { get; }

        public InMemoryFeatureOverrideStore Overrides { get; }

        public ServiceProvider Provider { get; }

        public IServiceScope Scope { get; }

        public IPermissionChecker Checker { get; }

        public IFeatureChecker Features { get; }

        public IPermissionCatalog Catalog { get; }

        public void Dispose()
        {
            Scope.Dispose();
            Provider.Dispose();
        }
    }

    private static Caller User(Guid id, Guid tenant) => new(PrincipalKind.User, id, tenant);

    [Fact]
    public void The_catalog_lists_the_declared_permissions_features_and_the_tenant_set()
    {
        using var f = new Fixture();

        Assert.Equal(Eolent.Kernel.Manifests.PermissionScope.Host, f.Catalog.FindPermission("Tenants.Tenants.Switch")!.Scope);
        Assert.NotNull(f.Catalog.FindPermission("Identity.Users.Create"));
        Assert.Null(f.Catalog.FindPermission("Identity.Nothing"));
        Assert.Contains("Identity.Users", f.Catalog.TenantPermissions);
        Assert.DoesNotContain("Tenants.Tenants.Switch", f.Catalog.TenantPermissions);
        Assert.NotNull(f.Catalog.FindFeature("Identity.TwoFactor"));

    }

    [Fact]
    public void A_group_expands_to_every_permission_below_it_at_any_depth_and_skips_host_permissions_for_a_tenant_role()
    {
        using var f = new Fixture();

        Assert.Equal(["Identity.Users.Create"], f.Catalog.Below("Identity.Users", Eolent.Kernel.Manifests.PermissionScope.Tenant));
        Assert.Equal(["Tenants.Tenants.Switch"], f.Catalog.Below("Tenants.Tenants", Eolent.Kernel.Manifests.PermissionScope.Host));
        Assert.Empty(f.Catalog.Below("Tenants.Tenants", Eolent.Kernel.Manifests.PermissionScope.Tenant));
    }

    [Fact]
    public async Task A_check_is_an_exact_match_a_parent_does_not_pass_for_its_child_nor_a_child_for_its_parent()
    {
        using var f = new Fixture();
        f.Grants.Set(Jana, TenantA, false, "Identity.Users");
        var jana = User(Jana, TenantA);

        Assert.True(await f.Checker.HasAsync(jana, "Identity.Users", CancellationToken.None));
        Assert.False(await f.Checker.HasAsync(jana, "Identity.Users.Create", CancellationToken.None));

        using var again = new Fixture();
        again.Grants.Set(Jana, TenantA, false, "Identity.Users.Create");
        Assert.False(await again.Checker.HasAsync(jana, "Identity.Users", CancellationToken.None));
        Assert.True(await again.Checker.HasAsync(jana, "Identity.Users.Create", CancellationToken.None));
    }

    [Fact]
    public async Task Checking_a_permission_no_module_declares_is_an_error_not_a_denial()
    {
        using var f = new Fixture();

        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Checker.HasAsync(User(Jana, TenantA), "Identity.Made.Up", CancellationToken.None));
    }

    [Fact]
    public async Task Require_throws_forbidden_without_naming_the_permission()
    {
        using var f = new Fixture();

        var exception = await Assert.ThrowsAsync<EolentException>(() => f.Checker.RequireAsync(User(Jana, TenantA), "Identity.Users", CancellationToken.None));

        Assert.Equal((403, "Eolent.Forbidden"), (exception.Status, exception.Code));
        Assert.DoesNotContain("Identity.Users", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Grants_in_one_tenant_say_nothing_about_another()
    {
        using var f = new Fixture();
        f.Grants.Set(Jana, TenantA, false, "Identity.Users");

        Assert.True(await f.Checker.HasAsync(User(Jana, TenantA), "Identity.Users", CancellationToken.None));
        Assert.False(await f.Checker.HasAsync(User(Jana, TenantB), "Identity.Users", CancellationToken.None));
    }

    [Fact]
    public async Task The_tenant_administrator_holds_every_tenant_permission_computed_at_check_time_and_never_a_host_permission()
    {
        using var f = new Fixture();
        f.Grants.Set(Admin, TenantA, true);

        var effective = await f.Checker.GetEffectivePermissionsAsync(User(Admin, TenantA), CancellationToken.None);

        Assert.True(f.Catalog.TenantPermissions.SetEquals(effective));
        Assert.DoesNotContain("Tenants.Tenants.Switch", effective);
        Assert.False(await f.Checker.HasAsync(User(Admin, TenantA), "Tenants.Tenants.Switch", CancellationToken.None));
    }

    [Fact]
    public async Task A_tenant_principal_never_passes_a_host_permission_even_when_a_grant_for_one_exists()
    {
        using var f = new Fixture();
        f.Grants.Set(Jana, TenantA, false, "Tenants.Tenants.Switch", "Identity.Roles");

        var effective = await f.Checker.GetEffectivePermissionsAsync(User(Jana, TenantA), CancellationToken.None);

        Assert.Equal(["Identity.Roles"], effective);
    }

    [Fact]
    public async Task A_host_principal_holds_its_host_grants_whatever_tenant_it_acts_in()
    {
        using var f = new Fixture();
        f.Grants.Set(Operator, null, false, "Tenants.Tenants.Switch");
        var host = new Caller(PrincipalKind.Host, Operator);

        Assert.True(await f.Checker.HasAsync(host, "Tenants.Tenants.Switch", CancellationToken.None));
        Assert.True(await f.Checker.HasAsync(host.In(TenantA), "Tenants.Tenants.Switch", CancellationToken.None));
        Assert.False(await f.Checker.HasAsync(new Caller(PrincipalKind.Host, Guid.NewGuid()), "Tenants.Tenants.Switch", CancellationToken.None));
    }

    [Fact]
    public async Task A_host_principal_holds_host_permissions_only_so_a_tenant_permission_stored_as_a_host_grant_never_passes()
    {
        using var f = new Fixture();
        f.Grants.Set(Operator, null, false, "Tenants.Tenants.Switch", "Identity.Users");
        var host = new Caller(PrincipalKind.Host, Operator).In(TenantA);

        var effective = await f.Checker.GetEffectivePermissionsAsync(host, CancellationToken.None);

        Assert.Equal(["Tenants.Tenants.Switch"], effective);
        Assert.False(await f.Checker.HasAsync(host, "Identity.Users", CancellationToken.None));
    }

    [Fact]
    public async Task When_the_deployment_allows_it_a_host_level_role_can_name_tenant_permissions_and_only_a_host_level_role_counts()
    {
        using var f = new Fixture(options => options.HostPrincipalsMayHoldTenantPermissions = true);
        f.Grants.Set(Operator, null, false, "Tenants.Tenants.Switch", "Identity.Users", "Identity.Made.Up");
        f.Grants.Set(Operator, TenantA, false, "Identity.Users.Create");
        var host = new Caller(PrincipalKind.Host, Operator);

        var inA = await f.Checker.GetEffectivePermissionsAsync(host.In(TenantA), CancellationToken.None);
        var inB = await f.Checker.GetEffectivePermissionsAsync(host.In(TenantB), CancellationToken.None);

        // The same host-level grants in every tenant; a name no module declares is no permission; a grant stored for a tenant never reaches a host principal.
        Assert.Equal(["Identity.Users", "Tenants.Tenants.Switch"], inA.Order(StringComparer.Ordinal));
        Assert.Equal(inA.Order(StringComparer.Ordinal), inB.Order(StringComparer.Ordinal));
        Assert.False(await f.Checker.HasAsync(host.In(TenantA), "Identity.Users.Create", CancellationToken.None));
    }

    [Fact]
    public async Task A_host_principal_has_one_cache_entry_however_many_tenants_it_switches_into()
    {
        using var f = new Fixture();
        f.Grants.Set(Operator, null, false, "Tenants.Tenants.Switch");
        var host = new Caller(PrincipalKind.Host, Operator);

        await f.Checker.GetEffectivePermissionsAsync(host.In(TenantA), CancellationToken.None);
        await f.Checker.GetEffectivePermissionsAsync(host.In(TenantB), CancellationToken.None);
        await f.Checker.GetEffectivePermissionsAsync(host, CancellationToken.None);

        Assert.Single(f.Provider.GetRequiredService<EffectivePermissionCache>().Entries);
    }

    [Fact]
    public async Task An_agent_holds_at_most_what_the_user_holds_and_only_what_was_granted_to_it()
    {
        using var f = new Fixture();
        f.Grants.Set(Jana, TenantA, false, "Identity.Users", "Identity.Roles");
        f.Grants.Set(Bot, TenantA, false, "Identity.Users", "Identity.Users.Create");
        var agent = new Caller(PrincipalKind.Agent, Bot, TenantA, Jana);

        var effective = await f.Checker.GetEffectivePermissionsAsync(agent, CancellationToken.None);

        // Identity.Users is in both sets; Identity.Users.Create the user lacks; Identity.Roles the agent lacks.
        Assert.Equal(["Identity.Users"], effective);
    }

    [Fact]
    public async Task An_agent_for_an_administrator_is_never_an_administrator_and_gets_only_what_was_granted_to_it()
    {
        using var f = new Fixture();
        f.Grants.Set(Admin, TenantA, true);
        f.Grants.Set(Bot, TenantA, true, "Identity.Roles");
        var agent = new Caller(PrincipalKind.Agent, Bot, TenantA, Admin);

        var effective = await f.Checker.GetEffectivePermissionsAsync(agent, CancellationToken.None);

        Assert.Equal(["Identity.Roles"], effective);
    }

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    [Fact]
    public async Task A_removed_grant_stops_passing_within_the_cache_duration_without_a_new_token()
    {
        var clock = new Clock(new DateTimeOffset(2026, 11, 21, 9, 0, 0, TimeSpan.Zero));
        using var f = new Fixture(o => o.CacheDuration = TimeSpan.FromSeconds(30), clock);
        f.Grants.Set(Jana, TenantA, false, "Identity.Users");
        var jana = User(Jana, TenantA);
        Assert.True(await f.Checker.HasAsync(jana, "Identity.Users", CancellationToken.None));

        f.Grants.Remove(Jana, TenantA);
        var cached = await f.Checker.HasAsync(jana, "Identity.Users", CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(31));
        var after = await f.Checker.HasAsync(jana, "Identity.Users", CancellationToken.None);

        Assert.True(cached);
        Assert.False(after);
    }

    [Fact]
    public async Task The_cache_drops_expired_entries_once_it_has_grown()
    {
        var clock = new Clock(new DateTimeOffset(2026, 11, 21, 9, 0, 0, TimeSpan.Zero));
        using var f = new Fixture(o => o.CacheDuration = TimeSpan.FromSeconds(10), clock);
        for (var i = 0; i < 1100; i++)
        {
            await f.Checker.GetEffectivePermissionsAsync(User(Guid.NewGuid(), TenantA), CancellationToken.None);
        }

        clock.Advance(TimeSpan.FromSeconds(11));
        await f.Checker.GetEffectivePermissionsAsync(User(Guid.NewGuid(), TenantA), CancellationToken.None);
        var entries = f.Provider.GetRequiredService<EffectivePermissionCache>().Entries.Count;

        Assert.True(entries < 100, $"{entries} entries left");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(61)]
    public void A_cache_duration_beyond_the_sixty_second_bound_is_refused(int seconds)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ServiceCollection().AddEolentAuthorization(o => o.CacheDuration = TimeSpan.FromSeconds(seconds)));
    }

    [Fact]
    public async Task A_feature_is_the_tenants_override_else_the_manifest_default_else_false()
    {
        using var f = new Fixture();

        var byDefault = await f.Features.IsEnabledAsync(TenantA, "Identity.TwoFactor", CancellationToken.None);
        f.Overrides.Set(TenantA, "Identity.TwoFactor", true);
        var overridden = await f.Features.IsEnabledAsync(TenantA, "Identity.TwoFactor", CancellationToken.None);
        var otherTenant = await f.Features.IsEnabledAsync(TenantB, "Identity.TwoFactor", CancellationToken.None);

        Assert.False(byDefault);
        Assert.True(overridden);
        Assert.False(otherTenant);
    }

    [Fact]
    public async Task An_override_of_the_wrong_type_is_ignored_and_never_turns_a_feature_on()
    {
        using var f = new Fixture();
        f.Overrides.Set(TenantA, "Identity.TwoFactor", "yes");

        Assert.False(await f.Features.IsEnabledAsync(TenantA, "Identity.TwoFactor", CancellationToken.None));
    }

    [Fact]
    public async Task A_gated_operation_with_the_feature_off_is_403_feature_disabled_and_on_passes()
    {
        using var f = new Fixture();

        var exception = await Assert.ThrowsAsync<EolentException>(() => f.Features.RequireEnabledAsync(TenantA, "Identity.TwoFactor", CancellationToken.None));
        f.Overrides.Set(TenantA, "Identity.TwoFactor", true);
        await f.Features.RequireEnabledAsync(TenantA, "Identity.TwoFactor", CancellationToken.None);

        Assert.Equal((403, "Eolent.FeatureDisabled"), (exception.Status, exception.Code));
    }

    [Fact]
    public async Task Only_a_declared_boolean_feature_can_gate_and_every_declared_feature_is_listed()
    {
        using var f = new Fixture();

        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Features.IsEnabledAsync(TenantA, "Identity.Nothing", CancellationToken.None));
        var all = await f.Features.GetAllAsync(TenantA, CancellationToken.None);

        Assert.Equal(f.Catalog.Features.Select(static x => x.Name).Order(), all.Keys);
        Assert.Equal(false, all["Identity.TwoFactor"]);
    }
}
