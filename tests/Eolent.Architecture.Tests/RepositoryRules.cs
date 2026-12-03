using System;
using System.Collections.Generic;
using System.Linq;
namespace Eolent.Architecture.Tests;

/// <summary>The rules that hold only for the Eolent repository itself, on top of the ones the Eolent.Architecture package gives every solution.</summary>
internal static class RepositoryRules
{
    /// <summary>
    /// The test token issuer (<c>Eolent.Kernel.Testing</c>) accepts tokens that it signs with a key it generates and switches off HTTPS metadata: it exists for tests, samples and conformance runs and must never
    /// reach a production package. No source project (the kernel, a module layer or a module package) may reference it; the tests and the samples may.
    /// </summary>
    public static IReadOnlyList<string> TestingProjectScope(ProjectGraph graph)
    {
        const string Testing = "Eolent.Kernel.Testing";
        return [.. graph.Sources
            .Where(p => p.Name != Testing && p.ProjectReferences.Contains(Testing))
            .Select(p => $"{p.Name} references {Testing}: the test token issuer is for tests, samples and conformance runs, never for a package that is published")];
    }

    /// <summary>
    /// The packages of the optional SQL Server package (ADR 0005, rule 2: two Microsoft-licensed binaries are accepted there and nowhere
    /// else) must not reach any other source project: no other project references the SQL Server project, and none references the SQL Server
    /// driver packages itself. The one exception is the SQL Server test package, which references the SQL Server project (ADR 0005, extended by ADR 0013).
    /// </summary>
    public static IReadOnlyList<string> OptionalPackageScope(ProjectGraph graph)
    {
        const string SqlServerProject = "Eolent.Kernel.Data.SqlServer";
        string[] sqlServerPackages = ["Microsoft.EntityFrameworkCore.SqlServer", "Microsoft.Data.SqlClient", "Microsoft.Data.SqlClient.SNI.runtime", "Microsoft.Identity.Client.NativeInterop"];
        var problems = new List<string>();
        // The licence exception covers the whole solution, so test projects are held to it too, except the ones that must reach the driver:
        // the SQL Server tests, and the architecture tests, which reference every source project.
        string[] allowedTestProjects = ["Eolent.Kernel.Data.SqlServer.Tests", "Eolent.Architecture.Tests"];
        // The SQL Server test package (Eolent.Kernel.Testing.Data.SqlServer) may reference the SQL Server project, and so resolve its driver: ADR 0005 extends the
        // exception to it (hub ADR 0013), because it brings the binaries only through that optional package. It must still not reference a driver package itself.
        const string SqlServerTestPackage = "Eolent.Kernel.Testing.Data.SqlServer";
        foreach (var project in graph.Sources.Where(static p => p.Name != SqlServerProject).Concat(graph.Tests.Where(p => !allowedTestProjects.Contains(p.Name))))
        {
            if (project.ProjectReferences.Contains(SqlServerProject) && project.Name != SqlServerTestPackage)
            {
                problems.Add($"{project.Name} references {SqlServerProject}: the SQL Server package is optional, and only an application opts into it (ADR 0005, rule 2)");
            }

            // The lock file lists the packages a project resolves to, transitive ones too, so a driver package that arrives through another package is found as well.
            // The test package resolves the driver, and only through the SQL Server project. That holds while it references that project and
            // the container package and nothing else, so anything more is refused: a second path to the driver could not be told apart.
            if (project.Name == SqlServerTestPackage)
            {
                foreach (var other in project.ProjectReferences.Where(static r => r != SqlServerProject))
                {
                    problems.Add($"{project.Name} references {other}: the SQL Server test package references only {SqlServerProject}, so the driver reaches it by that path alone (ADR 0005, extended by ADR 0013)");
                }

                foreach (var other in project.PackageReferences.Where(static r => r != "Testcontainers.MsSql"))
                {
                    problems.Add($"{project.Name} references the package {other}: the SQL Server test package references only Testcontainers.MsSql, so the driver reaches it through {SqlServerProject} alone (ADR 0005, extended by ADR 0013)");
                }
            }

            var packages = project.Name == SqlServerTestPackage ? project.PackageReferences : project.PackageReferences.Concat(project.Resolved);
            foreach (var package in packages.Intersect(sqlServerPackages, StringComparer.Ordinal))
            {
                problems.Add($"{project.Name} references the package {package}, which is accepted only inside {SqlServerProject} (ADR 0005, rule 2)");
            }
        }

        return problems;
    }
}
