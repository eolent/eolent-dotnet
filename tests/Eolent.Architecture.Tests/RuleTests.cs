using System.IO;
using System.Linq;
using System.Reflection;

namespace Eolent.Architecture.Tests;

/// <summary>The rules against synthetic projects: each rule must catch the violation it exists for.</summary>
public sealed class RuleTests
{
    private static readonly ArchitectureChecks Rules = new(ArchitectureOptions.Eolent);

    private static ProjectInfo Project(string name, string[]? projects = null, string[]? packages = null, string[]? frameworks = null, string? folder = null, string? directory = null, string[]? resolved = null)
        => new(name, folder ?? name, directory ?? Path.GetTempPath(), projects ?? [], packages ?? [], frameworks ?? [], resolved);

    private static ProjectGraph Graph(params ProjectInfo[] sources) => new(sources, []);

    private static readonly string RulesFolder = Path.Combine(ProjectGraph.FindRoot("Eolent.sln"), "build", "layer-rules");

    [Fact]
    public void Options_with_a_layer_that_has_no_allowed_references_are_refused_with_a_clear_message()
    {
        var options = ArchitectureOptions.Eolent with { Layers = ["Domain", "Presentation"] };
        var error = Assert.Throws<System.ArgumentException>(() => new ArchitectureChecks(options));
        Assert.Contains("Presentation", error.Message, System.StringComparison.Ordinal);
    }

    [Fact]
    public void Application_options_do_not_apply_the_kernel_rules_of_the_Eolent_repository()
    {
        var rules = new ArchitectureChecks(new ArchitectureOptions { Prefix = "Acme" });
        Assert.Equal(("umbrella", "Kernel", string.Empty), rules.Classify("Acme.Kernel"));
        Assert.Equal(("umbrella", "Kernel.Data", string.Empty), rules.Classify("Eolent.Kernel.Data"));
    }

    [Fact]
    public void A_test_project_of_the_whole_solution_is_allowed_only_when_the_options_name_it()
    {
        var graph = new ProjectGraph([Project("Acme.Billing")], [Project("Acme.Architecture.Tests"), Project("Acme.Billing.Tests")]);

        var strict = new ArchitectureChecks(new ArchitectureOptions { Prefix = "Acme" });
        Assert.Contains(strict.Layout(graph), static p => p.StartsWith("Acme.Architecture.Tests: no source project", System.StringComparison.Ordinal));

        var lenient = new ArchitectureChecks(new ArchitectureOptions { Prefix = "Acme", SolutionTestProjects = ["Acme.Architecture.Tests"] });
        Assert.Empty(lenient.Layout(graph));
    }

    [Fact]
    public void A_host_may_reference_module_packages_but_a_module_may_not()
    {
        var graph = new ProjectGraph([Project("Acme.Host", projects: ["Acme.Billing"]), Project("Acme.Billing"), Project("Acme.Crm", projects: ["Acme.Billing"])], []);

        var withoutHost = new ArchitectureChecks(new ArchitectureOptions { Prefix = "Acme" });
        Assert.Equal(2, withoutHost.References(graph).Count);

        var withHost = new ArchitectureChecks(new ArchitectureOptions { Prefix = "Acme", HostProjects = ["Acme.Host"] });
        Assert.Equal(["Acme.Crm references Acme.Billing: a module package references only the layers of its own module"], withHost.References(graph));
    }

    [Fact]
    public void A_rooted_source_folder_is_refused_instead_of_replacing_the_root()
    {
        var options = ArchitectureOptions.Eolent with { SourceFolder = Path.GetTempPath() };
        Assert.Throws<System.ArgumentException>(() => ProjectGraph.Load(Path.Combine(Path.GetTempPath(), "x"), options));
    }

    [Fact]
    public void A_missing_source_folder_fails_loudly_instead_of_passing_on_an_empty_graph()
    {
        var empty = Directory.CreateTempSubdirectory().FullName;
        try
        {
            Assert.Throws<DirectoryNotFoundException>(() => ProjectGraph.Load(empty, ArchitectureOptions.Eolent));
        }
        finally
        {
            Directory.Delete(empty, recursive: true);
        }
    }

