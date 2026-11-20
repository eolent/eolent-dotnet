using System;
using System.IO;

namespace Eolent.Kernel.Tests;

/// <summary>
/// Guards the predictable layout of ADR 0004 until the architecture tests of D3 exist:
/// every project under src is named Eolent.* and lives in a folder of the same name.
/// </summary>
public sealed class RepositoryLayoutTests
{
    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Eolent.sln")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return directory.FullName;
    }

    [Fact]
    public void Every_source_project_is_named_after_its_folder_and_starts_with_Eolent()
    {
        var src = Path.Combine(RepositoryRoot(), "src");
        var projects = Directory.GetFiles(src, "*.csproj", SearchOption.AllDirectories);

        Assert.NotEmpty(projects);
        foreach (var project in projects)
        {
            var name = Path.GetFileNameWithoutExtension(project);
            var folder = Path.GetFileName(Path.GetDirectoryName(project));
            Assert.StartsWith("Eolent.", name, StringComparison.Ordinal);
            Assert.Equal(name, folder);
        }
    }

    [Fact]
    public void Every_test_project_has_a_source_project_of_the_same_name_without_the_Tests_suffix()
    {
        var root = RepositoryRoot();
        var tests = Directory.GetFiles(Path.Combine(root, "tests"), "*.Tests.csproj", SearchOption.AllDirectories);

        Assert.NotEmpty(tests);
        foreach (var test in tests)
        {
            var source = Path.GetFileNameWithoutExtension(test).Replace(".Tests", string.Empty, StringComparison.Ordinal);
            Assert.True(
                Directory.GetFiles(Path.Combine(root, "src"), source + ".csproj", SearchOption.AllDirectories).Length == 1,
                $"{test} has no matching source project {source}");
        }
    }
}
