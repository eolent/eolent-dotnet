using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Files.Application;
using Eolent.Files.Contracts;
using Eolent.Files.Infrastructure;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Data;
using Eolent.Kernel.Loading;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Microsoft.AspNetCore.Hosting;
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

    /// <summary>
    /// Turns public pictures on (spec/files.md section 8): the encoder of the package <c>Eolent.Files.PublicImages</c>. Without it the module has neither the table, the settings nor the operation of public pictures, and an
    /// entity with <c>publicImages</c> in its manifest stops the start. With it the application needs a migration for <c>eolent_public_images</c>.
    /// </summary>
    public IPublicImageEncoder? PublicImageEncoder { get; init; }

    /// <inheritdoc />
    public override ModuleManifest LoadManifest(ManifestOptions options)
    {
        var manifest = base.LoadManifest(options);
        return PublicImageEncoder is not null ? manifest : manifest with
        {
            Settings = [.. manifest.Settings.Where(static s => !s.Name.StartsWith("Files.Public.", StringComparison.Ordinal))],
            Events = [.. manifest.Events.Where(static e => !e.Name.StartsWith("files.image.", StringComparison.Ordinal))],
            Errors = [.. manifest.Errors.Where(static e => !e.Code.StartsWith("Files.Public.", StringComparison.Ordinal))],
            Operations = [.. manifest.Operations.Where(static o => o.OperationId != RecordFilesEndpoints.PublicImageOperationId)],
        };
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

        if (PublicImageEncoder is { } encoder)
        {
            services.TryAddSingleton(encoder);
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IModuleModel, PublicImagesModel>());
            services.TryAddScoped<PublicImagePublications>();
            services.TryAddSingleton<PublicImageRoutes>();
            if (_options.PublicBaseUrl is not null)
            {
                services.TryAddEnumerable(ServiceDescriptor.Singleton<IStartupFilter, PublicImageHostFilter>());
            }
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
internal sealed class FilesStartupCheck(IFileStore store, IModuleCatalog modules, IServiceProviderIsService services, IEnumerable<RecordWithFiles> records) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var (manifest, entity) in modules.Manifests.SelectMany(static m => m.Entities.Where(static e => e.PublicImages).Select(e => (m, e))))
        {
            var type = ManifestNaming.PascalModule(manifest.Name) + "." + entity.Name;
            if (!services.IsService(typeof(IPublicImageEncoder)))
            {
                throw new InvalidOperationException($"{type} has publicImages in its manifest, but public pictures are off: add the package Eolent.Files.PublicImages and give its encoder to the files module (PublicImageEncoder).");
            }

            if (records.All(r => r.OwnerType != type))
            {
                throw new InvalidOperationException($"{type} has publicImages in its manifest, but its records have no files: register it with AddRecordFiles.");
            }
        }

        if (modules.Manifests.All(static m => m.Name != "audit") || !services.IsService(typeof(AuditEntryFactory)))
        {
            throw new InvalidOperationException("The files module records every opening of a file in the audit log: add the audit module (AddModule(new AuditModule())) and call AddEolentAudit().");
        }

        return store.CheckAsync(cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
