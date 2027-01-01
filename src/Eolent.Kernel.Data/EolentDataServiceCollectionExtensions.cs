using System;
using System.Linq;
using System.Threading.Tasks;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Eolent.Kernel.Data;

/// <summary>Registers the application's context, its unit of work and its outbox store.</summary>
public static class EolentDataServiceCollectionExtensions
{
    /// <summary>
    /// Adds <typeparamref name="TContext"/> (scoped), <see cref="IUnitOfWork"/> over it, the <see cref="IOutboxStore"/> the outbox
    /// dispatcher reads, and <see cref="IConflictRetry"/> (<see cref="ConflictRetry"/> for the Application layer). Call <c>AddEolent</c> first. The provider is chosen in <paramref name="configure"/>, for example
    /// <c>options.UseEolentPostgreSql(connectionString)</c>.
    /// </summary>
    public static IServiceCollection AddEolentData<TContext>(this IServiceCollection services, Action<IServiceProvider, DbContextOptionsBuilder> configure)
        where TContext : EolentDbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        services.AddDbContext<TContext>((provider, options) =>
        {
            // EF Core logs a failed command and a failed save at Error with the database's exception, and SQL Server's message of a taken unique value holds that value. The failure still reaches the caller as an exception, and
            // whoever does not handle it logs it. An application that wants EF's own entry sets the level of Microsoft.EntityFrameworkCore.Update to Debug.
            options.ConfigureWarnings(static warnings => warnings.Log((CoreEventId.SaveChangesFailed, LogLevel.Debug), (RelationalEventId.CommandError, LogLevel.Debug)));
            configure(provider, options);
            QuietRefusals(provider, options);
        });
        services.TryAddScoped<EolentDbContext>(static sp => sp.GetRequiredService<TContext>());
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork<TContext>>();
        // The lines of a record that is removed for good go with it (spec/lines.md section 7).
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IDeletionHandler, LinesDeletionHandler<TContext>>());
        services.TryAddScoped<IOutboxStore, EfOutboxStore<TContext>>();
        services.TryAddScoped<SoftDeleteOperations<TContext>>();
        // The generated endpoints of a soft-deletable entity (eolent entity add --delete) cannot name the application's context, so they ask for the base type: the same scoped context, resolved through EolentDbContext above.
        services.TryAddScoped<SoftDeleteOperations<EolentDbContext>>();
        services.TryAddScoped<EfSequenceAdmin<TContext>>();
        services.TryAddScoped<Eolent.Kernel.Numbering.ISequenceAdmin>(static sp => sp.GetRequiredService<EfSequenceAdmin<TContext>>());
        services.TryAddScoped<EfIdempotencyStore<TContext>>();
        services.TryAddScoped<Eolent.Kernel.Idempotency.IIdempotencyStore>(static sp => sp.GetRequiredService<EfIdempotencyStore<TContext>>());
        services.TryAddSingleton<IOutboxWriter, EfOutboxWriter<TContext>>();
        // ConflictRetry for the Application layer, with the attempts of services.Configure<ConflictRetryOptions>(...).
        services.AddOptions();
        services.TryAddSingleton<IConflictRetry, ConflictRetryService>();
        // The database is one of the things GET /health/ready asks about.
        services.TryAddEnumerable(ServiceDescriptor.Scoped<Eolent.Kernel.Health.IReadinessCheck, DatabaseReadinessCheck<TContext>>());
        // The tables of bound-tenant entities, which no migration covers, and the tenant they belong to (hub ADR 0017 and 0018).
        services.TryAddSingleton<ImportedTablesState<TContext>>();
        services.AddEolentBoundTenants();
        // Warns at start-up while a registered secret column holds values on a legacy purpose; without columns it does nothing.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<Microsoft.Extensions.Hosting.IHostedService, LegacySecretCheck>());
        return services;
    }

    // The database's message of a refused write holds the values that were sent (spec/error-format.md section 4b), and EF Core logs it as an error on its own. Where there are imported tables these lines are
    // kept for debugging only: a fault is still logged once, with its exception, by whoever handles it.
    private static void QuietRefusals(IServiceProvider provider, DbContextOptionsBuilder options)
    {
        if (provider.GetService<IModuleCatalog>() is { } catalog && catalog.Manifests.Any(static m => m.Entities.Any(static e => e.Tenancy == Tenancy.BoundTenant)))
        {
            options.ConfigureWarnings(static warnings => warnings.Log(
                (RelationalEventId.CommandError, LogLevel.Debug),
                (CoreEventId.SaveChangesFailed, LogLevel.Debug),
                (RelationalEventId.TransactionError, LogLevel.Debug)));
        }
    }
}

