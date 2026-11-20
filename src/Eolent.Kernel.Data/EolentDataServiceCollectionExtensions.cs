using System;
using System.Threading.Tasks;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Eolent.Kernel.Data;

/// <summary>Registers the application's context, its unit of work and its outbox store.</summary>
public static class EolentDataServiceCollectionExtensions
{
    /// <summary>
    /// Adds <typeparamref name="TContext"/> (scoped), <see cref="IUnitOfWork"/> over it, and the <see cref="IOutboxStore"/> the outbox
    /// dispatcher reads. Call <c>AddEolent</c> first. The provider is chosen in <paramref name="configure"/>, for example
    /// <c>options.UseEolentPostgreSql(connectionString)</c>.
    /// </summary>
    public static IServiceCollection AddEolentData<TContext>(this IServiceCollection services, Action<IServiceProvider, DbContextOptionsBuilder> configure)
        where TContext : EolentDbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        services.AddDbContext<TContext>(configure);
        services.TryAddScoped<EolentDbContext>(static sp => sp.GetRequiredService<TContext>());
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork<TContext>>();
        services.TryAddScoped<IOutboxStore, EfOutboxStore<TContext>>();
        return services;
    }
}

/// <summary>Applies the application's migrations. The application owns them (modules ship only model configuration).</summary>
public static class EolentDatabase
{
    /// <summary>Applies pending migrations of <typeparamref name="TContext"/> in a new scope. Call it at startup, or run the same migrations from your deployment tool instead.</summary>
    public static async Task MigrateAsync<TContext>(IServiceProvider services, System.Threading.CancellationToken cancellationToken = default)
        where TContext : EolentDbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        var scope = services.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            // Migrations run with no tenant: the schema belongs to the deployment, not to a tenant.
            await scope.ServiceProvider.GetRequiredService<TContext>().Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
