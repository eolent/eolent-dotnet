using System;
using System.IO;
using System.Reflection;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Microsoft.Extensions.DependencyInjection;

namespace AppPrefix.Host;

/// <summary>A stand-in for the tenants module: it only declares the permission to act within a tenant. Replace it with the tenants module when it is available.</summary>
internal sealed class TenantsStandInModule : EolentModule
{
    public override ModuleManifest LoadManifest(ManifestOptions options)
    {
        const string Resource = "modules/tenants.module.json";
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(Resource) ?? throw new InvalidOperationException($"The embedded manifest {Resource} is missing.");
        using var reader = new StreamReader(stream);
        return ManifestLoader.Load(reader.ReadToEnd(), Resource, options);
    }

    public override void ConfigureServices(IServiceCollection services)
    {
    }
}
