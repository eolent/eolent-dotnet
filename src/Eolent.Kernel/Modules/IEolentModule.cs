using System.Collections.Generic;
using Eolent.Kernel.Manifests;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Modules;

/// <summary>
/// The entry point of a module: it supplies the module's manifest and registers its services.
/// A module's <c>Api</c> project contains exactly one class that implements this interface, by convention
/// <c>&lt;Module&gt;Module</c> deriving from <see cref="EolentModule"/> (for example <c>IdentityModule</c>).
/// </summary>
public interface IEolentModule
{
    /// <summary>
    /// Loads and checks the module's manifest. Called once while the application is being composed, before any
    /// service is registered, so a module with an invalid manifest stops the application from starting.
    /// </summary>
    /// <param name="options">What the host supports, which decides the manifests it must refuse.</param>
    ModuleManifest LoadManifest(ManifestOptions options);

    /// <summary>
    /// Registers the module's services. Called after every module's manifest has passed validation, in dependency
    /// order, so a module may rely on the services of the modules it depends on. Registrations use
    /// <c>TryAdd*</c> for services another module or the host may replace, and plain <c>Add*</c> only for services
    /// that are meant to be collected (for example one handler of many).
    /// </summary>
    void ConfigureServices(IServiceCollection services);
}

/// <summary>
/// A module that ships localization resource files (spec/localization.md). The files are the ones its manifest lists in
/// <c>localization.resources</c>; <see cref="EolentModule"/> reads them from embedded resources.
/// </summary>
public interface IProvidesResources
{
    /// <summary>
    /// Reads the resource files the manifest lists, by the path as listed. A file that cannot be read is left out and reported in
    /// <paramref name="problems"/>.
    /// </summary>
    IReadOnlyDictionary<string, Eolent.Kernel.Localization.ResourceFile> LoadResources(ModuleManifest manifest, ICollection<string> problems);
}
