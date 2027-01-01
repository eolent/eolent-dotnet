using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Eolent.Cli;

public sealed partial class CliApp
{
    /// <summary>What a person is told before the files change (docs/plans/soft-delete-generator.md decision 4).</summary>
    internal const string SoftDeleteSentence = "from now on a delete keeps the row: it is hidden and can be restored or purged";

    /// <summary>
    /// <c>eolent entity soft-delete &lt;Module&gt; &lt;Entity&gt;</c>: makes the delete of an entity that exists keep the row (hub ADR 0039). It converts the delete the entity has (the generated one, or a hand-written one with
    /// the same pieces); it never adds a delete. Every anchor is checked before a file is written, so a hand-written change that cannot be found stops the command with the line to change and nothing is half-done.
    /// </summary>
    private static async Task<string?> EntitySoftDeleteAsync(Session session, Args args)
    {
        var problem = Check(args, ["prefix", "web"], 4);
        if (problem is not null)
        {
            return problem;
        }

        var module = args.Positional[2];
        var entity = args.Positional[3];
        if (!PascalName().IsMatch(module) || !PascalName().IsMatch(entity))
        {
            return "give the module and the entity as one word each, starting with a capital letter (letters and digits only)";
        }

        var root = HostWiring.FindRoot(session.WorkingDirectory);
        if (root is null)
        {
            return "no solution file found here or above; run the command inside an application (eolent new)";
        }

        var (moduleFolder, prefix, _, moduleProblem) = FindModule(root, session.WorkingDirectory, module, args.Get("prefix"));
        if (moduleProblem is not null)
        {
            return moduleProblem;
        }

        // The application's web project, if it has one: its screens say what a delete does, so they change with it.
        var web = WebProject(root, session.WorkingDirectory, args.Get("web"), out var webProblem);
        if (webProblem is not null && args.Get("web") is not null)
        {
            return webProblem;
        }

        var ns = prefix + "." + module;
        var api = Path.Combine(moduleFolder, ns + ".Api");
        var endpointsPath = Path.Combine(api, entity + "Endpoints.cs");
        var servicePath = Path.Combine(moduleFolder, ns + ".Application", entity + "Service.cs");
        if (!File.Exists(endpointsPath) || !File.Exists(servicePath))
        {
            return $"the module {module} has no entity {entity} (no {entity}Endpoints.cs and {entity}Service.cs): add it first with eolent entity add {entity} --module {module} --delete";
        }

        var text = File.ReadAllText(endpointsPath);
        var plural = CliApp.ReadPermission(module, text).Groups["plural"].Value;
        if (plural.Length == 0)
        {
            session.Fail($"{endpointsPath} does not look like the endpoints of an entity made by eolent entity add (its Read permission): make the delete keep the row by hand (docs/plans/soft-delete.md).");
            return null;
        }

        if (File.Exists(Path.Combine(api, entity + "Lines.cs")))
        {
            return $"{entity} has lines, and this command does not convert a record with lines: add the soft delete to it by hand (the class, the manifest and the endpoints as eolent entity add --delete writes them; its restore answers the record with its lines, {entity}Endpoints.DocumentAsync)";
        }

        var route = ApiRoute.Read(text, entity, plural);
        if (!text.Contains($"MapDelete(\"/api/v1/{route.Segment}/{{", StringComparison.Ordinal))
        {
            return $"{entity} has no delete operation: write the delete first (eolent entity add {entity} --module {module} --delete for a new entity), then run this";
        }

        var edits = SoftDeleteEdits(prefix, module, entity, plural, route, moduleFolder, root);
        var missing = edits.FirstOrDefault(static e => !File.Exists(e.Path) && e.Required);
        if (missing is not null)
        {
            session.Fail($"{missing.Path} does not exist: {missing.Description}");
            return null;
        }

        // Every change is made in memory first: one that cannot be made stops the command before any file is written.
        foreach (var edit in edits.Where(static e => File.Exists(e.Path)))
        {
            try
            {
                _ = edit.Change(File.ReadAllText(edit.Path));
            }
            catch (Exception exception) when (exception is InvalidOperationException or JsonException)
            {
                session.Fail($"{edit.Path}: {exception.Message}");
                return null;
            }
        }

        var screens = web is not null && File.Exists(WebDefinition.PathOf(moduleFolder, entity)) && WebTool.CanConvertScreens(WebTool.ApplicationVersion(root));
        if (screens && !session.DryRun && await WebTool.ProblemAsync(session, root, WebTool.ApplicationVersion(root)).ConfigureAwait(false) is { } nodeProblem)
        {
            session.Fail(nodeProblem);
            return null;
        }

        var already = edits.Where(static e => File.Exists(e.Path)).All(static e => e.Change(File.ReadAllText(e.Path)) == File.ReadAllText(e.Path));
        if (!already)
        {
            session.Next.Add(SoftDeleteSentence);
        }

        foreach (var edit in edits)
        {
            if (File.Exists(edit.Path))
            {
                session.Edit(edit.Path, edit.Description, edit.Change);
            }
            else
            {
                session.Skip("edit", edit.Path, "the file does not exist: " + edit.Description);
            }
        }

        MarkSoftDefinition(session, moduleFolder, entity);
        if (session.Failed)
        {
            return null;
        }

        if (screens)
        {
            // The code is written by now: a failure here is in the report, and the hints below are said all the same.
            await ConvertScreensAsync(session, root, web!, moduleFolder, entity).ConfigureAwait(false);
        }
        else if (web is not null)
        {
            session.Next.Add(File.Exists(WebDefinition.PathOf(moduleFolder, entity))
                ? $"the screens of {entity} still say that a removed record is gone for good: this application's @eolent/web ({WebTool.ApplicationVersion(root)}) cannot change them; raise EolentVersion to {WebTool.FirstSoftDeleteScreensRelease} or later and run this command again"
                : $"{entity} has no definition for the web project ({WebDefinition.PathOf(moduleFolder, entity)}), so screens of it were not changed: check that none says that a removed record is gone for good");
        }

        await RunModuleTestsAsync(session, root, ns).ConfigureAwait(false);

        // The hints say what the entity is now, not what this run changed: a repeat (after a failed test run, say) names the migration again, and a failed test run does not hide it.
        if (File.Exists(Path.Combine(moduleFolder, ns + ".Api", entity + "Bulk.cs")))
        {
            session.Next.Add($"{entity}Bulk.cs was written for the delete for good: delete it and run eolent bulk add {module} {entity} again, so that delete-many answers the new versions and restore-many is there");
        }

        session.Next.Add($"eolent migrations add SoftDelete{entity}   (three columns: IsDeleted, DeletedAt, DeletedBy; existing rows are not deleted)");
        session.Next.Add($"a person with {module}.{plural}.Restore or .Purge lists the deleted rows (GET /api/v1/{route.Segment}?filter[deleted]=true) and restores or purges one (POST .../actions/restore, .../actions/purge); the administrator holds both");
        session.Next.Add($"the unique index of {entity} keeps a deleted row's key: a new record with it is refused until the deleted one is purged (the retention period is the setting Jobs.SoftDelete.RetentionDays)");

        return null;
    }

