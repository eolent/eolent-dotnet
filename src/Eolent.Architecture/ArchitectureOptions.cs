using System;
using System.Collections.Generic;

namespace Eolent.Architecture;

/// <summary>What the rules need to know about a solution: how its projects are named and where they live.</summary>
public sealed record ArchitectureOptions
{
    /// <summary>The options of the Eolent repository itself: projects are <c>Eolent.&lt;Module&gt;.&lt;Layer&gt;</c> under <c>src</c> and <c>Eolent.&lt;Name&gt;.Tests</c> under <c>tests</c>, and <c>Eolent.Kernel</c> is the kernel.</summary>
    public static ArchitectureOptions Eolent { get; } = new() { KernelProject = "Eolent.Kernel" };

    /// <summary>The first part of every project name of the solution (ADR 0004 uses <c>Eolent</c>; an application of your own uses its own, for example <c>Acme</c>).</summary>
    public string Prefix { get; init; } = "Eolent";

    /// <summary>
    /// The kernel project, when the solution contains it (the Eolent repository sets it in <see cref="Eolent"/>; an application references the kernel as packages, not as projects, and leaves this null, which is the default).
    /// The kernel and its integration projects (<c>&lt;Kernel&gt;.*</c>) are not modules and may be referenced by every layer, within the rules of <see cref="ArchitectureChecks.References"/>.
    /// </summary>
    public string? KernelProject { get; init; }

    /// <summary>The folder with the projects that are packages or modules, below the root of the solution.</summary>
    public string SourceFolder { get; init; } = "src";

    /// <summary>The folder with the test projects, below the root of the solution.</summary>
    public string TestFolder { get; init; } = "tests";

    /// <summary>
    /// The names of test projects that test the whole solution and so have no source project of the same name (a project of architecture tests, for example <c>Acme.Architecture.Tests</c>).
    /// Every other test project must be <c>&lt;source project&gt;.Tests</c>.
    /// </summary>
    public IReadOnlyList<string> SolutionTestProjects { get; init; } = [];

    /// <summary>
    /// The names of the host projects: the applications that compose modules (<c>Acme.Host</c>). A host may reference the package of every module and the layers it needs to wire them;
    /// the rules of a module's own projects do not apply to it.
    /// </summary>
    public IReadOnlyList<string> HostProjects { get; init; } = [];

    /// <summary>The layers of a module, from the inside out (ADR 0004).</summary>
    public IReadOnlyList<string> Layers { get; init; } = ["Domain", "Contracts", "Application", "Infrastructure", "Api"];

    /// <summary>The layers each layer may reference inside its own module.</summary>
    public IReadOnlyDictionary<string, string[]> AllowedWithinModule { get; init; } = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["Domain"] = [],
        ["Contracts"] = [],
        ["Application"] = ["Domain", "Contracts"],
        ["Infrastructure"] = ["Application", "Domain", "Contracts"],
        ["Api"] = ["Application", "Infrastructure", "Contracts"],
    };
}
