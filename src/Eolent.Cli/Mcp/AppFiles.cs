using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Eolent.Cli.Mcp;

/// <summary>One module of the solution, as the read tools see it: its folder and its manifest.</summary>
/// <param name="Folder">The module's folder under <c>src</c>.</param>
/// <param name="Prefix">The first part of the project names.</param>
/// <param name="Module">The module name as the folders spell it.</param>
/// <param name="Manifest">The parsed <c>module.json</c>, or null when there is none or it is not JSON.</param>
internal sealed record ModuleInfo(string Folder, string Prefix, string Module, JsonObject? Manifest)
{
    /// <summary>The manifest <c>name</c> (the key other modules use), or the folder's module name.</summary>
    public string Key => Text(Manifest?["name"]) ?? Module;

    /// <summary>The text of a JSON node, or null when it is not a text (a manifest that is wrong in one place must not stop the read tools).</summary>
    public static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}

/// <summary>What the read tools may look at: the modules and manifests of the application the server was started in. Nothing outside <c>src/*/*.Api/module.json</c> and the module guides is read here.</summary>
internal sealed class AppFiles(string root)
{
    private static readonly JsonDocumentOptions Lenient = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>The folder the server was started in (or <c>--root</c>).</summary>
    public string Root { get; } = Path.GetFullPath(root);

    /// <summary>The application's root (where the solution file is), or null when there is none above <see cref="Root"/>.</summary>
    public string? AppRoot => HostWiring.FindRoot(Root);

    /// <summary>The modules under <c>src</c>: a folder with a <c>*.Domain</c> project folder is a module.</summary>
    public IReadOnlyList<ModuleInfo> Modules()
    {
        var app = AppRoot;
        var src = app is null ? null : Path.Combine(app, "src");
        if (src is null || !Directory.Exists(src))
        {
            return [];
        }

        var modules = new List<ModuleInfo>();
        foreach (var folder in Directory.EnumerateDirectories(src).Order(StringComparer.Ordinal))
        {
            if (!Directory.EnumerateDirectories(folder, "*.Domain").Any() || new DirectoryInfo(folder).LinkTarget is not null)
            {
                continue;
            }

            var name = Path.GetFileName(folder);
            var dot = name.IndexOf('.', StringComparison.Ordinal);
            if (dot < 0)
            {
                continue;
            }

            modules.Add(new ModuleInfo(folder, name[..dot], name[(dot + 1)..], ReadManifest(app!, Path.Combine(folder, name + ".Api", "module.json"))));
        }

        return modules;
    }

    /// <summary>The module with this name (the folder's module name or the manifest name, ignoring case), or null.</summary>
    public ModuleInfo? Find(string module)
        => Modules().FirstOrDefault(m => string.Equals(m.Module, module, StringComparison.OrdinalIgnoreCase) || string.Equals(m.Key, module, StringComparison.OrdinalIgnoreCase));

    /// <summary>The text of a file under the application root, or null when it does not exist or is, or lies behind, a link.</summary>
    public string? ReadText(string path) => AppRoot is { } app ? Confinement.ReadText(app, path) : null;

    private static JsonObject? ReadManifest(string app, string path)
    {
        var text = Confinement.ReadText(app, path);
        if (text is null)
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(text, documentOptions: Lenient) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
