using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Eolent.Cli;

public sealed partial class CliApp
{
    /// <summary>
    /// <c>eolent import add --entity X</c>: the import of an entity that exists (hub ADR 0041, spec/import.md). It reads the entity from its files, writes new files and inserts at known places of the
    /// module's own; where a place is not found it says what to add by hand. <c>entity add --import</c> does the same for a new entity.
    /// </summary>
    private static async Task<string?> ImportAddAsync(Session session, Args args)
    {
        var problem = Check(args, ["entity", "module", "prefix"], 2);
        if (problem is not null)
        {
            return problem;
        }

        var entity = args.Get("entity");
        if (entity is null || !PascalName().IsMatch(entity))
        {
            return "give --entity, one word starting with a capital letter (letters and digits only)";
        }

        var root = HostWiring.FindRoot(session.WorkingDirectory);
        if (root is null)
        {
            return "no solution file found here or above; run the command inside an application (eolent new)";
        }

        var (moduleFolder, prefix, module, moduleProblem) = FindModule(root, session.WorkingDirectory, args.Get("module"), args.Get("prefix"));
        if (moduleProblem is not null)
        {
            return moduleProblem;
        }

        var ns = prefix + "." + module;
        var files = new ModuleFiles(moduleFolder, new Dictionary<string, string>(StringComparer.Ordinal));
        var (shape, shapeProblem) = ImportShape.Read(ns, module, entity, files.Read, files.Under(ns + ".Application"));
        if (shape is null)
        {
            return shapeProblem;
        }

        if (AddImport(session, root, files, prefix, module, shape) && !session.Failed)
        {
            await RunModuleTestsAsync(session, root, ns).ConfigureAwait(false);
        }

        if (!session.Failed)
        {
            ImportNext(session, prefix, module, shape, files);
            if (await AddImportButtonAsync(session, root, WebDefinition.PathOf(moduleFolder, entity), module, entity).ConfigureAwait(false))
            {
                session.Next.Add("eolent web sync   (the button calls the import, which the host's API description must have)");
                session.Next.Add("cd web && npm run typecheck && npm test");
            }
        }

        return null;
    }

    /// <summary>
    /// Puts Import from Excel into the screens written before the entity had an import, with <c>@eolent/web import</c> (which keeps what was edited). Nothing runs where there is no such screen, or where the screen
    /// has the import's file already: a button that a person took away stays away. True when the tool ran.
    /// </summary>
    private static async Task<bool> AddImportButtonAsync(Session session, string root, string definition, string module, string entity)
    {
        var web = Path.Combine(root, WebFolder);
        var screens = Path.Combine(web, "src", "modules", Kebab(module));
        if (!File.Exists(Path.Combine(screens, Kebab(entity) + ".tsx")) || File.Exists(Path.Combine(screens, Kebab(entity) + ".import.tsx")))
        {
            return false;
        }

        var version = WebTool.ApplicationVersion(root);
        if (!WebTool.CanAddImportButton(version))
        {
            session.Next.Add($"the list of {entity} has no Import from Excel button: @eolent/web {version} cannot add it; raise EolentVersion to {WebTool.FirstImportScreensRelease} or later and run `eolent web sync`");
            return false;
        }

        if (!session.DryRun && await WebTool.ProblemAsync(session, root, version).ConfigureAwait(false) is { } problem)
        {
            session.Next.Add($"the list of {entity} has no Import from Excel button: {problem}; then run `eolent web sync`");
            return false;
        }

        return await WebTool.RunAsync(session, root, version, "import", "--definition", definition, "--web", web).ConfigureAwait(false);
    }

