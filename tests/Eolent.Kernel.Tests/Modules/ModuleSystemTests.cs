using System;
using System.Collections.Generic;
using System.Linq;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Tests.Modules;

public sealed class ModuleSystemTests
{
    private sealed class FakeModule(string json, Action<IServiceCollection>? configure = null, List<string>? log = null) : IEolentModule, IProvidesResources
    {
        public IReadOnlyDictionary<string, Eolent.Kernel.Localization.ResourceFile> LoadResources(ModuleManifest manifest, ICollection<string> problems)
            => new JsonModule(json).LoadResources(manifest, problems);

        public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(json, "fake", options);

        public void ConfigureServices(IServiceCollection services)
        {
            log?.Add(ManifestLoader.Load(json, "fake", new ManifestOptions()).Name);
            configure?.Invoke(services);
        }
    }

    private static FakeModule Module(string name, string version = "0.1.0", string? dependencies = null, List<string>? log = null)
        => new(Samples.Minimal(name, version, dependencies), log: log);

    private static ServiceCollection Compose(params IEolentModule[] modules)
    {
        var services = new ServiceCollection();
        services.AddEolent(builder =>
        {
            foreach (var module in modules)
            {
                builder.AddModule(module);
            }
        });
        return services;
    }

    [Fact]
    public void Services_are_configured_after_the_modules_they_depend_on_whatever_the_order_added()
    {
        var log = new List<string>();

        var services = Compose(
            Module("billing", dependencies: """[{ "name": "identity" }]""", log: log),
            Module("identity", dependencies: """[{ "name": "tenants" }]""", log: log),
            Module("tenants", log: log));

        Assert.Equal(["tenants", "identity", "billing"], log);
        var catalog = services.BuildServiceProvider().GetRequiredService<IModuleCatalog>();
        Assert.Equal(["tenants", "identity", "billing"], catalog.Manifests.Select(m => m.Name));
        Assert.Equal("identity", catalog.Find("identity")!.Name);
        Assert.Null(catalog.Find("nothing"));
    }

    [Fact]
    public void A_missing_optional_dependency_is_not_an_error_and_waits_for_nothing()
    {
        var log = new List<string>();

        var services = Compose(Module("identity", dependencies: """[{ "name": "tenants", "optional": true }]""", log: log), Module("audit", log: log));

        Assert.Equal(["identity", "audit"], log);
        var catalog = services.BuildServiceProvider().GetRequiredService<IModuleCatalog>();
        Assert.True(catalog.Find("identity")!.Dependencies.Single().Optional);
    }

    [Fact]
    public void An_installed_optional_dependency_is_ordered_first_and_its_range_holds()
    {
        var log = new List<string>();

        Compose(
            Module("identity", dependencies: """[{ "name": "tenants", "versionRange": ">=0.1.0 <1.0.0", "optional": true }]""", log: log),
            Module("tenants", log: log));
        var exception = Assert.Throws<ManifestException>(() => Compose(
            Module("identity", dependencies: """[{ "name": "tenants", "versionRange": ">=2.0.0", "optional": true }]"""),
            Module("tenants")));

        Assert.Equal(["tenants", "identity"], log);
        Assert.Contains(exception.Problems, p => p.Contains("needs \"tenants\" >=2.0.0, but version 0.1.0 is installed", StringComparison.Ordinal));
    }

