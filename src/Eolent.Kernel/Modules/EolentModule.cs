using Eolent.Kernel.Manifests;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Modules;

/// <summary>
/// Base class for modules. The manifest is the file <c>module.json</c>, embedded in the assembly that contains the
/// derived class (add <c>&lt;EmbeddedResource Include="module.json" /&gt;</c> to the project).
/// </summary>
public abstract class EolentModule : IEolentModule
{
    /// <inheritdoc />
    public virtual ModuleManifest LoadManifest(ManifestOptions options)
    {
        return ManifestLoader.LoadFromAssembly(GetType().Assembly, options);
    }

    /// <inheritdoc />
    public abstract void ConfigureServices(IServiceCollection services);
}
