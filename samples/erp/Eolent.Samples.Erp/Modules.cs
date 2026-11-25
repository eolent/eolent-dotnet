using System;
using System.IO;
using System.Reflection;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Samples.Erp;

/// <summary>A stand-in for the tenants module (D15): it only declares the permission to act within a tenant.</summary>
internal sealed class TenantsStandInModule : EolentModule
{
    public override ModuleManifest LoadManifest(ManifestOptions options)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("modules/tenants.module.json") ?? throw new InvalidOperationException("The embedded manifest is missing.");
        using var reader = new StreamReader(stream);
        return ManifestLoader.Load(reader.ReadToEnd(), "modules/tenants.module.json", options);
    }

    public override void ConfigureServices(IServiceCollection services)
    {
    }
}