    [Fact]
    public void A_cycle_through_an_optional_dependency_is_still_a_cycle()
    {
        var exception = Assert.Throws<ManifestException>(() => Compose(
            Module("identity", dependencies: """[{ "name": "tenants", "optional": true }]"""),
            Module("tenants", dependencies: """[{ "name": "identity" }]""")));

        Assert.Contains(exception.Problems, p => p.Contains("cycle", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Independent_modules_keep_the_order_they_were_added_in()
    {
        var log = new List<string>();

        Compose(Module("zeta", log: log), Module("alpha", log: log), Module("mid", log: log));

        Assert.Equal(["zeta", "alpha", "mid"], log);
    }

    [Fact]
    public void A_module_can_register_services_that_resolve()
    {
        var services = new ServiceCollection();

        services.AddEolent(builder => builder.AddModule(new FakeModule(Samples.Minimal("tenants"), s => s.AddSingleton("hello"))));

        Assert.Equal("hello", services.BuildServiceProvider().GetRequiredService<string>());
    }

    [Fact]
    public void Nothing_is_registered_when_the_module_set_is_invalid()
    {
        var registered = false;
        var services = new ServiceCollection();
        var good = new FakeModule(Samples.Minimal("tenants"), _ => registered = true);

        Assert.Throws<ManifestException>(() => services.AddEolent(builder => builder.AddModule(good).AddModule(Module("identity", dependencies: """[{ "name": "missing" }]"""))));

        Assert.False(registered);
        Assert.Empty(services);
    }

    [Fact]
    public void Problems_of_all_modules_are_listed_together()
    {
        var exception = Assert.Throws<ManifestException>(() => Compose(
            Module("identity", dependencies: """[{ "name": "missing" }]"""),
            Module("billing", dependencies: """[{ "name": "tenants", "versionRange": ">=2.0.0" }]"""),
            Module("tenants")));

        Assert.Equal(2, exception.Problems.Count);
        Assert.Contains(exception.Problems, p => p.Contains("depends on \"missing\", which is not part of the application", StringComparison.Ordinal));
        Assert.Contains(exception.Problems, p => p.Contains("needs \"tenants\" >=2.0.0, but version 0.1.0 is installed", StringComparison.Ordinal));
    }

    [Fact]
    public void A_module_that_fails_to_load_does_not_cause_dependency_errors_for_its_dependants()
    {
        var exception = Assert.Throws<ManifestException>(() => Compose(
            new FakeModule("{ nope"),
            Module("identity", dependencies: "[{ \"name\": \"tenants\" }]")));

        Assert.Single(exception.Problems);
        Assert.DoesNotContain("not part of the application", exception.Problems[0], StringComparison.Ordinal);
    }

    [Fact]
    public void The_pre_release_hint_is_given_only_when_the_range_has_no_pre_release_bound()
    {
        var plain = Assert.Throws<ManifestException>(() => Compose(
            Module("identity", dependencies: "[{ \"name\": \"tenants\", \"versionRange\": \">=0.1.0 <1.0.0\" }]"),
            Module("tenants", version: "0.1.0-alpha.0")));
        var bounded = Assert.Throws<ManifestException>(() => Compose(
            Module("identity", dependencies: "[{ \"name\": \"tenants\", \"versionRange\": \">=0.2.0-alpha.0 <1.0.0\" }]"),
            Module("tenants", version: "0.1.0-alpha.0")));

        Assert.Contains("pre-release", plain.Problems[0], StringComparison.Ordinal);
        Assert.DoesNotContain("pre-release", bounded.Problems[0], StringComparison.Ordinal);
    }

    [Fact]
    public void A_dependency_range_that_is_not_a_range_is_reported()
    {
        var exception = Assert.Throws<ManifestException>(() => Compose(
            Module("identity", dependencies: """[{ "name": "tenants", "versionRange": "^0.1" }]"""),
            Module("tenants")));

        Assert.Contains("not a version range", Assert.Single(exception.Problems), StringComparison.Ordinal);
    }

    [Fact]
    public void A_cycle_is_reported_with_the_modules_in_it()
    {
        var exception = Assert.Throws<ManifestException>(() => Compose(
            Module("alpha", dependencies: """[{ "name": "beta" }]"""),
            Module("beta", dependencies: """[{ "name": "alpha" }]"""),
            Module("free")));

        var problem = Assert.Single(exception.Problems);
        Assert.Contains("\"alpha\"", problem, StringComparison.Ordinal);
        Assert.Contains("\"beta\"", problem, StringComparison.Ordinal);
        Assert.DoesNotContain("\"free\"", problem, StringComparison.Ordinal);
    }

    private sealed class ThrowingModule : IEolentModule
    {
        public ModuleManifest LoadManifest(ManifestOptions options) => throw new System.IO.IOException("disk gone");

        public void ConfigureServices(IServiceCollection services)
        {
        }
    }

    [Fact]
    public void Any_load_failure_of_a_module_is_listed_with_the_other_problems()
    {
        var exception = Assert.Throws<ManifestException>(() => Compose(new ThrowingModule(), new FakeModule("{ nope")));

        Assert.Equal(2, exception.Problems.Count);
        Assert.Contains(exception.Problems, p => p.Contains("ThrowingModule", StringComparison.Ordinal) && p.Contains("disk gone", StringComparison.Ordinal));
    }

    [Fact]
    public void A_cycle_is_listed_together_with_other_set_problems()
    {
        var exception = Assert.Throws<ManifestException>(() => Compose(
            Module("alpha", dependencies: "[{ \"name\": \"beta\" }]"),
            Module("beta", dependencies: "[{ \"name\": \"alpha\" }, { \"name\": \"missing\" }]")));

        Assert.Equal(2, exception.Problems.Count);
        Assert.Contains(exception.Problems, p => p.Contains("cycle", StringComparison.Ordinal));
        Assert.Contains(exception.Problems, p => p.Contains("\"missing\"", StringComparison.Ordinal));
    }

    [Fact]
    public void A_module_cannot_depend_on_itself_or_be_added_twice()
    {
        var self = Assert.Throws<ManifestException>(() => Compose(Module("alpha", dependencies: """[{ "name": "alpha" }]""")));
        var twice = Assert.Throws<ManifestException>(() => Compose(Module("alpha"), Module("alpha")));

        Assert.Contains("depends on itself", Assert.Single(self.Problems), StringComparison.Ordinal);
        Assert.Contains("added more than once", Assert.Single(twice.Problems), StringComparison.Ordinal);
    }

    [Fact]
    public void Two_modules_cannot_declare_the_same_method_and_path()
    {
        // The Identity people lookup and the Parties people resource once both mapped GET /api/v1/people; the host failed to start.
        static string WithOperation(string name, string operationId) => Samples.Minimal(name).Replace(
            "\"version\"",
            $$"""
            "operations": [{ "operationId": "{{operationId}}", "method": "GET", "path": "/api/v1/people", "description": "People.", "tenancy": "tenantScoped" }], "version"
            """,
            StringComparison.Ordinal);

        var exception = Assert.Throws<ManifestException>(() => Compose(
            new FakeModule(WithOperation("identity", "identityPeopleList")),
            new FakeModule(WithOperation("parties", "partiesPeopleList"))));

        Assert.Equal("method and path \"GET /api/v1/people\" is declared by both \"identity\" and \"parties\"", Assert.Single(exception.Problems));
    }

    [Fact]
    public void Two_modules_cannot_declare_the_same_name()
    {
        // Module "a" may declare names that start with "A." and module "a.b" names that start with "A.B.", so "A.B.Read" fits both prefixes.
        var a = Samples.Minimal("a").Replace("\"version\"", "\"permissions\": [{ \"name\": \"A.B.Read\" }], \"version\"", StringComparison.Ordinal);
        var ab = Samples.Minimal("a.b").Replace("\"version\"", "\"permissions\": [{ \"name\": \"A.B.Read\" }], \"version\"", StringComparison.Ordinal);

        var exception = Assert.Throws<ManifestException>(() => Compose(new FakeModule(a), new FakeModule(ab)));

        Assert.Equal("permission \"A.B.Read\" is declared by both \"a\" and \"a.b\"", Assert.Single(exception.Problems));
    }

    [Fact]
    public void Calling_AddEolent_twice_is_an_error()
    {
        var services = new ServiceCollection();
        services.AddEolent(builder => builder.AddModule(Module("tenants")));

        Assert.Throws<InvalidOperationException>(() => services.AddEolent(builder => builder.AddModule(Module("identity"))));
    }

    [Fact]
    public void The_options_reach_every_module()
    {
        var withReads = Samples.Changed("identity", m => m["entities"]!.AsArray()[0]!.AsObject()["auditReads"] = true);
        var services = new ServiceCollection();

        Assert.Throws<ManifestException>(() => services.AddEolent(builder =>
        {
            builder.Events.SchemaBaseUri = new Uri("https://schemas.example.com/");
            builder.AddModule(Module("tenants")).AddModule(new FakeModule(withReads));
        }));
        var supported = new ServiceCollection();
        supported.AddEolent(builder =>
        {
            builder.Options = new ManifestOptions { SupportsAuditReads = true };
            builder.Events.SchemaBaseUri = new Uri("https://schemas.example.com/");
            builder.AddModule(Module("tenants")).AddModule(new FakeModule(withReads));
        });
        Assert.Equal(2, supported.BuildServiceProvider().GetRequiredService<IModuleCatalog>().Manifests.Count);
    }

    [Fact]
    public void A_module_with_no_embedded_manifest_says_how_to_fix_it()
    {
        var exception = Assert.Throws<ManifestException>(() => ManifestLoader.LoadFromAssembly(typeof(object).Assembly));

        Assert.Contains("EmbeddedResource", Assert.Single(exception.Problems), StringComparison.Ordinal);
    }

    [Fact]
    public void EolentModule_loads_module_json_from_its_own_assembly()
    {
        var module = new SampleModule();

        var manifest = module.LoadManifest(new ManifestOptions());

        Assert.Equal("sample", manifest.Name);
    }

    private sealed class SampleModule : EolentModule
    {
        public override void ConfigureServices(IServiceCollection services)
        {
        }
    }
}
