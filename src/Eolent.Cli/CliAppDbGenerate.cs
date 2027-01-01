using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Cli.Db;

namespace Eolent.Cli;

/// <summary><c>eolent db import --generate</c>: the module over the tables of an answered report. It asks nothing of the database.</summary>
public sealed partial class CliApp
{
    private static readonly string[] DatabaseOptions = ["connection", "provider", "schema", "tables", "describe", "driver"];

    private static async Task<string?> DbGenerateAsync(Session session, Args args, string module)
    {
        if (DatabaseOptions.FirstOrDefault(o => args.Get(o) is not null) is { } unused)
        {
            return $"--generate reads import/{module}.import.json and asks nothing of the database: leave out --{unused}";
        }

        if (module.AsSpan(1).ContainsAnyInRange('A', 'Z'))
        {
            return $"a module name is one word with a capital only at the start ({module} is not): the manifest name is the lower-case name, so its permissions could not match";
        }

        var root = HostWiring.FindRoot(session.WorkingDirectory);
        if (root is null)
        {
            return "no solution file found here or above; run the command inside an application (eolent new)";
        }

        var file = Path.Combine(session.WorkingDirectory, "import", module + ".import.json");
        if (!File.Exists(file))
        {
            session.Fail($"there is no {file}: run eolent db import --module {module} first and answer what it asks");
            return null;
        }

        // Everything is read, checked and built before anything is written: a failure after the template has run would leave a half module that a repeat refuses to touch.
        if (await ReadReportAsync(session, file).ConfigureAwait(false) is not { } model)
        {
            return null;
        }

        NameUnreachable(session, model.Report);

        string? hostProblem = null;
        var host = args.Get("host") is { } given ? Path.GetFullPath(given, session.WorkingDirectory) : HostWiring.FindHostProject(root, out hostProblem);
        if (host is null && hostProblem is not null)
        {
            return hostProblem;
        }

        if (host is not null && !File.Exists(host))
        {
            return "the host project " + host + " does not exist; name it with --host or run the command in the application.";
        }

        var importFolder = Path.Combine(session.WorkingDirectory, "import");
        var recordFile = GeneratedRecord.PathOf(importFolder, module);
        GeneratedRecord? record;
        try
        {
            record = File.Exists(recordFile) ? GeneratedRecord.Parse(await File.ReadAllTextAsync(recordFile).ConfigureAwait(false), recordFile) : null;
        }
        catch (ImportException exception)
        {
            session.Fail(exception.Message);
            return null;
        }

        var inRepository = File.Exists(Path.Combine(root, "src", "Eolent.Kernel", "Eolent.Kernel.csproj"));
        var external = args.Get("external") is not null ? args.Flag("external") : !inRepository;
        var prefix = args.Get("prefix") ?? record?.Prefix ?? (host is not null ? Path.GetFileNameWithoutExtension(host).Replace(".Host", string.Empty, StringComparison.Ordinal) : inRepository ? "Eolent" : null);
        if (prefix is null)
        {
            return "give --prefix (no host project to take it from)";
        }

        var projectFolder = Path.Combine(root, "src", prefix + "." + module);
        // A record without its module is of code that was moved away: the module is generated anew.
        var repeat = Directory.Exists(projectFolder) && record is not null;
        if (repeat && (record!.Prefix != prefix || (args.Get("external") is not null && record.External != external)))
        {
            return $"the module was generated with --prefix {record.Prefix} --external {(record.External ? "true" : "false")}: leave them out";
        }

        external = repeat ? record!.External : external;
        if (Directory.Exists(projectFolder) && record is null)
        {
            session.Fail($"{projectFolder} exists and there is no {recordFile} that says what of it was generated: code is never rewritten without that, so nothing of it is changed. Move it away, or import into another --module");
            return null;
        }

        var missing = model.OtherModules.FirstOrDefault(m => !Directory.Exists(Path.Combine(root, "src", prefix + "." + m)));
        if (missing is not null)
        {
            session.Fail($"the records refer to the module {missing}, which is not in the application: generate it first (eolent db import --module {missing} --generate)");
            return null;
        }

        var tests = Path.Combine(root, "tests", prefix + "." + module + ".Tests");
        if (Installed(session, root, prefix, model.OtherModules) is not { } installed)
        {
            return null;
        }

        var (others, readable) = await ModelsAsync(session, importFolder, installed).ConfigureAwait(false);
        if (!readable)
        {
            return null;
        }

        // A host that issues its own tokens and has nothing that answers "what may I do" gets the endpoint from this module, or the web project cannot sign anyone in.
        var program = host is null ? null : Path.Combine(Path.GetDirectoryName(host)!, "Program.cs");
        var access = repeat ? record!.Access : program is not null && HostWiring.NeedsAccessEndpoint(program);
        IReadOnlyList<GenFile> files;
        try
        {
            files = ImportGenerator.Files(prefix, model, VersionToken,
                (other, entity) => WebDefinition.Target(Path.Combine(root, "src", prefix + "." + other), entity), installed, others, access);
        }
        catch (ImportException exception)
        {
            session.Fail($"{file}: {exception.Message}");
            return null;
        }
        catch (Exception exception) when (exception is InvalidOperationException or KeyNotFoundException or NullReferenceException or ArgumentException)
        {
            session.Fail($"{file} is damaged ({exception.Message}): run the import again or correct it");
            return null;
        }

        string Target(GenFile generated) => Path.GetFullPath(Path.Combine(generated.Test ? tests : projectFolder, generated.Path));
        if (!repeat && files.Select(Target).FirstOrDefault(File.Exists) is { } there)
        {
            session.Fail($"{there} exists, and generated code is never rewritten: move it away, or import into another --module");
            return null;
        }

        // The screens are asked for: the web project and Node are there before anything is written.
        string? web = null;
        if (args.Flag("ui"))
        {
            web = WebProject(root, session.WorkingDirectory, args.Get("web"), out var webProblem);
            if (webProblem is not null)
            {
                return webProblem;
            }

            if (!session.DryRun && await WebTool.ProblemAsync(session, root, WebTool.ApplicationVersion(root)).ConfigureAwait(false) is { } nodeProblem)
            {
                session.Fail(nodeProblem);
                return null;
            }
        }

        var manifestFile = Path.Combine(projectFolder, $"{prefix}.{module}.Api", "module.json");
        var next = new GeneratedRecord { Prefix = prefix, External = external, Access = access, Report = model.Report };
        string Relative(string path) => Path.GetRelativePath(root, path).Replace('\\', '/');
        var newEntities = model.Entities;
        var first = model.Entities[0];
        if (repeat)
        {
            var before = OldModel(record!.Report);
            newEntities = [.. model.Entities.Where(e => before is null || before.Entities.All(x => x.Name != e.Name))];
            foreach (var change in SchemaChanges.Compare(record.Report, model.Report, generated: true).Where(static c => c.Stop))
            {
                session.Record(new ReportStep("change", change.What, "stop", change.Means));
            }

            var version = ModuleVersion(manifestFile);
            Dictionary<string, string>? old = null;
            if (before is not null)
            {
                try
                {
                    old = ImportGenerator.Files(prefix, before, VersionToken, (other, entity) => WebDefinition.Target(Path.Combine(root, "src", prefix + "." + other), entity), installed, others, access)
                        .ToDictionary(f => Relative(Target(f)), f => Session.Normalize(f.Path, f.Text.Replace(VersionToken, version, StringComparison.Ordinal)), StringComparer.Ordinal);
                }
                catch (Exception exception) when (exception is ImportException or InvalidOperationException or KeyNotFoundException or NullReferenceException or ArgumentException)
                {
                    // Without the earlier text the difference to make by hand is between the file as it is and the new one.
                }
            }

            var rendered = files.ToDictionary(f => Relative(Target(f)), f => Session.Normalize(f.Path, f.Text.Replace(VersionToken, version, StringComparison.Ordinal)), StringComparer.Ordinal);
            var patch = UpdateModule(session, root, rendered, old, record, next);
            if (patch.Length > 0)
            {
                WritePatch(session, importFolder, module, patch);
            }
        }
        else
        {
            // Only what this run makes is ever removed.
            var placeholders = Placeholders(projectFolder, tests, prefix + "." + module, first.Name).Where(static f => !File.Exists(f)).ToList();
            await session.RunAsync(root, "dotnet", "new", "eolent-module", "-n", module, "--entity", first.Name, "--plural", first.Plural, "--prefix", prefix, "--external", external ? "true" : "false").ConfigureAwait(false);
            if (session.Failed)
            {
                session.Hint("If the template is missing: dotnet new install Eolent.Templates");
                return null;
            }

            var version = ModuleVersion(manifestFile);
            WriteModule(session, files, Target, placeholders, manifestFile);
            SortUsings(session, [projectFolder, tests]);
            foreach (var generated in files)
            {
                var path = Target(generated);
                next.Files[Relative(path)] = new GeneratedFile { Generated = GeneratedRecord.Hash(Session.Normalize(path, generated.Text.Replace(VersionToken, version, StringComparison.Ordinal))) };
            }
        }

        if (model.Writes)
        {
            var api = Path.Combine(projectFolder, $"{prefix}.{module}.Api", $"{prefix}.{module}.Api.csproj");
            if (File.Exists(api))
            {
                session.Edit(api, "embed the texts of the module", EmbedTexts);
            }
            else
            {
                session.Skip("edit", api, "the template creates this file; embed the texts of the module");
            }
        }

        foreach (var other in model.OtherModules)
        {
            var infrastructure = Path.Combine(projectFolder, $"{prefix}.{module}.Infrastructure", $"{prefix}.{module}.Infrastructure.csproj");
            AddReference(session, infrastructure, "reference the contracts of " + other, $"..\\..\\{prefix}.{other}\\{prefix}.{other}.Contracts\\{prefix}.{other}.Contracts.csproj");
        }

        var testProject = Path.Combine(tests, $"{prefix}.{module}.Tests.csproj");
        foreach (var other in installed)
        {
            AddReference(session, testProject, "reference " + other + " in the tests", $"..\\..\\src\\{prefix}.{other}\\{prefix}.{other}\\{prefix}.{other}.csproj");
        }

        var provider = model.Report.Database == "sqlserver" ? "SqlServer" : "PostgreSql";
        var testing = "Eolent.Kernel.Testing.Data." + provider;
        if (external)
        {
            AddPackage(session, testProject, testing);
            var versions = Path.Combine(root, "Directory.Packages.props");
            if (File.Exists(versions) && File.ReadAllText(versions).Contains("<PackageVersion Include=\"Eolent.", StringComparison.Ordinal))
            {
                session.Edit(versions, "the version of " + testing, xml => HostWiring.AddPackageVersion(xml, testing));
            }
        }
        else
        {
            AddReference(session, testProject, "reference " + testing, $"..\\..\\src\\{testing}\\{testing}.csproj");
        }

        if (host is null)
        {
            session.Skip("edit", "host project", "no *.Host project under src: the module is created but not wired; add the reference, the registration and the endpoint mapping by hand");
        }
        else
        {
            var hostFolder = Path.GetDirectoryName(host)!;
            var include = Path.GetRelativePath(hostFolder, Path.Combine(projectFolder, prefix + "." + module, prefix + "." + module + ".csproj")).Replace('/', '\\');
            if (session.Edit(host, "reference " + prefix + "." + module, text => HostWiring.AddProjectReference(text, include)) && File.Exists(program))
            {
                session.Edit(program!, "register and map " + module, text => HostWiring.AddEndpointMapping(HostWiring.AddModuleRegistration(HostWiring.AddUsing(text, prefix + "." + module + ".Api"), module), module));
                if (access)
                {
                    session.Edit(program!, "map GET /api/v1/me/access", text => HostWiring.AddAccessEndpoint(text, model.Key));
                    var operations = Path.Combine(tests, "ManifestOperationsTests.cs");
                    if (File.Exists(operations))
                    {
                        session.Edit(operations, "map the access endpoint in the manifest test", text => HostWiring.AddAccessEndpointToTest(text, module, model.Key));
                    }
                    else
                    {
                        session.Skip("edit", operations, "the template creates this file; map the access endpoint in the manifest test");
                    }
                }
            }
            else if (!File.Exists(program))
            {
                session.Fail($"{program} does not exist; wire the module by hand.");
            }
        }

        // A module that this one refers to may serve the access endpoint: its manifest lists the operation, so this test maps it too.
        var test = Path.Combine(tests, "ManifestOperationsTests.cs");
        foreach (var other in installed)
        {
            var manifest = Path.Combine(root, "src", prefix + "." + other, prefix + "." + other + ".Api", "module.json");
            if (HostWiring.AccessKey(manifest) is { } key)
            {
                if (File.Exists(test))
                {
                    session.Edit(test, "map the access endpoint of " + other + " in the manifest test", text => HostWiring.AddAccessEndpointToTest(text, other, key));
                }
                else
                {
                    session.Skip("edit", test, "the template creates this file; map the access endpoint of " + other + " in the manifest test");
                }
            }
        }

        // The files of this run as the command leaves them, after its own edits: what a later run takes for untouched.
        if (!session.DryRun)
        {
            foreach (var (path, entry) in next.Files)
            {
                var full = Path.Combine(root, path);
                if (File.Exists(full) && (!repeat || entry.Written.Length > 0))
                {
                    entry.Written = GeneratedRecord.Hash(await File.ReadAllTextAsync(full).ConfigureAwait(false));
                }
            }

            WriteOutput(session, recordFile, next.ToJson());
        }

        if (!session.Failed)
        {
            session.Next.Add($"`eolent db adopt --module {module} --apply` runs import/{module}.adopt.{model.Report.Database}.sql on the database (--window for adopt-window, when there is one, in a maintenance window; --rollback takes it back)");
            if (BoundTenantStep(host, model.Key) is { } setting)
            {
                session.Next.Add(setting);
            }

            session.Next.Add($"dotnet test tests/{prefix}.{module}.Tests   (needs Docker; this command did not build or test what it generated)");
        }

        if (web is not null && !session.Failed)
        {
            // Screens that exist are a person's to keep: only a new entity gets them.
            foreach (var entity in newEntities)
            {
                await AddWebScreensAsync(session, root, web, projectFolder, entity.Name).ConfigureAwait(false);
                if (session.Failed)
                {
                    break;
                }
            }

            if (repeat && !session.Failed)
            {
                NameStaleScreens(session, root, web, projectFolder, model.Entities.Except(newEntities));
            }
        }

        return null;
    }