    [Theory]
    [InlineData("Eolent.Kernel", "kernel", "", "")]
    [InlineData("Eolent.Kernel.Data", "kernel", "", "")]
    [InlineData("Eolent.Kernel.AspNetCore", "kernel", "", "")]
    [InlineData("Eolent.Identity", "umbrella", "Identity", "")]
    [InlineData("Eolent.Identity.Domain", "layer", "Identity", "Domain")]
    [InlineData("Eolent.Billing.Invoices.Api", "layer", "Billing.Invoices", "Api")]
    [InlineData("Eolent.Billing.Invoices", "umbrella", "Billing.Invoices", "")]
    public void Names_are_classified(string name, string kind, string module, string layer)
    {
        Assert.Equal((kind, module, layer), Rules.Classify(name));
    }

    [Fact]
    public void The_kernel_integration_projects_may_reference_the_kernel_and_the_domain_layers_may_not_use_aspnet_core()
    {
        var graph = Graph(
            Project("Eolent.Kernel"),
            Project("Eolent.Kernel.AspNetCore", projects: ["Eolent.Kernel"]),
            Project("Eolent.Kernel.Data", projects: ["Eolent.Kernel"]),
            Project("Eolent.Billing.Api", projects: ["Eolent.Kernel.AspNetCore"]),
            Project("Eolent.Billing.Infrastructure", projects: ["Eolent.Kernel.Data"]),
            Project("Eolent.Kernel.Validation", projects: ["Eolent.Kernel"]),
            Project("Eolent.Billing.Application", projects: ["Eolent.Kernel.Validation"]),
            Project("Eolent.Billing.Contracts", projects: ["Eolent.Kernel.Validation"]),
            Project("Eolent.Billing.Infrastructure", projects: ["Eolent.Kernel.Validation"]),
            Project("Eolent.Billing.Api", projects: ["Eolent.Kernel.Validation"]),
            Project("Eolent.Billing.Domain", projects: ["Eolent.Kernel.AspNetCore"]));

        var problems = Rules.References(graph);

        Assert.Equal(4, problems.Count);
        Assert.Contains("Eolent.Billing.Domain references Eolent.Kernel.AspNetCore: only Infrastructure and Api may use the ASP.NET Core integration", problems);
        Assert.Contains(problems, p => p.StartsWith("Eolent.Billing.Contracts references Eolent.Kernel.Validation", System.StringComparison.Ordinal));
        Assert.Contains(problems, p => p.StartsWith("Eolent.Billing.Infrastructure references Eolent.Kernel.Validation", System.StringComparison.Ordinal));
        Assert.Contains(problems, p => p.StartsWith("Eolent.Billing.Api references Eolent.Kernel.Validation", System.StringComparison.Ordinal));
    }

    [Fact]
    public void The_application_layer_may_not_reference_the_HTTP_package_and_the_outer_layers_may()
    {
        var graph = Graph(
            Project("Eolent.Kernel"),
            Project("Eolent.Kernel.Http", projects: ["Eolent.Kernel"]),
            Project("Eolent.Billing.Application", projects: ["Eolent.Kernel", "Eolent.Kernel.Http"]),
            Project("Eolent.Billing.Infrastructure", projects: ["Eolent.Kernel.Http"]),
            Project("Eolent.Billing.Api", projects: ["Eolent.Kernel.Http"]),
            Project("Acme.Supply.Application", packages: ["Eolent.Kernel", "Eolent.Kernel.Http"]),
            Project("Acme.Supply.Infrastructure", packages: ["Eolent.Kernel.Http"]));

        var problems = Rules.References(graph);

        Assert.Equal(
            [
                "Eolent.Billing.Application references Eolent.Kernel.Http: the Application layer makes outgoing calls through a client interface that Infrastructure implements; the failure kinds are in Eolent.Kernel (Eolent.Kernel.Outgoing)",
                "Acme.Supply.Application references Eolent.Kernel.Http: the Application layer makes outgoing calls through a client interface that Infrastructure implements; the failure kinds are in Eolent.Kernel (Eolent.Kernel.Outgoing)",
            ],
            problems);
    }