    /// <summary>Brings the screens written while the delete was for good to the soft delete, with <c>@eolent/web soft-delete</c> (which keeps what was edited).</summary>
    private static async Task ConvertScreensAsync(Session session, string root, string web, string moduleFolder, string entity)
    {
        var definition = WebDefinition.PathOf(moduleFolder, entity);
        if (await WebTool.RunAsync(session, root, WebTool.ApplicationVersion(root), "soft-delete", "--definition", definition, "--web", web).ConfigureAwait(false))
        {
            session.Next.Add("eolent web sync   (the screens call restore and purge, which the host's API description must have)");
            session.Next.Add("cd web && npm run typecheck && npm test");
        }
    }

    private sealed record SoftEdit(string Path, string Description, Func<string, string> Change, bool Required = true);

    private static SoftEdit[] SoftDeleteEdits(string prefix, string module, string entity, string plural, ApiRoute route, string moduleFolder, string root)
    {
        var ns = prefix + "." + module;
        var tests = Path.Combine(root, "tests", ns + ".Tests");
        string Snippet(string name) => EntityGenerator.SoftSnippetText(name, prefix, module, entity, plural, route) + "\n";
        var lower = entity.ToLowerInvariant();
        return
        [
            new(Path.Combine(moduleFolder, ns + ".Domain", entity + ".cs"), "the class keeps its row when deleted (ISoftDeletable)", code => SoftDomain(code, entity)),
            new(Path.Combine(moduleFolder, ns + ".Application", entity + "Store.cs"), "the store lists the deleted rows", code => SoftOnce(code, "ListDeletedAsync(", "void Remove(" + entity + " entity);\n", Snippet("SoftStore"), true)),
            new(Path.Combine(moduleFolder, ns + ".Application", entity + "Service.cs"), "the service lists the deleted rows", code => SoftServiceCode(code, Snippet("SoftService"))),
            new(Path.Combine(moduleFolder, ns + ".Infrastructure", entity + "Store.cs"), "the model index and the deleted list of the store", code => SoftInfra(code, entity, Snippet(code.Contains(entity + "Order.Properties", StringComparison.Ordinal) ? "SoftInfra" : "SoftInfraNewestFirst"))),
            new(Path.Combine(moduleFolder, ns + ".Api", entity + "Endpoints.cs"), "restore, purge, the deleted list and the deleted fields", code => SoftEndpoints(code, module, entity, plural, Snippet("SoftMap"))),
            new(Path.Combine(moduleFolder, ns + ".Api", "module.json"), "the Restore and Purge permissions and softDelete in the manifest", json => SoftManifest(json, module, entity, plural)),
            new(Path.Combine(tests, "Memory" + entity + "Store.cs"), "the test store lists the deleted rows", code => SoftOnce(code, "ListDeletedAsync(", "public void Remove(" + entity + " entity) => Rows.Remove(entity);\n", Snippet("SoftFake"), true), false),
            new(Path.Combine(tests, entity + "StoreTests.cs"), "a store test for a deleted row", code => SoftLast(code, "A_deleted_row_is_hidden_from_the_list_and_listed_as_deleted", Snippet("SoftStoreTest")), false),
            new(Path.Combine(tests, entity + "ApiTests.cs"), "an API test for delete, restore and purge", code => SoftApiTests(code, lower, ApiTestSnippet(prefix, module, entity, plural, route)), false),
        ];
    }

