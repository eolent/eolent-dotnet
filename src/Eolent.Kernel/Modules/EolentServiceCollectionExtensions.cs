using System;
using System.Linq;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Events;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Localization;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Microsoft.Extensions.Configuration;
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
        services.AddSingleton<IPermissionCatalog>(new PermissionCatalog(catalog));
        services.TryAddSingleton<IDefaultCultureProvider, FixedDefaultCultureProvider>();
        services.TryAddSingleton<IMessageLocalizer, MessageLocalizer>();
        services.TryAddScoped<LocalizationContextFactory>();
        services.AddSingleton(builder.Events);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IIdGenerator, GuidV7IdGenerator>();
        services.TryAddSingleton<IEventContextAccessor, AmbientEventContext>();
        services.TryAddSingleton<EventEnvelopeFactory>();
        services.TryAddScoped<DomainEventDispatcher>();
        services.TryAddSingleton(new Eolent.Kernel.Lines.LineLimit());
        services.TryAddScoped<IOutbox, OutboxCollector>();
        services.TryAddSingleton<Mail.IMailSender, Mail.UnavailableMailSender>();
        foreach (var module in ordered)
        {
            module.ConfigureServices(services);
        }

        return services;
    }

    /// <summary>
    /// Adds the settings system: <see cref="ISettings"/> over an <see cref="ISettingStore"/> that the host or the settings and features module (D16) supplies, and the
    /// default cultures taken from the setting <c>Localization.DefaultCulture</c> instead of the fixed <c>en</c>.
    /// </summary>
    public static IServiceCollection AddEolentSettings(this IServiceCollection services, Action<SettingsOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = new SettingsOptions();
        configure?.Invoke(options);
        if (options.CacheDuration < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(configure), "SettingsOptions.CacheDuration must not be negative.");
        }

        // Error responses read the default culture from the settings, so a missing store would break the error path itself: fail at startup instead.
        if (!services.Any(static d => d.ServiceType == typeof(ISettingStore)))
        {
            throw new InvalidOperationException("AddEolentSettings needs an ISettingStore: register one (InMemorySettingStore for development) before calling it.");
        }

        services.AddSingleton(options);
        services.TryAddSingleton<SettingCache>();
        services.TryAddScoped<ISettings, Eolent.Kernel.Settings.SettingsService>();
        services.Replace(ServiceDescriptor.Scoped<IDefaultCultureProvider, SettingsDefaultCultureProvider>());
        return services;
    }

    /// <summary>
    /// Adds authorization: the permission checker (exact-match checks, the computed tenant administrator, the intersection for agents, host permissions only for host
    /// principals) and the feature checker. The identity module (D14) supplies the <see cref="IGrantStore"/>, the settings and features module (D16) the
    /// <see cref="IFeatureOverrideStore"/>; until then a host registers its own, for example the in-memory ones.
    /// </summary>
    public static IServiceCollection AddEolentAuthorization(this IServiceCollection services, Action<AuthorizationOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = new AuthorizationOptions();
        configure?.Invoke(options);
        if (options.CacheDuration <= TimeSpan.Zero || options.CacheDuration > TimeSpan.FromSeconds(60))
        {
            throw new ArgumentOutOfRangeException(nameof(configure), "AuthorizationOptions.CacheDuration must be above zero and at most 60 seconds: a change of grants must take effect within 60 seconds (spec/permissions.md section 2).");
        }

        services.AddSingleton(options);
        services.TryAddSingleton<EffectivePermissionCache>();
        services.TryAddSingleton<ICallerAccessor, AmbientCaller>();
        services.TryAddScoped<IPermissionChecker, PermissionChecker>();
        services.TryAddScoped<Eolent.Kernel.RecordAccess.IDepartmentMembership, Eolent.Kernel.RecordAccess.NoDepartments>();
        services.TryAddScoped<Eolent.Kernel.RecordAccess.IRecordScopeResolver>(static sp => new Eolent.Kernel.RecordAccess.RecordScopeResolver(sp.GetRequiredService<IModuleCatalog>(), sp.GetRequiredService<IPermissionChecker>(), sp.GetService<Eolent.Kernel.RecordAccess.IDepartmentMembership>()));
        services.TryAddScoped<IFeatureChecker, FeatureChecker>();
        services.TryAddScoped<Eolent.Kernel.Errors.Warnings>();
        services.TryAddScoped<Eolent.Kernel.Errors.IWarnings>(static sp => sp.GetRequiredService<Eolent.Kernel.Errors.Warnings>());
        return services;
    }

    /// <summary>
    /// Adds tenancy with the settings of a configuration section, normally <c>Eolent:Tenancy</c>: <c>Mode</c> (<c>Single</c> or <c>Multi</c>, Multi when absent),
    /// <c>BuiltInTenantId</c>, <c>BuiltInTenantName</c>, <c>BaseDomain</c> and <c>ReservedLabels</c> (a list). <paramref name="configure"/> runs after the section
    /// is read. The removed key <c>FixedTenantId</c> stops the application here; the delegate overload does not read configuration, so it cannot check for it. See <see cref="AddEolentTenancy(IServiceCollection, Action{TenancyOptions}?)"/>.
    /// </summary>
    public static IServiceCollection AddEolentTenancy(this IServiceCollection services, IConfiguration section, Action<TenancyOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(section);
        return services.AddEolentTenancy(options =>
        {
            Bind(section, options);
            configure?.Invoke(options);
        });
    }

    // Read by hand, so a wrong value names its key instead of failing somewhere in a binder.
    private static void Bind(IConfiguration section, TenancyOptions options)
    {
        // The option was removed (hub plan remove-fixed-tenant). The key is checked by name, because binding by hand would ignore it silently.
        // To be dropped in the release after the one that removed the option.
        if (section["FixedTenantId"] is not null)
        {
            throw new InvalidOperationException(
                "Eolent:Tenancy:FixedTenantId was removed. A deployment with one tenant sets Eolent:Tenancy:Mode to Single and Eolent:Tenancy:BuiltInTenantId to the tenant's id (see docs/single-deployment.md); a deployment with several tenants sets Mode to Multi and no fixed tenant.");
        }

        if (section["Mode"] is { Length: > 0 } mode)
        {
            options.Mode = TenancyModes.TryParse(mode, out var parsed)
                ? parsed
                : throw new InvalidOperationException($"Eolent:Tenancy:Mode must be Single or Multi, not '{mode}'.");
        }

        if (section["BuiltInTenantId"] is { Length: > 0 } id)
        {
            options.BuiltInTenantId = Guid.TryParse(id, out var parsedId)
                ? parsedId
                : throw new InvalidOperationException($"Eolent:Tenancy:BuiltInTenantId must be a UUID, not '{id}'.");
        }

        if (section["BuiltInTenantName"] is { Length: > 0 } name)
        {
            options.BuiltInTenantName = name;
        }

        if (section["BaseDomain"] is { Length: > 0 } domain)
        {
            options.BaseDomain = domain;
        }

        foreach (var label in section.GetSection("ReservedLabels").GetChildren())
        {
            if (label.Value is { Length: > 0 } value)
            {
                options.ReservedLabels.Add(value);
            }
        }
    }

    /// <summary>
    /// Adds tenancy: the ambient <see cref="ITenantContext"/>, the options of resolution and the delivery scope that gives event
    /// handlers the tenant of the event. In a multi deployment the host or the tenants module supplies <see cref="ITenantDirectory"/>; in a single
    /// deployment (<see cref="TenancyMode.SingleTenant"/>) this registers <see cref="BuiltInTenantDirectory"/>. Settings that do not fit together (a single
    /// deployment without a built-in tenant or with a base domain; a multi deployment with a built-in tenant) stop the application here.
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
        if (options.Problems() is { Count: > 0 } problems)
        {
            throw new InvalidOperationException("The tenancy settings do not fit together: " + string.Join(" ", problems));
        }

        services.AddSingleton(options);
        services.AddSingleton<ITenancyMode>(options);
        if (options.Mode == TenancyMode.SingleTenant)
        {
            services.TryAddSingleton<ITenantDirectory>(new BuiltInTenantDirectory(options));
        }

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
    /// <see cref="IEventSubscriber"/>s, and a second one that deletes delivered events older than <see cref="OutboxOptions.RetainDelivered"/>. The data layer registers the <see cref="IOutboxStore"/> they use.
    /// </summary>
    public static IServiceCollection AddEolentOutbox(this IServiceCollection services, Action<OutboxOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = new OutboxOptions();
        configure?.Invoke(options);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.PruneBatchSize, 1, nameof(options.PruneBatchSize));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.PruneInterval, TimeSpan.Zero, nameof(options.PruneInterval));
        services.AddSingleton(options);
        services.TryAddSingleton<OutboxSignal>();
        services.TryAddSingleton<OutboxDispatcher>();
        services.AddHostedService<OutboxDispatcherService>();
        services.TryAddSingleton<OutboxPruner>();
        services.AddHostedService<OutboxPruneService>();
        return services;
    }

    /// <summary>Sets how many lines one record may have in this deployment (spec/lines.md section 9): 500 without it, 2000 at most.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The limit is not 1 to 2000.</exception>
    public static IServiceCollection AddEolentLineLimit(this IServiceCollection services, int maxPerRecord)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.RemoveAll<Eolent.Kernel.Lines.LineLimit>();
        services.AddSingleton(new Eolent.Kernel.Lines.LineLimit(maxPerRecord));
        return services;
    }
}