    [Fact]
    public void Only_the_SQL_Server_package_may_use_the_SQL_Server_driver()
    {
        var graph = Graph(
            Project("Eolent.Kernel.Data.SqlServer", packages: ["Microsoft.EntityFrameworkCore.SqlServer"]),
            Project("Eolent.Billing.Infrastructure", projects: ["Eolent.Kernel.Data.SqlServer"]),
            Project("Eolent.Kernel.Data.Other", packages: ["Microsoft.Data.SqlClient"]),
            Project("Eolent.Kernel.Data.PostgreSql", packages: ["Npgsql.EntityFrameworkCore.PostgreSQL"]),
            Project("Eolent.Kernel.Data.Indirect", packages: ["Some.Package"], resolved: ["Some.Package", "Microsoft.Identity.Client.NativeInterop"]));

        var problems = RepositoryRules.OptionalPackageScope(graph);

        Assert.Equal(3, problems.Count);
        Assert.Contains(problems, p => p.StartsWith("Eolent.Kernel.Data.Indirect references the package Microsoft.Identity.Client.NativeInterop", System.StringComparison.Ordinal));
        Assert.Contains(problems, p => p.StartsWith("Eolent.Billing.Infrastructure references", System.StringComparison.Ordinal));
        Assert.Contains(problems, p => p.StartsWith("Eolent.Kernel.Data.Other references the package Microsoft.Data.SqlClient", System.StringComparison.Ordinal));
    }

    [Fact]
    public void A_source_project_may_not_reference_the_test_token_issuer()
    {
        var graph = Graph(
            Project("Eolent.Kernel.Testing"),
            Project("Eolent.Billing.Api", projects: ["Eolent.Kernel.Testing"]),
            Project("Eolent.Kernel.AspNetCore", projects: ["Eolent.Kernel"]));

        var problems = RepositoryRules.TestingProjectScope(graph);

        Assert.StartsWith("Eolent.Billing.Api references Eolent.Kernel.Testing", Assert.Single(problems), System.StringComparison.Ordinal);
    }

    [Fact]
    public void Test_projects_are_held_to_the_SQL_Server_scope_except_the_two_that_need_the_driver()
    {
        var graph = new ProjectGraph(
            [Project("Eolent.Kernel.Data.SqlServer", packages: ["Microsoft.Data.SqlClient"])],
            [
                Project("Eolent.Kernel.Data.SqlServer.Tests", resolved: ["Microsoft.Data.SqlClient"]),
                Project("Eolent.Architecture.Tests", resolved: ["Microsoft.Identity.Client.NativeInterop"]),
                Project("Eolent.Kernel.Data.Tests", resolved: ["Microsoft.Data.SqlClient.SNI.runtime"]),
            ]);

        var problems = RepositoryRules.OptionalPackageScope(graph);

        Assert.StartsWith("Eolent.Kernel.Data.Tests references the package Microsoft.Data.SqlClient.SNI.runtime", Assert.Single(problems), System.StringComparison.Ordinal);
    }

    [Fact]
    public void A_checkout_path_with_a_bin_segment_does_not_hide_projects()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var project = Path.Combine(root, "bin", "checkout", "src", "Eolent.Thing");
            Directory.CreateDirectory(project);
            File.WriteAllText(Path.Combine(project, "Eolent.Thing.csproj"), "<Project />");
            Directory.CreateDirectory(Path.Combine(project, "obj"));
            File.WriteAllText(Path.Combine(project, "obj", "Eolent.Thing.csproj"), "<Project />");
            Directory.CreateDirectory(Path.Combine(root, "bin", "checkout", "tests"));

            var graph = ProjectGraph.Load(Path.Combine(root, "bin", "checkout"), ArchitectureOptions.Eolent);

            Assert.Equal(["Eolent.Thing"], graph.Sources.Select(p => p.Name));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void A_clean_module_passes()
    {
        var graph = Graph(
            Project("Eolent.Kernel"),
            Project("Eolent.Identity", projects: ["Eolent.Identity.Domain", "Eolent.Identity.Application", "Eolent.Identity.Contracts", "Eolent.Identity.Infrastructure", "Eolent.Identity.Api"]),
            Project("Eolent.Identity.Domain", projects: ["Eolent.Kernel"]),
            Project("Eolent.Identity.Contracts"),
            Project("Eolent.Identity.Application", projects: ["Eolent.Identity.Domain", "Eolent.Identity.Contracts"]),
            Project("Eolent.Identity.Infrastructure", projects: ["Eolent.Identity.Application"]),
            Project("Eolent.Identity.Api", projects: ["Eolent.Identity.Application", "Eolent.Identity.Infrastructure", "Eolent.Billing.Contracts"]),
            Project("Eolent.Billing.Contracts"));

        Assert.Empty(Rules.References(graph));
    }

