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

        var namespaces = new List<string>();
        foreach (var line in File.ReadAllLines(path).Select(static l => l.Trim()).Where(static l => l.Length > 0 && !l.StartsWith('#')))
        {
            if (line.StartsWith("N:", StringComparison.Ordinal))
            {
                namespaces.Add(line[2..]);
            }
            else if (line.Length < 2 || line[1] != ':' || !"TMFPE".Contains(line[0], StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Unsupported layer rule \"{line}\"; a line is N:, T:, M:, F:, P: or E: followed by a symbol");
            }

            // T:, M:, F:, P: and E: lines ban single symbols: the compiler's analyzer enforces them, the namespace checks of the tests do not need them.
        }

        return namespaces;
    }
}
