using System;
using System.Linq;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Events;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Localization;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Tenants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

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

        var (catalog, ordered, messages) = ModuleCatalog.Build(builder.Modules, builder.Options);
        var eventProblems = EventEnvelopeFactory.CheckManifests(catalog, builder.Events);
        if (eventProblems.Count > 0)
        {
            throw new ManifestException("The module set", eventProblems);
        }

        services.AddSingleton<IModuleCatalog>(catalog);
        services.AddSingleton(messages);
        services.TryAddSingleton<IDefaultCultureProvider, FixedDefaultCultureProvider>();
        services.TryAddSingleton<IMessageLocalizer, MessageLocalizer>();
        services.AddSingleton(builder.Events);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IIdGenerator, GuidV7IdGenerator>();
        services.TryAddSingleton<IEventContextAccessor, AmbientEventContext>();
        services.TryAddSingleton<EventEnvelopeFactory>();
        services.TryAddScoped<DomainEventDispatcher>();
        services.TryAddScoped<IOutbox, OutboxCollector>();
        foreach (var module in ordered)
        {
            module.ConfigureServices(services);
        }

        return services;
    }

    /// <summary>
    /// Adds tenancy: the ambient <see cref="ITenantContext"/>, the options of resolution and the delivery scope that gives event
    /// handlers the tenant of the event. The host or the tenants module supplies <see cref="ITenantDirectory"/>.
    /// </summary>
    public static IServiceCollection AddEolentTenancy(this IServiceCollection services, Action<TenancyOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (services.Any(static descriptor => descriptor.ServiceType == typeof(TenancyOptions)))
        {
            throw new InvalidOperationException("AddEolentTenancy was already called for this service collection; call it once.");
        }

        var options = new TenancyOptions();
        configure?.Invoke(options);
        services.AddSingleton(options);
        services.TryAddSingleton<ITenantContext, AmbientTenantContext>();
        // Events carry the tenant of the request or job: take it from the tenant context, not from a second place to set.
        // Only the framework default is replaced: a host that registered its own accessor keeps it (and supplies the tenant itself).
        var accessor = services.LastOrDefault(static d => d.ServiceType == typeof(IEventContextAccessor));
        if (accessor is null || accessor.ImplementationType == typeof(AmbientEventContext))
        {
            services.Replace(ServiceDescriptor.Singleton<IEventContextAccessor, TenantAwareEventContext>());
        }
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IEventDeliveryScope, TenantEventDeliveryScope>());
        return services;
    }

    /// <summary>
    /// Adds the in-process outbox dispatcher: a background service that delivers committed events to the registered
    /// <see cref="IEventSubscriber"/>s. The data layer registers the <see cref="IOutboxStore"/> it reads from.
    /// </summary>
    public static IServiceCollection AddEolentOutbox(this IServiceCollection services, Action<OutboxOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = new OutboxOptions();
        configure?.Invoke(options);
        services.AddSingleton(options);
        services.TryAddSingleton<OutboxSignal>();
        services.TryAddSingleton<OutboxDispatcher>();
        services.AddHostedService<OutboxDispatcherService>();
        return services;
    }
}
