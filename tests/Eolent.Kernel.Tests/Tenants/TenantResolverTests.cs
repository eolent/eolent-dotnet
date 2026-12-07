using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Tenants;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Tests.Tenants;

public sealed class TenantResolverTests
{
    private static readonly TenantInfo A = new(Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001"), "acme", TenantStatus.Active);
    private static readonly TenantInfo B = new(Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002"), "globex", TenantStatus.Active);
    private static readonly TenantInfo Suspended = new(Guid.Parse("cccccccc-0000-4000-8000-000000000003"), "initech", TenantStatus.Suspended);
    private static readonly Guid Unknown = Guid.Parse("dddddddd-0000-4000-8000-000000000004");

    private sealed class Directory(params TenantInfo[] tenants) : ITenantDirectory
    {
        public int Lookups { get; private set; }

        public Task<TenantInfo?> FindByIdAsync(Guid id, CancellationToken cancellationToken)
        {
            Lookups++;
            return Task.FromResult(tenants.FirstOrDefault(t => t.Id == id));
        }

        public Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken)
        {
            Lookups++;
            return Task.FromResult(tenants.FirstOrDefault(t => t.Slug == slug));
        }
    }

    private static TenancyOptions Options(Guid? fixedTenant = null)
    {
        // These tests cover the deprecated fixed tenant itself, which stays until every implementation supports the single mode (hub ADR 0017).
#pragma warning disable CS0618
        var options = new TenancyOptions { BaseDomain = "example.com", FixedTenantId = fixedTenant };
#pragma warning restore CS0618
        options.ReservedLabels.Add("api");
        options.ReservedLabels.Add("www");
        return options;
    }

    private static Task<TenantResolution> Resolve(
        TenantSignals signals,
        Tenancy operation = Tenancy.TenantScoped,
        bool canSwitch = false,
        Guid? fixedTenant = null,
        Directory? directory = null,
        Func<System.Threading.CancellationToken, Task<bool>>? switchCheck = null)
        => TenantResolver.ResolveAsync(signals, operation, directory ?? new Directory(A, B, Suspended), Options(fixedTenant), switchCheck ?? (_ => Task.FromResult(canSwitch)), CancellationToken.None);

    private static TenantSignals TenantPrincipal(TenantInfo tenant, string? header = null, string? host = null) => new(true, tenant.Id, header, host);

    private static TenantSignals HostPrincipal(string? header = null, string? host = null) => new(true, null, header, host);

    private static TenantSignals Anonymous(string? header = null, string? host = null) => new(false, null, header, host);

    private static void AssertError(TenantResolution result, int status, string code)
    {
        Assert.NotNull(result.Error);
        Assert.Equal((status, code), (result.Error.Status, result.Error.Code));
        Assert.Null(result.Tenant);
    }

    [Fact]
    public async Task A_tenant_principal_is_bound_to_the_tenant_of_its_token()
    {
        var result = await Resolve(TenantPrincipal(A));

        Assert.Equal(A, result.Tenant);
    }

    [Fact]
    public async Task A_token_whose_tenant_does_not_exist_is_unauthenticated()
    {
        var result = await Resolve(new TenantSignals(true, Unknown, null, null));

        AssertError(result, 401, "Eolent.Unauthenticated");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_tenant_principal_naming_another_tenant_by_header_is_a_mismatch_whether_or_not_it_exists(bool exists)
    {
        var result = await Resolve(TenantPrincipal(A, header: (exists ? B.Id : Unknown).ToString()));

        AssertError(result, 403, "Eolent.TenantMismatch");
    }

    [Fact]
    public async Task A_tenant_principal_may_send_its_own_tenant_in_the_header_and_host_name()
    {
        var result = await Resolve(TenantPrincipal(A, header: A.Id.ToString(), host: "acme.example.com"));

        Assert.Equal(A, result.Tenant);
    }

    [Theory]
    [InlineData("globex.example.com")]
    [InlineData("nobody.example.com")]
    public async Task A_tenant_principal_whose_host_label_names_any_other_tenant_gets_a_mismatch(string host)
    {
        AssertError(await Resolve(TenantPrincipal(A, host: host)), 403, "Eolent.TenantMismatch");
    }

    [Fact]
    public async Task An_anonymous_request_resolves_from_the_header_or_the_host_name()
    {
        Assert.Equal(B, (await Resolve(Anonymous(header: B.Id.ToString()))).Tenant);
        Assert.Equal(A, (await Resolve(Anonymous(host: "acme.example.com"))).Tenant);
        Assert.Equal(A, (await Resolve(Anonymous(host: "ACME.Example.com"))).Tenant);
    }

    [Fact]
    public async Task An_anonymous_request_naming_a_tenant_that_does_not_exist_gets_not_found()
    {
        AssertError(await Resolve(Anonymous(header: Unknown.ToString())), 404, "Eolent.TenantNotFound");
        AssertError(await Resolve(Anonymous(host: "nobody.example.com")), 404, "Eolent.TenantNotFound");
    }

    [Fact]
    public async Task Header_and_host_name_for_different_tenants_are_a_mismatch()
    {
        AssertError(await Resolve(Anonymous(header: A.Id.ToString(), host: "globex.example.com")), 403, "Eolent.TenantMismatch");
    }

    [Theory]
    [InlineData("not-a-uuid")]
    [InlineData("acme")]
    [InlineData("")]
    public async Task A_header_that_is_not_a_tenant_id_is_a_validation_error_before_anything_is_looked_up(string header)
    {
        var directory = new Directory(A);
        var checkedPermission = false;

        var result = await Resolve(HostPrincipal(header: header), directory: directory, switchCheck: _ => { checkedPermission = true; return Task.FromResult(true); });

        AssertError(result, 400, "Eolent.Validation");
        Assert.Equal("X-Eolent-Tenant", result.Error!.Parameter);
        Assert.Equal(0, directory.Lookups);
        Assert.False(checkedPermission);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_host_principal_without_the_switching_permission_gets_forbidden_whether_or_not_the_tenant_exists(bool exists)
    {
        var directory = new Directory(A);
        var id = exists ? A.Id : Unknown;

        var byHeader = await Resolve(HostPrincipal(header: id.ToString()), canSwitch: false, directory: directory);
        var byHost = await Resolve(HostPrincipal(host: (exists ? "acme" : "nobody") + ".example.com"), canSwitch: false, directory: directory);

        AssertError(byHeader, 403, "Eolent.Forbidden");
        AssertError(byHost, 403, "Eolent.Forbidden");
        Assert.Equal(0, directory.Lookups);
    }

    [Fact]
    public async Task A_host_principal_with_the_permission_acts_within_the_named_tenant_even_when_suspended()
    {
        Assert.Equal(A, (await Resolve(HostPrincipal(header: A.Id.ToString()), canSwitch: true)).Tenant);
        Assert.Equal(Suspended, (await Resolve(HostPrincipal(header: Suspended.Id.ToString()), canSwitch: true)).Tenant);
        AssertError(await Resolve(HostPrincipal(header: Unknown.ToString()), canSwitch: true), 404, "Eolent.TenantNotFound");
    }

    [Fact]
    public async Task A_host_principal_with_no_tenant_signal_calling_a_tenant_scoped_operation_needs_a_tenant()
    {
        AssertError(await Resolve(HostPrincipal()), 400, "Eolent.TenantRequired");
        AssertError(await Resolve(Anonymous()), 400, "Eolent.TenantRequired");
    }

    [Theory]
    [InlineData("api.example.com")]
    [InlineData("www.example.com")]
    [InlineData("example.com")]
    [InlineData("a.b.example.com")]
    [InlineData("acme.other.org")]
    public async Task Reserved_labels_and_hosts_outside_the_base_domain_do_not_take_part_in_resolution(string host)
    {
        AssertError(await Resolve(Anonymous(host: host)), 400, "Eolent.TenantRequired");
    }

    [Fact]
    public async Task The_fixed_tenant_is_used_only_when_nothing_else_names_a_tenant()
    {
        Assert.Equal(A, (await Resolve(Anonymous(), fixedTenant: A.Id)).Tenant);
        Assert.Equal(A, (await Resolve(HostPrincipal(), canSwitch: true, fixedTenant: A.Id)).Tenant);
        AssertError(await Resolve(HostPrincipal(), canSwitch: false, fixedTenant: A.Id), 403, "Eolent.Forbidden");
        Assert.Equal(B, (await Resolve(Anonymous(header: B.Id.ToString()), fixedTenant: A.Id)).Tenant);
        Assert.Equal(B, (await Resolve(TenantPrincipal(B), fixedTenant: A.Id)).Tenant);
        AssertError(await Resolve(TenantPrincipal(B, header: A.Id.ToString()), fixedTenant: A.Id), 403, "Eolent.TenantMismatch");
    }

    [Fact]
    public async Task A_fixed_tenant_that_the_directory_does_not_know_is_not_found()
    {
        AssertError(await Resolve(Anonymous(), fixedTenant: Unknown), 404, "Eolent.TenantNotFound");
    }

    [Fact]
    public async Task A_suspended_tenant_blocks_its_users_and_anonymous_requests_on_tenant_scoped_operations()
    {
        AssertError(await Resolve(TenantPrincipal(Suspended)), 403, "Eolent.TenantSuspended");
        AssertError(await Resolve(Anonymous(header: Suspended.Id.ToString())), 403, "Eolent.TenantSuspended");
        AssertError(await Resolve(Anonymous(host: "initech.example.com")), 403, "Eolent.TenantSuspended");
    }

    [Fact]
    public async Task A_none_operation_establishes_no_tenant_and_ignores_suspension()
    {
        var suspended = await Resolve(TenantPrincipal(Suspended), Tenancy.None);
        var named = await Resolve(Anonymous(header: A.Id.ToString()), Tenancy.None);
        var nothing = await Resolve(Anonymous(), Tenancy.None);

        Assert.True(suspended.Succeeded);
        Assert.Null(suspended.Tenant);
        Assert.True(named.Succeeded);
        Assert.Null(named.Tenant);
        Assert.True(nothing.Succeeded);
    }

    [Fact]
    public async Task A_none_operation_still_reports_the_errors_of_resolution()
    {
        AssertError(await Resolve(Anonymous(header: Unknown.ToString()), Tenancy.None), 404, "Eolent.TenantNotFound");
        AssertError(await Resolve(TenantPrincipal(A, header: B.Id.ToString()), Tenancy.None), 403, "Eolent.TenantMismatch");
        AssertError(await Resolve(HostPrincipal(header: A.Id.ToString()), Tenancy.None, canSwitch: false), 403, "Eolent.Forbidden");
        AssertError(await Resolve(Anonymous(header: "x"), Tenancy.None), 400, "Eolent.Validation");
    }

    [Fact]
    public void Host_labels_are_taken_only_from_label_dot_base_domain()
    {
        var options = Options();

        Assert.Equal("acme", TenantResolver.HostLabel("Acme.example.com", options));
        Assert.Null(TenantResolver.HostLabel(".example.com", options));
        Assert.Null(TenantResolver.HostLabel("acme.example.com", new TenancyOptions()));
        Assert.Null(TenantResolver.HostLabel(null, options));
    }
}

public sealed class TenancyRegistrationTests
{
    private sealed class HostAccessor : Eolent.Kernel.Events.IEventContextAccessor
    {
        public Eolent.Kernel.Events.EventContext Current => Eolent.Kernel.Events.EventContext.System;
    }

    [Fact]
    public void A_host_supplied_event_context_accessor_is_kept_and_the_default_is_replaced()
    {
        var host = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        host.AddSingleton<Eolent.Kernel.Events.IEventContextAccessor, HostAccessor>();
        Eolent.Kernel.Modules.EolentServiceCollectionExtensions.AddEolentTenancy(host);

        var defaulted = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        defaulted.AddSingleton<Eolent.Kernel.Events.IEventContextAccessor, Eolent.Kernel.Events.AmbientEventContext>();
        Eolent.Kernel.Modules.EolentServiceCollectionExtensions.AddEolentTenancy(defaulted);

        Assert.Equal(typeof(HostAccessor), host.Last(d => d.ServiceType == typeof(Eolent.Kernel.Events.IEventContextAccessor)).ImplementationType);
        Assert.Equal(typeof(TenantAwareEventContext), defaulted.Last(d => d.ServiceType == typeof(Eolent.Kernel.Events.IEventContextAccessor)).ImplementationType);
    }

    [Fact]
    public void AddEolentTenancy_twice_is_an_error_and_the_delivery_scope_is_registered_once()
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        Eolent.Kernel.Modules.EolentServiceCollectionExtensions.AddEolentTenancy(services);

        Assert.Throws<InvalidOperationException>(() => Eolent.Kernel.Modules.EolentServiceCollectionExtensions.AddEolentTenancy(services));
        Assert.Single(services, d => d.ServiceType == typeof(Eolent.Kernel.Outbox.IEventDeliveryScope));
    }
}

public sealed class TenantAwareEventContextTests
{
    [Fact]
    public void The_tenant_context_decides_when_it_has_a_tenant_and_an_explicit_ambient_tenant_stays_otherwise()
    {
        var ambientTenant = Guid.NewGuid();
        var requestTenant = Guid.NewGuid();
        var accessor = new TenantAwareEventContext(new AmbientTenantContext());

        using (Eolent.Kernel.Events.AmbientEventContext.Use(new Eolent.Kernel.Events.EventContext(ambientTenant, Eolent.Kernel.Events.ActorType.System, null)))
        {
            Assert.Equal(ambientTenant, accessor.Current.TenantId);
            using (AmbientTenantContext.Use(requestTenant))
            {
                Assert.Equal(requestTenant, accessor.Current.TenantId);
            }
        }

        Assert.Null(accessor.Current.TenantId);
    }
}

public sealed class TenantContextTests
{
    [Fact]
    public void There_is_no_tenant_unless_one_is_set_and_requiring_one_fails_closed()
    {
        var context = new AmbientTenantContext();

        Assert.Null(context.CurrentTenantId);
        Assert.Throws<TenantRequiredException>(() => context.RequireTenantId());
    }

    [Fact]
    public void A_scope_sets_the_tenant_and_restores_the_previous_one()
    {
        var context = new AmbientTenantContext();
        var outer = Guid.NewGuid();
        var inner = Guid.NewGuid();

        using (AmbientTenantContext.Use(outer))
        {
            using (AmbientTenantContext.Use(inner))
            {
                Assert.Equal(inner, context.RequireTenantId());
            }

            Assert.Equal(outer, context.RequireTenantId());

            using (AmbientTenantContext.Use(null))
            {
                Assert.Null(context.CurrentTenantId);
            }
        }

        Assert.Null(context.CurrentTenantId);
    }

    [Fact]
    public async Task The_tenant_flows_to_async_continuations_but_not_back_out()
    {
        var context = new AmbientTenantContext();
        var tenant = Guid.NewGuid();

        using (AmbientTenantContext.Use(tenant))
        {
            await Task.Yield();
            Assert.Equal(tenant, context.CurrentTenantId);
        }

        Assert.Null(context.CurrentTenantId);
    }

    [Fact]
    public void Event_delivery_sets_the_tenant_and_the_actor_of_the_event_and_leaves_afterwards()
    {
        var tenant = Guid.NewGuid();
        var actor = Guid.NewGuid();
        var envelope = new Eolent.Kernel.Events.EventEnvelope
        {
            Id = Guid.NewGuid(),
            Source = "urn:eolent:module:identity",
            Type = "identity.user.created",
            Time = DateTimeOffset.UtcNow,
            Data = System.Text.Json.JsonElement.Parse("{}"),
            TraceParent = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01",
            ActorType = Eolent.Kernel.Events.ActorType.User,
            ActorId = actor,
            TenantId = tenant,
        };

        using (new TenantEventDeliveryScope().Enter(envelope))
        {
            Assert.Equal(tenant, new AmbientTenantContext().CurrentTenantId);
            var events = new Eolent.Kernel.Events.AmbientEventContext().Current;
            Assert.Equal((tenant, actor), (events.TenantId, events.ActorId));
        }

        Assert.Null(new AmbientTenantContext().CurrentTenantId);
        Assert.Equal(Eolent.Kernel.Events.ActorType.System, new Eolent.Kernel.Events.AmbientEventContext().Current.ActorType);
    }

    [Fact]
    public void An_event_without_a_tenant_delivers_with_no_tenant_even_inside_another_tenant()
    {
        using (AmbientTenantContext.Use(Guid.NewGuid()))
        {
            var envelope = new Eolent.Kernel.Events.EventEnvelope
            {
                Id = Guid.NewGuid(),
                Source = "urn:eolent:module:audit",
                Type = "audit.host-entry.recorded",
                Time = DateTimeOffset.UtcNow,
                Data = System.Text.Json.JsonElement.Parse("{}"),
                TraceParent = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01",
                ActorType = Eolent.Kernel.Events.ActorType.System,
            };

            using (new TenantEventDeliveryScope().Enter(envelope))
            {
                Assert.Null(new AmbientTenantContext().CurrentTenantId);
            }
        }
    }
}
