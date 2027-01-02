using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace Eolent.Cli;

public sealed partial class CliApp
{
    /// <summary>
    /// <c>eolent bulk add Module Entity</c>: delete, change and restore several records of an entity that exists in one request (hub ADR 0051, spec/many-rows.md). It reads the entity from its files, writes a
    /// file of its own and inserts at known places of the module's; where a place is not found it says what to add by hand. <c>entity add --bulk</c> does the same for a new entity.
    /// </summary>
    private static async Task<string?> BulkAddAsync(Session session, Args args)
    {
        var problem = Check(args, ["prefix"], 4);
        if (problem is not null)
        {
            return problem;
        }

        var (name, entity) = (args.Positional[2], args.Positional[3]);
        if (!PascalName().IsMatch(name) || !PascalName().IsMatch(entity))
        {
            return "give the module and the entity, each one word starting with a capital letter (letters and digits only)";
        }

        var root = HostWiring.FindRoot(session.WorkingDirectory);
        if (root is null)
        {
            return "no solution file found here or above; run the command inside an application (eolent new)";
        }

        var (moduleFolder, prefix, module, moduleProblem) = FindModule(root, session.WorkingDirectory, name, args.Get("prefix"));
        if (moduleProblem is not null)
        {
            return moduleProblem;
        }

        var ns = prefix + "." + module;
        var files = new ModuleFiles(moduleFolder, new Dictionary<string, string>(StringComparer.Ordinal));
        var (shape, shapeProblem) = BulkShape.Read(ns, module, entity, files.Read, files.Under(ns + ".Application"));
        if (shape is null)
        {
            return shapeProblem;
        }

        if (AddBulk(session, root, files, prefix, module, shape) && !session.Failed)
        {
            await RunModuleTestsAsync(session, root, ns).ConfigureAwait(false);
        }

        if (!session.Failed)
        {
            BulkNext(session, module, shape);
            if (Directory.Exists(Path.Combine(root, "web")) && File.Exists(WebDefinition.PathOf(moduleFolder, entity)))
            {
                session.Next.Add($"screens of {entity} written before stay as they were (screens are never overwritten): for rows to be chosen, delete them and run `eolent entity add {entity} ... --ui` again, or copy the bulk parts from new ones");
            }
        }

        return null;
    }

    /// <summary>What an entity that <c>--bulk</c> is given for gets, from the files the generator writes for it, or why it gets nothing: asked before anything is written.</summary>
    private static (BulkShape? Shape, string? Problem) BulkShapeOf(string moduleFolder, string prefix, string module, EntityDefinition entity)
    {
        var planned = EntityGenerator.Files(prefix, module, entity)
            .ToDictionary(f => Path.GetFullPath(Path.Combine(moduleFolder, f.Path)), static f => f.Text.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparer.Ordinal);
        var files = new ModuleFiles(moduleFolder, planned);
        var ns = prefix + "." + module;
        return BulkShape.Read(ns, module, entity.Name, files.Read, files.Under(ns + ".Application"));
    }

