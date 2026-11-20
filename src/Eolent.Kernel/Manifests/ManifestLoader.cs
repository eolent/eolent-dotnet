using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using LateApexEarlySpeed.Json.Schema;

namespace Eolent.Kernel.Manifests;

/// <summary>
/// Reads a module manifest and checks it: against the manifest JSON Schema, then against the cross-reference rules
/// the schema cannot express. A manifest that fails is never returned; <see cref="ManifestException"/> lists every problem.
/// </summary>
public static class ManifestLoader
{
    /// <summary>The conventional name of a module manifest embedded in the module's assembly.</summary>
    public const string EmbeddedManifestName = "module.json";

    private const string SchemaResourceName = "Eolent.Kernel.module.schema.json";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        ReadCommentHandling = JsonCommentHandling.Disallow,
    };

    private static readonly Lazy<JsonValidator> Validator = new(CreateValidator);

    /// <summary>Loads and checks the manifest in <paramref name="json"/>. <paramref name="source"/> names it in error messages.</summary>
    public static ModuleManifest Load(string json, string source, ManifestOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(json);
        ArgumentException.ThrowIfNullOrEmpty(source);

        try
        {
            using (JsonDocument.Parse(json))
            {
            }
        }
        catch (JsonException exception)
        {
            throw new ManifestException(source, [$"not valid JSON: {exception.Message}"]);
        }

        var result = Validator.Value.Validate(json);
        if (!result.IsValid)
        {
            var problems = result.ValidationErrors
                .Select(static error => $"{(string.IsNullOrEmpty(error.InstanceLocation?.ToString()) ? "(root)" : error.InstanceLocation)}: {error.ErrorMessage}")
                .Distinct(StringComparer.Ordinal)
                .ToList();
            throw new ManifestException(source, problems);
        }

        ModuleManifest manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<ModuleManifest>(json, SerializerOptions)
                ?? throw new ManifestException(source, ["the manifest is empty"]);
        }
        catch (JsonException exception)
        {
            throw new ManifestException(source, [$"cannot be read: {exception.Message}"]);
        }

        var checks = ManifestChecks.Check(manifest, options ?? new ManifestOptions());
        if (checks.Count > 0)
        {
            throw new ManifestException($"{source} (module \"{manifest.Name}\")", checks);
        }

        return manifest;
    }

    /// <summary>Loads the manifest embedded in <paramref name="assembly"/> as a resource whose name ends with <c>module.json</c>.</summary>
    public static ModuleManifest LoadFromAssembly(Assembly assembly, ManifestOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        var assemblyName = assembly.GetName().Name ?? "assembly";
        var names = assembly.GetManifestResourceNames()
            .Where(static name => name == EmbeddedManifestName || name.EndsWith("." + EmbeddedManifestName, StringComparison.Ordinal))
            .ToList();
        if (names.Count != 1)
        {
            throw new ManifestException(assemblyName, [names.Count == 0
                ? $"no embedded resource named {EmbeddedManifestName}; add the manifest to the project as an EmbeddedResource"
                : $"{names.Count} embedded resources end with {EmbeddedManifestName}: {string.Join(", ", names)}"]);
        }

        using var stream = assembly.GetManifestResourceStream(names[0])!;
        using var reader = new StreamReader(stream);
        return Load(reader.ReadToEnd(), $"{assemblyName}/{names[0]}", options);
    }

    private static JsonValidator CreateValidator()
    {
        using var stream = typeof(ManifestLoader).Assembly.GetManifestResourceStream(SchemaResourceName)
            ?? throw new InvalidOperationException($"The embedded schema {SchemaResourceName} is missing from the kernel assembly.");
        return new JsonValidator(stream);
    }
}
