using System;
using System.Linq;
using Eolent.Identity.Application;
using Eolent.Identity.Contracts;
using Eolent.Identity.Infrastructure;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Data;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Outbox;
using Eolent.Tenants.Contracts;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Eolent.Identity.Api;

/// <summary>
/// The Identity module: the principals of a tenant (invited, active, disabled), its roles, the permissions of its roles and who holds them. It supplies the grants the permission checker reads
/// (<see cref="IGrantStore"/>), serves <c>GET /api/v1/me/access</c>, and takes over a new tenant (its administrator role and its first administrator). Add it with <c>builder.AddModule(new IdentityModule())</c>
/// after the tenants module; the application's context must be given the module's model (<c>IModuleModel</c>), which this registers. Map the operations with <c>endpoints.MapEolentIdentity()</c> and call
/// <c>AddEolentListQueries()</c> for their cursors. A host that has this module registers no <see cref="IGrantStore"/>. Settings are read from the configuration section <c>Identity</c>.
/// </summary>
public sealed class IdentityModule : EolentModule
{
    /// <summary>The configuration section the module reads.</summary>
    public const string ConfigurationSection = "Identity";

    /// <inheritdoc />
    public override void ConfigureServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddOptions<IdentityOptions>().BindConfiguration(ConfigurationSection);
        services.TryAddSingleton(static provider => provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<IdentityOptions>>().Value);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IModuleModel, IdentityModel>());
        services.TryAddScoped<IIdentityStore, EfIdentityStore>();
        services.TryAddScoped<IdentityService>();
        services.TryAddScoped<IDepartmentStore, EfDepartmentStore>();
        services.TryAddSingleton<DepartmentMembershipCache>();
        services.TryAddScoped<DepartmentService>();
        // The record access filter asks which departments a person belongs to (hub ADR 0034).
        services.Replace(ServiceDescriptor.Scoped<Eolent.Kernel.RecordAccess.IDepartmentMembership>(static provider => provider.GetRequiredService<DepartmentService>()));
        // A row of an import names a department by its name (spec/import.md section 4).
        services.TryAddScoped<Eolent.Kernel.RecordAccess.IDepartmentNames, EfDepartmentStore>();
        services.TryAddScoped<IHostStore, EfHostStore>();
        // The tenants module's host reads say whether a tenant has an administrator (it is an optional dependency: a single deployment has no such reads).
        services.TryAddScoped<ITenantAdministratorReport, EfTenantAdministratorReport>();
        services.TryAddScoped<HostService>();

        // Other modules use this one only through its Contracts project (ADR 0009).
        services.TryAddScoped<IPrincipalLookup>(static provider => provider.GetRequiredService<IdentityService>());
        services.TryAddScoped<Eolent.Kernel.Audit.IPersonNames, PersonNames>();
        services.TryAddScoped<IPrincipalDirectory>(static provider => provider.GetRequiredService<IdentityService>());

        // The grants of the permission checker come from the roles of this module. A registration made after AddEolent wins over this one: a host with this module registers none.
        services.TryAddScoped<IdentityGrantStore>();
        // With grants from an external source (Identity:ExternalGrants:CheckUri), the ordinary permissions come from the company's permission service; administrators stay this module's.
        services.TryAddScoped<ExternalGrantStore>();
        services.TryAddSingleton<IExternalGrantSource>(static provider => new HttpExternalGrantSource(new System.Net.Http.HttpClient(new System.Net.Http.SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) }), provider.GetRequiredService<IdentityOptions>()));
        services.Replace(ServiceDescriptor.Scoped<IGrantStore>(static provider => provider.GetRequiredService<IdentityOptions>().ExternalGrants.Enabled
            ? provider.GetRequiredService<ExternalGrantStore>()
            : provider.GetRequiredService<IdentityGrantStore>()));
        // The built-in Everyone role is held by every active user of the tenant; the permission checker asks this module who they are, never the external source (hub ADR 0038).
        services.Replace(ServiceDescriptor.Scoped<IEveryoneMembership, IdentityEveryoneMembership>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IEventSubscriber, TenantCreatedSubscriber>());

        // Sign-in: the token of the identity provider becomes a caller of the kernel (the claims transformation), remembered per instance for a short time.
        services.TryAddSingleton<PrincipalCache>();
        services.Replace(ServiceDescriptor.Singleton<IPrincipalCache>(static provider => provider.GetRequiredService<PrincipalCache>()));
        services.TryAddSingleton<AutoProvisionLimiter>();
        services.TryAddScoped<SignInResolver>();

        // Assignments from groups: the groups of a token decide some roles (off until Identity:GroupRoles maps a group).
        services.TryAddScoped<GroupRoleService>();
        services.TryAddScoped<HostGroupRoleService>();
        services.TryAddSingleton<GroupRoleReconciler>();
        // The report of the mapping: sightings are written by a background service, never on the request path.
        if (!services.Any(static d => d.ServiceType == typeof(GroupMappingRecorder)))
        {
            services.AddSingleton<GroupMappingRecorder>();
            services.AddSingleton<IGroupMappingRecorder>(static provider => provider.GetRequiredService<GroupMappingRecorder>());
            services.AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(static provider => provider.GetRequiredService<GroupMappingRecorder>());
        }

        services.TryAddScoped<IGroupSightingStore, EfGroupSightingStore>();
        services.TryAddScoped<GroupMappingReportService>();
        services.AddHttpContextAccessor();
        services.Replace(ServiceDescriptor.Transient<IClaimsTransformation, IdentitySignInTransformation>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<Microsoft.Extensions.Hosting.IHostedService, IdentityStartup>());
    }
}