    /// <summary>Writes the operations over many records of an entity and wires them in; a step that is done already is left alone. True when something changed (or would, in a dry run).</summary>
    private static bool AddBulk(Session session, string root, ModuleFiles files, string prefix, string module, BulkShape shape)
    {
        var before = session.Steps.Count;
        var ns = prefix + "." + module;
        var entity = shape.Entity;
        var api = files.PathOf(ns + ".Api");
        var file = Path.Combine(api, entity + "Bulk.cs");
        var own = files.Read($"{ns}.Api/{entity}Bulk.cs");
        if (own is not null && !own.Contains("MapBulk(", StringComparison.Ordinal))
        {
            session.Fail($"{file} exists and is something else (an entity called {entity}Bulk?): map the operations over many {shape.Plural} by hand with endpoints.MapBulk.");
            return false;
        }

        // A module may map them by hand, in a file of its own: it is left as it is.
        var elsewhere = files.Under(ns + ".Api").FirstOrDefault(f => Path.GetFileName(f) != entity + "Bulk.cs"
            && files.Read(f) is { } code && code.Contains("MapBulk(", StringComparison.Ordinal) && code.Contains($"Entity = \"{entity}\"", StringComparison.Ordinal) && code.Contains("BulkActions", StringComparison.Ordinal));
        if (elsewhere is not null)
        {
            session.Skip("edit", files.PathOf(elsewhere), entity + " has operations over many records already");
            return false;
        }

        if (own is null)
        {
            session.WriteFile(file, BulkCode(ns, module, shape));
        }
        else
        {
            session.Skip("create", file, "exists and is kept");
        }

        EditImport(session, Path.Combine(api, module + "Endpoints.cs"), "map the operations over many " + shape.Plural, code => ModuleWiring.AddEndpointCall(code, $"endpoints.Map{entity}Bulk();", module));
        var manifest = Path.Combine(api, "module.json");
        if (session.DryRun && File.Exists(manifest) && !File.ReadAllText(manifest).Contains($"\"name\": \"{entity}\"", StringComparison.Ordinal))
        {
            // The entity that this run would add is not in the manifest yet.
            session.Record(new ReportStep("edit", manifest, "planned", "the operations over many " + shape.Plural + " and their permissions"));
        }
        else
        {
            EditImport(session, manifest, "the operations over many " + shape.Plural + " and their permissions", json => AddBulkToManifest(json, module, shape));
        }

        MarkBulkDefinition(session, files.Folder, shape);
        AddBulkTests(session, root, ns, module, shape);
        return session.Steps.Skip(before).Any(static s => s.Status is "done" or "planned");
    }

    /// <summary>The definition for the web project says <c>bulk</c>, so that the screens written from it choose rows (a definition that does not exist is left alone).</summary>
    private static void MarkBulkDefinition(Session session, string moduleFolder, BulkShape shape)
    {
        var path = WebDefinition.PathOf(moduleFolder, shape.Entity);
        if (File.Exists(path))
        {
            EditImport(session, path, "bulk in the definition of " + shape.Entity + " for the web project", json => WebDefinition.AddBulk(json, shape));
        }
    }

