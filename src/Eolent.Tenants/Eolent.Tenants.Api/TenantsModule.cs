using System;
using Eolent.Kernel.Data;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Tenants;
using Eolent.Tenants.Application;
using Eolent.Tenants.Contracts;
using Eolent.Tenants.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Eolent.Tenants.Api;

/// <summary>
/// The Tenants module: tenant management for the host operator (list, create, rename, suspend, reactivate). Add it with <c>builder.AddModule(new TenantsModule())</c>; the application's context must be given
/// the module's model (<c>IModuleModel</c>), which this registers. Map the operations with <c>endpoints.MapEolentTenants()</c> and call <c>AddEolentListQueries()</c> for their cursors. Settings are read from
/// the configuration section <c>Tenants</c> (<see cref="TenantsOptions"/>).
/// </summary>
public sealed class TenantsModule : EolentModule
{
    /// <summary>The configuration section the module reads.</summary>
    public const string ConfigurationSection = "Tenants";

    /// <inheritdoc />
    public override void ConfigureServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddOptions<TenantsOptions>()
            .BindConfiguration(ConfigurationSection)
            .Validate(static options => options.Problems().Count == 0, "The Tenants settings are not valid.")
            .ValidateOnStart();
        services.TryAddSingleton(static provider =>
        {
            var options = provider.GetRequiredService<IOptions<TenantsOptions>>().Value;
            var problems = options.Problems();
            return problems.Count == 0 ? options : throw new InvalidOperationException(string.Join(" ", problems));
        });
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IModuleModel, TenantsModel>());
        services.TryAddScoped<ITenantStore, EfTenantStore>();
        services.TryAddScoped<Eolent.Kernel.Jobs.IActiveTenantList, EfActiveTenantList>();
        services.TryAddSingleton<IReservedSlugs, TenancyReservedSlugs>();
        services.TryAddScoped<TenantService>();
        services.TryAddScoped<TenantProvisioner>();

        // The directory replaces whatever ITenantDirectory a host registered before (a configured one, say), and is also what tells itself that a tenant changed. A registration made after AddEolent wins over this
        // one: a host that has the module removes its own.
        services.TryAddSingleton<TenantDirectory>();
        services.Replace(ServiceDescriptor.Singleton<ITenantDirectory>(static provider => provider.GetRequiredService<TenantDirectory>()));
        services.Replace(ServiceDescriptor.Singleton<ITenantCacheInvalidator>(static provider => provider.GetRequiredService<TenantDirectory>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, TenantsBootstrap>());

        // A new tenant gets the starting data of the installed modules (ITenantSeed, AddEolentTenantSeed) from the event of its creation.
        services.TryAddEnumerable(ServiceDescriptor.Scoped<Eolent.Kernel.Outbox.IEventSubscriber, TenantSeedSubscriber>());

        // Other modules use this one only through its Contracts project (ADR 0009).
        services.TryAddScoped<ITenantLookup>(static provider => provider.GetRequiredService<TenantService>());
        services.TryAddScoped<ITenantAdministratorHandover>(static provider => provider.GetRequiredService<TenantService>());
    }
}

/// <summary>The reserved labels of <see cref="TenancyOptions"/> are not available as tenant slugs: they never select a tenant.</summary>
internal sealed class TenancyReservedSlugs(TenancyOptions tenancy) : IReservedSlugs
{
    /// <inheritdoc />
    public bool IsReserved(string slug) => tenancy.ReservedLabels.Contains(slug);
}