    private static string ApiTestSnippet(string prefix, string module, string entity, string plural, ApiRoute route)
        => EntityGenerator.SoftSnippetText("SoftApiTest", prefix, module, entity, plural, route);

    private static string SoftDomain(string code, string entity)
    {
        if (code.Contains("ISoftDeletable", StringComparison.Ordinal))
        {
            return code;
        }

        var declaration = Regex.Match(code, @"(public (?:sealed )?(?:partial )?class " + Regex.Escape(entity) + @"\b[^\r\n{]*?)(\r?\n)\{", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        if (!declaration.Success)
        {
            throw new InvalidOperationException($"no \"class {entity}\" found; add the interface by hand: class {entity} : ..., ISoftDeletable");
        }

        code = code.Remove(declaration.Groups[1].Index, declaration.Groups[1].Length).Insert(declaration.Groups[1].Index, declaration.Groups[1].Value + (declaration.Groups[1].Value.Contains(':', StringComparison.Ordinal) ? ", ISoftDeletable" : " : ISoftDeletable"));
        const string Properties = "\n    /// <summary>Whether the row is deleted: a delete keeps it, hidden, until it is restored or purged (hub ADR 0039). The data layer sets it.</summary>\n    public bool IsDeleted { get; set; }\n\n    /// <summary>When the row was deleted; the data layer sets it.</summary>\n    public DateTimeOffset? DeletedAt { get; set; }\n\n    /// <summary>Who deleted the row (null when the system did); the data layer sets it.</summary>\n    public Guid? DeletedBy { get; set; }\n";
        // Where the generator puts them: before the concurrency token; a class written by hand gets them at its end.
        var version = code.IndexOf("    /// <summary>The concurrency token", StringComparison.Ordinal);
        if (version >= 0)
        {
            return code.Insert(version, Properties.TrimStart('\n') + "\n");
        }

        var last = code.LastIndexOf('}');
        if (last < 0)
        {
            throw new InvalidOperationException("no closing brace found; add IsDeleted, DeletedAt and DeletedBy by hand");
        }

        return code.Insert(last, Properties);
    }

    // Inserts the snippet after the anchor line, unless the text has the marker already.
    private static string SoftOnce(string code, string marker, string anchor, string snippet, bool after)
    {
        if (code.Contains(marker, StringComparison.Ordinal))
        {
            return code;
        }

        var at = code.IndexOf(anchor, StringComparison.Ordinal);
        if (at < 0)
        {
            throw new InvalidOperationException($"no \"{anchor.Trim()}\" found; add by hand:{snippet.TrimEnd()}");
        }

        return code.Insert(at + (after ? anchor.Length : 0), snippet);
    }

    // Puts the snippet before the closing brace of the file's last type.
    private static string SoftLast(string code, string marker, string snippet)
    {
        if (code.Contains(marker, StringComparison.Ordinal))
        {
            return code;
        }

        var last = code.LastIndexOf('}');
        if (last < 0)
        {
            throw new InvalidOperationException($"no closing brace found; add by hand:{snippet.TrimEnd()}");
        }

        return code.Insert(last, snippet);
    }

    // Where the generator puts it: before the count of the live rows; a service written by hand gets it at its end.
    private static string SoftServiceCode(string code, string snippet)
    {
        const string Count = "    /// <summary>How many rows of the current tenant pass the filter.</summary>";
        var at = code.IndexOf(Count, StringComparison.Ordinal);
        return code.Contains("ListDeletedAsync(", StringComparison.Ordinal) ? code : at >= 0 ? code.Insert(at, snippet.TrimStart('\n') + "\n") : SoftLast(code, "ListDeletedAsync(", snippet);
    }

    private static string SoftInfra(string code, string entity, string snippet)
    {
        if (!code.Contains("e.IsDeleted", StringComparison.Ordinal))
        {
            const string Index = "            entity.HasIndex(static e => new { e.TenantId, e.IsDeleted });\n";
            var first = code.LastIndexOf("            entity.HasIndex(", StringComparison.Ordinal);
            var firstEnd = first < 0 ? -1 : code.IndexOf('\n', first) + 1;
            code = firstEnd > 0 ? code.Insert(firstEnd, Index) : InsertAfter(code, "entity.HasKey(static e => e.Id);\n", Index);
        }

        const string Remove = "_context.Set<";
        if (code.Contains("ListDeletedAsync(", StringComparison.Ordinal))
        {
            return code;
        }

        var at = code.IndexOf(Remove + entity + ">().Remove(entity);\n    }\n", StringComparison.Ordinal);
        if (at < 0)
        {
            throw new InvalidOperationException($"no \"_context.Set<{entity}>().Remove(entity);\" found in the store's Remove; add ListDeletedAsync and CountDeletedAsync by hand:{snippet.TrimEnd()}");
        }

        var end = code.IndexOf("    }\n", at, StringComparison.Ordinal) + "    }\n".Length;
        return code.Insert(end, snippet);
    }

    private static string SoftEndpoints(string code, string module, string entity, string plural, string mapSnippet)
    {
        if (code.Contains("MapSoftDeleteActions(", StringComparison.Ordinal))
        {
            return code;
        }

        // The usings.
        foreach (var line in new[] { "using Eolent.Kernel.Data;", "using Microsoft.Extensions.DependencyInjection;" })
        {
            if (!code.Contains(line, StringComparison.Ordinal))
            {
                code = InsertAfter(code, "using Eolent.Kernel.AspNetCore;\n", line + "\n");
            }
        }

        // The response record and Show.
        var record = Regex.Match(code, @"(public sealed record " + entity + @"Response\([^\r\n]*UpdatedAt)\);", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        if (!record.Success)
        {
            throw new InvalidOperationException($"no \"record {entity}Response(... UpdatedAt)\" found; add DateTimeOffset? DeletedAt and Guid? DeletedBy to the end of it by hand");
        }

        code = code.Insert(record.Groups[1].Index + record.Groups[1].Length, ", DateTimeOffset? DeletedAt, Guid? DeletedBy");

        // An entity with long text has an item of its own for its lists, and a second method that makes it: both get the two values too.
        const string Shown = "entity.UpdatedAt);\n";
        const string ShownDeleted = "entity.UpdatedAt, entity.DeletedAt, entity.DeletedBy);\n";
        var listItem = Regex.Match(code, @"(public sealed record " + entity + @"ListItem\([^\r\n]*UpdatedAt)\);", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        if (listItem.Success)
        {
            code = code.Insert(listItem.Groups[1].Index + listItem.Groups[1].Length, ", DateTimeOffset? DeletedAt, Guid? DeletedBy");
            if (code.Split(Shown).Length != 3)
            {
                throw new InvalidOperationException($"the Show and the Item of {entity}: add entity.DeletedAt, entity.DeletedBy to the end of both by hand");
            }

            code = code.Replace(Shown, ShownDeleted, StringComparison.Ordinal);
        }
        else
        {
            code = ReplaceOnce(code, Shown, ShownDeleted, $"the Show of {entity}: add entity.DeletedAt, entity.DeletedBy to its end");
        }


        // The list: the deleted filter, the deleted rows.
        var filterable = Regex.Match(code, @"Filterable = \[[^\r\n]*\],", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        if (!filterable.Success)
        {
            throw new InvalidOperationException("no \"Filterable = [...],\" in the list spec found; add SoftDeleteEndpoints.DeletedFilter to it by hand");
        }

        code = code.Insert(filterable.Index + filterable.Length - 2, ", SoftDeleteEndpoints.DeletedFilter");
        code = ReplaceOnce(code, "        var sort = request.Sort[0];\n", $"        var sort = request.Sort[0];\n        // filter[deleted]=true lists the deleted rows (403 unless the caller may restore or purge); false is no filter.\n        var deleted = await SoftDeleteEndpoints.RequestsDeletedAsync(context, request, \"{module}.{plural}.Restore\", \"{module}.{plural}.Purge\").ConfigureAwait(false);\n\n", "the list handler: after var sort = request.Sort[0]; add the deleted check (see the generated code of a new entity)");
        // A list made since it can be sorted takes the search and the order in its filter, so the deleted list has them too; only an older one needs what follows.
        var ordered = code.Contains(entity + "Order.Properties", StringComparison.Ordinal);
        const string Shortcut = "sort.Property == \"sortOrder\" && !sort.Descending && request.Search is null)";
        if (!ordered && code.Contains("\"sortOrder\"", StringComparison.Ordinal))
        {
            // A lookup lists by its order through a shortcut that reads live rows only: the deleted list must not take it.
            code = ReplaceOnce(code, Shortcut, Shortcut[..^1] + " && !deleted)", "the sortOrder shortcut of the list: add && !deleted to its condition");
        }
        var filter = Regex.Match(code, @"        var filter = new " + entity + @"Filter\([^\r\n]*\);\n", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        if (!ordered && !filter.Success)
        {
            throw new InvalidOperationException($"no \"var filter = new {entity}Filter(...)\" found in the list handler; refuse q with filter[deleted]=true by hand");
        }

        code = ordered ? code : code.Insert(filter.Index + filter.Length, "        // The deleted rows have no search (and no other order than newest first): q with filter[deleted]=true is refused, not ignored.\n        if (deleted && request.Search is not null)\n        {\n            throw new EolentValidationException([ValidationItem.InvalidParameter(\"q\")]);\n        }\n\n");
        // A lookup has a second handler (ListInOrderAsync) with the same total: the first one is the handler of the list.
        const string Total = "await service.CountAsync(filter, context.RequestAborted).ConfigureAwait(false) : null;";
        var total = code.IndexOf(Total, StringComparison.Ordinal);
        if (total < 0)
        {
            throw new InvalidOperationException("not found: \"" + Total + "\"; change by hand: the total of the list: use CountDeletedAsync when deleted");
        }

        code = code.Remove(total, Total.Length).Insert(total, "await (deleted ? service.CountDeletedAsync(filter, context.RequestAborted) : service.CountAsync(filter, context.RequestAborted)).ConfigureAwait(false) : null;");
        code = ReplaceOnce(code, "await service.ListAsync(request.Limit, after, filter, context.RequestAborted).ConfigureAwait(false);", "await (deleted ? service.ListDeletedAsync(request.Limit, after, filter, context.RequestAborted) : service.ListAsync(request.Limit, after, filter, context.RequestAborted)).ConfigureAwait(false);", "the page of the list: use ListDeletedAsync when deleted");

        // The delete operation's description and the restore and purge.
        var operation = $"\"{module.ToLowerInvariant()}{plural}Delete\"";
        var op = code.IndexOf(operation, StringComparison.Ordinal);
        if (op < 0)
        {
            throw new InvalidOperationException($"no operation {operation} found; map restore and purge by hand after the delete (MapSoftDeleteActions)");
        }

        code = code.Replace($"\"Delete a {entity}.\"", $"\"Delete a {entity}: it is hidden and can be restored until the retention period ends.\"", StringComparison.Ordinal);
        var produces = code.IndexOf(".Produces(StatusCodes.Status204NoContent);\n", op, StringComparison.Ordinal);
        if (produces < 0)
        {
            throw new InvalidOperationException($"no \".Produces(StatusCodes.Status204NoContent);\" after the delete operation found; map restore and purge after it by hand (MapSoftDeleteActions)");
        }

        return code.Insert(produces + ".Produces(StatusCodes.Status204NoContent);\n".Length, mapSnippet);
    }

    private static string ReplaceOnce(string code, string old, string replacement, string byHand)
    {
        var at = code.IndexOf(old, StringComparison.Ordinal);
        if (at < 0 || code.IndexOf(old, at + 1, StringComparison.Ordinal) >= 0)
        {
            throw new InvalidOperationException($"not found exactly once: \"{old.Trim()}\"; change by hand: {byHand}");
        }

        return code.Remove(at, old.Length).Insert(at, replacement);
    }

    private static string SoftManifest(string json, string module, string entity, string plural)
    {
        JsonObject root;
        try
        {
            root = JsonNode.Parse(json) as JsonObject ?? throw new InvalidOperationException("module.json is not a JSON object");
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException("module.json is not JSON: " + exception.Message);
        }

        var permissions = root["permissions"] as JsonArray ?? throw new InvalidOperationException("module.json has no permissions");
        var group = $"{module}.{plural}";
        foreach (var (suffix, display) in new[] { ("Restore", "Restore deleted "), ("Purge", "Purge deleted ") })
        {
            if (!permissions.Any(p => p?["name"]?.GetValue<string>() == group + "." + suffix))
            {
                permissions.Add(new JsonObject { ["name"] = group + "." + suffix, ["displayName"] = display + plural, ["parent"] = group });
            }
        }

        var node = (root["entities"] as JsonArray)?.FirstOrDefault(n => n?["name"]?.GetValue<string>() == entity) as JsonObject
            ?? throw new InvalidOperationException($"module.json has no entity {entity}");
        node["softDelete"] = true;
        var text = root.ToJsonString(ModuleWiring.ManifestJson);
        return json.EndsWith('\n') ? text + "\n" : text;
    }

    private static string SoftApiTests(string code, string lower, string snippet)
    {
        if (code.Contains("_hidden_listed_as_deleted_restored_and_purged", StringComparison.Ordinal))
        {
            return code;
        }

        if (!code.Contains("using System.Net.Http;", StringComparison.Ordinal))
        {
            code = "using System.Net.Http;\n" + code;
        }

        var anchor = "    [Fact]\n    public async Task A_person_without_the_permission_is_refused()";
        var at = code.IndexOf(anchor, StringComparison.Ordinal);
        if (at < 0)
        {
            at = code.LastIndexOf('}');
            return at < 0 ? throw new InvalidOperationException("no place for the API test found; copy the test of a new entity made with --delete") : code.Insert(at, snippet + "\n");
        }

        // The snippet starts with a blank line and ends before the next test's own [Fact].
        return code.Insert(at, snippet.TrimStart('\n') + "\n\n");
    }

    /// <summary>The definition for the web project says <c>softDelete: true</c>, so that its screens can offer restore (a definition that does not exist is left alone).</summary>
    private static void MarkSoftDefinition(Session session, string moduleFolder, string entity)
    {
        var path = WebDefinition.PathOf(moduleFolder, entity);
        if (!File.Exists(path))
        {
            return;
        }

        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(File.ReadAllText(path));
        }
        catch (JsonException)
        {
            session.Next.Add($"{path} is not valid JSON, so it was not marked: add \"softDelete\": true by hand");
            return;
        }

        if (parsed is not JsonObject definition || definition["softDelete"] is JsonValue flag && flag.TryGetValue<bool>(out var marked) && marked)
        {
            return;
        }

        definition["softDelete"] = true;
        session.ReplaceFile(path, definition.ToJsonString(new JsonSerializerOptions { WriteIndented = true, IndentSize = 2 }) + "\n", "the definition of " + entity + " for the web project: softDelete");
    }
}
