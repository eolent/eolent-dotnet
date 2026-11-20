using System;
using System.Collections.Generic;
using Eolent.Kernel.Localization;
using Eolent.Kernel.Manifests;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Modules;

/// <summary>
/// Base class for modules. The manifest is the file <c>module.json</c>, embedded in the assembly that contains the
/// derived class (add <c>&lt;EmbeddedResource Include="module.json" /&gt;</c> to the project).
/// </summary>
public abstract class EolentModule : IEolentModule, IProvidesResources
{
    /// <inheritdoc />
    public virtual ModuleManifest LoadManifest(ManifestOptions options)
    {
        return ManifestLoader.LoadFromAssembly(GetType().Assembly, options);
    }

    /// <summary>
    /// Reads each resource file of the manifest from an embedded resource of the module's assembly whose logical name is the path as the
    /// manifest lists it, for example <c>i18n/en.json</c> (<c>&lt;EmbeddedResource Include="i18n\**\*.json" LogicalName="i18n/%(RecursiveDir)%(Filename)%(Extension)" /&gt;</c>, which keeps the folder of files below <c>i18n</c>).
    /// </summary>
    public virtual IReadOnlyDictionary<string, ResourceFile> LoadResources(ModuleManifest manifest, ICollection<string> problems)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(problems);
        var files = new Dictionary<string, ResourceFile>(StringComparer.Ordinal);
        var assembly = GetType().Assembly;
        foreach (var path in manifest.Localization?.Resources ?? [])
        {
            using var stream = ResourceFile.OpenEmbedded(assembly, path);
            if (stream is null)
            {
                problems.Add($"resource file \"{path}\" is not embedded in {assembly.GetName().Name} (add it as an EmbeddedResource with the manifest path as its LogicalName)");
                continue;
            }

            try
            {
                files[path] = ResourceFile.Parse(path, stream, problems);
            }
            catch (FormatException exception)
            {
                problems.Add(exception.Message);
            }
        }

        return files;
    }

    /// <inheritdoc />
    public abstract void ConfigureServices(IServiceCollection services);
}