    // Screens are written once. Where the definition of an entity that has them changed in this run, they show what it was: say so, and how to write them again.
    private static void NameStaleScreens(Session session, string root, string web, string projectFolder, IEnumerable<GenEntity> entities)
    {
        var changed = entities
            .Select(e => (e.Name, Definition: Path.GetFullPath(WebDefinition.PathOf(projectFolder, e.Name))))
            .Where(e => session.Steps.Any(s => s.Action is "replace" or "keep" && s.Target == e.Definition))
            .ToList();
        if (changed.Count == 0)
        {
            return;
        }

        string Relative(string path) => Path.GetRelativePath(root, path).Replace('\\', '/');
        session.Next.Add($"The screens of {string.Join(", ", changed.Select(static e => e.Name))} are left as they are, although what defines them changed. To write them again, run for each "
            + $"`npx --yes --package {WebTool.PackageSpec(WebTool.ApplicationVersion(root))} eolent-web screens --definition <definition> --web {Relative(web)}`, delete the files that it names as different and that you have not changed, and run it again. "
            + "Definitions: " + string.Join(", ", changed.Select(e => Relative(e.Definition))));
    }

    private const string VersionToken = "0.0.0-of-the-template";

    // The model of the report the module was generated from; null when this version of the command line cannot make it.
    private static GenModule? OldModel(ImportReport report)
    {
        try
        {
            return ImportModel.Build(ImportReport.Parse(report.ToJson(), "the record of what was generated"));
        }
        catch (Exception exception) when (exception is ImportException or InvalidOperationException or KeyNotFoundException or NullReferenceException or ArgumentException)
        {
            return null;
        }
    }

