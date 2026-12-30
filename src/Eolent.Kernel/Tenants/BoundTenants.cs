using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Eolent.Kernel.Tenants;

/// <summary>Registers what a module with <c>boundTenant</c> entities needs (hub ADR 0017). The data layer and the jobs call it; an application does not have to.</summary>
public static class EolentBoundTenantServiceCollectionExtensions
{
    /// <summary>
    /// Adds the <see cref="IBoundTenantProvider"/> over the configuration (<c>Eolent:BoundTenants:&lt;module&gt;</c>, the tenant's id; the built-in tenant of a single deployment when a module has
    /// none) and a check at startup that every module with <c>boundTenant</c> entities has one (that the tenant exists is part of the data layer's readiness check). An application's own provider, registered first, wins.
    /// </summary>
    public static IServiceCollection AddEolentBoundTenants(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<IBoundTenantProvider, ConfiguredBoundTenantProvider>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, BoundTenantStartCheck>());
        return services;
    }

    internal static IEnumerable<string> ModulesWithBoundEntities(IServiceProvider services)
        => services.GetService<IModuleCatalog>()?.Manifests.Where(static m => m.Entities.Any(static e => e.Tenancy == Tenancy.BoundTenant)).Select(static m => m.Name) ?? [];
}

internal sealed class ConfiguredBoundTenantProvider(IServiceProvider services) : IBoundTenantProvider
{
    public Guid? BoundTenantOf(string moduleName)
    {
        var key = "Eolent:BoundTenants:" + moduleName;
        if (services.GetService<IConfiguration>()?[key] is { Length: > 0 } text)
        {
            return Guid.TryParse(text, out var id) && id != Guid.Empty ? id : throw new InvalidOperationException($"{key} must be the id (a UUID) of a tenant, not '{text}'.");
        }

        return JobScheduler.SingleTenantOf(services);
    }
}

// An application whose modules declare boundTenant entities and whose bound tenant cannot be determined does not start (spec/tenancy.md section 4).
internal sealed class BoundTenantStartCheck(IServiceProvider services, IBoundTenantProvider provider) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var missing = EolentBoundTenantServiceCollectionExtensions.ModulesWithBoundEntities(services).Where(m => provider.BoundTenantOf(m) is null).ToList();
        return missing.Count == 0
            ? Task.CompletedTask
            : throw new InvalidOperationException($"No bound tenant for the boundTenant entities of {string.Join(", ", missing.Select(static m => $"module \"{m}\""))}: set Eolent:BoundTenants:<module> to the tenant's id (a single deployment uses its built-in tenant).");
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
