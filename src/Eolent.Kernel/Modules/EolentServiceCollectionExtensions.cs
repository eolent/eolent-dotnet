using System;
using System.Linq;
using Eolent.Kernel.Manifests;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Modules;

/// <summary>Composes an application from Eolent modules.</summary>
public static class EolentServiceCollectionExtensions
{
    /// <summary>
    /// Loads and validates the manifests of the modules named in <paramref name="configure"/>, then registers
    /// <see cref="IModuleCatalog"/> and the services of every module in dependency order. Everything is checked
    /// before the first service is registered, and one <see cref="ManifestException"/> lists every problem, so a
    /// broken module set stops the application at startup instead of failing a request later.
    /// </summary>
    /// <exception cref="ManifestException">A manifest or the module set is not valid.</exception>
    /// <exception cref="InvalidOperationException">Called twice on the same service collection.</exception>
    public static IServiceCollection AddEolent(this IServiceCollection services, Action<EolentBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        if (services.Any(static descriptor => descriptor.ServiceType == typeof(IModuleCatalog)))
        {
            throw new InvalidOperationException("AddEolent was already called for this service collection; call it once and add every module in it.");
        }

        var builder = new EolentBuilder();
        configure(builder);

        var (catalog, ordered) = ModuleCatalog.Build(builder.Modules, builder.Options);
        services.AddSingleton<IModuleCatalog>(catalog);
        foreach (var module in ordered)
        {
            module.ConfigureServices(services);
        }

        return services;
    }
}