    // A second run: a file that is as it was written is replaced or removed, a new one is written, and a person's file is left and named. The difference that is left to make by hand.
    private static string UpdateModule(Session session, string root, Dictionary<string, string> rendered, Dictionary<string, string>? old, GeneratedRecord record, GeneratedRecord next)
    {
        var patch = new StringBuilder();
        var done = session.DryRun ? "planned" : "done";
        foreach (var path in rendered.Keys.Union(record.Files.Keys).Order(StringComparer.Ordinal))
        {
            var full = Path.GetFullPath(Path.Combine(root, path));
            var current = File.Exists(full) ? File.ReadAllText(full) : null;
            var currentHash = current is null ? null : GeneratedRecord.Hash(current);
            var entry = record.Files.GetValueOrDefault(path);
            var untouched = entry is not null && currentHash == entry.Written;
            if (!rendered.TryGetValue(path, out var text))
            {
                if (untouched)
                {
                    Remove(session, full);
                }
                else if (current is not null)
                {
                    session.Record(new ReportStep("keep", full, "by hand", "it is no longer generated, and it was changed after it was: remove it, or what it says of what is gone"));
                }

                continue;
            }

            var hash = GeneratedRecord.Hash(text);
            var earlier = old?.GetValueOrDefault(path);
            var same = entry is not null && (entry.Generated == hash || (earlier is not null && GeneratedRecord.Hash(earlier) == hash));
            var kept = next.Files[path] = new GeneratedFile { Generated = hash, Written = untouched ? entry!.Written : "" };
            if (same)
            {
                continue;
            }

            if (entry is null && current is null)
            {
                session.WriteFile(full, text);
                kept.Written = hash;
            }
            else if (current is null)
            {
                // A file that a person removed stays removed, and no patch is made against what is not there.
                session.Record(new ReportStep("keep", full, "by hand", "it was removed after it was generated, so it is not written again"));
            }
            else if (untouched || currentHash == hash)
            {
                if (currentHash != hash)
                {
                    session.ReplaceFile(full, text, "as it was generated, so it is generated anew");
                }

                kept.Written = hash;
            }
            else
            {
                // The difference from what was generated before to what is generated now; where that text is not known, from the file as it is.
                var exact = earlier is not null && entry is not null && GeneratedRecord.Hash(earlier) == entry.Generated;
                patch.Append(UnifiedDiff.Of(path, exact ? earlier! : current, text));
                session.Record(new ReportStep("keep", full, "by hand", "it was changed after it was generated: it is left as it is, make the difference of the patch by hand"));
            }
        }

        if (!session.Steps.Any(s => s.Action is "create" or "replace" or "delete" or "keep" && s.Status is "by hand" || s.Status == done && s.Action is "create" or "replace" or "delete"))
        {
            session.Skip("replace", "the generated files", "nothing that is generated changed");
        }

        return patch.ToString();
    }

