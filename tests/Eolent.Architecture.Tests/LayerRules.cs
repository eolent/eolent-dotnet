using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Eolent.Architecture.Tests;

/// <summary>Reads <c>build/layer-rules/&lt;Layer&gt;.txt</c>, the list of namespaces a layer must not use.</summary>
internal static class LayerRules
{
    public static IReadOnlyList<string> Load(string folder, string layer)
    {
        var path = Path.Combine(folder, layer, "BannedSymbols.txt");
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"No layer rules for {layer}", path);
        }

        return [.. File.ReadAllLines(path)
            .Select(static line => line.Trim())
            .Where(static line => line.Length > 0 && !line.StartsWith('#'))
            .Select(static line => line.StartsWith("N:", StringComparison.Ordinal)
                ? line[2..]
                : throw new InvalidDataException($"Unsupported layer rule \"{line}\"; only N:Namespace lines are used"))];
    }
}
