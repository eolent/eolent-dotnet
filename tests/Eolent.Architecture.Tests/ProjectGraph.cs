using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace Eolent.Architecture.Tests;

/// <summary>One project of the repository as the architecture rules see it: its references, read from the project file.</summary>
internal sealed record ProjectInfo(
    string Name,
    string Folder,
    string Directory,
    IReadOnlyList<string> ProjectReferences,
    IReadOnlyList<string> PackageReferences,
    IReadOnlyList<string> FrameworkReferences,
    IReadOnlyList<string>? ResolvedPackages = null)
{
    /// <summary>Every package the project resolves to, direct and transitive, from its packages.lock.json (empty when there is no lock file).</summary>
    public IReadOnlyList<string> Resolved => ResolvedPackages ?? [];
}

/// <summary>The projects under <c>src</c> and <c>tests</c>.</summary>
internal sealed class ProjectGraph
{
    public ProjectGraph(IReadOnlyList<ProjectInfo> sources, IReadOnlyList<ProjectInfo> tests)
    {
        Sources = sources;
        Tests = tests;
    }

    public IReadOnlyList<ProjectInfo> Sources { get; }

    public IReadOnlyList<ProjectInfo> Tests { get; }

    public static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Eolent.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Eolent.sln was not found above " + AppContext.BaseDirectory);
    }

    public static ProjectGraph Load(string root)
    {
        return new ProjectGraph(Read(Path.Combine(root, "src")), Read(Path.Combine(root, "tests")));
    }

    private static string[] ReadResolved(string lockFile)
    {
        if (!File.Exists(lockFile))
        {
            return [];
        }

        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(lockFile));
        return [.. document.RootElement.GetProperty("dependencies").EnumerateObject()
            .SelectMany(static framework => framework.Value.EnumerateObject().Select(static package => package.Name))
            .Distinct(StringComparer.Ordinal)];
    }

    private static List<ProjectInfo> Read(string folder)
    {
        var projects = new List<ProjectInfo>();
        foreach (var file in System.IO.Directory.GetFiles(folder, "*.csproj", SearchOption.AllDirectories))
        {
            // Only the part of the path below src or tests counts, so a checkout under ~/bin does not skip every project.
            if (Path.GetRelativePath(folder, file).Split(Path.DirectorySeparatorChar).Any(static part => part is "bin" or "obj"))
            {
                continue;
            }

            var document = XDocument.Load(file);
            string[] Values(string element, string attribute) => [.. document.Descendants(element).Select(e => (string?)e.Attribute(attribute)).Where(static v => v is not null).Select(static v => v!)];

            projects.Add(new ProjectInfo(
                Path.GetFileNameWithoutExtension(file),
                Path.GetFileName(Path.GetDirectoryName(file))!,
                Path.GetDirectoryName(file)!,
                [.. Values("ProjectReference", "Include").Select(static path => Path.GetFileNameWithoutExtension(path.Replace('\\', '/')))],
                Values("PackageReference", "Include"),
                Values("FrameworkReference", "Include"),
                ReadResolved(Path.Combine(Path.GetDirectoryName(file)!, "packages.lock.json"))));
        }

        return projects;
    }
}
