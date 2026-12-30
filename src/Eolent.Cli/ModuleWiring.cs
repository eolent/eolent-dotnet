using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Eolent.Cli;

/// <summary>The edits that put a new entity into its module: the registration, the endpoint mapping and the manifest. Each is idempotent and refuses, naming what to add by hand, when the file does not look like the template's.</summary>
internal static class ModuleWiring
{
    internal static readonly JsonSerializerOptions ManifestJson = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Adds the registrations of the entity at the end of <c>ConfigureServices</c> of the module class.</summary>
    public static string AddRegistration(string code, string entity, bool lookup = false)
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
        var registered = code.Insert(end, block.TrimEnd('\n').Replace("\n\n\n", "\n\n", StringComparison.Ordinal));
        return lookup ? AddTenantSeed(registered, entity) : registered;
    }

    /// <summary>
    /// Adds <c>services.AddEolentTenantSeed&lt;{Entity}Seed&gt;();</c> at the end of the module's <c>ConfigureServices</c> (the starting rows of a lookup, for every tenant), with the using of the kernel's
    /// tenants namespace; a module class that has it is left alone.
    /// </summary>
    public static string AddTenantSeed(string code, string entity)
    {
        ArgumentNullException.ThrowIfNull(code);
        var line = $"services.AddEolentTenantSeed<{entity}Seed>();";
        if (code.Contains(line, StringComparison.Ordinal))
        {
            return code;
        }

        if (!code.Contains("using Eolent.Kernel.Tenants;", StringComparison.Ordinal))
        {
            var at = code.IndexOf("using Eolent.Kernel.Modules;", StringComparison.Ordinal);
            if (at >= 0)
            {
                code = code.Insert(code.IndexOf('\n', at) + 1, "using Eolent.Kernel.Tenants;\n");
            }
        }

        var end = code.LastIndexOf("\n    }\n", StringComparison.Ordinal);
        if (end < 0 || !code.Contains("ConfigureServices(IServiceCollection services)", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"this does not look like the module class of the template; add {line} to its ConfigureServices by hand");
        }

        return code.Insert(end, "\n\n        // The starting rows of every tenant (ITenantSeed of the kernel).\n        " + line);
    }

    /// <summary>
    /// Registers the secret columns of an entity at the end of the module's <c>ConfigureServices</c> (<c>services.AddEolentSecretColumn(...)</c>), with the using of the kernel's settings namespace; a
    /// column that is registered is left alone.
    /// </summary>
    public static string AddSecretColumns(string code, string entity, IReadOnlyList<string> properties)
    {
        ArgumentNullException.ThrowIfNull(code);
        ArgumentNullException.ThrowIfNull(properties);
        var lines = properties.Select(p => $"services.AddEolentSecretColumn({entity}Secrets.{p});").Where(l => !code.Contains(l, StringComparison.Ordinal)).ToList();
        if (lines.Count == 0)
        {
            return code;
        }

        if (!code.Contains("using Eolent.Kernel.Settings;", StringComparison.Ordinal))
        {
            var at = code.IndexOf("using Eolent.Kernel.Modules;", StringComparison.Ordinal);
            if (at >= 0)
            {
                code = code.Insert(code.IndexOf('\n', at) + 1, "using Eolent.Kernel.Settings;\n");
            }
        }

        var end = code.LastIndexOf("\n    }\n", StringComparison.Ordinal);
        if (end < 0 || !code.Contains("ConfigureServices(IServiceCollection services)", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"this does not look like the module class of the template; add {string.Join(' ', lines)} to its ConfigureServices by hand");
        }

        return code.Insert(end, "\n\n        // Secrets of records: the re-encryption jobs walk these columns, and the host keeps its key ring.\n        " + string.Join("\n        ", lines));
    }

    /// <summary>Lists the secrets of an entity in its <c>sensitiveProperties</c> in the manifest, so that the audit log redacts them.</summary>
    public static string AddSensitiveProperties(string json, string entity, IReadOnlyList<string> properties)
    {
        ArgumentNullException.ThrowIfNull(json);
        ArgumentNullException.ThrowIfNull(properties);
        var manifest = JsonNode.Parse(json) as JsonObject ?? throw new InvalidOperationException("module.json is not a JSON object.");
        var node = (manifest["entities"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(e => e["name"]?.GetValue<string>() == entity)
            ?? throw new InvalidOperationException($"module.json has no entity {entity}; list {string.Join(", ", properties)} in its sensitiveProperties by hand");
        var listed = node["sensitiveProperties"] as JsonArray ?? [];
        var missing = properties.Where(p => !listed.Any(n => n?.GetValue<string>() == p)).ToList();
        if (missing.Count == 0)
        {
            return json;
        }

        foreach (var property in missing)
        {
            listed.Add(JsonValue.Create(property));
        }

        node["sensitiveProperties"] ??= listed;
        var text = manifest.ToJsonString(ManifestJson);
        return json.EndsWith('\n') ? text + "\n" : text;
    }

    /// <summary>Lists <c>GET /api/v1/me/access</c> (<c>app.MapEolentAccess("key")</c>) among the manifest's operations; a manifest that has it is left alone.</summary>
    public static string AddAccessOperation(string json, string key)
    {
        ArgumentNullException.ThrowIfNull(json);
        var manifest = JsonNode.Parse(json) as JsonObject ?? throw new InvalidOperationException("module.json is not a JSON object.");
        var operations = manifest["operations"] as JsonArray ?? [];
        if (operations.Any(static o => o?["path"]?.GetValue<string>() == "/api/v1/me/access"))
        {
            return json;
        }

        operations.Add((JsonNode)new JsonObject
        {
            ["operationId"] = key + "MeAccessGet",
            ["method"] = "GET",
            ["path"] = "/api/v1/me/access",
            ["description"] = "What the current caller may do in the current tenant: the permissions and the features.",
            ["tenancy"] = "tenantScoped",
        });
        manifest["operations"] ??= operations;
        var text = manifest.ToJsonString(ManifestJson);
        return json.EndsWith('\n') ? text + "\n" : text;
    }

    /// <summary>Adds a line at the end of the generated block of a module's <c>AGENTS.md</c> (before <c>&lt;!-- eolent:end --&gt;</c>); a guide that has the line is left alone.</summary>
    public static string AddGuideLine(string text, string line)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Contains(line, StringComparison.Ordinal))
        {
            return text;
        }

        var end = text.IndexOf(CliApp.GuideBlockEnd, StringComparison.Ordinal);
        return end < 0
            ? throw new InvalidOperationException("the module's AGENTS.md has no generated block; add this line by hand: " + line)
            : text.Insert(end, line + "\n");
    }

    /// <summary>Gives the module's test host a key ring, which an entity with a secret needs; a host that has one is left alone.</summary>
    public static string AddTestKeyRing(string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        if (code.Contains("AddEolentDataProtection", StringComparison.Ordinal))
        {
            return code;
        }

        const string Line = "builder.Services.AddEolentDataProtection(new EolentDataProtectionOptions { KeysPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), \"eolent-api-tests-keys\") });";
        var at = code.IndexOf("builder.Services.AddEolentTestAuthentication(", StringComparison.Ordinal);
        return at < 0
            ? throw new InvalidOperationException("this does not look like the module's test host; add to its services by hand: " + Line)
            : code.Insert(at, Line + "\n        ");
    }

    /// <summary>Adds <c>endpoints.Map{Entity}Operations();</c> before the return of <c>MapEolent{Module}</c>.</summary>
    public static string AddEndpointMapping(string code, string entity, string module) => AddEndpointCall(code, $"endpoints.Map{entity}Operations();", module);

    /// <summary>Adds a call (<c>endpoints.Map...();</c>) before the return of <c>MapEolent{Module}</c>; a module that has it is left alone.</summary>
    public static string AddEndpointCall(string code, string call, string module)
    {
        ArgumentNullException.ThrowIfNull(code);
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

    /// <summary>
    /// Removes from a module's manifest the native create or update of an entity the template wrote with both: their permissions and the
    /// operations those permissions gate (module add --no-create / --no-update).
    /// </summary>
    public static string RemoveNativeOperations(string json, string module, string plural, bool create, bool update)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (JsonNode.Parse(json) is not JsonObject manifest)
        {
            throw new InvalidOperationException("module.json is not a JSON object.");
        }

        var gone = new HashSet<string>(StringComparer.Ordinal);
        if (!create)
        {
            gone.Add($"{module}.{plural}.Create");
        }

        if (!update)
        {
            gone.Add($"{module}.{plural}.Update");
        }

        foreach (var key in new[] { "permissions", "operations" })
        {
            if (manifest[key] is not JsonArray items)
            {
                continue;
            }

            var field = key == "permissions" ? "name" : "permission";
            foreach (var item in items.Where(i => i?[field]?.GetValue<string>() is { } value && gone.Contains(value)).ToList())
            {
                items.Remove(item);
            }
        }

        var text = manifest.ToJsonString(ManifestJson);
        return json.EndsWith('\n') ? text + "\n" : text;
    }

    /// <summary>Removes the create or update of an entity from the operations the template's manifest test pins by name.</summary>
    public static string UnpinNativeOperations(string code, string module, string plural, bool create, bool update)
    {
        ArgumentNullException.ThrowIfNull(code);
        var key = module.ToLowerInvariant() + plural;
        foreach (var (keep, name) in new[] { (create, "Create"), (update, "Update") })
        {
            if (!keep)
            {
                code = code.Replace("\"" + key + name + "\", ", "", StringComparison.Ordinal).Replace(", \"" + key + name + "\"", "", StringComparison.Ordinal);
            }
        }

        return code;
    }

    /// <summary>Adds the entity and its four permissions to the manifest (the operations come from the endpoints, by the manifest test).</summary>
    public static string AddToManifest(string json, string module, string entity, string plural, bool delete = false, string deletePermission = "Delete", bool create = true, bool update = true, string? owned = null, bool softDelete = false)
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
        if (owned is not null)
        {
            Add(group + ".ReadAll", "Read all " + plural, group);
            Add(group + ".WriteAll", "Change all " + plural, group);
        }

        if (delete)
        {
            Add(group + "." + deletePermission, (deletePermission == "Delete" ? "Delete " : deletePermission + " ") + plural, group);
        }

        if (softDelete)
        {
            Add(group + ".Restore", "Restore deleted " + plural, group);
            Add(group + ".Purge", "Purge deleted " + plural, group);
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
            var added = new JsonObject { ["name"] = entity, ["tenancy"] = "tenantScoped", ["auditing"] = true };
            if (softDelete)
            {
                added["softDelete"] = true;
            }

            if (owned is not null)
            {
                added["recordAccess"] = new JsonObject { ["rule"] = owned, ["readAll"] = group + ".ReadAll", ["writeAll"] = group + ".WriteAll" };
            }

            entities.Add(added);
        }

        var text = manifest.ToJsonString(ManifestJson);
        return json.EndsWith('\n') ? text + "\n" : text;
    }

    /// <summary>
    /// The references the module's API tests need in its test project (an in-process host and the test tokens): <c>Microsoft.AspNetCore.TestHost</c> and <c>Eolent.Kernel.Testing</c>, a package in an
    /// application and a project in the eolent-dotnet repository. A test project made from an older template gets them; one that has them is left alone. It throws when the project has no item group to add them to.
    /// </summary>
    public static string AddApiTestReferences(string csproj, bool inRepository)
    {
        ArgumentNullException.ThrowIfNull(csproj);
        var text = csproj;
        // After the in-memory provider the template references; in a project without it, at the start of its first item group.
        var anchor = text.Contains("<PackageReference Include=\"Microsoft.EntityFrameworkCore.InMemory\" />", StringComparison.Ordinal)
            ? "<PackageReference Include=\"Microsoft.EntityFrameworkCore.InMemory\" />"
            : "<ItemGroup>";
        var indent = anchor == "<ItemGroup>" ? "  " : string.Empty;
        if (!text.Contains("\"Microsoft.AspNetCore.TestHost\"", StringComparison.Ordinal))
        {
            text = InsertAfterLine(text, anchor, indent + "<PackageReference Include=\"Microsoft.AspNetCore.TestHost\" />");
        }

        if (!text.Contains("Eolent.Kernel.Testing", StringComparison.Ordinal))
        {
            text = InsertAfterLine(text, anchor, indent + (inRepository
                ? "<ProjectReference Include=\"..\\..\\src\\Eolent.Kernel.Testing\\Eolent.Kernel.Testing.csproj\" />"
                : "<PackageReference Include=\"Eolent.Kernel.Testing\" />"));
        }

        return text;
    }

    /// <summary>The versions of the test packages of <see cref="AddApiTestReferences"/> in an application's <c>Directory.Packages.props</c> (central package management), when it lacks them.</summary>
    public static string AddTestPackageVersions(string props)
    {
        ArgumentNullException.ThrowIfNull(props);
        var text = props;
        if (!text.Contains("\"Eolent.Kernel.Testing\"", StringComparison.Ordinal))
        {
            var after = text.Contains("<PackageVersion Include=\"Eolent.Kernel.AspNetCore\"", StringComparison.Ordinal) ? "<PackageVersion Include=\"Eolent.Kernel.AspNetCore\"" : "<PackageVersion ";
            text = InsertAfterLine(text, after, "<PackageVersion Include=\"Eolent.Kernel.Testing\" Version=\"$(EolentVersion)\" />");
        }

        if (!text.Contains("\"Microsoft.AspNetCore.TestHost\"", StringComparison.Ordinal))
        {
            var after = text.Contains("<PackageVersion Include=\"Microsoft.EntityFrameworkCore.InMemory\"", StringComparison.Ordinal) ? "<PackageVersion Include=\"Microsoft.EntityFrameworkCore.InMemory\"" : "<PackageVersion ";
            text = InsertAfterLine(text, after, $"<PackageVersion Include=\"Microsoft.AspNetCore.TestHost\" Version=\"{AspNetCoreVersion(text)}\" />");
        }

        return text;
    }

    // The version of ASP.NET Core and EF Core packages the application already pins (they move together with the runtime), so the test host matches them; the template's when it pins none.
    private static string AspNetCoreVersion(string props)
    {
        foreach (var package in new[] { "Microsoft.AspNetCore.Authentication.JwtBearer", "Microsoft.EntityFrameworkCore.InMemory", "Microsoft.EntityFrameworkCore.Design" })
        {
            var match = System.Text.RegularExpressions.Regex.Match(props, "<PackageVersion Include=\"" + System.Text.RegularExpressions.Regex.Escape(package) + "\" Version=\"(?<version>[^\"$]+)\"", System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            if (match.Success)
            {
                return match.Groups["version"].Value;
            }
        }

        return "10.0.16";
    }

    // Inserts a line after the first line that contains the anchor, with the anchor line's indentation.
    private static string InsertAfterLine(string text, string anchor, string line)
    {
        var at = text.IndexOf(anchor, StringComparison.Ordinal);
        if (at < 0)
        {
            throw new InvalidOperationException($"no line with {anchor} to add {line} after: add it by hand");
        }

        var start = text.LastIndexOf('\n', at) + 1;
        var end = text.IndexOf('\n', at);
        end = end < 0 ? text.Length : end;
        var crlf = end > start && text[end - 1] == '\r';
        var lineEnd = crlf ? end - 1 : end;
        return text[..lineEnd] + (crlf ? "\r\n" : "\n") + text[start..at] + line + text[lineEnd..];
    }
}
