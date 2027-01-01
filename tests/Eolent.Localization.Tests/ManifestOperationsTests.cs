using System;
using System.IO;
using System.Linq;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Modules;
using Eolent.Localization.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Localization.Tests;

/// <summary>The manifest <c>operations</c> of the localization module are generated from its endpoint, never hand-written (decision MF1).</summary>
public sealed class ManifestOperationsTests
{
    private static string ManifestPath()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Eolent.sln")))
        {
            directory = directory.Parent;
        }

        return Path.Combine(directory?.FullName ?? throw new InvalidOperationException("Eolent.sln was not found above the test output."), "src", "Eolent.Localization", "Eolent.Localization.Api", "module.json");
    }

    [Fact]
    public void The_manifest_lists_exactly_the_operations_the_endpoints_declare()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddEolent(b => b.AddModule(new LocalizationModule()));
        using var app = builder.Build();
        app.MapEolentLocalization();
        var operations = OpenApiDocument.Operations(((IEndpointRouteBuilder)app).DataSources);

        // Run once with EOLENT_UPDATE_MANIFESTS=1 to rewrite module.json from the code.
        if (Environment.GetEnvironmentVariable("EOLENT_UPDATE_MANIFESTS") == "1")
        {
            if (ManifestOperations.Update(ManifestPath(), operations, "localization"))
            {
                // The module under test was loaded from the embedded copy, which only a build refreshes. A run that only updated must not go green by accident: build and run again to check.
                Assert.Fail("module.json was rewritten from the code. Build and run the tests again to check it.");
            }
        }

        var problems = ManifestOperations.Check(operations, app.Services.GetRequiredService<IModuleCatalog>());

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
        Assert.Equal(["localizationContentLanguagesGet", "localizationResourcesGet"], operations.Select(static o => o.OperationId).Order(StringComparer.Ordinal));
    }
}
