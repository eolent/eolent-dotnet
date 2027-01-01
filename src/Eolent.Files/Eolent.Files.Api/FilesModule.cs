using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Files.Application;
using Eolent.Files.Contracts;
using Eolent.Files.Infrastructure;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Data;
using Eolent.Kernel.Loading;
using Eolent.Kernel.Modules;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Eolent.Files.Api;

/// <summary>
/// The files module (ADR 0029, spec/files.md): it stores the files that other modules attach to their records. Add it with <c>builder.AddModule(new FilesModule(configuration))</c> together with
/// <c>AddEolentData</c>, <c>AddEolentSettings()</c>, the audit module and <c>AddEolentAudit()</c> (every opening is audited); the application's migrations create its tables. Outside Development the host does
/// not start without <c>Eolent:Files:Folder</c> or <c>Eolent:Files:S3:Bucket</c>. The module has no endpoints of its own: the module of the record registers its entity with <c>AddRecordFiles</c> and maps them with <c>MapRecordFiles</c>.
/// </summary>
public sealed class FilesModule : EolentModule
{
    private readonly FilesOptions _options;

    /// <summary>Creates the module with the folder of <paramref name="configuration"/> (<c>Eolent:Files:Folder</c>).</summary>
    public FilesModule(IConfiguration configuration)
        : this(FilesOptions.From(configuration))
    {
    }

    /// <summary>Creates the module with <paramref name="options"/>.</summary>
    public FilesModule(FilesOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _options = options;
    }

    /// <inheritdoc />
    public override void ConfigureServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(_options);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IModuleModel, FilesModel>());
        if (_options.S3 is null)
        {
            services.TryAddSingleton<IFileStore, FolderFileStore>();
        }
        else
        {
            services.TryAddSingleton<IFileStore, S3FileStore>();
        }

        services.TryAddScoped<IRecordFiles, EfRecordFiles>();
        services.TryAddScoped<ILoadFiles, LoadFiles>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IDeletionHandler, FilesOfDeletedRecords>());
        services.TryAddSingleton<FileCleanup>();

        // The check comes first: a host with no place for files stops before anything runs.
        services.AddHostedService<FilesStartupCheck>();
        services.AddHostedService<FileCleanupService>();
    }
}

/// <summary>Stops the start of a host that could not keep files or could not audit their openings.</summary>
internal sealed class FilesStartupCheck(IFileStore store, IModuleCatalog modules, IServiceProviderIsService services) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (modules.Manifests.All(static m => m.Name != "audit") || !services.IsService(typeof(AuditEntryFactory)))
        {
            throw new InvalidOperationException("The files module records every opening of a file in the audit log: add the audit module (AddModule(new AuditModule())) and call AddEolentAudit().");
        }

        return store.CheckAsync(cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