/// <summary>Audit recording of the data layer.</summary>
public static class EolentAuditServiceCollectionExtensions
{
    /// <summary>
    /// Turns on audit recording (spec/audit.md): every unit of work writes an <c>audit.entry.recorded</c> event for each change to an entity whose manifest has <c>auditing</c>,
    /// in the same transaction as the change. The audit module's manifest, which declares the events, must be installed, or the first commit with an audited change fails.
    /// Changes saved without the unit of work are not audited.
    /// </summary>
    public static IServiceCollection AddEolentAudit(this IServiceCollection services, Action<AuditOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = new AuditOptions();
        configure?.Invoke(options);
        if (options.MaxChanges < 1 || options.DeniedPerMinute < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(configure), "AuditOptions.MaxChanges and DeniedPerMinute must be at least 1.");
        }

        // Called twice, the last options win and there is still one registration.
        services.RemoveAll<AuditOptions>();
        services.AddSingleton(options);
        services.TryAddScoped<AuditEntryFactory>();
        services.TryAddScoped<AuditChangeRecorder>();
        services.TryAddSingleton<DeniedAuditLimiter>();
        services.TryAddScoped<IDeniedAuditRecorder, DeniedAuditRecorder>();
        services.TryAddScoped<ITenantSwitchAuditor, TenantSwitchAuditor>();
        services.TryAddScoped<IAuditTrail, AuditTrail>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<Microsoft.Extensions.Hosting.IHostedService, ModuleRootsLogger>());
        return services;
    }
}

/// <summary>Applies the application's migrations. The application owns them (modules ship only model configuration).</summary>
public static class EolentDatabase
{
    /// <summary>
    /// Applies pending migrations of <typeparamref name="TContext"/> in a new scope. Call it at startup, or run the same migrations from your deployment tool instead (the template host does it with <c>--migrate</c>).
    /// A database that has tables but no migration history was made from the model (<c>EnsureCreated</c>, which the template host does in Development while the application has no migration): it cannot be migrated, and this method says so and
    /// changes nothing instead of failing half way with "relation already exists". Where the model maps tables of another application (<c>eolent db import</c>; they are excluded from migrations), that
    /// database has tables before the first migration: it is refused only when one of the application's own tables is there.
    /// </summary>
    public static async Task MigrateAsync<TContext>(IServiceProvider services, System.Threading.CancellationToken cancellationToken = default)
        where TContext : EolentDbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        var scope = services.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            // Migrations run with no tenant: the schema belongs to the deployment, not to a tenant.
            var context = scope.ServiceProvider.GetRequiredService<TContext>();
            if (await context.Database.CanConnectAsync(cancellationToken).ConfigureAwait(false)
                && !(await context.Database.GetAppliedMigrationsAsync(cancellationToken).ConfigureAwait(false)).Any()
                && context.Database.GetService<IRelationalDatabaseCreator>() is { } creator
                && await creator.HasTablesAsync(cancellationToken).ConfigureAwait(false)
                && await ImportedTables.HoldsOwnTablesAsync(context, cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("The database has tables but no migration history: it was created from the model (EnsureCreated, which the template host does in Development until the application has its first migration), so it cannot be migrated. Drop the database and run the migrations on an empty one, or use another database.");
            }

            await context.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
