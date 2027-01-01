using System;
using System.IO;
using System.Linq;
using System.Reflection;

namespace Eolent.Architecture.Tests;

/// <summary>The rules applied to this repository. They pass today and fail the pull request that breaks them.</summary>
public sealed class RepositoryTests
{
    // Eolent.Files.PublicImages is not a layer but an optional package of the Files module (hub ADR 0053) that implements an interface of its Contracts. The rules know no such project, so it is listed with the hosts.
    private static readonly ArchitectureOptions Options = ArchitectureOptions.Eolent with { HostProjects = ["Eolent.Files.PublicImages"] };

    private static readonly ArchitectureChecks Rules = new(Options);

    private static readonly string Root = ProjectGraph.FindRoot("Eolent.sln");
    private static readonly string RulesFolder = Path.Combine(Root, "build", "layer-rules");
    private static readonly ProjectGraph Graph = ProjectGraph.Load(Root, Options);

    [Fact]
    public void The_project_graph_is_not_empty_so_no_rule_passes_vacuously()
    {
        Assert.Contains(Graph.Sources, p => p.Name == "Eolent.Kernel");
        Assert.Contains(Graph.Tests, p => p.Name == "Eolent.Architecture.Tests");
    }

    [Fact]
    public void A_sample_is_never_packed_so_it_cannot_be_published_as_a_package()
    {
        var samples = Path.Combine(Root, "samples");
        var packable = Directory.Exists(samples)
            ? Directory.EnumerateFiles(samples, "*.csproj", SearchOption.AllDirectories).Where(p => !Path.GetRelativePath(samples, p).Split(Path.DirectorySeparatorChar).Contains("obj"))
                .Where(static p => !File.ReadAllText(p).Contains("<IsPackable>false</IsPackable>", StringComparison.Ordinal)).ToList()
            : [];

        Assert.True(packable.Count == 0, "These sample projects must set <IsPackable>false</IsPackable>: " + string.Join(", ", packable));
    }

    [Fact]
    public void No_package_references_the_load_library_so_no_web_host_gets_it()
    {
        // Hub spec/load.md section 2: no HTTP route of an application may reach a load. Only a load program references Eolent.Kernel.Load, and no source project is one.
        var offenders = Graph.Sources.Where(static p => p.Name != "Eolent.Kernel.Load" && p.ProjectReferences.Contains("Eolent.Kernel.Load")).Select(static p => p.Name).ToList();

        Assert.Contains(Graph.Sources, static p => p.Name == "Eolent.Kernel.Load");
        Assert.True(offenders.Count == 0, "These projects reference the load library: " + string.Join(", ", offenders));
    }

    [Fact]
    public void Only_the_data_layer_lifts_a_query_filter()
    {
        // Hub ADR 0039 rule R1: a deleted row is hidden by one filter, and the code that must see deleted rows (restore, the deleted list, purge, the retention job) goes through
        // EolentDbContext.Deleted<T>() and IncludingDeleted<T>(). Any call of IgnoreQueryFilters outside the data layer would lift it (and the tenant and record access filters with it).
        var dataLayer = Path.Combine(Root, "src", "Eolent.Kernel.Data") + Path.DirectorySeparatorChar;
        var offenders = Directory.EnumerateFiles(Path.Combine(Root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(p => !p.StartsWith(dataLayer, StringComparison.Ordinal) && !Path.GetRelativePath(Root, p).Split(Path.DirectorySeparatorChar).Contains("obj"))
            .Where(static p => File.ReadAllText(p).Contains("IgnoreQueryFilters", StringComparison.Ordinal))
            .Select(p => Path.GetRelativePath(Root, p)).ToList();

        Assert.True(offenders.Count == 0, "These files call IgnoreQueryFilters outside Eolent.Kernel.Data; use EolentDbContext.Deleted<T>() or IncludingDeleted<T>() instead: " + string.Join(", ", offenders));
    }

    [Fact]
    public void Projects_follow_the_naming_and_folder_layout()
    {
        Assert.Empty(Rules.Layout(Graph));
    }

    [Fact]
    public void Project_references_point_inward_and_between_modules_only_through_Contracts()
    {
        Assert.Empty(Rules.References(Graph));
    }

    [Fact]
    public void Layer_projects_reference_no_package_or_framework_their_layer_bans()
    {
        Assert.Empty(Rules.Packages(Graph, RulesFolder));
    }

    [Fact]
    public void The_optional_SQL_Server_package_and_its_licence_exceptions_stay_inside_it()
    {
        Assert.Empty(RepositoryRules.OptionalPackageScope(Graph));
    }

    [Fact]
    public void SkiaSharp_stays_in_the_public_pictures_package()
    {
        // ADR 0005 and ADR 0053: an application without public pictures gets no SkiaSharp.
        const string Package = "Eolent.Files.PublicImages";
        var offenders = Graph.Sources.Where(static p => p.Name != Package && (p.ProjectReferences.Contains(Package) || p.Resolved.Any(static r => r.StartsWith("SkiaSharp", StringComparison.Ordinal))))
            .Select(static p => p.Name).ToList();

        Assert.Contains(Graph.Sources, static p => p.Name == Package && p.PackageReferences.Contains("SkiaSharp"));
        Assert.Equal(["Eolent.Files.Contracts"], Graph.Sources.Single(static p => p.Name == Package).ProjectReferences);
        Assert.True(offenders.Count == 0, "These projects get SkiaSharp: " + string.Join(", ", offenders));
    }

    [Fact]
    public void No_published_project_references_the_test_token_issuer()
    {
        Assert.Empty(RepositoryRules.TestingProjectScope(Graph));
    }

    [Fact]
    public void A_module_declares_in_its_manifest_every_module_it_uses()
    {
        Assert.Empty(Rules.DeclaredDependencies(Graph));
    }

    // Passes while the repository has no module; the rule itself is proved on fixture types in RuleTests. The first module's
    // pull request is the first time this loop examines a real layer assembly.
    [Fact]
    public void Compiled_layer_types_depend_on_no_namespace_their_layer_bans()
    {
        var failures = new System.Collections.Generic.List<string>();
        foreach (var file in Directory.GetFiles(AppContext.BaseDirectory, "Eolent.*.dll"))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            var (kind, _, layer) = Rules.Classify(name);
            if (kind != "layer")
            {
                continue;
            }

            var assembly = Assembly.LoadFrom(file);
            failures.AddRange(TypeRules.Violations(assembly, LayerRules.Load(RulesFolder, layer))
                .Select(type => $"{name}: {type} depends on a namespace the {layer} layer bans"));
        }

        Assert.Empty(failures);
    }

    [Fact]
    public void Every_layer_has_a_rules_file()
    {
        foreach (var layer in Rules.Layers)
        {
            Assert.NotEmpty(LayerRules.Load(RulesFolder, layer));
        }
    }

    [Fact]
    public void Every_source_project_is_covered_by_this_test_assembly()
    {
        // The test project references src/**/*.csproj by glob; this proves the glob still finds every project.
        var loaded = Directory.GetFiles(AppContext.BaseDirectory, "Eolent.*.dll").Select(Path.GetFileNameWithoutExtension).ToHashSet(StringComparer.Ordinal);

        foreach (var project in Graph.Sources)
        {
            Assert.Contains(project.Name, loaded);
        }
    }
}