    // A patch that was not yet made by hand is not overwritten by the next.
    private static void WritePatch(Session session, string folder, string module, string patch)
    {
        var file = Path.Combine(folder, module + ".patch");
        for (var number = 2; File.Exists(file); number++)
        {
            file = Path.Combine(folder, $"{module}.{number}.patch");
        }

        session.WriteFile(file, patch);
    }

    // The entity the template makes, which the generated files replace.
    private static IEnumerable<string> Placeholders(string projectFolder, string tests, string p, string entity)
        => new[] { $"Domain/{entity}.cs", $"Application/{entity}Service.cs", $"Application/{entity}Store.cs", $"Application/{entity}Rules.cs", $"Contracts/{entity}Lookup.cs", $"Infrastructure/{entity}Store.cs", $"Api/{entity}Endpoints.cs" }
            .Select(path => Path.Combine(projectFolder, $"{p}.{path}"))
            .Append(Path.Combine(tests, entity + "ServiceTests.cs"))
            .Append(Path.Combine(tests, entity + "StoreTests.cs"));

    private static void WriteModule(Session session, IReadOnlyList<GenFile> files, Func<GenFile, string> target, IReadOnlyList<string> placeholders, string manifest)
    {
        foreach (var path in placeholders)
        {
            Remove(session, path);
        }

        var version = ModuleVersion(manifest);
        foreach (var file in files)
        {
            // The template wrote some of these a moment ago (a file that was there before is refused): they are replaced.
            var path = target(file);
            Remove(session, path);
            session.WriteFile(path, file.Text.Replace(VersionToken, version, StringComparison.Ordinal));
        }
    }