    private static string BulkCode(string ns, string module, BulkShape shape)
    {
        var entity = shape.Entity;
        var path = "/api/v1/" + shape.Route.Segment;
        var usings = new List<string> { "System", "Eolent.Kernel.AspNetCore", "Eolent.Kernel.Errors", ns + ".Application", "Microsoft.AspNetCore.Routing", "Microsoft.Extensions.DependencyInjection" };
        var actions = new StringBuilder();
        var load = Indented($"""
            var service = services.GetRequiredService<{entity}Service>();
            var entity = await service.GetRequiredAsync(Key(id), cancellationToken).ConfigureAwait(false);
            EolentPreconditions.CheckVersion(entity, version);
            """, 8);
        if (shape.DeletePermission is { } delete)
        {
            var answer = shape.RestorePermission is null ? "return null;" : "return entity.IsDeleted ? entity.Version : null;";
            actions.Append(Indented($$"""
                Delete = new BulkDelete
                {
                    Permission = "{{delete}}",
                    ManyPermission = "{{module}}.{{shape.Plural}}.DeleteMany",
                    Run = static async (services, id, version, cancellationToken) =>
                    {
                {{load}}
                        await service.DeleteAsync(entity, cancellationToken).ConfigureAwait(false);
                        {{answer}}
                    },
                },
                """, 12)).Append('\n');
        }

        if (shape.UpdatePermission is { } update)
        {
            usings.Add("System.Collections.Generic");
            var values = Indented(string.Join('\n', shape.Properties.Select(static p => p.ValueType is null
                ? $"{p.Name} = BulkSet.Text(set, \"{p.Wire}\", cleared),"
                : $"{p.Name} = BulkSet.Value<{p.ValueType}>(set, \"{p.Wire}\", cleared),")), 12);
            var excluded = shape.Excluded.Count == 0 ? string.Empty : "\n    Excluded = [" + string.Join(", ", shape.Excluded.Select(static e => "\"" + e + "\"")) + "],";
            actions.Append(Indented($$"""
                Change = new BulkChange
                {
                    Permission = "{{update}}",
                    ManyPermission = "{{module}}.{{shape.Plural}}.ChangeMany",
                    Request = typeof(Update{{entity}}),{{excluded}}
                    Run = static async (services, id, version, set, cancellationToken) =>
                    {
                {{load}}
                        var cleared = new HashSet<string>();
                        var change = new Update{{entity}}
                        {
                {{values}}
                            Cleared = cleared,
                        };
                        await service.UpdateAsync(entity, change, cancellationToken).ConfigureAwait(false);
                        return entity.Version;
                    },
                },
                """, 12)).Append('\n');
        }

        if (shape.RestorePermission is { } restore)
        {
            usings.Add("Eolent.Kernel.Data");
            usings.Add(ns + ".Domain");
            actions.Append(Indented($$"""
                Restore = new BulkRestore
                {
                    Permission = "{{restore}}",
                    ManyPermission = "{{module}}.{{shape.Plural}}.DeleteMany",
                    Run = static async (services, id, version, cancellationToken) =>
                        (await services.GetRequiredService<SoftDeleteOperations<EolentDbContext>>().RestoreAsync<{{entity}}>(Key(id), version, cancellationToken).ConfigureAwait(false)).Version,
                },
                """, 12)).Append('\n');
        }

        var head = string.Concat(usings.Order(StringComparer.Ordinal).Select(static u => $"using {u};\n"));
        var body = $$"""

            namespace {{ns}}.Api;

            /// <summary>
            /// Delete, change and restore of several {{shape.Plural}} in one request (spec/many-rows.md): <c>POST {{path}}/actions/delete-many</c> and its companions, all records or none. The kernel checks the request,
            /// the permissions and the limit; this says how one record is done, through the same use case as for one record.
            /// </summary>
            public static class {{entity}}Bulk
            {
                /// <summary>Maps the operations over many {{shape.Plural}}.</summary>
                public static IEndpointRouteBuilder Map{{entity}}Bulk(this IEndpointRouteBuilder endpoints)
                {
                    ArgumentNullException.ThrowIfNull(endpoints);
                    return endpoints.MapBulk(new BulkActions
                    {
                        Module = {{module}}Endpoints.Module,
                        Entity = "{{entity}}",
                        CollectionPath = "{{path}}",
                        OperationPrefix = "{{shape.OperationPrefix}}",

            """;
        const string Tail = """
                    });
                }

                private static Guid Key(string id) => Guid.TryParse(id, out var key) ? key : throw EolentException.NotFound();
            }

            """;
        return (head + body + actions + Tail).Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    // Every line that holds something, moved right; an interpolated part of a raw string keeps its own indentation otherwise.
    private static string Indented(string text, int spaces)
        => string.Join('\n', text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Select(line => line.Length == 0 ? line : new string(' ', spaces) + line));

    /// <summary>The manifest's part: the permissions of many and <c>"bulk": true</c> of the entity.</summary>
    private static string AddBulkToManifest(string json, string module, BulkShape shape)
    {
        var group = $"{module}.{shape.Plural}";
        var manifest = ParseObject(json, $"module.json is not JSON: add the permissions {group}.DeleteMany and {group}.ChangeMany and \"bulk\": true of {shape.Entity} by hand");
        var changed = false;
        var permissions = manifest["permissions"] as JsonArray;
        if (permissions is null)
        {
            permissions = [];
            manifest["permissions"] = permissions;
        }

        void Add(string name, string display)
        {
            if (permissions.Any(p => p?["name"]?.GetValue<string>() == name))
            {
                return;
            }

            var item = new JsonObject { ["name"] = name, ["displayName"] = display };
            if (permissions.Any(p => p?["name"]?.GetValue<string>() == group))
            {
                item["parent"] = group;
            }

            permissions.Add((JsonNode)item);
            changed = true;
        }

        if (shape.DeletePermission is not null)
        {
            Add(group + ".DeleteMany", (shape.RestorePermission is null ? "Delete" : "Delete and restore") + " many " + shape.Plural);
        }

        if (shape.UpdatePermission is not null)
        {
            Add(group + ".ChangeMany", "Change many " + shape.Plural);
        }

        var node = (manifest["entities"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(e => e["name"]?.GetValue<string>() == shape.Entity)
            ?? throw new InvalidOperationException($"module.json has no entity {shape.Entity}; add it to entities with \"bulk\": true by hand");
        if (node["bulk"]?.GetValueKind() != JsonValueKind.True)
        {
            node["bulk"] = true;
            changed = true;
        }

        if (!changed)
        {
            return json;
        }

        var text = manifest.ToJsonString(ModuleWiring.ManifestJson);
        return json.EndsWith('\n') ? text + "\n" : text;
    }

    // What needs no database: the wiring, the permission of many and the check of a request that is wrong as a whole. A batch itself runs on a real database only.
    private static void AddBulkTests(Session session, string root, string ns, string module, BulkShape shape)
    {
        var folder = Path.Combine(root, "tests", ns + ".Tests");
        var tests = Path.Combine(folder, shape.Entity + "BulkTests.cs");
        if (!File.Exists(Path.Combine(folder, module + "ApiHost.cs")) && !session.DryRun)
        {
            session.Skip("create", tests, "the module has no test host (" + module + "ApiHost.cs): no test was written");
            return;
        }

        if (File.Exists(tests))
        {
            session.Skip("create", tests, "exists and is kept");
            return;
        }

        var action = shape.DeletePermission is null ? "change-many" : "delete-many";
        session.WriteFile(tests, $$"""
            using System;
            using System.Collections.Generic;
            using System.Net;
            using System.Threading.Tasks;

            namespace {{ns}}.Tests;

            /// <summary>Several {{shape.Plural}} in one request: who may ask for it, and a request that is wrong as a whole. The batch itself needs a real database.</summary>
            public sealed class {{shape.Entity}}BulkTests
            {
                private static readonly Uri Operation = new("/api/v1/{{shape.Route.Segment}}/actions/{{action}}", UriKind.Relative);

                [Fact]
                public async Task A_person_without_the_permissions_is_refused()
                {
                    await using var host = new {{module}}ApiHost();
                    using var client = host.Client({{module}}ApiHost.NoRoleA, {{module}}ApiHost.TenantA);
                    using var answer = await client.PostAsync(Operation, {{module}}ApiHost.Json(new Dictionary<string, object?>()));
                    Assert.Equal(HttpStatusCode.Forbidden, answer.StatusCode);
                }

                [Fact]
                public async Task A_request_without_records_is_refused()
                {
                    await using var host = new {{module}}ApiHost();
                    using var client = host.Client({{module}}ApiHost.AdminA, {{module}}ApiHost.TenantA);
                    using var answer = await client.PostAsync(Operation, {{module}}ApiHost.Json(new Dictionary<string, object?> { ["items"] = Array.Empty<object>() }));
                    Assert.Equal(HttpStatusCode.BadRequest, answer.StatusCode);
                }
            }

            """.Replace("\r\n", "\n", StringComparison.Ordinal));
    }

    private static void BulkNext(Session session, string module, BulkShape shape)
    {
        var path = "/api/v1/" + shape.Route.Segment;
        var operations = new[] { shape.DeletePermission is null ? null : "delete-many", shape.UpdatePermission is null ? null : "change-many", shape.RestorePermission is null ? null : "restore-many" }.OfType<string>();
        var permissions = new[] { shape.DeletePermission is null ? null : $"{module}.{shape.Plural}.DeleteMany", shape.UpdatePermission is null ? null : $"{module}.{shape.Plural}.ChangeMany" }.OfType<string>();
        session.Next.Add($"POST {path}/actions/{string.Join(", ", operations)} with {{\"items\":[{{\"id\":\"...\",\"version\":\"...\"}}]}} (change-many also \"set\"): give {string.Join(" and ", permissions)} to who may; the permission for one record is needed too");
        if (shape.Excluded.Count > 0)
        {
            session.Next.Add($"change-many does not set {string.Join(", ", shape.Excluded)}");
        }
    }
}
