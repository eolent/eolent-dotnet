using System.Collections.Generic;
using Eolent.Kernel.Manifests;

namespace Eolent.Kernel.Modules;

/// <summary>
/// The modules of the running application, with their validated manifests. Registered as a singleton by
/// <c>AddEolent</c>. Everything that is generated from manifests (permissions, OpenAPI, agent tools) reads it.
/// </summary>
public interface IModuleCatalog
{
    /// <summary>The manifests in dependency order: a module comes after every module it depends on.</summary>
    IReadOnlyList<ModuleManifest> Manifests { get; }

    /// <summary>Finds the manifest of the module with the given manifest name, or null when it is not part of the application.</summary>
    ModuleManifest? Find(string name);

    /// <summary>
    /// The namespace root of a module, with a trailing dot: derived from the namespace of its <see cref="IEolentModule"/> class when that ends in a layer name
    /// (<c>Acme.Billing.Api</c> gives <c>Acme.Billing.</c>), otherwise <c>Eolent.&lt;Module&gt;.</c>. The legacy root always counts as well (see <see cref="ModuleNamespaces"/>).
    /// A catalog that does not record roots returns the legacy one.
    /// </summary>
    string RootOf(string moduleName) => ModuleNamespaces.LegacyRoot(moduleName);
}
