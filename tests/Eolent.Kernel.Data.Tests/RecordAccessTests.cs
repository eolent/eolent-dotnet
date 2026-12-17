using System;
using Eolent.Billing.Domain;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Data.Tests;

/// <summary>The record access contract on the in-memory provider.</summary>
public sealed class InMemoryRecordAccessTests : Eolent.Kernel.Data.Contract.RecordAccessContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseInMemoryDatabase(database);
}

public sealed class RecordAccessModelTests
{
    // EF builds the model once per context type, so the model-check test needs a type of its own.
    private sealed class BareContext(DbContextOptions<BareContext> options, ITenantContext tenant, IModuleCatalog catalog) : EolentDbContext(options, tenant, catalog)
    {
        public DbSet<Note> Notes => Set<Note>();
    }

    private sealed class Json(string json) : IEolentModule
    {
        public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(json, "billing", options);

        public void ConfigureServices(IServiceCollection services)
        {
        }
    }

    [Fact]
    public void An_entity_that_is_owned_in_code_but_has_no_recordAccess_in_the_manifest_stops_the_model_from_building()
    {
        var services = new ServiceCollection();
        services.AddEolent(b => b.AddModule(new Json("""{ "manifestVersion": "0.2", "name": "billing", "version": "0.1.0", "entities": [{ "name": "Note" }] }""")));
        var catalog = services.BuildServiceProvider().GetRequiredService<IModuleCatalog>();
        using (var context = new BareContext(new DbContextOptionsBuilder<BareContext>().UseInMemoryDatabase("bare").Options, new AmbientTenantContext(), catalog))
        {
            var exception = Assert.Throws<ManifestException>(() => context.Model);
            Assert.Contains(exception.Problems, static p => p.Contains("declares no recordAccess", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void The_manifest_refuses_a_record_access_that_names_one_permission_twice_or_an_undeclared_one()
    {
        var manifest = """
        { "manifestVersion": "0.2", "name": "billing", "version": "0.1.0",
          "permissions": [{ "name": "Billing.Notes.ReadAll", "description": "x" }],
          "entities": [{ "name": "Note", "recordAccess": { "rule": "person", "readAll": "Billing.Notes.ReadAll", "writeAll": "Billing.Notes.WriteAll" } }] }
        """;
        var services = new ServiceCollection();

        var exception = Assert.Throws<ManifestException>(() => services.AddEolent(b => b.AddModule(new Json(manifest))));

        Assert.Contains(exception.Problems, static p => p.Contains("undeclared permission", StringComparison.Ordinal));
    }
}
