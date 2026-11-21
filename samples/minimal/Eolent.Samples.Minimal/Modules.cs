using System;
using System.IO;
using System.Reflection;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Samples.Minimal;

/// <summary>Reads the manifests of the sample's two modules, which live in one assembly and so are embedded under their own names.</summary>
internal static class SampleManifests
{
    public static ModuleManifest Load(string resource, ManifestOptions options)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource) ?? throw new InvalidOperationException($"The embedded manifest {resource} is missing.");
        using var reader = new StreamReader(stream);
        return ManifestLoader.Load(reader.ReadToEnd(), resource, options);
    }
}

/// <summary>The sample's one module: a tenant-scoped entity, its permissions, its messages in two languages.</summary>
internal sealed class WidgetsModule : EolentModule
{
    public override ModuleManifest LoadManifest(ManifestOptions options) => SampleManifests.Load("modules/widgets.module.json", options);

    public override void ConfigureServices(IServiceCollection services)
    {
    }
}

/// <summary>A stand-in for the tenants module (D15): it only declares the permission to act within a tenant.</summary>
internal sealed class TenantsStandInModule : EolentModule
{
    public override ModuleManifest LoadManifest(ManifestOptions options) => SampleManifests.Load("modules/tenants.module.json", options);

    public override void ConfigureServices(IServiceCollection services)
    {
    }
}
