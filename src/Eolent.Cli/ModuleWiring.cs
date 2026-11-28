using System;
using System.Collections.Generic;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Eolent.Cli;

/// <summary>The edits that put a new entity into its module: the registration, the endpoint mapping and the manifest. Each is idempotent and refuses, naming what to add by hand, when the file does not look like the template's.</summary>
internal static class ModuleWiring
{
    private static readonly JsonSerializerOptions ManifestJson = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Adds the registrations of the entity at the end of <c>ConfigureServices</c> of the module class.</summary>
    public static string AddRegistration(string code, string entity)
    {
        ArgumentNullException.ThrowIfNull(code);
        var marker = $"IModuleModel, {entity}Model>";
        if (code.Contains(marker, StringComparison.Ordinal))
        {
            return code;
        }

        // The method ends where the class does: the last "    }" line before the closing brace of the class.
        var end = code.LastIndexOf("\n    }\n", StringComparison.Ordinal);
        if (end < 0 || !code.Contains("ConfigureServices(IServiceCollection services)", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"this does not look like the module class of the template; add the registrations of {entity} by hand (IModuleModel {entity}Model, I{entity}Store, {entity}Service, I{entity}Lookup).");
        }

        var block = $"""


                    services.TryAddEnumerable(ServiceDescriptor.Singleton<IModuleModel, {entity}Model>());
                    services.TryAddScoped<I{entity}Store, Ef{entity}Store>();
                    services.TryAddScoped<{entity}Service>();
                    services.TryAddScoped<I{entity}Lookup>(static provider => provider.GetRequiredService<{entity}Service>());
            """.Replace("\r\n", "\n", StringComparison.Ordinal);
        return code.Insert(end, block.TrimEnd('\n').Replace("\n\n\n", "\n\n", StringComparison.Ordinal));
    }

    /// <summary>Adds <c>endpoints.Map{Entity}Operations();</c> before the return of <c>MapEolent{Module}</c>.</summary>
    public static string AddEndpointMapping(string code, string entity, string module)
    {
        ArgumentNullException.ThrowIfNull(code);
        var call = $"endpoints.Map{entity}Operations();";
        if (code.Contains(call, StringComparison.Ordinal))
        {
            return code;
        }

        var method = code.IndexOf($"MapEolent{module}(", StringComparison.Ordinal);
        var ret = method < 0 ? -1 : code.IndexOf("        return endpoints;", method, StringComparison.Ordinal);
        if (ret < 0)
        {
            throw new InvalidOperationException($"MapEolent{module} with its \"return endpoints;\" was not found; add {call} by hand.");
        }

        return code.Insert(ret, "        " + call + "\n");
    }

    /// <summary>Adds the entity and its four permissions to the manifest (the operations come from the endpoints, by the manifest test).</summary>
    public static string AddToManifest(string json, string module, string entity, string plural, bool delete = false, string deletePermission = "Delete", bool create = true, bool update = true)
    {
        ArgumentNullException.ThrowIfNull(json);
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException("module.json is not JSON: " + exception.Message);
        }

        if (root is not JsonObject manifest)
        {
            throw new InvalidOperationException("module.json is not a JSON object.");
        }

        var permissions = manifest["permissions"] as JsonArray ?? [];
        manifest["permissions"] ??= permissions;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in permissions)
        {
            if (node?["name"]?.GetValue<string>() is { } name)
            {
                names.Add(name);
            }
        }

        var group = $"{module}.{plural}";
        void Add(string name, string display, string? parent)
        {
            if (!names.Add(name))
            {
                return;
            }

            var item = new JsonObject { ["name"] = name, ["displayName"] = display };
            if (parent is not null)
            {
                item["parent"] = parent;
            }

            permissions.Add(item);
        }

        Add(group, plural, null);
        Add(group + ".Read", "Read " + plural, group);
        if (create)
        {
            Add(group + ".Create", "Create " + plural, group);
        }

        if (update)
        {
            Add(group + ".Update", "Change " + plural, group);
        }
        if (delete)
        {
            Add(group + "." + deletePermission, (deletePermission == "Delete" ? "Delete " : deletePermission + " ") + plural, group);
        }

        var entities = manifest["entities"] as JsonArray ?? [];
        manifest["entities"] ??= entities;
        var has = false;
        foreach (var node in entities)
        {
            has |= node?["name"]?.GetValue<string>() == entity;
        }

        if (!has)
        {
            entities.Add(new JsonObject { ["name"] = entity, ["tenancy"] = "tenantScoped", ["auditing"] = true });
        }

        var text = manifest.ToJsonString(ManifestJson);
        return json.EndsWith('\n') ? text + "\n" : text;
    }
}