    /// <summary>The entities that have an import and, perhaps, screens written before it: their buttons are added, as <c>import add</c> does.</summary>
    private static async Task AddImportButtonsAsync(Session session, string root)
    {
        var source = Path.Combine(root, "src");
        if (!Directory.Exists(source))
        {
            return;
        }

        foreach (var definition in Directory.EnumerateDirectories(source).Select(static m => Path.Combine(m, "entities")).Where(Directory.Exists)
            .SelectMany(static f => Directory.EnumerateFiles(f, "*.json")).Order(StringComparer.Ordinal))
        {
            string? module = null;
            string? entity = null;
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(definition));
                var json = document.RootElement;
                if (json.ValueKind == JsonValueKind.Object && json.TryGetProperty("import", out var import) && import.ValueKind == JsonValueKind.True
                    && json.TryGetProperty("module", out var m) && json.TryGetProperty("entity", out var e))
                {
                    (module, entity) = (m.GetString(), e.GetString());
                }
            }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
            {
                // Not an entity definition that can be read: eolent-web screens says so when it is asked for.
            }

            if (module is not null && entity is not null)
            {
                await AddImportButtonAsync(session, root, definition, module, entity).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The files of a module by their path relative to its folder, with the files that this run is about to write (a dry run writes none).</summary>
    private sealed class ModuleFiles(string folder, IReadOnlyDictionary<string, string> planned)
    {
        public string Folder => folder;

        public string PathOf(string relative) => Path.GetFullPath(Path.Combine(folder, relative));

        public string? Read(string relative)
        {
            var path = PathOf(relative);
            var text = planned.TryGetValue(path, out var written) ? written : File.Exists(path) ? File.ReadAllText(path) : null;
            return text?.Replace("\r\n", "\n", StringComparison.Ordinal);
        }

        public IEnumerable<string> Under(string relative)
        {
            var at = PathOf(relative);
            var onDisk = Directory.Exists(at) ? Directory.EnumerateFiles(at, "*.cs", SearchOption.AllDirectories) : [];
            return onDisk.Concat(planned.Keys.Where(p => p.StartsWith(at + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
                .Distinct(StringComparer.Ordinal)
                .Where(static p => !p.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !p.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                .Order(StringComparer.Ordinal)
                .Select(p => Path.GetRelativePath(folder, p));
        }
    }

    /// <summary>What an entity that <c>--import</c> is given for is made of, from the files the generator writes for it, or why it cannot be imported: asked before anything is written.</summary>
    private static (ImportShape? Shape, string? Problem) ImportShapeOf(string moduleFolder, string prefix, string module, EntityDefinition entity, IReadOnlyDictionary<string, ReferenceTarget> targets)
    {
        var planned = EntityGenerator.Files(prefix, module, entity)
            .ToDictionary(f => Path.GetFullPath(Path.Combine(moduleFolder, f.Path)), static f => f.Text.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparer.Ordinal);
        planned[Path.GetFullPath(WebDefinition.PathOf(moduleFolder, entity.Name))] = WebDefinition.Text(module, entity, targets);
        var files = new ModuleFiles(moduleFolder, planned);
        var ns = prefix + "." + module;
        return ImportShape.Read(ns, module, entity.Name, files.Read, files.Under(ns + ".Application"));
    }

    /// <summary>
    /// The text the generator writes for a file of an entity, or the file's own when the only difference is what the import added to it (the key's error code in the service), so that a repeat of
    /// <c>entity add</c> is not refused for an entity that has an import.
    /// </summary>
    private static string OrImported(string path, string text, string module, EntityDefinition entity)
    {
        if (entity.Key is null || entity.Lookup || !path.EndsWith(Path.DirectorySeparatorChar + entity.Name + "Service.cs", StringComparison.Ordinal) || !File.Exists(path))
        {
            return text;
        }

        var field = entity.KeyField!;
        try
        {
            var imported = Session.Normalize(path, AddKeyCatch(text.Replace("\r\n", "\n", StringComparison.Ordinal), module, entity.Name, entity.Plural, new ImportKeyShape(field, entity.KeyWithinField, false)));
            return File.ReadAllText(path) == imported ? imported : text;
        }
        catch (InvalidOperationException)
        {
            return text;
        }
    }

    /// <summary>
    /// Writes the import of an entity and wires it in; a step that is done already is left alone. True when something changed (or would, in a dry run).
    /// </summary>
    private static bool AddImport(Session session, string root, ModuleFiles files, string prefix, string module, ImportShape shape)
    {
        var before = session.Steps.Count;
        var ns = prefix + "." + module;
        var entity = shape.Entity;
        var api = files.PathOf(ns + ".Api");
        var endpointFile = Path.Combine(api, entity + "Import.cs");
        var own = files.Read($"{ns}.Api/{entity}Import.cs");
        if (own is not null && !own.Contains("MapImport(", StringComparison.Ordinal))
        {
            session.Fail($"{endpointFile} exists and is something else (an entity called {entity}Import?): map the import of {entity} by hand with endpoints.MapImport.");
            return false;
        }

        // A module may map the import by hand, in a file of its own: it is left as it is.
        var elsewhere = files.Under(ns + ".Api").FirstOrDefault(f => Path.GetFileName(f) != entity + "Import.cs"
            && files.Read(f) is { } code && code.Contains($"ImportAction<Create{entity}>", StringComparison.Ordinal));
        if (elsewhere is not null)
        {
            session.Skip("edit", files.PathOf(elsewhere), entity + " has an import already");
            return false;
        }

        if (own is null)
        {
            if (ImportCode.HasQueries(shape))
            {
                var queries = files.PathOf($"{ns}.Infrastructure/{entity}ImportQueries.cs");
                if (File.Exists(queries))
                {
                    session.Skip("create", queries, "exists and is kept");
                }
                else
                {
                    session.WriteFile(queries, ImportCode.Queries(ns, shape));
                }
            }

            session.WriteFile(endpointFile, ImportCode.Endpoint(ns, module, shape, OperationPrefix(files.Read($"{ns}.Api/{entity}Endpoints.cs") ?? string.Empty, module, shape.Plural)));
        }
        else
        {
            session.Skip("create", endpointFile, "exists and is kept");
        }

        var key = shape.Key is { Lookup: false } ? shape.Key : null;
        EditImport(session, Path.Combine(api, module + "Endpoints.cs"), "map the import of " + entity, code => ModuleWiring.AddEndpointCall(code, $"endpoints.Map{entity}Import();", module));
        if (key is not null)
        {
            AddImportTexts(session, files, ns, module, shape, key);
        }

        var manifest = Path.Combine(api, "module.json");
        if (session.DryRun && File.Exists(manifest) && !File.ReadAllText(manifest).Contains($"\"name\": \"{entity}\"", StringComparison.Ordinal))
        {
            // The entity that this run would add is not in the manifest yet.
            session.Record(new ReportStep("edit", manifest, "planned", "the import of " + entity + " and its permission"));
        }
        else
        {
            EditImport(session, manifest, "the import of " + entity + " and its permission", json => AddImportToManifest(json, module, entity, shape.Plural, key));
        }

        if (key is not null)
        {
            EditImport(session, files.PathOf($"{ns}.Application/{entity}Service.cs"), "a key that is taken is the module's own error", code => AddKeyCatch(code, module, entity, shape.Plural, key));
        }

        MarkImport(session, files.Folder, entity, shape.Key?.Field.Wire);
        AddImportTests(session, root, ns, module, shape);
        return session.Steps.Skip(before).Any(static s => s.Status is "done" or "planned");
    }

    // A file that this run would write first is not there yet in a dry run; a line end of Windows stays one.
    private static void EditImport(Session session, string path, string description, Func<string, string> change)
    {
        if (File.Exists(path))
        {
            session.Edit(path, description, text =>
            {
                if (!text.Contains("\r\n", StringComparison.Ordinal))
                {
                    return change(text);
                }

                var plain = text.Replace("\r\n", "\n", StringComparison.Ordinal);
                var changed = change(plain);
                return changed == plain ? text : changed.Replace("\n", "\r\n", StringComparison.Ordinal);
            });
        }
        else if (session.DryRun)
        {
            session.Record(new ReportStep("edit", path, "planned", description));
        }
        else
        {
            session.Record(new ReportStep("edit", path, "failed", description + ": the file does not exist"));
            session.Fail($"{path} does not exist: {description} by hand.");
        }
    }

    private static string OperationPrefix(string endpoints, string module, string plural)
    {
        var found = Regex.Match(endpoints, "EolentOperation\\([^\"\\n]*\"(?<prefix>\\w+)Create\"", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        return found.Success ? found.Groups["prefix"].Value : module.ToLowerInvariant() + plural;
    }

    private static string KeyTaken(string module, string plural, ImportKeyShape key) => $"{module}.{plural}.{key.Field.Name}Taken";

    /// <summary>Maps a unique violation of the key in the create use case to the module's own error code.</summary>
    private static string AddKeyCatch(string code, string module, string entity, string plural, ImportKeyShape key)
    {
        var error = KeyTaken(module, plural, key);
        if (code.Contains("\"" + error + "\"", StringComparison.Ordinal))
        {
            return code;
        }

        const string Commit = "        _store.Add(entity);\n        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);\n";
        // An entity with a loading operation commits in AddAsync, which its CreateAsync calls.
        var method = Regex.Match(code, $@"\bAddAsync\(\s*Create{entity}\s+(?<request>\w+)\s*,", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        method = method.Success ? method : Regex.Match(code, $@"\bCreateAsync\(\s*Create{entity}\s+(?<request>\w+)\s*,", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        var at = method.Success ? code.IndexOf(Commit, method.Index, StringComparison.Ordinal) : -1;
        var next = method.Success ? code.IndexOf("\n    }\n", method.Index, StringComparison.Ordinal) : -1;

        // The name the model gives the index, as far as a database keeps it whole (PostgreSQL: 63 characters); the table of the entity is not known here, so the end of the name is compared.
        var filter = $"exception.ConstraintName is null || exception.ConstraintName.EndsWith(\"_{key.Field.Name}\", StringComparison.Ordinal)";
        var request = method.Success ? method.Groups["request"].Value : "request";
        var replacement = "        _store.Add(entity);\n        try\n        {\n            await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);\n        }\n        catch (UniqueViolationException exception) when (" + filter + ")\n        {\n            throw EolentException.Of(\"" + error + "\", 409, (\"" + key.Field.Wire + "\", " + request + "." + key.Field.Name + "));\n        }\n\n";
        if (at < 0 || next < at)
        {
            throw new InvalidOperationException($"the commit of {entity}Service.CreateAsync is not where eolent entity add writes it; catch the unique violation of the key there by hand: catch (UniqueViolationException) {{ throw EolentException.Of(\"{error}\", 409, (\"{key.Field.Wire}\", {request}.{key.Field.Name})); }}");
        }

        code = code[..at] + replacement + code[(at + Commit.Length)..];
        code = HostWiring.AddUsing(code, "System");
        code = HostWiring.AddUsing(code, "Eolent.Kernel.Errors");
        return HostWiring.AddUsing(code, "Eolent.Kernel.Persistence");
    }

    /// <summary>The manifest's part of an import: the permission, <c>"import": true</c> of the entity and, for an entity with a key, the error code and the block that says where its texts are.</summary>
    private static string AddImportToManifest(string json, string module, string entity, string plural, ImportKeyShape? key)
    {
        var permission = $"{module}.{plural}.Import";
        var manifest = ParseObject(json, $"module.json is not JSON: add the permission {permission}, \"import\": true of {entity}" + (key is null ? string.Empty : $" and the error code {KeyTaken(module, plural, key)}") + " by hand");
        var changed = false;
        var permissions = manifest["permissions"] as JsonArray;
        if (permissions is null)
        {
            permissions = [];
            manifest["permissions"] = permissions;
        }

        if (!permissions.Any(p => p?["name"]?.GetValue<string>() == permission))
        {
            var item = new JsonObject { ["name"] = permission, ["displayName"] = "Import " + plural };
            if (permissions.Any(p => p?["name"]?.GetValue<string>() == $"{module}.{plural}"))
            {
                item["parent"] = $"{module}.{plural}";
            }

            permissions.Add((JsonNode)item);
            changed = true;
        }

        var node = (manifest["entities"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(e => e["name"]?.GetValue<string>() == entity)
            ?? throw new InvalidOperationException($"module.json has no entity {entity}; add it to entities with \"import\": true by hand");
        if (node["import"]?.GetValueKind() != JsonValueKind.True)
        {
            node["import"] = true;
            changed = true;
        }

        if (key is not null)
        {
            var code = KeyTaken(module, plural, key);
            if (manifest["errors"] is not JsonArray errors)
            {
                errors = [];
                manifest["errors"] = errors;
            }

            if (!errors.Any(e => e?["code"]?.GetValue<string>() == code))
            {
                errors.Add((JsonNode)new JsonObject { ["code"] = code, ["status"] = 409, ["description"] = $"Another {entity} has this {key.Field.Wire}.", ["arguments"] = new JsonArray(key.Field.Wire) });
                changed = true;
            }

            if (manifest["localization"] is null)
            {
                manifest["localization"] = new JsonObject { ["defaultCulture"] = "en", ["resources"] = new JsonArray("i18n/en.json") };
                changed = true;
            }
        }

        if (!changed)
        {
            return json;
        }

        var text = manifest.ToJsonString(ModuleWiring.ManifestJson);
        return json.EndsWith('\n') ? text + "\n" : text;
    }

    private static JsonObject ParseObject(string json, string problem)
    {
        try
        {
            return JsonNode.Parse(json) as JsonObject ?? throw new InvalidOperationException(problem);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException(problem);
        }
    }

    /// <summary>The texts of the key's error code in the module's default culture, and the line of the Api project that embeds them.</summary>
    private static void AddImportTexts(Session session, ModuleFiles files, string ns, string module, ImportShape shape, ImportKeyShape key)
    {
        var resource = DefaultResource(files.Read($"{ns}.Api/module.json"));
        var path = files.PathOf($"{ns}.Api/{resource}");
        var code = KeyTaken(module, shape.Plural, key);
        string Add(string json)
        {
            var texts = ParseObject(json, $"{resource} is not JSON: add {code}.Title and {code}.Detail by hand");
            if (texts.ContainsKey(code + ".Title"))
            {
                return json;
            }

            texts[code + ".Title"] = $"This {key.Field.Wire} is taken";
            texts[code + ".Detail"] = $"Another {shape.Entity} has the {key.Field.Wire} {{{key.Field.Wire}}}.";
            return texts.ToJsonString(ModuleWiring.ManifestJson) + "\n";
        }

        if (File.Exists(path))
        {
            EditImport(session, path, "the texts of " + code, Add);
        }
        else
        {
            session.WriteFile(path, Add("{}"));
        }

        EditImport(session, files.PathOf($"{ns}.Api/{ns}.Api.csproj"), "embed the texts of the module", EmbedTexts);
    }

    /// <summary>The Api project of a module with the lines that embed its texts; unchanged when it embeds them already.</summary>
    internal static string EmbedTexts(string csproj)
    {
        if (csproj.Contains("Include=\"i18n", StringComparison.Ordinal))
        {
            return csproj;
        }

        const string Item = "  <ItemGroup>\n    <EmbeddedResource Include=\"i18n\\**\\*.json\" LogicalName=\"i18n/%(RecursiveDir)%(Filename)%(Extension)\" />\n  </ItemGroup>\n\n";
        var end = csproj.LastIndexOf("</Project>", StringComparison.Ordinal);
        return end < 0
            ? throw new InvalidOperationException("no </Project>; embed the texts by hand: <EmbeddedResource Include=\"i18n\\**\\*.json\" LogicalName=\"i18n/%(RecursiveDir)%(Filename)%(Extension)\" />")
            : csproj.Insert(end, Item);
    }

    private static string DefaultResource(string? manifest)
    {
        try
        {
            var localization = manifest is null ? null : JsonNode.Parse(manifest)?["localization"];
            var culture = localization?["defaultCulture"]?.GetValue<string>();
            var resource = (localization?["resources"] as JsonArray)?.Select(static r => r?.GetValue<string>()).FirstOrDefault(r => r is not null && Path.GetFileNameWithoutExtension(r) == culture);
            return resource ?? "i18n/en.json";
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return "i18n/en.json";
        }
    }

    /// <summary>The entity's definition for the web project says <c>import: true</c>, so that a screen can offer the action, and <c>importKey</c> when a row is skipped by a key.</summary>
    private static void MarkImport(Session session, string moduleFolder, string entity, string? key)
    {
        var path = WebDefinition.PathOf(moduleFolder, entity);
        if (!File.Exists(path))
        {
            return;
        }

        EditImport(session, path, "the definition of " + entity + " for the web project: import", json =>
        {
            var definition = ParseObject(json, "the definition is not valid JSON: add \"import\": true by hand");
            // Version 1 has no optional actions: an application that reads it cannot show one.
            if ((definition["import"]?.GetValueKind() == JsonValueKind.True && (key is null || definition["importKey"] is not null)) || !(definition["definitionVersion"] is JsonValue number && number.TryGetValue<int>(out var version) && version >= 2))
            {
                return json;
            }

            definition["import"] = true;
            if (key is not null)
            {
                definition["importKey"] = key;
            }

            return definition.ToJsonString(new JsonSerializerOptions { WriteIndented = true, IndentSize = 2 }) + "\n";
        });
    }

    private static bool IsSqlServer(string root)
    {
        var file = Path.Combine(root, "eolent.json");
        try
        {
            return File.Exists(file) && JsonNode.Parse(File.ReadAllText(file))?["database"]?.GetValue<string>() == "sqlserver";
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>What the command line says about an import of a new entity: <c>--import</c>, <c>--no-import</c>, or nothing (null).</summary>
    private static bool? ImportAsked(Args args, out string? problem)
    {
        problem = args.Flag("import") && args.Flag("no-import") ? "give --import or --no-import, not both" : null;
        return args.Flag("import") ? true : args.Flag("no-import") ? false : null;
    }

    /// <summary>
    /// The import a new entity gets. <c>--import</c> asks for it and refuses with the reason it cannot be met. With nothing said, a new entity (one without a definition yet) with screens
    /// (<c>--ui</c>) has one: where it cannot be met it is left out and the report says why, and the command goes on.
    /// </summary>
    private static (ImportShape? Shape, string? Problem) ImportOfNew(Session session, Args args, string moduleFolder, string prefix, string module, EntityDefinition entity, IReadOnlyDictionary<string, ReferenceTarget> targets)
    {
        var asked = ImportAsked(args, out var both);
        if (both is not null || asked == false || (asked is null && (!args.Flag("ui") || File.Exists(WebDefinition.PathOf(moduleFolder, entity.Name)))))
        {
            return (null, both);
        }

        var (shape, problem) = ImportShapeOf(moduleFolder, prefix, module, entity, targets);
        if (asked == true)
        {
            return (shape, problem);
        }

        // A test host changed by hand that the import's tests cannot use would stop the command halfway.
        var host = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(moduleFolder)))!, "tests", prefix + "." + module + ".Tests", module + "ApiHost.cs");
        if (problem is null && File.Exists(host))
        {
            try
            {
                var code = AddHostDatabase(File.ReadAllText(host), module);
                if (shape?.Department is not null)
                {
                    AddHostDepartmentName(code);
                }
            }
            catch (InvalidOperationException e)
            {
                (shape, problem) = (null, e.Message);
            }
        }

        if (shape is null)
        {
            session.Skip("create", "the import of " + entity.Name, "left out: " + problem);
        }

        return (shape, null);
    }

    private static void AddImportTests(Session session, string root, string ns, string module, ImportShape shape)
    {
        var folder = Path.Combine(root, "tests", ns + ".Tests");
        var project = Path.Combine(folder, ns + ".Tests.csproj");
        var host = Path.Combine(folder, module + "ApiHost.cs");
        if (!File.Exists(project))
        {
            session.Skip("create", project, "the module has no test project: no test was written");
            return;
        }

        var tests = Path.Combine(folder, shape.Entity + "ImportTests.cs");
        if (File.Exists(tests))
        {
            session.Skip("create", tests, "exists and is kept");
            return;
        }

        var sqlServer = IsSqlServer(root);
        var provider = sqlServer ? "SqlServer" : "PostgreSql";
        string[] packages = ["Eolent.Kernel.Data." + provider, "Eolent.Kernel.Testing.Data." + provider];
        var inRepository = File.Exists(Path.Combine(root, "src", "Eolent.Kernel", "Eolent.Kernel.csproj"));

        // The host comes first: without its database the tests would not compile, so none is written when it cannot be changed.
        if (File.Exists(host))
        {
            if (!session.Edit(host, "a real database for the import tests", code => AddHostDatabase(code, module))
                || (shape.Department is not null && !session.Edit(host, "a named department for the import tests", AddHostDepartmentName)))
            {
                return;
            }
        }
        else if (session.DryRun)
        {
            session.Record(new ReportStep("edit", host, "planned", "a real database for the import tests"));
            if (shape.Department is not null)
            {
                session.Record(new ReportStep("edit", host, "planned", "a named department for the import tests"));
            }
        }
        else
        {
            session.Skip("create", tests, "the module has no test host (" + module + "ApiHost.cs): no test was written");
            return;
        }

        var server = Path.Combine(folder, module + "ImportServer.cs");
        if (File.Exists(server))
        {
            session.Skip("create", server, "exists and is kept");
        }
        else
        {
            session.WriteFile(server, ImportCode.Server(ns, module, sqlServer));
        }

        session.WriteFile(tests, ImportCode.Tests(ns, module, shape));
        foreach (var package in packages)
        {
            EditImport(session, project, "reference " + package, xml => inRepository ? AddProjectReference(xml, package) : AddTestPackage(xml, package));
            var props = Path.Combine(root, "Directory.Packages.props");
            if (!inRepository && File.Exists(props))
            {
                EditImport(session, props, "the version of " + package, xml => HostWiring.AddPackageVersion(xml, package));
            }
        }
    }

    private static string AddProjectReference(string csproj, string project)
    {
        var include = $"..\\..\\src\\{project}\\{project}.csproj";
        return csproj.Contains(include, StringComparison.Ordinal) ? csproj : HostWiring.AddProjectReference(csproj, include);
    }

    private static string AddTestPackage(string csproj, string package)
    {
        if (csproj.Contains($"<PackageReference Include=\"{package}\"", StringComparison.Ordinal))
        {
            return csproj;
        }

        var at = csproj.IndexOf("<PackageReference ", StringComparison.Ordinal);
        if (at < 0)
        {
            throw new InvalidOperationException($"no PackageReference to add <PackageReference Include=\"{package}\" /> beside: add it by hand");
        }

        var start = csproj.LastIndexOf('\n', at) + 1;
        return csproj.Insert(start, csproj[start..at] + $"<PackageReference Include=\"{package}\" />\n");
    }

    /// <summary>Gives the sample department of the module's test host the name alpha, so that a row can name it; a host that names departments is left alone.</summary>
    internal static string AddHostDepartmentName(string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        var plain = code.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (plain.Contains("IDepartmentNames", StringComparison.Ordinal))
        {
            return code;
        }

        const string Declared = "class Departments : IDepartmentMembership\n    {\n";
        const string Registered = "        builder.Services.AddSingleton<IDepartmentMembership, Departments>();\n";
        if (!plain.Contains(Declared, StringComparison.Ordinal) || !plain.Contains(Registered, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("the test host is not as eolent wrote it; register by hand an IDepartmentNames that knows the sample department as alpha, and run this command again");
        }

        plain = plain.Replace(Declared, """
            class Departments : IDepartmentMembership, IDepartmentNames
                {
                    public Task<IReadOnlyList<NamedDepartment>> FindActiveAsync(IReadOnlyList<string> names, IReadOnlyCollection<Guid?>? among, CancellationToken cancellationToken)
                    {
                        Guid? sample = Guid.Parse("11111111-1111-4111-8111-111111111111");
                        return Task.FromResult<IReadOnlyList<NamedDepartment>>(names.Contains("alpha") && (among is null || among.Contains(sample)) ? [new(sample.Value, "alpha")] : []);
                    }


            """.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal)
            .Replace(Registered, Registered + "        builder.Services.AddSingleton<IDepartmentNames, Departments>();\n", StringComparison.Ordinal);
        return code.Contains("\r\n", StringComparison.Ordinal) ? plain.Replace("\n", "\r\n", StringComparison.Ordinal) : plain;
    }

    /// <summary>Lets the module's test host run over a database it is given (and creates the schema there); a host that can is left alone.</summary>
    internal static string AddHostDatabase(string code, string module)
    {
        ArgumentNullException.ThrowIfNull(code);
        var plain = code.Replace("\r\n", "\n", StringComparison.Ordinal);
        var constructor = $"public {module}ApiHost(Action<DbContextOptionsBuilder>? database = null)";
        if (plain.Contains(constructor, StringComparison.Ordinal))
        {
            return code;
        }

        var declared = $"public {module}ApiHost()";
        const string Memory = "        var database = Guid.NewGuid().ToString();\n        builder.Services.AddEolentData<Context>((_, options) => options.UseInMemoryDatabase(database));\n";
        const string Built = "        _app = builder.Build();\n";
        if (!plain.Contains(declared, StringComparison.Ordinal) || !plain.Contains(Memory, StringComparison.Ordinal) || !plain.Contains(Built, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"the test host is not as eolent wrote it; give it by hand a constructor {constructor} that configures the data layer with it (when given) and then creates the schema (Database.EnsureCreated()), and run this command again");
        }

        plain = plain.Replace(declared, constructor, StringComparison.Ordinal)
            .Replace(Memory, "        var memory = Guid.NewGuid().ToString();\n        builder.Services.AddEolentData<Context>((_, options) =>\n        {\n            if (database is null)\n            {\n                options.UseInMemoryDatabase(memory);\n            }\n            else\n            {\n                database(options);\n            }\n        });\n", StringComparison.Ordinal)
            .Replace(Built, Built + "        if (database is not null)\n        {\n            using var schema = _app.Services.CreateScope();\n            schema.ServiceProvider.GetRequiredService<EolentDbContext>().Database.EnsureCreated();\n        }\n\n", StringComparison.Ordinal);
        return code.Contains("\r\n", StringComparison.Ordinal) ? plain.Replace("\n", "\r\n", StringComparison.Ordinal) : plain;
    }

    private static void ImportNext(Session session, string prefix, string module, ImportShape shape, ModuleFiles files)
    {
        var path = "/api/v1/" + shape.Route.Segment;
        session.Next.Add($"POST {path}/actions/import with {{\"dryRun\":true,\"rows\":[...]}} checks rows and \"dryRun\":false creates them; it takes {module}.{shape.Plural}.Import and {module}.{shape.Plural}.Create");
        foreach (var link in shape.Links.Where(static l => l.Name is not null))
        {
            var name = link.Name!;
            var by = name.Kind == ImportNameKind.Lookup ? "code or name" : (name.Kind == ImportNameKind.Key ? "key, " : string.Empty) + char.ToLowerInvariant(name.Property[0]) + name.Property[1..];
            session.Next.Add($"a row names the {link.Target} of {char.ToLowerInvariant(link.Property[0]) + link.Property[1..]} by \"{link.Text}\": its {by}");
        }

        if (shape.Department is not null)
        {
            session.Next.Add("a row names the department of departmentId by \"department\": its name, among the departments the caller may name");
        }

        foreach (var note in shape.Notes)
        {
            session.Next.Add(note);
        }

        if (shape.Key is null && files.Read($"{prefix}.{module}.Application/{shape.Entity}Service.cs") is { } service && service.Contains($"{shape.Entity}Info(entity.Id, entity.Id.ToString(", StringComparison.Ordinal))
        {
            session.Next.Add($"a {shape.Entity} is named by a short id, which no import can look up: a row of another entity gives its id");
        }

        session.Next.Add($"when creating a {shape.Entity} does something that the unit of work cannot undo (a call to another service), take the import out again: a check of an import rolls back the database only");
        session.Next.Add($"dotnet test tests/{prefix}.{module}.Tests   (the import tests need Docker: without it they are skipped, in CI they fail; this command did not run them)");
    }
}
