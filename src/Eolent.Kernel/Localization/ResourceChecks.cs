using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Eolent.Kernel.Manifests;

namespace Eolent.Kernel.Localization;

/// <summary>
/// The rules for the resource files of one module (spec/localization.md sections 3 and 4). Mirrors <c>checkLocalization</c> in
/// <c>scripts/localization-checks.mjs</c> of the hub.
/// </summary>
internal static partial class ResourceChecks
{
    [GeneratedRegex(@"^[A-Z][A-Za-z0-9]*(\.[A-Z][A-Za-z0-9]*)+$", RegexOptions.CultureInvariant)]
    private static partial Regex KeyPattern();

    /// <param name="manifest">The module's manifest.</param>
    /// <param name="files">The resource files that were loaded, by the path the manifest lists. A listed file that is not here is reported as missing.</param>
    public static IReadOnlyList<string> Check(ModuleManifest manifest, IReadOnlyDictionary<string, ResourceFile> files)
    {
        var problems = new List<string>();
        var localization = manifest.Localization;
        if (localization is null)
        {
            var titleKeys = (manifest.Ui?.Routes.Any(static r => r.TitleKey is not null) ?? false)
                || (manifest.Ui?.Menu.Count > 0)
                || manifest.Errors.Count > 0;
            if (titleKeys)
            {
                problems.Add("the manifest names title keys or error codes but has no localization block with a default culture file");
            }

            return problems;
        }

        var prefix = ManifestNaming.PascalModule(manifest.Name) + ".";
        var resources = localization.Resources;
        string CultureOf(string path) => System.IO.Path.GetFileNameWithoutExtension(path);

        if (resources.Select(CultureOf).Distinct(StringComparer.Ordinal).Count() != resources.Count)
        {
            problems.Add("localization.resources lists two files for one culture");
        }
        else if (resources.Select(r => CultureOf(r).ToLowerInvariant()).Distinct(StringComparer.Ordinal).Count() != resources.Count)
        {
            problems.Add("localization.resources lists two files whose cultures differ only in case");
        }

        // The default culture and the file name are compared exactly (spec/localization.md section 3); only the matching of a requested culture is case-insensitive.
        var defaultPath = resources.FirstOrDefault(r => CultureOf(r) == localization.DefaultCulture);
        if (defaultPath is null)
        {
            problems.Add($"localization.defaultCulture \"{localization.DefaultCulture}\" has no file in resources");
        }

        foreach (var path in resources)
        {
            if (!files.TryGetValue(path, out var file))
            {
                problems.Add($"resource file \"{path}\" is missing or not valid JSON");
                continue;
            }

            foreach (var (key, value) in file.Messages)
            {
                if (!MessageSyntax.BracesBalanced(value))
                {
                    problems.Add($"{path}: message \"{key}\" has unbalanced braces or an unterminated quote");
                }

                if (!KeyPattern().IsMatch(key))
                {
                    problems.Add($"{path}: key \"{key}\" is not a dotted PascalCase name");
                }
                else if (key.StartsWith("Eolent.", StringComparison.Ordinal))
                {
                    problems.Add($"{path}: key \"{key}\" uses the reserved prefix \"Eolent.\"");
                }
                else if (!key.StartsWith(prefix, StringComparison.Ordinal))
                {
                    problems.Add($"{path}: key \"{key}\" must start with \"{prefix}\"");
                }
            }
        }

        if (defaultPath is not null && files.TryGetValue(defaultPath, out var defaults))
        {
            var needed = new HashSet<string>(StringComparer.Ordinal);
            foreach (var route in manifest.Ui?.Routes ?? [])
            {
                if (route.TitleKey is not null)
                {
                    needed.Add(route.TitleKey);
                }
            }

            foreach (var item in manifest.Ui?.Menu ?? [])
            {
                needed.Add(item.TitleKey);
            }

            foreach (var error in manifest.Errors)
            {
                needed.Add(error.Code + ".Title");
            }

            foreach (var key in needed.Where(key => !defaults.HasKey(key)))
            {
                problems.Add($"default culture file lacks the key \"{key}\" that the manifest names");
            }

            foreach (var path in resources.Where(path => path != defaultPath))
            {
                if (!files.TryGetValue(path, out var other))
                {
                    continue;
                }

                foreach (var key in other.Keys.Where(key => !defaults.HasKey(key)))
                {
                    problems.Add($"{path}: key \"{key}\" has no counterpart in the default culture file");
                }
            }
        }

        var listed = manifest.Errors.ToDictionary(static e => e.Code, static e => new HashSet<string>(e.Arguments, StringComparer.Ordinal), StringComparer.Ordinal);
        foreach (var path in resources)
        {
            if (!files.TryGetValue(path, out var file))
            {
                continue;
            }

            foreach (var (key, value) in file.Messages.Where(static m => m.Key.EndsWith(".Detail", StringComparison.Ordinal)))
            {
                var code = key[..^".Detail".Length];
                if (!listed.TryGetValue(code, out var allowed))
                {
                    continue;
                }

                // A message that cannot be parsed is already reported as unbalanced above.
                foreach (var name in MessageSyntax.Arguments(value) ?? new HashSet<string>())
                {
                    if (!allowed.Contains(name))
                    {
                        problems.Add($"{path}: message \"{key}\" uses argument \"{name}\" that the manifest does not list for \"{code}\"");
                    }
                }
            }
        }

        return problems;
    }
}
