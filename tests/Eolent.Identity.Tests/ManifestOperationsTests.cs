using System;
using System.IO;
using System.Linq;
using Eolent.Audit.Api;
using Eolent.Identity.Api;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Modules;
using Eolent.Tenants.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Identity.Tests;

/// <summary>The manifest <c>operations</c> of the module are generated from its endpoints, never hand-written (decision MF1).</summary>
public sealed class ManifestOperationsTests
{
    private static string ManifestPath()
    {
        // The solution is the nearest folder above the test output that holds the module (a repository clone or an application).
        var relative = Path.Combine("src", "Eolent.Identity", "Eolent.Identity.Api", "module.json");
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, relative)))
        {
            directory = directory.Parent;
        }

        return directory is null ? throw new InvalidOperationException(relative + " was not found above the test output.") : Path.Combine(directory.FullName, relative);
    }

    [Fact]
    public void The_manifest_lists_exactly_the_operations_the_endpoints_declare()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddEolent(b => b.AddModule(new TenantsModule()).AddModule(new AuditModule()).AddModule(new IdentityModule()));
        builder.Services.AddEolentListQueries();
        using var app = builder.Build();
        app.MapEolentAudit();
        app.MapEolentTenants();
        app.MapEolentIdentity();
        var operations = OpenApiDocument.Operations(((IEndpointRouteBuilder)app).DataSources);

        // Run once with EOLENT_UPDATE_MANIFESTS=1 to rewrite module.json from the code.
        if (Environment.GetEnvironmentVariable("EOLENT_UPDATE_MANIFESTS") == "1")
        {
            if (ManifestOperations.Update(ManifestPath(), operations, "identity"))
            {
                // The module under test was loaded from the embedded copy, which only a build refreshes. A run that only updated must not go green by accident: build and run again to check.
                Assert.Fail("module.json was rewritten from the code. Build and run the tests again to check it.");
            }
        }

        var problems = ManifestOperations.Check(operations, app.Services.GetRequiredService<IModuleCatalog>());
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));

        // The operations of the first entity are pinned by name, so that renaming or removing one is a decision made in this test; an entity added later (`eolent entity add`) declares more, which is why
        // the list is not compared for equality (the check above already compares the manifest with the declarations).
        var ids = operations.Select(static o => o.OperationId).ToHashSet(StringComparer.Ordinal);
        var pinned = new[] { "identityUsersList", "identityUsersInvite", "identityUsersGet", "identityUsersUpdate", "identityUsersDisable", "identityUsersEnable", "identityUsersRolesAssign", "identityUsersRolesUnassign", "identityRolesList", "identityRolesCreate", "identityRolesGet", "identityRolesUpdate", "identityRolesDelete", "identityRolesGrantsAdd", "identityRolesGrantsRemove", "identityPermissionsList", "identityHostOperatorsList", "identityHostOperatorsCreate", "identityHostOperatorsDisable", "identityHostOperatorsEnable", "identityHostOperatorsRolesAssign", "identityHostOperatorsRolesUnassign", "identityHostRolesList", "identityHostRolesCreate", "identityHostRolesDelete", "identityHostRolesGrantsAdd", "identityHostRolesGrantsRemove", "identityTenantAdministratorsInvite" };
        foreach (var id in pinned)
        {
            Assert.Contains(id, ids);
        }
    }
}