    // The model of an answered report; null, and the reason with the file, when it cannot be generated from.
    private static async Task<GenModule?> ReadReportAsync(Session session, string file)
    {
        try
        {
            var report = ImportReport.Parse(await File.ReadAllTextAsync(file).ConfigureAwait(false), file);
            var open = ImportModel.Open(report);
            if (open.Count > 0)
            {
                session.Fail($"nothing is generated while the report has open questions (answer them in {file}, then run the import again):\n  " + string.Join("\n  ", open));
                return null;
            }

            return ImportModel.Build(report);
        }
        catch (ImportException exception)
        {
            session.Fail(exception.Message.Contains(file, StringComparison.Ordinal) ? exception.Message : $"{file}: {exception.Message}");
            return null;
        }
        catch (Exception exception) when (exception is InvalidOperationException or KeyNotFoundException or NullReferenceException or ArgumentException)
        {
            // Valid JSON that no import writes: a table or a column that another part of the report names is gone.
            session.Fail($"{file} is damaged ({exception.Message}): run the import again or correct it");
            return null;
        }
    }

    // The models of the modules it needs, from their reports: the store tests make their tables too. No models when one has no report here; not readable when one cannot be generated from.
    private static async Task<(List<GenModule>? Models, bool Readable)> ModelsAsync(Session session, string folder, IReadOnlyList<string> modules)
    {
        var models = new List<GenModule>();
        foreach (var name in modules)
        {
            var file = Path.Combine(folder, name + ".import.json");
            if (!File.Exists(file))
            {
                session.Skip("create", "StoreTests.cs", $"there is no {file}, so the tables of the module {name} are not known: write the store tests by hand");
                return (null, true);
            }

            if (await ReadReportAsync(session, file).ConfigureAwait(false) is not { } model)
            {
                return (null, false);
            }

            models.Add(model);
        }

        return (models, true);
    }