    [Theory]
    [InlineData("Eolent.Identity.Domain", "Eolent.Identity.Application")]
    [InlineData("Eolent.Identity.Domain", "Eolent.Identity.Contracts")]
    [InlineData("Eolent.Identity.Contracts", "Eolent.Identity.Domain")]
    [InlineData("Eolent.Identity.Application", "Eolent.Identity.Infrastructure")]
    [InlineData("Eolent.Identity.Application", "Eolent.Identity.Api")]
    [InlineData("Eolent.Identity.Infrastructure", "Eolent.Identity.Api")]
    [InlineData("Eolent.Identity.Api", "Eolent.Identity.Domain")]
    public void An_outward_or_sideways_reference_inside_a_module_is_a_violation(string from, string to)
    {
        var graph = Graph(Project(from, projects: [to]), Project(to));

        Assert.Single(Rules.References(graph));
    }

    [Theory]
    [InlineData("Eolent.Identity.Application", "Eolent.Billing.Domain")]
    [InlineData("Eolent.Identity.Api", "Eolent.Billing.Application")]
    [InlineData("Eolent.Identity.Domain", "Eolent.Billing.Infrastructure")]
    public void Another_module_is_used_through_its_Contracts_only(string from, string to)
    {
        var graph = Graph(Project(from, projects: [to]), Project(to));

        Assert.Contains("through its Contracts project only", Assert.Single(Rules.References(graph)), System.StringComparison.Ordinal);
    }

