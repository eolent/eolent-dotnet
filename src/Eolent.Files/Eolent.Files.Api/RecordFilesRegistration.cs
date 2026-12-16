using System;
using Eolent.Files.Application;
using Eolent.Kernel.Manifests;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Files.Api;

/// <summary>Registers an entity whose records have files.</summary>
public static class RecordFilesRegistration
{
    /// <summary>
    /// Says that the records of <typeparamref name="TEntity"/> have files, so that their files are removed with them. Call it in <c>ConfigureServices</c> of the module that owns the entity; <c>MapRecordFiles</c>
    /// refuses an entity that is not registered.
    /// </summary>
    /// <param name="services">The services.</param>
    /// <param name="module">The manifest name of the module (<c>contracts</c>).</param>
    /// <param name="idOf">The id of a record.</param>
    public static IServiceCollection AddRecordFiles<TEntity>(this IServiceCollection services, string module, Func<TEntity, Guid> idOf)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(module);
        ArgumentNullException.ThrowIfNull(idOf);

        // The class is named like the manifest entity, which the data layer checks.
        return services.AddSingleton(new RecordWithFiles(typeof(TEntity), ManifestNaming.PascalModule(module) + "." + typeof(TEntity).Name, record => idOf((TEntity)record)));
    }
}