    private static void AddPackage(Session session, string project, string package)
    {
        if (!File.Exists(project))
        {
            session.Skip("edit", project, "the template creates this file; reference " + package);
            return;
        }

        session.Edit(project, "reference " + package, xml => HostWiring.AddPackageReference(xml, package));
    }

    // The names of settings do not depend on upper and lower case, as in the application itself.
    private static bool TryGetSetting(JsonElement parent, string name, out JsonElement value)
    {
        value = default;
        if (parent.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (var property in parent.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        return false;
    }

    // What a multi-tenant application still has to say: whose the records are. A single-tenant application has its built-in tenant.
    private static string? BoundTenantStep(string? host, string module)
    {
        var settings = host is null ? [] : Directory.GetFiles(Path.GetDirectoryName(host)!, "appsettings*.json");
        var single = false;
        foreach (var file in settings)
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(file), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                if (document.RootElement.ValueKind != JsonValueKind.Object || !TryGetSetting(document.RootElement, "Eolent", out var eolent))
                {
                    continue;
                }

                if (TryGetSetting(eolent, "BoundTenants", out var bound) && TryGetSetting(bound, module, out var tenant) && !string.IsNullOrEmpty(tenant.GetString()))
                {
                    return null;
                }

                single |= TryGetSetting(eolent, "Tenancy", out var tenancy) && TryGetSetting(tenancy, "Mode", out var mode)
                    && (mode.GetString()?.StartsWith("Single", StringComparison.OrdinalIgnoreCase) ?? false);
            }
            catch (Exception exception) when (exception is JsonException or InvalidOperationException)
            {
                // A settings file that cannot be read says nothing; the line to add is then shown.
            }
        }

        var line = $"\"Eolent\": {{ \"BoundTenants\": {{ \"{module}\": \"<id of the tenant the records belong to>\" }} }}";
        if (single)
        {
            return null;
        }

        var missing = host is null
            ? $"no host was found to read the bound tenant of {module} from; an application with several tenants does not start without it, one with a single tenant needs nothing"
            : $"the bound tenant of {module} is not set, and a multi-tenant application does not start without it";
        return $"{missing}: add to the host's appsettings.json {line}, or set the environment variable Eolent__BoundTenants__{module}";
    }

