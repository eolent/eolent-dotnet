using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Eolent.Kernel.Localization;

/// <summary>One resource file of a module: the messages of one culture (spec/localization.md section 3).</summary>
/// <param name="Path">The relative path as the manifest lists it, for example <c>i18n/en.json</c>.</param>
/// <param name="Culture">The culture, the file name without <c>.json</c>, spelled as in the file name.</param>
/// <param name="Messages">Message key to ICU MessageFormat message.</param>
public sealed record ResourceFile(string Path, string Culture, IReadOnlyDictionary<string, string> Messages)
{
    /// <summary>Reads a resource file. A value that is not a string is kept out of <see cref="Messages"/> and reported by <paramref name="problems"/>.</summary>
    /// <exception cref="FormatException">The text is not a JSON object.</exception>
    public static ResourceFile Parse(string path, string json, ICollection<string> problems)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(json);
        ArgumentNullException.ThrowIfNull(problems);

        var culture = System.IO.Path.GetFileNameWithoutExtension(path);
        var messages = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new FormatException($"resource file \"{path}\" must be a JSON object");
            }

            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (messages.ContainsKey(property.Name))
                {
                    // JSON allows a repeated key and the last one would win; a translation silently dropped is a defect of the file.
                    problems.Add($"{path}: key \"{property.Name}\" appears more than once");
                }

                if (property.Value.ValueKind == JsonValueKind.String)
                {
                    messages[property.Name] = property.Value.GetString()!;
                }
                else
                {
                    problems.Add($"{path}: value of \"{property.Name}\" must be a string");
                }
            }
        }
        catch (JsonException exception)
        {
            throw new FormatException($"resource file \"{path}\" is not valid JSON: {exception.Message}", exception);
        }

        return new ResourceFile(path, culture, messages);
    }

    /// <summary>Reads a resource file from a stream.</summary>
    public static ResourceFile Parse(string path, Stream stream, ICollection<string> problems)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var reader = new StreamReader(stream);
        return Parse(path, reader.ReadToEnd(), problems);
    }

    /// <summary>
    /// Opens the embedded resource whose logical name is <paramref name="path"/>. A logical name built with <c>%(RecursiveDir)</c> has the platform's
    /// separator on Windows, so names are compared with <c>\</c> read as <c>/</c>.
    /// </summary>
    public static Stream? OpenEmbedded(System.Reflection.Assembly assembly, string path)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        ArgumentException.ThrowIfNullOrEmpty(path);
        var exact = assembly.GetManifestResourceStream(path);
        if (exact is not null)
        {
            return exact;
        }

        var name = assembly.GetManifestResourceNames().FirstOrDefault(n => string.Equals(n.Replace('\\', '/'), path, StringComparison.Ordinal));
        return name is null ? null : assembly.GetManifestResourceStream(name);
    }

    internal bool HasKey(string key) => Messages.ContainsKey(key);

    internal IEnumerable<string> Keys => Messages.Keys.Order(StringComparer.Ordinal);
}
