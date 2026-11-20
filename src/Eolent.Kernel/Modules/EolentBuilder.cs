using System;
using System.Collections.Generic;
using Eolent.Kernel.Manifests;

namespace Eolent.Kernel.Modules;

/// <summary>Collects the modules of an application. Used inside <c>AddEolent</c>.</summary>
public sealed class EolentBuilder
{
    private readonly List<IEolentModule> _modules = [];

    internal IReadOnlyList<IEolentModule> Modules => _modules;

    /// <summary>What the host supports. Defaults to the kernel's own capabilities.</summary>
    public ManifestOptions Options { get; set; } = new();

    /// <summary>Adds a module by type; the type needs a public parameterless constructor.</summary>
    public EolentBuilder AddModule<TModule>()
        where TModule : IEolentModule, new()
    {
        _modules.Add(new TModule());
        return this;
    }

    /// <summary>Adds a module instance.</summary>
    public EolentBuilder AddModule(IEolentModule module)
    {
        ArgumentNullException.ThrowIfNull(module);
        _modules.Add(module);
        return this;
    }
}
