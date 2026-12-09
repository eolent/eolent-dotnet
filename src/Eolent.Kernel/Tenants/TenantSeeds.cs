using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Events;
using Eolent.Kernel.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Eolent.Kernel.Tenants;

/// <summary>
/// Starting data a module gives every tenant (the rows of a lookup a tenant manages: priorities, categories). It runs with the tenant set (<see cref="AmbientTenantContext"/>), in a DI scope of its own,
/// as the system: at the host's start for every tenant there is, and for a tenant created later. It runs again and again (every start, every redelivery of the event), so it must be an <b>ensure</b>:
/// add only what is missing, and leave alone what the tenant has changed. Register it with <see cref="TenantSeedServiceCollectionExtensions.AddEolentTenantSeed{TSeed}"/>.
/// </summary>
public interface ITenantSeed
{
    /// <summary>Adds what the current tenant is missing and commits it through the unit of work.</summary>
    Task SeedAsync(CancellationToken cancellationToken);
}

/// <summary>The types of the registered seeds, in the order they were registered: what <see cref="TenantSeeder"/> builds one by one.</summary>
public sealed class TenantSeedRegistry
{
    private readonly List<Type> _types = [];

    /// <summary>The seed types.</summary>
    public IReadOnlyList<Type> Types
    {
        get
        {
            lock (_types)
            {
                return [.. _types];
            }
        }
    }

    internal void Add(Type type)
    {
        lock (_types)
        {
            if (!_types.Contains(type))
            {
                _types.Add(type);
            }
        }
    }
}

/// <summary>
/// Runs every registered <see cref="ITenantSeed"/> for one tenant: each in a scope of its own, with the tenant set and the system as the actor of what it saves. The tenants module calls it for a new
/// tenant (from its <c>tenants.tenant.created</c> event, with the outbox's retries); <see cref="TenantSeedStartup"/> calls it for every tenant when the host starts.
/// </summary>
public sealed class TenantSeeder
{
    private readonly IServiceScopeFactory _scopes;
    private readonly TenantSeedRegistry _registry;

    /// <summary>Creates the seeder.</summary>
    public TenantSeeder(IServiceScopeFactory scopes, TenantSeedRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(registry);
        _scopes = scopes;
        _registry = registry;
    }

    /// <summary>Runs every seed for <paramref name="tenantId"/>; the first failure is thrown after the others have run.</summary>
    public async Task SeedAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        Exception? failure = null;
        foreach (var type in _registry.Types)
        {
            try
            {
                using var tenant = AmbientTenantContext.Use(tenantId);
                using var actor = AmbientEventContext.Use(new EventContext(tenantId, ActorType.System, null) { ActorExtensions = new Dictionary<string, string> { ["x-component"] = "tenant-seed" } });
                await using var scope = _scopes.CreateAsyncScope();

                // Each seed is built on its own, so one whose constructor throws is a failure of that seed only.
                var seed = (ITenantSeed)scope.ServiceProvider.GetRequiredService(type);
                await seed.SeedAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                failure ??= exception;
            }
        }

        if (failure is not null)
        {
            throw new InvalidOperationException($"A seed of tenant {tenantId} failed: {failure.Message}", failure);
        }
    }
}

/// <summary>
/// Runs the seeds for every tenant when the host starts, after the migrations: the built-in tenant of a single deployment, or every active tenant of a multi one (<see cref="IActiveTenantList"/>, which
/// the tenants module registers). It covers a module added to an application that already has tenants. A tenant whose seed fails is logged and skipped, and a tenant list that cannot be read is logged too, so neither stops the host;
/// the next start tries it again.
/// </summary>
public sealed partial class TenantSeedStartup : IHostedService
{
    private readonly IServiceProvider _services;
    private readonly TenantSeeder _seeder;
    private readonly ILogger<TenantSeedStartup> _logger;

    /// <summary>Creates the startup step.</summary>
    public TenantSeedStartup(IServiceProvider services, TenantSeeder seeder, ILogger<TenantSeedStartup> logger)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(seeder);
        ArgumentNullException.ThrowIfNull(logger);
        _services = services;
        _seeder = seeder;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<Guid> tenants;
        if (_services.GetService<ITenancyMode>() is { Mode: TenancyMode.SingleTenant, BuiltInTenantId: { } builtIn })
        {
            tenants = [builtIn];
        }
        else
        {
            // The tenants module's list reads the database, so it lives in a scope.
            await using var scope = _services.CreateAsyncScope();
            if (scope.ServiceProvider.GetService<IActiveTenantList>() is not { } list)
            {
                return;
            }

            try
            {
                tenants = await list.ListActiveAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The list could not be read (a database that is not migrated yet, say): the host starts, and the next start tries again. A new tenant is still seeded from its event.
                LogTenantListFailed(exception);
                return;
            }
        }

        foreach (var tenant in tenants)
        {
            try
            {
                await _seeder.SeedAsync(tenant, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                LogSeedFailed(exception, tenant);
            }
        }
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Warning, Message = "The starting data of tenant {TenantId} could not be added at startup; the next start tries again")]
    private partial void LogSeedFailed(Exception exception, Guid tenantId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The active tenants could not be read at startup, so no tenant got its starting data; the next start tries again")]
    private partial void LogTenantListFailed(Exception exception);
}

/// <summary>Registration of tenant seeds.</summary>
public static class TenantSeedServiceCollectionExtensions
{
    /// <summary>
    /// Registers <typeparamref name="TSeed"/> as starting data of every tenant (scoped), the <see cref="TenantSeeder"/> and the startup step that runs the seeds for the tenants there are. A module calls it in
    /// its <c>ConfigureServices</c>; registering the same seed twice registers it once.
    /// </summary>
    public static IServiceCollection AddEolentTenantSeed<TSeed>(this IServiceCollection services)
        where TSeed : class, ITenantSeed
    {
        ArgumentNullException.ThrowIfNull(services);
        var registry = services.Select(static d => d.ImplementationInstance).OfType<TenantSeedRegistry>().FirstOrDefault();
        if (registry is null)
        {
            registry = new TenantSeedRegistry();
            services.AddSingleton(registry);
        }

        registry.Add(typeof(TSeed));
        services.TryAddScoped<TSeed>();
        services.TryAddSingleton<TenantSeeder>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, TenantSeedStartup>());
        return services;
    }
}
