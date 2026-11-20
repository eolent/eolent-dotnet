using System;
using System.IO;
using System.Text.Json.Nodes;

namespace Eolent.Kernel.Tests;

internal static class Samples
{
    public static string Json(string name)
    {
        using var stream = typeof(Samples).Assembly.GetManifestResourceStream($"Example-{name}.module")
            ?? throw new InvalidOperationException($"No example {name}.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>The identity example, changed by <paramref name="change"/>, as JSON text.</summary>
    public static string Changed(string name, Action<JsonObject> change)
    {
        var node = JsonNode.Parse(Json(name))!.AsObject();
        change(node);
        return node.ToJsonString();
    }

    /// <summary>A small valid manifest for a module called <paramref name="name"/>.</summary>
    public static string Minimal(string name, string version = "0.1.0", string? dependencies = null)
    {
        var deps = dependencies is null ? string.Empty : $", \"dependencies\": {dependencies}";
        return $$"""{ "manifestVersion": "0.2", "name": "{{name}}", "version": "{{version}}"{{deps}} }""";
    }
}
