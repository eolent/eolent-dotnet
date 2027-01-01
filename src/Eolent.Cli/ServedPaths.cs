using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Eolent.Cli;

/// <summary>
/// The paths that the modules of an application already serve, read from their manifests and from nothing that runs: the <c>module.json</c> files under <c>src</c>, and, from the host's restored
/// <c>obj/project.assets.json</c>, those of the projects it references and those embedded in the assemblies of the packages that depend on Eolent (an installed add-on carries its manifest as a resource).
/// </summary>
internal static class ServedPaths
{
    private const string Manifest = "module.json";

    /// <summary>
    /// Why the new list and records of <paramref name="segment"/> cannot be served, or null: another module serves <c>/api/v1/{segment}</c> or <c>/api/v1/{segment}/{id}</c>, or a manifest or the
    /// restore output cannot be read, so that it is not known.
    /// </summary>
    /// <param name="root">The application's folder.</param>
    /// <param name="host">The host project, or null when there is none.</param>
    /// <param name="ownFolder">The folder of the module that gets the entity.</param>
    /// <param name="segment">The segment of the new list.</param>
    public static string? Problem(string root, string? host, string ownFolder, string segment)
    {
        var own = Path.GetFullPath(ownFolder) + Path.DirectorySeparatorChar;
        List<(string Text, string Source)> manifests;
        try
        {
            manifests = [.. FromSources(root, own)];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"the manifests of the modules cannot be read ({e.Message}), so it is not known whether /api/v1/{segment} is free; nothing was written";
        }

        try
        {
            manifests.AddRange(FromHost(host, own));
        }
        catch (InvalidDataException e)
        {
            return $"an installed package cannot be read ({e.Message}), so it is not known whether /api/v1/{segment} is free: remove the package's folder from the packages folder, delete the folder obj "
                + $"of the host {Path.GetFileName(host)} and run the command again; nothing was written";
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            return $"what the restore of the host wrote cannot be read ({e.Message}), so it is not known whether /api/v1/{segment} is free: delete the folder obj of the host {Path.GetFileName(host)} "
                + "and run the command again; nothing was written";
        }

        // Nothing else refuses a second entity of one module with the plural of the first: the manifest keeps one permission for both, and its operations are written by the build. The endpoints say it.
        // (This is asked only for an entity whose own endpoints are not there.)
        try
        {
            var endpoints = Directory.Exists(ownFolder) ? Directory.EnumerateFiles(ownFolder, "*Endpoints.cs", SearchOption.AllDirectories).Order(StringComparer.Ordinal) : Enumerable.Empty<string>();
            foreach (var file in endpoints)
            {
                if (Maps(File.ReadAllText(file), segment))
                {
                    return $"/api/v1/{segment} is already served by this module ({Path.GetFileName(file)}), and two entities cannot serve one path. Give the entity another plural "
                        + $"(--plural {Suggestion(segment)}); nothing was written";
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"the endpoints of the module cannot be read ({e.Message}), so it is not known whether /api/v1/{segment} is free; nothing was written";
        }

        foreach (var (text, source) in manifests)
        {
            string module;
            List<string> paths;
            try
            {
                (module, paths) = Read(text);
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException)
            {
                return $"the manifest ({source}) cannot be read ({e.Message}), so it is not known whether /api/v1/{segment} is free; nothing was written";
            }

            if (paths.FirstOrDefault(p => IsOf(p, segment)) is { } taken)
            {
                return $"{taken} is already served by the module {module} ({source}), and two modules cannot serve one path. Give the entity another name or plural, so that its path differs "
                    + $"(--plural {Suggestion(segment)}, or a longer name of the entity); nothing was written";
            }
        }

        return null;
    }

    // Whether these endpoints map the list or a record of the segment (an action below a record is not one).
    private static bool Maps(string endpoints, string segment)
        => Regex.IsMatch(endpoints, "Map(?:Get|Post|Patch|Put|Delete)\\(\\s*\"/api/v1/" + Regex.Escape(segment) + "(?:/\\{[^}\"/]+\\})?\"", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    // A word to start from: units -> MyUnits.
    private static string Suggestion(string segment)
        => "My" + string.Concat(segment.Split('-', StringSplitOptions.RemoveEmptyEntries).Select(static w => char.ToUpperInvariant(w[0]) + w[1..]));

    private static bool IsOf(string path, string segment)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts is ["api", "v1", var first, ..] && string.Equals(first, segment, StringComparison.OrdinalIgnoreCase) && (parts.Length == 3 || (parts.Length == 4 && parts[3].StartsWith('{')));
    }

    private static (string Module, List<string> Paths) Read(string text)
    {
        using var document = JsonDocument.Parse(text);
        var json = document.RootElement;
        var module = json.TryGetProperty("name", out var name) ? name.GetString() ?? "?" : "?";
        var paths = json.TryGetProperty("operations", out var operations) && operations.ValueKind == JsonValueKind.Array
            ? operations.EnumerateArray().Select(static o => o.TryGetProperty("path", out var p) ? p.GetString() ?? string.Empty : string.Empty).ToList()
            : [];
        return (module, paths);
    }

    private static IEnumerable<(string Text, string Source)> FromSources(string root, string own)
    {
        var sources = Path.Combine(root, "src");
        if (!Directory.Exists(sources))
        {
            yield break;
        }

        foreach (var file in Directory.EnumerateFiles(sources, Manifest, SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (!relative.Contains("/bin/", StringComparison.Ordinal) && !relative.Contains("/obj/", StringComparison.Ordinal) && !Path.GetFullPath(file).StartsWith(own, StringComparison.Ordinal))
            {
                yield return (File.ReadAllText(file), relative);
            }
        }
    }

    private static List<(string Text, string Source)> FromHost(string? host, string own)
    {
        var found = new List<(string Text, string Source)>();
        if (host is null)
        {
            return found;
        }

        var folder = Path.GetDirectoryName(host)!;
        var assets = Path.Combine(folder, "obj", "project.assets.json");
        if (!File.Exists(assets))
        {
            return found;
        }

        using var document = JsonDocument.Parse(File.ReadAllText(assets));
        var json = document.RootElement;
        if (!json.TryGetProperty("libraries", out var libraries) || !json.TryGetProperty("targets", out var targets))
        {
            return found;
        }

        var packages = json.TryGetProperty("packageFolders", out var folders) ? folders.EnumerateObject().Select(static f => f.Name).ToList() : [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var library in targets.EnumerateObject().SelectMany(static t => t.Value.EnumerateObject()))
        {
            if (!seen.Add(library.Name) || !libraries.TryGetProperty(library.Name, out var entry) || !entry.TryGetProperty("type", out var type))
            {
                continue;
            }

            if (type.GetString() == "project")
            {
                // A module of another folder that the host references (a checkout beside the application).
                if (entry.TryGetProperty("msbuildProject", out var project))
                {
                    var file = Path.GetFullPath(Path.Combine(folder, Path.GetDirectoryName(project.GetString()!.Replace('\\', '/'))!, Manifest));
                    if (File.Exists(file) && !file.StartsWith(own, StringComparison.Ordinal))
                    {
                        found.Add((File.ReadAllText(file), file));
                    }
                }

                continue;
            }

            var id = library.Name.Split('/')[0];
            if (!OfEolent(id, library.Value) || !entry.TryGetProperty("path", out var path) || !library.Value.TryGetProperty("runtime", out var runtime))
            {
                continue;
            }

            foreach (var assembly in runtime.EnumerateObject().Select(static a => a.Name).Where(static a => a.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)))
            {
                // A package that was restored and is not there, or cannot be read, may serve anything: it is not passed over.
                var file = packages.Select(p => Path.Combine(p, path.GetString()!, assembly)).FirstOrDefault(File.Exists)
                    ?? throw new InvalidDataException($"package {id}: {assembly} is in none of the packages folders");
                if (ManifestOf(file) is { } text)
                {
                    found.Add((text, "package " + id));
                }
            }
        }

        return found;
    }

    private static bool OfEolent(string id, JsonElement library)
        => id.StartsWith("Eolent.", StringComparison.OrdinalIgnoreCase)
            || (library.TryGetProperty("dependencies", out var dependencies) && dependencies.EnumerateObject().Any(static d => d.Name.StartsWith("Eolent.", StringComparison.OrdinalIgnoreCase)));

    /// <summary>The embedded <c>module.json</c> of an assembly, read from its metadata without loading it, or null when it has none.</summary>
    /// <exception cref="InvalidDataException">The assembly cannot be read.</exception>
    private static string? ManifestOf(string file)
    {
        try
        {
            using var stream = File.OpenRead(file);
            using var portable = new PEReader(stream);
            if (!portable.HasMetadata || portable.PEHeaders.CorHeader is not { } header)
            {
                return null;
            }

            var metadata = portable.GetMetadataReader();
            foreach (var handle in metadata.ManifestResources)
            {
                var resource = metadata.GetManifestResource(handle);
                var name = metadata.GetString(resource.Name);
                if (!resource.Implementation.IsNil || (name != Manifest && !name.EndsWith("." + Manifest, StringComparison.Ordinal)))
                {
                    continue;
                }

                var reader = portable.GetSectionData(header.ResourcesDirectory.RelativeVirtualAddress).GetReader();
                reader.Offset = checked((int)resource.Offset);
                var bytes = reader.ReadBytes(reader.ReadInt32());
                using var content = new StreamReader(new MemoryStream(bytes));
                return content.ReadToEnd();
            }

            return null;
        }
        catch (Exception e) when (e is BadImageFormatException or IOException or UnauthorizedAccessException or ArgumentException or OverflowException)
        {
            throw new InvalidDataException($"{file}: {e.Message}", e);
        }
    }
}