    [Fact]
    public void The_kernel_references_no_module_and_a_layer_no_module_package()
    {
        var graph = Graph(
            Project("Eolent.Kernel", projects: ["Eolent.Identity.Contracts"]),
            Project("Eolent.Identity.Contracts"),
            Project("Eolent.Billing.Application", projects: ["Eolent.Billing"]),
            Project("Eolent.Billing"));

        var problems = Rules.References(graph);

        Assert.Equal(2, problems.Count);
        Assert.Contains(problems, p => p.Contains("the kernel references no module", System.StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("never references a module package", System.StringComparison.Ordinal));
    }

    [Fact]
    public void A_module_package_references_only_its_own_layers()
    {
        var graph = Graph(Project("Eolent.Identity", projects: ["Eolent.Billing.Contracts"]), Project("Eolent.Billing.Contracts"));

        Assert.Single(Rules.References(graph));
    }

    [Fact]
    public void Layout_catches_wrong_names_folders_and_test_projects_without_a_source()
    {
        var graph = new ProjectGraph(
            [Project("Other.Thing"), Project("Eolent.Billing", folder: "Billing")],
            [Project("Eolent.Billing.Tests"), Project("Eolent.Ghost.Tests"), Project("Strange")]);

        var problems = Rules.Layout(graph);

        Assert.Equal(4, problems.Count);
    }

    [Theory]
    [InlineData("Eolent.Identity.Domain", "Microsoft.EntityFrameworkCore.SqlServer", null)]
    [InlineData("Eolent.Identity.Domain", "Dapper", null)]
    [InlineData("Eolent.Identity.Contracts", "FluentValidation", null)]
    [InlineData("Eolent.Identity.Application", "Microsoft.EntityFrameworkCore", null)]
    [InlineData("Eolent.Identity.Application", "Eolent.Kernel.Http", null)]
    [InlineData("Eolent.Identity.Api", "Dapper", null)]
    [InlineData("Eolent.Identity.Infrastructure", null, "Microsoft.AspNetCore.App")]
    [InlineData("Eolent.Identity.Domain", null, "Microsoft.AspNetCore.App")]
    public void A_banned_package_or_framework_is_a_violation(string project, string? package, string? framework)
    {
        var graph = Graph(Project(project, packages: package is null ? [] : [package], frameworks: framework is null ? [] : [framework]));

        Assert.Single(Rules.Packages(graph, RulesFolder));
    }

    [Theory]
    [InlineData("Eolent.Identity.Application", "FluentValidation")]
    [InlineData("Eolent.Identity.Infrastructure", "Microsoft.EntityFrameworkCore")]
    [InlineData("Eolent.Identity.Api", "Microsoft.Extensions.DependencyInjection.Abstractions")]
    [InlineData("Eolent.Identity.Infrastructure", "Eolent.Kernel.Http")]
    [InlineData("Eolent.Identity.Application", "Eolent.Kernel")]
    [InlineData("Eolent.Identity.Domain", "Microsoft.EntityFrameworkCoreExtras")]
    public void An_allowed_package_passes(string project, string package)
    {
        var graph = Graph(Project(project, packages: [package]));

        Assert.Empty(Rules.Packages(graph, RulesFolder));
    }

    [Fact]
    public void A_module_must_declare_the_modules_it_uses()
    {
        var directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            File.WriteAllText(Path.Combine(directory, "module.json"), """{ "name": "user-admin", "dependencies": [{ "name": "tenants" }] }""");
            var graph = Graph(
                Project("Eolent.UserAdmin.Api", projects: ["Eolent.Tenants.Contracts", "Eolent.Billing.Contracts"], directory: directory),
                Project("Eolent.Tenants.Contracts"),
                Project("Eolent.Billing.Contracts"));

            var problems = Rules.DeclaredDependencies(graph);

            Assert.Contains("Eolent.UserAdmin.Api: the module uses Billing but its module.json does not declare it as a dependency", problems);
            Assert.DoesNotContain(problems, p => p.Contains("uses Tenants", System.StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void A_module_without_an_Api_project_is_checked_through_its_other_layers()
    {
        var directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            File.WriteAllText(Path.Combine(directory, "module.json"), "{ \"name\": \"billing\" }");
            var graph = Graph(
                Project("Eolent.Billing.Application", projects: ["Eolent.Tenants.Contracts"], directory: directory),
                Project("Eolent.Tenants.Contracts"));

            Assert.Contains(Rules.DeclaredDependencies(graph), p => p.Contains("uses Tenants but its module.json does not declare", System.StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void A_module_without_a_manifest_is_a_violation()
    {
        var graph = Graph(Project("Eolent.Billing.Api", directory: Directory.CreateTempSubdirectory().FullName));

        Assert.Contains("no module.json", Assert.Single(Rules.DeclaredDependencies(graph)), System.StringComparison.Ordinal);
    }

    [Fact]
    public void The_type_rule_finds_a_type_that_depends_on_a_banned_namespace_and_only_that_one()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var banned = LayerRules.Load(RulesFolder, "Domain");

        var bad = TypeRules.Violations(assembly, banned, "Eolent.Architecture.Tests.Fixtures.Bad");
        var good = TypeRules.Violations(assembly, banned, "Eolent.Architecture.Tests.Fixtures.Good");

        Assert.Equal(["Eolent.Architecture.Tests.Fixtures.Bad.UsesHttp"], bad);
        Assert.Empty(good);
    }

    [Fact]
    public void The_type_rule_finds_every_way_of_depending_on_a_namespace()
    {
        var found = TypeRules.Violations(Assembly.GetExecutingAssembly(), ["System.Net.Http"], "Eolent.Architecture.Tests.Fixtures.Kinds");

        string[] expected =
        [
            "FromAsync", "FromAttributeArray", "FromAttributeByteEnum", "FromAttributeEnum", "FromAttributeGeneric", "FromAttributeTypeof", "FromBase", "FromCatch", "FromEvent", "FromField", "FromGenericArgument", "FromGenericConstraint", "FromInterface",
            "FromLambda", "FromLocalAndCall", "FromMethodParameter", "FromNested/Inner", "FromParameterAttribute", "FromStaticCall",
        ];
        Assert.Equal(expected.Select(n => "Eolent.Architecture.Tests.Fixtures.Kinds." + n), found);
    }

    [Fact]
    public void A_type_that_uses_only_primitives_depends_on_the_System_namespace()
    {
        var found = TypeRules.Violations(Assembly.GetExecutingAssembly(), ["System"], "Eolent.Architecture.Tests.Fixtures.Kinds");

        Assert.Contains("Eolent.Architecture.Tests.Fixtures.Kinds.IOnlyPrimitives", found);
    }

    [Fact]
    public void Layer_rule_files_accept_symbol_lines_but_reject_unknown_ones_and_return_only_namespaces()
    {
        var directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(directory, "Domain"));
            File.WriteAllText(Path.Combine(directory, "Domain", "BannedSymbols.txt"), "# comment\n\nN:System.Net.Http\nT:System.String\nX:what\n");

            Assert.Throws<InvalidDataException>(() => LayerRules.Load(directory, "Domain"));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
