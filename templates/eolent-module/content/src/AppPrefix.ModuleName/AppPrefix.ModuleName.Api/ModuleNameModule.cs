using System;
using Eolent.Kernel.Data;
using Eolent.Kernel.Modules;
using AppPrefix.ModuleName.Application;
using AppPrefix.ModuleName.Contracts;
using AppPrefix.ModuleName.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AppPrefix.ModuleName.Api;

/// <summary>
/// The ModuleName module. Add it with <c>builder.AddModule(new ModuleNameModule())</c>; the application's context must be given the module's model (<c>IModuleModel</c>), which this registers.
/// Map the operations with <c>endpoints.MapEolentModuleName()</c> and call <c>AddEolentListQueries()</c> for their cursors.
/// </summary>
public sealed class ModuleNameModule : EolentModule
{
    /// <inheritdoc />
    public override void ConfigureServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IModuleModel, ModuleNameModel>());
        services.TryAddScoped<IEntityNameStore, EfEntityNameStore>();
        services.TryAddScoped<EntityNameService>();

        // Other modules use this one only through its Contracts project (ADR 0009).
        services.TryAddScoped<IEntityNameLookup>(static provider => provider.GetRequiredService<EntityNameService>());
    }
}