    private static void NameUnreachable(Session session, ImportReport report)
    {
        foreach (var (column, table) in ImportModel.Unreachable(report))
        {
            session.Skip("reference", column, $"the table {table} has no entity, so the module has no property for this column");
        }
    }

    // The template writes the project files, so a dry run has none to change.
    private static void AddReference(Session session, string project, string description, string include)
    {
        if (!File.Exists(project))
        {
            session.Skip("edit", project, "the template creates this file; " + description);
            return;
        }

        session.Edit(project, description, text => HostWiring.AddProjectReference(text, include));
    }

    // The modules of the application that these need, and those they need in turn (a module of a package is not among them).
    private static List<string>? Installed(Session session, string root, string prefix, IEnumerable<string> modules)
    {
        var source = Path.Combine(root, "src");
        var folders = Directory.Exists(source) ? Directory.GetDirectories(source, prefix + ".*").Select(Path.GetFileName).Select(f => f![(prefix.Length + 1)..]).ToList() : [];
        var found = new List<string>();
        var open = new Queue<string>(modules);
        while (open.TryDequeue(out var name))
        {
            if (folders.FirstOrDefault(f => string.Equals(f, name, StringComparison.OrdinalIgnoreCase)) is not { } folder || found.Contains(folder, StringComparer.Ordinal))
            {
                continue;
            }

            found.Add(folder);
            var manifest = Path.Combine(root, "src", $"{prefix}.{folder}", $"{prefix}.{folder}.Api", "module.json");
            if (File.Exists(manifest))
            {
                try
                {
                    using var document = JsonDocument.Parse(File.ReadAllText(manifest));
                    if (document.RootElement.TryGetProperty("dependencies", out var dependencies))
                    {
                        foreach (var dependency in dependencies.EnumerateArray())
                        {
                            open.Enqueue(dependency.GetProperty("name").GetString()!);
                        }
                    }
                }
                catch (Exception exception) when (exception is JsonException or InvalidOperationException or KeyNotFoundException)
                {
                    session.Fail($"{manifest} cannot be read ({exception.Message}): correct it first");
                    return null;
                }
            }
        }

        return found;
    }

    // The version the template gave the module; a dry run has no template output.
    private static string ModuleVersion(string manifest)
    {
        if (!File.Exists(manifest))
        {
            return "0.1.0";
        }

        using var document = JsonDocument.Parse(File.ReadAllText(manifest));
        return document.RootElement.GetProperty("version").GetString()!;
    }

    private static void Remove(Session session, string path)
    {
        if (!File.Exists(path))
        {
            return;
        }

        if (!session.DryRun)
        {
            File.Delete(path);
        }

        session.Record(new ReportStep("delete", path, session.DryRun ? "planned" : "done"));
    }
}
