using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Eolent.Cli;

/// <summary>A property of the update request that <c>set</c> of <c>change-many</c> may carry: its name and, for a value type, its type.</summary>
internal sealed record BulkProperty(string Name, string? ValueType)
{
    public string Wire => char.ToLowerInvariant(Name[0]) + Name[1..];
}

/// <summary>
/// What the operations over several records of an entity are made of (hub spec/many-rows.md), read from the entity's own files like <see cref="ImportShape"/> reads an import: which operations for one record it
/// has, with which permissions, and the properties of its update request.
/// </summary>
/// <param name="Entity">The entity.</param>
/// <param name="Plural">Its plural.</param>
/// <param name="Route">Where its list and record are.</param>
/// <param name="OperationPrefix">What its operation ids start with.</param>
/// <param name="DeletePermission">The permission of its delete, or null when it has none.</param>
/// <param name="UpdatePermission">The permission of its update, or null when it has none or nothing of it can be set for many.</param>
/// <param name="RestorePermission">The permission of its restore, or null when it has no soft delete.</param>
/// <param name="Properties">The properties of the update request that may be set for many.</param>
/// <param name="Excluded">The wire names that may not: the unique key, secrets and lines.</param>
internal sealed record BulkShape(
    string Entity,
    string Plural,
    ApiRoute Route,
    string OperationPrefix,
    string? DeletePermission,
    string? UpdatePermission,
    string? RestorePermission,
    IReadOnlyList<BulkProperty> Properties,
    IReadOnlyList<string> Excluded)
{
    private static readonly string[] ValueTypes = ["int", "long", "decimal", "bool", "DateOnly", "DateTimeOffset", "Guid"];

    private static Regex Pattern(string pattern) => new(pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>Reads the entity, or says why its records cannot be changed together. <paramref name="read"/> and <paramref name="applicationFiles"/> are those of <see cref="ImportShape.Read"/>.</summary>
    public static (BulkShape? Shape, string? Problem) Read(string ns, string module, string entity, Func<string, string?> read, IEnumerable<string> applicationFiles)
    {
        var endpoints = read($"{ns}.Api/{entity}Endpoints.cs");
        var service = read($"{ns}.Application/{entity}Service.cs");
        if (IsLines(read($"{ns}.Api/module.json"), entity))
        {
            return (null, $"{entity} is the lines of a record: lines are changed only with their record, so they have no operations over many");
        }

        if (endpoints is null || service is null)
        {
            return (null, $"the module {module} has no entity {entity} (no {entity}Endpoints.cs and {entity}Service.cs): add it first with eolent entity add {entity} --module {module} --bulk");
        }

        var plural = Pattern("RequirePermission\\(\"" + Regex.Escape(module) + "\\.(?<plural>[A-Z][A-Za-z0-9]*)\\.Read\"\\)").Match(endpoints).Groups["plural"].Value;
        if (plural.Length == 0)
        {
            return (null, $"{entity}Endpoints.cs does not look like the endpoints of an entity made by eolent entity add (no Read permission): map the operations by hand with endpoints.MapBulk");
        }

        var route = ApiRoute.Read(endpoints, entity, plural);
        if (!Pattern($@"\b{entity}(\?)?>?\s+GetRequiredAsync\(\s*Guid\s+\w+").IsMatch(service))
        {
            return (null, $"{entity}Service has no GetRequiredAsync(Guid, CancellationToken): map the operations by hand with endpoints.MapBulk");
        }

        var delete = Single(endpoints, "MapDelete", route);
        if (delete is not null && !Pattern($@"\bDeleteAsync\(\s*{entity}\s+\w+\s*,").IsMatch(service))
        {
            return (null, $"{entity}Service has no DeleteAsync({entity}, CancellationToken): map the operations by hand with endpoints.MapBulk");
        }

        var restore = delete is null ? null : Pattern("RestorePermission = \"(?<name>[^\"]+)\"").Match(endpoints) is { Success: true } found ? found.Groups["name"].Value : null;
        var properties = new List<BulkProperty>();
        var excluded = new List<string>();
        var update = Single(endpoints, "MapPatch", route);
        if (update is not null)
        {
            if (!Pattern($@"\bUpdateAsync\(\s*{entity}\s+\w+\s*,\s*Update{entity}\s+\w+\s*,\s*CancellationToken\b").IsMatch(service))
            {
                return (null, $"{entity}Service has no UpdateAsync({entity}, Update{entity}, CancellationToken): map the operations by hand with endpoints.MapBulk");
            }

            var declared = applicationFiles.Select(read).Where(static t => t is not null).Select(t => Body(t!, "Update" + entity)).FirstOrDefault(static b => b is not null);
            if (declared is null)
            {
                return (null, $"no class Update{entity} in {ns}.Application: map the operations by hand with endpoints.MapBulk");
            }

            var secrets = Secrets(read($"{ns}.Application/{entity}Secrets.cs"), read($"entities/{entity}.json"));
            var key = ImportShape.KeyProperty(read($"{ns}.Infrastructure/{entity}Store.cs") ?? string.Empty);
            foreach (Match property in Pattern(@"(?<attribute>\[[^\]\n]*JsonIgnore[^\]\n]*\]\s*)?public (?<type>[\w.<>\[\]]+?)(?<optional>\?)? (?<name>\w+) \{ get; init; \}").Matches(declared))
            {
                var (name, type) = (property.Groups["name"].Value, property.Groups["type"].Value);
                if (property.Groups["attribute"].Success)
                {
                    continue;
                }

                if (name == key || secrets.Contains(name) || (type != "string" && !ValueTypes.Contains(type)))
                {
                    excluded.Add(char.ToLowerInvariant(name[0]) + name[1..]);
                }
                else
                {
                    properties.Add(new BulkProperty(name, type == "string" ? null : type));
                }
            }

            if (properties.Count == 0)
            {
                update = null;
            }
        }

        if (delete is null && update is null)
        {
            return (null, $"{entity} has neither a delete nor an update with a property that many records can be given (a unique key, a secret and lines cannot), so there is nothing to do for many at once");
        }

        var created = Pattern("EolentOperation\\([^\"\\n]*\"(?<prefix>\\w+)(Create|Get|List)\"").Match(endpoints);
        var prefix = created.Success ? created.Groups["prefix"].Value : module.ToLowerInvariant() + plural;
        return (new BulkShape(entity, plural, route, prefix, delete, update, restore, properties, excluded), null);
    }

    // The permission of the operation of one record that the endpoints map with this verb, or null when they map none.
    private static string? Single(string endpoints, string map, ApiRoute route)
    {
        var found = Pattern($"{map}\\(\\s*\"/api/v1/{route.Segment}/\\{{\\w+\\}}\"[^;]*?\\.RequirePermission\\(\"(?<name>[^\"]+)\"\\)").Match(endpoints);
        return found.Success ? found.Groups["name"].Value : null;
    }

    private static string? Body(string code, string type)
    {
        var declaration = Pattern($@"\b(class|record)\s+{type}\b[^{{;]*\{{").Match(code);
        if (!declaration.Success)
        {
            return null;
        }

        var depth = 1;
        var from = declaration.Index + declaration.Length;
        for (var i = from; i < code.Length; i++)
        {
            depth += code[i] == '{' ? 1 : code[i] == '}' ? -1 : 0;
            if (depth == 0)
            {
                return code[from..i];
            }
        }

        return null;
    }

    private static HashSet<string> Secrets(string? columns, string? definition)
    {
        var secrets = Pattern(@"SecretColumn (?<name>\w+) =").Matches(columns ?? string.Empty).Select(static m => m.Groups["name"].Value).ToHashSet(StringComparer.Ordinal);
        try
        {
            foreach (var field in (JsonNode.Parse(definition ?? "{}")?["fields"] as JsonArray)?.OfType<JsonObject>() ?? [])
            {
                if (field["type"]?.GetValue<string>() == "secret" && field["name"]?.GetValue<string>() is { Length: > 0 } name)
                {
                    secrets.Add(char.ToUpperInvariant(name[0]) + name[1..]);
                }
            }
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // A definition that is not one says nothing: the code is what counts.
        }

        return secrets;
    }

    private static bool IsLines(string? manifest, string entity)
    {
        try
        {
            return (JsonNode.Parse(manifest ?? "{}")?["entities"] as JsonArray)?.OfType<JsonObject>().Any(e => e["name"]?.GetValue<string>() == entity && e["linesOf"] is not null) == true;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return false;
        }
    }
}
