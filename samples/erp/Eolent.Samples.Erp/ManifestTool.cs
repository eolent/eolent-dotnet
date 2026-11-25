using System;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Modules;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Samples.Erp;

/// <summary>Checks that the manifests of the modules list exactly the operations their endpoints declare; the manifests are generated in the module projects (<c>EOLENT_UPDATE_MANIFESTS=1</c> in their tests), not here.</summary>
internal static class ManifestTool
{
    public static int Run(string mode, WebApplication app)
    {
        if (mode != "check")
        {
            Console.Error.WriteLine("Only --manifests=check is supported here: the module manifests are generated in their own projects.");
            return 2;
        }

        var operations = OpenApiDocument.Operations(((IEndpointRouteBuilder)app).DataSources);
        var problems = ManifestOperations.Check(operations, app.Services.GetRequiredService<IModuleCatalog>());
        foreach (var problem in problems)
        {
            Console.Error.WriteLine(problem);
        }

        Console.WriteLine(problems.Count == 0 ? "The manifest operations match the code." : $"{problems.Count} problem(s).");
        return problems.Count == 0 ? 0 : 1;
    }
}
