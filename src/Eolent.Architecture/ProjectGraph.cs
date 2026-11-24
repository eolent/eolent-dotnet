using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace Eolent.Architecture;

/// <summary>One project of the solution as the architecture rules see it: its references, read from the project file.</summary>
/// <param name="Name">The project name (the file name without the extension).</param>
/// <param name="Folder">The name of the folder the project file is in.</param>
/// <param name="Directory">The full path of that folder.</param>
/// <param name="ProjectReferences">The names of the referenced projects.</param>
/// <param name="PackageReferences">The ids of the referenced packages.</param>
/// <param name="FrameworkReferences">The names of the referenced frameworks.</param>
/// <param name="ResolvedPackages">Every package the project resolves to, direct and transitive, from its <c>packages.lock.json</c>; null when there is no lock file.</param>
public sealed record ProjectInfo(
    string Name,
    string Folder,
    string Directory,
    IReadOnlyList<string> ProjectReferences,
    IReadOnlyList<string> PackageReferences,
    IReadOnlyList<string> FrameworkReferences,
    IReadOnlyList<string>? ResolvedPackages = null)
{
    /// <summary>Every package the project resolves to, direct and transitive (empty when there is no lock file).</summary>
    public IReadOnlyList<string> Resolved => ResolvedPackages ?? [];
}

/// <summary>The projects of a solution, those under the source folder and those under the test folder.</summary>
public sealed class ProjectGraph
{
    /// <summary>Creates a graph from projects that were read or made up (the rules are tested on made-up ones).</summary>
    public ProjectGraph(IReadOnlyList<ProjectInfo> sources, IReadOnlyList<ProjectInfo> tests)
    {
        Sources = sources;
        Tests = tests;
    }

    /// <summary>The projects of the source folder.</summary>
    public IReadOnlyList<ProjectInfo> Sources { get; }

    /// <summary>The projects of the test folder.</summary>
    public IReadOnlyList<ProjectInfo> Tests { get; }

    /// <summary>
    /// Finds the root of the solution: the nearest folder above <paramref name="startDirectory"/> (default: the folder of the running test assembly) that holds a file named <paramref name="marker"/>,
    /// for example <c>MyApp.sln</c>.
    /// </summary>
    public static string FindRoot(string marker, string? startDirectory = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(marker);
        var start = startDirectory ?? AppContext.BaseDirectory;
        var directory = new DirectoryInfo(start);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, marker)))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException($"{marker} was not found above {start}");
    }

    /// <summary>Reads the project files below the source and test folders of <paramref name="root"/>. The options are required: the rules of another solution must not be applied by default.</summary>
    public static ProjectGraph Load(string root, ArchitectureOptions options)
    {
        ArgumentException.ThrowIfNullOrEmpty(root);
        ArgumentNullException.ThrowIfNull(options);
        var settings = options;

        // Path.Combine lets a rooted folder replace the root silently: the folders are relative to the root of the solution.
        if (Path.IsPathRooted(settings.SourceFolder) || Path.IsPathRooted(settings.TestFolder))
        {
            throw new ArgumentException("SourceFolder and TestFolder are relative to the root of the solution, not rooted paths.", nameof(options));
        }

        // A misspelled source folder or a wrong root must fail loudly: every rule passes on an empty graph. The test folder may legitimately be missing.
        var sourceFolder = Path.Combine(root, settings.SourceFolder);
        if (!System.IO.Directory.Exists(sourceFolder))
        {
            throw new DirectoryNotFoundException($"The source folder {sourceFolder} does not exist; the rules would pass on an empty graph.");
        }

        return new ProjectGraph(Read(sourceFolder), Read(Path.Combine(root, settings.TestFolder)));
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
        if (!System.IO.Directory.Exists(folder))
        {
            return projects;
        }

        foreach (var file in System.IO.Directory.GetFiles(folder, "*.csproj", SearchOption.AllDirectories))
        {
            // Only the part of the path below the folder counts, so a checkout under ~/bin does not skip every project.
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
