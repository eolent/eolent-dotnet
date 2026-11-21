using System;
using System.IO;
using System.Linq;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Modules;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Samples.Minimal;

/// <summary>The sample's way of keeping the manifest operations generated from the code: <c>check</c> for CI, <c>update</c> after changing an endpoint.</summary>
internal static class ManifestTool
{
    public static int Run(string mode, WebApplication app)
    {
        var operations = OpenApiDocument.Operations(((IEndpointRouteBuilder)app).DataSources);
        if (mode == "update")
        {
            var directory = ModulesDirectory();
            foreach (var module in operations.Select(static o => o.Module).Distinct(StringComparer.Ordinal))
            {
                var path = Path.Combine(directory, module + ".module.json");
                if (File.Exists(path))
                {
                    Console.WriteLine($"{path}: {(ManifestOperations.Update(path, operations, module) ? "rewritten" : "unchanged")}");
                }
            }

            return 0;
        }

        var problems = ManifestOperations.Check(operations, app.Services.GetRequiredService<IModuleCatalog>());
        foreach (var problem in problems)
        {
            Console.Error.WriteLine(problem);
        }

        Console.WriteLine(problems.Count == 0 ? "The manifest operations match the code." : $"{problems.Count} problem(s).");
        return problems.Count == 0 ? 0 : 1;
    }

    // The folder of the embedded manifests in the source tree: found from the repository root, so the tool works from any working directory.
    private static string ModulesDirectory()
    {
        var directory = new DirectoryInfo(Directory.GetCurrentDirectory());
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Eolent.sln")))
        {
            directory = directory.Parent;
        }

        return Path.Combine(directory?.FullName ?? throw new InvalidOperationException("Run it inside the eolent-dotnet checkout."), "samples", "minimal", "Eolent.Samples.Minimal", "modules");
    }
}
