using System;
using System.IO;
using System.Linq;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Modules;
using Eolent.Webhooks.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Webhooks.Tests;

/// <summary>The manifest <c>operations</c> of the module are generated from its endpoints, never hand-written (decision MF1).</summary>
public sealed class ManifestOperationsTests
{
    private static string ManifestPath()
    {
        // The solution is the nearest folder above the test output that holds the module (a repository clone or an application).
        var relative = Path.Combine("src", "Eolent.Webhooks", "Eolent.Webhooks.Api", "module.json");
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, relative)))
        {
            directory = directory.Parent;
        }

        return directory is null ? throw new InvalidOperationException(relative + " was not found above the test output.") : Path.Combine(directory.FullName, relative);
    }

    // The application the endpoints are mapped on. Minimal-API parameter inference takes a service that is not registered here for the request body, and the check then fails with a binding error:
    // register in Services what your handlers ask for (a stub is enough, nothing is called), for example services.AddSingleton<IAuditTrail>(...).
    private static void Services(IServiceCollection services) => services.AddEolentListQueries();

    [Fact]
    public void The_manifest_lists_exactly_the_operations_the_endpoints_declare()
    {
        // Run once with EOLENT_UPDATE_MANIFESTS=1 to rewrite module.json from the code. The operations are read from the endpoints of an application without the module loaded: the embedded
        // module.json may not load at all (an operation that names a permission you removed), and the rewrite is what repairs it.
        if (Environment.GetEnvironmentVariable("EOLENT_UPDATE_MANIFESTS") == "1")
        {
            var bare = WebApplication.CreateBuilder();
            bare.Services.AddEolent(static _ => { });
            new WebhooksModule().ConfigureServices(bare.Services);
            Services(bare.Services);
            using var unloaded = bare.Build();
            unloaded.MapEolentWebhooks();
            if (ManifestOperations.Update(ManifestPath(), OpenApiDocument.Operations(((IEndpointRouteBuilder)unloaded).DataSources), "webhooks"))
            {
                // The module under test is loaded from the embedded copy, which only a build refreshes. A run that only updated must not go green by accident: build and run again to check.
                Assert.Fail("module.json was rewritten from the code. Build and run the tests again to check it.");
            }
        }

        var builder = WebApplication.CreateBuilder();
        builder.Services.AddEolent(b => b.AddModule(new WebhooksModule()));
        Services(builder.Services);
        using var app = builder.Build();
        app.MapEolentWebhooks();
        // An application that maps the access endpoint of the module in its host (app.MapEolentAccess("webhooks")) maps it here too: it is an operation of the manifest, and the check below reports
        // it as extra when this test does not know it.
        var operations = OpenApiDocument.Operations(((IEndpointRouteBuilder)app).DataSources);

        var problems = ManifestOperations.Check(operations, app.Services.GetRequiredService<IModuleCatalog>());
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));

        // The operations of the hub example manifest (spec/events.md section 9), pinned by name.
        var ids = operations.Select(static o => o.OperationId).ToHashSet(StringComparer.Ordinal);
        var pinned = new[]
        {
            "webhooksSubscriptionsList", "webhooksSubscriptionsCreate", "webhooksSubscriptionsGet", "webhooksSubscriptionsUpdate", "webhooksSubscriptionsDelete", "webhooksSubscriptionsRotateSecret",
            "webhooksDeliveriesList", "webhooksDeliveriesResend",
            "webhooksHostSubscriptionsList", "webhooksHostSubscriptionsCreate", "webhooksHostSubscriptionsDelete", "webhooksHostSubscriptionsRotateSecret",
            "webhooksHostDeliveriesList", "webhooksHostDeliveriesResend",
        };
        Assert.Equal(pinned.Order(StringComparer.Ordinal), ids.Order(StringComparer.Ordinal));
    }
}
