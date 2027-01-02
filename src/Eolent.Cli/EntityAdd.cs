using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Eolent.Cli;

public sealed partial class CliApp
{
    private static async Task<string?> EntityAddAsync(Session session, Args args)
    {
        var problem = Check(args, ["module", "plural", "field", "prefix", "ui", "web", "delete", "hard-delete", "delete-permission", "no-create", "no-update", "lookup", "row", "key", "key-within", "server", "sortable", "filterable", "attachments", "owned", "bulk", "import", "no-import", "lines-of", "total", "history", "number"], 3);
        if (problem is not null)
        {
            return problem;
        }

        if (args.Flag("lines-of") || args.Get("lines-of") is not null)
        {
            return await LinesAddAsync(session, args).ConfigureAwait(false);
        }

        if (args.Flag("total") || args.Get("total") is not null)
        {
            return "--total names what is computed from the lines of a record: give --lines-of too";
        }

        var name = args.Positional[2];
        var plural = args.Get("plural") ?? Db.Naming.Plural(name);
        if (!PascalName().IsMatch(name) || !PascalName().IsMatch(plural))
        {
            return "give the entity name and --plural as one word starting with a capital letter (letters and digits only)";
        }

        if (args.Flag("hard-delete") && !args.Flag("delete"))
        {
            return "--hard-delete says that the delete operation removes the row for good: give --delete too";
        }

        var deletePermission = args.Get("delete-permission") ?? "Delete";
        if (args.Get("delete-permission") is not null && !args.Flag("delete"))
        {
            return "--delete-permission names the permission of the delete operation: give --delete too";
        }

        if (!PascalName().IsMatch(deletePermission) || deletePermission is "Read" or "Create" or "Update")
        {
            return "--delete-permission is one word starting with a capital letter (letters and digits only) that is not Read, Create or Update, for example Moderate";
        }

        var lookup = args.Flag("lookup");
        if (lookup && args.GetAll("field").Count > 0)
        {
            return "a lookup has the fields name, code and sortOrder: leave out --field (a list with fields of its own is an ordinary entity)";
        }

        if (!lookup && args.GetAll("row").Count > 0)
        {
            return "--row gives a lookup its starting rows: give --lookup too";
        }

        var (rows, rowProblem) = EntityDefinition.ParseRows(args.GetAll("row"));
        if (rowProblem is not null)
        {
            return rowProblem;
        }

        var (fields, fieldProblem) = lookup ? (EntityDefinition.LookupFields, null) : EntityDefinition.ParseFields(args.GetAll("field"));
        if (fieldProblem is not null)
        {
            return fieldProblem;
        }

        var owned = args.Get("owned");
        if (owned is not null)
        {
            if (owned is not ("person" or "department"))
            {
                return "--owned is person (each person sees their own rows) or department (each person sees the rows of their departments)";
            }

            if (lookup)
            {
                return "a lookup is shared by everybody: --owned does not fit it";
            }

            if (owned == "department" && args.Flag("no-create"))
            {
                return "--owned department with --no-create: no client could name the department of a row; use --owned person, or keep the native create";
            }

            var ownerField = EntityDefinition.OwnerField(owned);
            if (fields.Any(f => string.Equals(f.Name, ownerField.Name, StringComparison.OrdinalIgnoreCase)))
            {
                return $"--owned {owned} adds the field {ownerField.Name} itself: remove the --field {ownerField.Name} of your own";
            }

            if (owned == "department" && args.GetAll("server").Any(n => string.Equals(n, ownerField.Name, StringComparison.OrdinalIgnoreCase)))
            {
                return $"--owned department: the client names the department of a row, so {ownerField.Name} cannot be a --server field";
            }

            fields = [.. fields, ownerField];
        }

        (fields, fieldProblem) = EntityDefinition.MarkServer(fields, args.GetAll("server"));
        if (fieldProblem is not null)
        {
            return fieldProblem;
        }

        (fields, fieldProblem) = EntityDefinition.MarkQueried(fields, args.GetAll("sortable"), args.GetAll("filterable"));
        if (fieldProblem is not null)
        {
            return fieldProblem;
        }

        var (key, keyWithin, keyProblem) = EntityDefinition.CheckKey(fields, args.Get("key"), args.Get("key-within"), lookup);
        if (keyProblem is not null)
        {
            return keyProblem;
        }

        if (EntityDefinition.CheckServerDefaults(fields, !args.Flag("no-create")) is { } serverProblem)
        {
            return serverProblem;
        }

        if (args.Flag("number"))
        {
            if (args.Get("number") is not { } numberName)
            {
                return "--number takes the name of the field that holds the number, such as --number Number";
            }

            if (lookup || args.Flag("no-create"))
            {
                return lookup ? "a lookup is named by its name: --number does not fit it" : "--number with --no-create: a number is given when a record is created through the module";
            }

            var (number, numberProblem) = EntityDefinition.NumberFieldOf(numberName);
            if (numberProblem is not null)
            {
                return numberProblem;
            }

            if (fields.Any(f => string.Equals(f.Name, number!.Name, StringComparison.OrdinalIgnoreCase)))
            {
                return $"--number {number!.Name} adds the field {number.Name} itself: remove the --field {number.Name} of your own";
            }

            fields = [number!, .. fields];
        }

        if (fields.Any(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            return $"the field \"{name}\" has the name of the entity, which C# does not allow for a member; choose another name";
        }

        var root = HostWiring.FindRoot(session.WorkingDirectory);
        if (root is null)
        {
            return "no solution file found here or above; run the command inside an application (eolent new)";
        }

        if (args.Flag("ui") && fields.Any(static f => f.IsSecret))
        {
            return SecretUiProblem;
        }

        var attachments = args.Flag("attachments");
        if (attachments && args.Flag("no-update"))
        {
            return "--attachments with --no-update: " + AttachmentsNeedUpdate;
        }

        if (attachments && AttachmentsProblem(root) is { } attachmentsProblem)
        {
            return attachmentsProblem;
        }

        var history = args.Flag("history");

        string? web = null;
        if (args.Flag("ui"))
        {
            web = WebProject(root, session.WorkingDirectory, args.Get("web"), out var webProblem);
            if (webProblem is not null)
            {
                return webProblem;
            }
        }

        var (moduleFolder, prefix, module, moduleProblem) = FindModule(root, session.WorkingDirectory, args.Get("module"), args.Get("prefix"));
        if (moduleProblem is not null)
        {
            return moduleProblem;
        }

        if (EntityNames.Problem(name, prefix, module) is { } unbuildable)
        {
            return unbuildable;
        }

        // The default is for a new entity: one that is there keeps the plural it was written with.
        if (args.Get("plural") is null && RecordedPlural(moduleFolder, prefix, module, name) is { } recorded)
        {
            plural = recorded;
        }

        if (history && HistoryProblem(root) is { } historyProblem)
        {
            return historyProblem;
        }

        var ns = prefix + "." + module;
        var api = Path.Combine(moduleFolder, ns + ".Api");
        var moduleClass = Path.Combine(api, module + "Module.cs");
        var endpoints = Path.Combine(api, module + "Endpoints.cs");
        var manifest = Path.Combine(api, "module.json");
        var missing = new[] { moduleClass, endpoints, manifest }.FirstOrDefault(static p => !File.Exists(p));
        if (missing is not null)
        {
            session.Fail($"{missing} does not exist: this does not look like a module made from the eolent-module template.");
            return null;
        }

        var entity = new EntityDefinition(name, plural, fields, args.Flag("delete"), deletePermission, !args.Flag("no-create"), !args.Flag("no-update"), lookup, lookup ? rows : null, key, keyWithin, owned, args.Flag("delete") && !args.Flag("hard-delete"));
        // An entity that is there keeps its path: a repeat must write the same files.
        entity = entity with
        {
            Existing = ApiRoute.Of(api, name, plural),
            ReferredNumbers = fields.Where(static f => f.Reference is not null).Select(f => (f.Reference, Number: EntityDefinition.NumberPropertyOf(moduleFolder, ns, f.Reference!)))
                .Where(static t => t.Number is not null).DistinctBy(static t => t.Reference).ToDictionary(static t => t.Reference!, static t => t.Number!, StringComparer.Ordinal),
        };
        // A new one takes a path that no other module serves, the installed add-ons included.
        if (!File.Exists(Path.Combine(api, name + "Endpoints.cs")))
        {
            var (pathProblem, restored) = await PathProblemAsync(session, args, root, moduleFolder, entity.Route.Segment).ConfigureAwait(false);
            if (!restored)
            {
                return null;
            }

            if (pathProblem is not null)
            {
                return pathProblem;
            }
        }

        if (AddOnReference.Problem(root, api, name, fields, web is not null) is { } addOnProblem)
        {
            return addOnProblem;
        }

        // A reference field needs its target before anything is written: the backend keeps the id as a plain guid, and the screens need the target's list and screens to make a picker.
        IReadOnlyDictionary<string, ReferenceTarget> targets = new Dictionary<string, ReferenceTarget>();
        if (fields.Any(static f => f.Reference is not null))
        {
            if (web is null)
            {
                foreach (var reference in fields.Where(static f => f.Reference is not null))
                {
                    if (string.Equals(reference.Reference, name, StringComparison.Ordinal))
                    {
                        // A row of an import may name an earlier one, so an imported entity may refer to itself; its service checks the row with its own store.
                        if (args.Flag("import") && !args.Flag("no-import") && !reference.Required)
                        {
                            continue;
                        }

                        if (args.Flag("import"))
                        {
                            return $"{reference.Name} is ref={name} and required: no first {name} could be created; leave out :required";
                        }

                        return $"{reference.Name} is ref={reference.Reference} in {name} itself: an entity cannot pick from its own list yet (its screens do not exist before the entity does); use a plain guid field";
                    }

                    if (!File.Exists(Path.Combine(api, reference.Reference + "Endpoints.cs")))
                    {
                        return $"{reference.Name} is ref={reference.Reference}, and the module {module} has no entity {reference.Reference}: ref= names an entity of the same module, so add it first";
                    }
                }

                // The entity's definition names the targets it can read (their own definitions); --ui later needs them all and says which is missing.
                targets = fields.Where(static f => f.Reference is not null)
                    .Select(f => (f.Name, Target: string.Equals(f.Reference, name, StringComparison.Ordinal) ? SelfTarget(entity) : WebDefinition.Target(moduleFolder, f.Reference!)))
                    .Where(static t => t.Target is not null)
                    .ToDictionary(static t => t.Name, static t => t.Target!, StringComparer.Ordinal);
            }
            else
            {
                var (found, referenceProblem) = ReferenceTarget.ReadAll(moduleFolder, module, entity);
                if (referenceProblem is not null)
                {
                    return referenceProblem;
                }

                targets = found;
            }
        }

        // A field of fixed values needs screens that read definitions of version 2: an application of an older release would get a text box for it.
        if (web is not null && fields.FirstOrDefault(static f => f.Values is not null) is { } coded && WebDefinition.VersionFor(WebTool.ApplicationVersion(root)) < 2)
        {
            return $"{coded.Name} has values, and the screens of this application's @eolent/web ({WebTool.ApplicationVersion(root)}) cannot show them: they need {WebDefinition.FirstVersion2Release} or later. Raise EolentVersion in Directory.Packages.props, or leave out --ui";
        }

        // An older @eolent/web ignores "readOnly" and would put the number into the create form, which no request takes.
        if (web is not null && entity.NumberField is not null && WebTool.NumberProblem(WebTool.ApplicationVersion(root)) is { } numberedProblem)
        {
            return numberedProblem;
        }

        // An older @eolent/web ignores "long" and would give the list a column of the whole text.
        if (web is not null && fields.Any(static f => f.Group is not null) && WebTool.GroupsProblem(WebTool.ApplicationVersion(root)) is { } groupsProblem)
        {
            return groupsProblem;
        }

        if (web is not null && fields.FirstOrDefault(static f => f.Long) is { } longText && WebTool.LongTextProblem(longText.Name, WebTool.ApplicationVersion(root)) is { } longProblem)
        {
            return longProblem;
        }

        if (web is not null && fields.FirstOrDefault(static f => f.IsJson) is { } json && WebTool.JsonProblem(json.Name, WebTool.ApplicationVersion(root)) is { } jsonProblem)
        {
            return jsonProblem;
        }

        // An @eolent/web that does not know softDelete would ignore it, and its screens would say that a removed record is gone for good.
        if (web is not null && entity.SoftDelete && WebTool.SoftDeleteProblem(WebTool.ApplicationVersion(root)) is { } softProblem)
        {
            return softProblem;
        }

        // --ui runs @eolent/web through npx: an old or missing Node stops the command before anything is written.
        if (web is not null && !session.DryRun && await WebTool.ProblemAsync(session, root, WebTool.ApplicationVersion(root)).ConfigureAwait(false) is { } nodeProblem)
        {
            session.Fail(nodeProblem);
            return null;
        }

        var (bulk, bulkProblem) = args.Flag("bulk") ? BulkShapeOf(moduleFolder, prefix, module, entity) : (null, null);
        if (bulkProblem is not null)
        {
            return bulkProblem;
        }

        var (shape, importProblem) = ImportOfNew(session, args, moduleFolder, prefix, module, entity, targets);
        if (importProblem is not null)
        {
            return importProblem;
        }

        var files = EntityGenerator.Files(prefix, module, entity).Select(f => (Path: Path.GetFullPath(Path.Combine(moduleFolder, f.Path)), f.Text))
            .Select(f => (f.Path, Text: OrImported(f.Path, f.Text, module, entity))).ToList();
        // A repeat for an entity whose files exist (to finish a half-done run, or to write the definition of an entity made before definitions) cannot tell whether its table has a migration yet.
        var existed = files.All(static f => File.Exists(f.Path));
        var differing = files.FirstOrDefault(f => Session.Differs(f.Path, f.Text));
        if (differing.Path is not null)
        {
            session.Fail($"the entity already exists with another definition: {differing.Path} differs from what this command would write. Change it by hand, or delete the entity's files and run the command again.");
            return null;
        }

        foreach (var (path, text) in files)
        {
            session.WriteFile(path, text);
        }

        WriteApiTestSupport(session, root, moduleFolder, prefix, module, entity);
        session.Edit(moduleClass, "register " + name, code => ModuleWiring.AddRegistration(code, name, lookup));
        session.Edit(endpoints, "map the operations of " + name, code => ModuleWiring.AddEndpointMapping(code, name, module));
        session.Edit(manifest, "the entity and its permissions", json => ModuleWiring.AddToManifest(json, module, name, plural, entity.Delete, entity.DeletePermission, entity.Create, entity.Update, entity.Owned, entity.SoftDelete));
        AddSecrets(session, moduleClass, manifest, entity);
        AddMirrorNote(session, moduleFolder, entity);
        var owner = new FilesOwner(prefix, module, name, plural, entity.Route, entity.Delete, entity.SoftDelete);
        owner = owner with { RowKey = EntityDefinition.NumberAssignment(entity.NumberField?.Name) + (entity.KeyField is { } rowKey && !entity.Lookup ? $"{rowKey.Name} = {EntityGenerator.DistinctValue(rowKey.Type, rowKey.Length)}, " : string.Empty) };
        var wiredFiles = attachments && !session.Failed && AddAttachments(session, root, moduleFolder, owner);
        if (session.Failed)
        {
            AttachmentsMigration(session, wiredFiles);
            return null;
        }

        // The definition for the web project once the entity is wired in, so a failed edit leaves none without the backend it describes.
        WriteDefinition(session, moduleFolder, module, entity, targets, attachments, history, bulk);
        if (entity.Fields.Any(static f => f.IsJson && f.Client) && WebTool.JsonNote(name, WebTool.ApplicationVersion(root)) is { } jsonNote)
        {
            session.Next.Add(jsonNote);
        }

        var historyOwner = history ? HistoryOfNew(moduleFolder, prefix, module, entity, targets) : null;
        if (historyOwner is not null)
        {
            AddHistory(session, root, moduleFolder, historyOwner);
            if (session.Failed)
            {
                return null;
            }

            if (WebTool.HistoryProblem(WebTool.ApplicationVersion(root)) is { } older)
            {
                session.Next.Add(older);
            }
        }
        if (shape is not null)
        {
            // The files written above are what the dry run of the import reads.
            var planned = files.ToDictionary(static f => f.Path, static f => f.Text, StringComparer.Ordinal);
            var written = new ModuleFiles(moduleFolder, session.DryRun ? planned : new Dictionary<string, string>(StringComparer.Ordinal));
            AddImport(session, root, written, prefix, module, shape);
            if (session.Failed)
            {
                return null;
            }
        }

        if (bulk is not null)
        {
            var planned = files.ToDictionary(static f => f.Path, static f => f.Text, StringComparer.Ordinal);
            AddBulk(session, root, new ModuleFiles(moduleFolder, session.DryRun ? planned : new Dictionary<string, string>(StringComparer.Ordinal)), prefix, module, bulk);
            if (session.Failed)
            {
                return null;
            }
        }

        await RunModuleTestsAsync(session, root, ns).ConfigureAwait(false);

        if (!session.Failed)
        {
            session.Next.Add(existed
                ? "eolent migrations add Add" + name + "   (only if " + name + " has no migration yet: its files were already there, so this run cannot tell)"
                : "eolent migrations add Add" + name + "   (when you add several entities one after the other, one migration can hold them all: name it after the module, as the tutorial does)");
        }

        if (attachments && !session.Failed)
        {
            AttachmentsNext(session, root, owner, wiredFiles);
        }
        else if (attachments)
        {
            // The module's tests failed after the host was wired: a repeat finds the files module there and would not name the migration.
            AttachmentsMigration(session, wiredFiles);
        }

        if (historyOwner is not null && !session.Failed)
        {
            HistoryNext(session, historyOwner);
        }

        if (shape is not null && !session.Failed)
        {
            ImportNext(session, prefix, module, shape, new ModuleFiles(moduleFolder, new Dictionary<string, string>(StringComparer.Ordinal)));
        }

        if (bulk is not null && !session.Failed)
        {
            BulkNext(session, module, bulk);
            if (web is not null && !WebTool.ShowsBulk(WebTool.ApplicationVersion(root)))
            {
                session.Next.Add($"the list of {entity.Name} chooses no rows: the screens of this application's @eolent/web ({WebTool.ApplicationVersion(root)}) do not do that, they need {WebTool.FirstBulkWebVersion} or later");
            }
        }

        if (web is not null && !session.Failed)
        {
            await AddWebScreensAsync(session, root, web, moduleFolder, entity.Name).ConfigureAwait(false);
        }

        return null;
    }

    /// <summary>What a picker of an entity's own rows needs: none when the entity has no field that names a row.</summary>
    private static ReferenceTarget SelfTarget(EntityDefinition entity)
        => new(entity.Name, entity.Plural, entity.Route.Segment, entity.Route.IdParam, entity.Display?.Wire ?? entity.NameWithoutText!, entity.Lookup);

    /// <summary>
    /// The operations of the manifest come from the endpoints: the module's manifest test rewrites them (and fails by design when it did), a build makes the module carry the new manifest, and the tests
    /// decide. A module without its test project is reported, not failed.
    /// </summary>
    internal static async Task RunModuleTestsAsync(Session session, string root, string ns)
    {
        var tests = Path.Combine(root, "tests", ns + ".Tests", ns + ".Tests.csproj");
        if (!File.Exists(tests))
        {
            session.Skip("run", tests, "the module's test project was not found: run its tests with EOLENT_UPDATE_MANIFESTS=1, build, and run them again to write the operations into module.json");
            return;
        }

        // The import tests need a database server (Docker), which the command does not ask of a machine: they are left to the person.
        string[] filter = Directory.EnumerateFiles(Path.GetDirectoryName(tests)!, "*ImportTests.cs").Any(static f => File.ReadAllText(f).Contains("[Trait(\"Category\", \"Database\")]", StringComparison.Ordinal))
            ? ["--filter", "Category!=Database"]
            : [];
        var environment = new Dictionary<string, string> { ["EOLENT_UPDATE_MANIFESTS"] = "1" };
        if (await session.RunExpectingAsync(root, "dotnet", environment, "module.json was rewritten", ["test", tests, .. filter]).ConfigureAwait(false)
            && await session.RunAsync(root, "dotnet", "build", tests).ConfigureAwait(false))
        {
            await session.RunAsync(root, "dotnet", ["test", tests, "--no-build", .. filter]).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// What the API tests of the module's entities need: the module's test host (written when it is missing, never replaced: an application adds what its handlers need to it), the test references of
    /// its test project and, in an application, their versions in <c>Directory.Packages.props</c>.
    /// </summary>
    internal static void WriteApiTestSupport(Session session, string root, string moduleFolder, string prefix, string module, EntityDefinition entity)
    {
        ArgumentNullException.ThrowIfNull(session);
        var (relative, text) = ApiTestGenerator.HostFile(prefix, module);
        var host = Path.GetFullPath(Path.Combine(moduleFolder, relative));
        if (File.Exists(host))
        {
            session.Skip("create", host, "the module's test host exists and is kept");
        }
        else
        {
            session.WriteFile(host, text);
        }

        if (entity.Secrets.Count > 0)
        {
            // In a dry run a host that would be written is not there yet.
            if (File.Exists(host))
            {
                session.Edit(host, "a key ring for the secrets", ModuleWiring.AddTestKeyRing);
            }
            else
            {
                session.Record(new ReportStep("edit", host, "planned", "a key ring for the secrets"));
            }
        }

        var inRepository = File.Exists(Path.Combine(root, "src", "Eolent.Kernel", "Eolent.Kernel.csproj"));
        var tests = Path.Combine(root, "tests", prefix + "." + module + ".Tests", prefix + "." + module + ".Tests.csproj");
        if (File.Exists(tests) && File.ReadAllText(tests).Contains("<ItemGroup>", StringComparison.Ordinal))
        {
            session.Edit(tests, "the references of the API tests", text => ModuleWiring.AddApiTestReferences(text, inRepository));
        }
        else if (File.Exists(tests))
        {
            session.Skip("edit", tests, "no item group to add the references of the API tests to: reference Microsoft.AspNetCore.TestHost and Eolent.Kernel.Testing by hand");
        }

        var props = Path.Combine(root, "Directory.Packages.props");
        if (!inRepository && File.Exists(props) && File.ReadAllText(props).Contains("<PackageVersion ", StringComparison.Ordinal))
        {
            session.Edit(props, "the versions of the test packages", ModuleWiring.AddTestPackageVersions);
        }
    }

    /// <summary>The marker that ends the generated block of a module's <c>AGENTS.md</c>: what the command line adds to the guide goes before it.</summary>
    internal const string GuideBlockEnd = "<!-- eolent:end -->";

    /// <summary>
    /// For a mirror (a key, no native create or update), a line in the generated block of the module's <c>AGENTS.md</c> that says how the entity is written: by a sync, through its store, in one unit of work.
    /// A guide without the block (a module made before it) is left alone and the report says what to add.
    /// </summary>
    internal static void AddMirrorNote(Session session, string moduleFolder, EntityDefinition entity)
    {
        if (!entity.Mirror)
        {
            return;
        }

        var guide = Path.Combine(moduleFolder, "AGENTS.md");
        var within = entity.KeyWithinField is { } parent ? $" within `{parent.Wire}`" : string.Empty;
        var line = $"- `{entity.Name}` is a mirror of the other side (key `{entity.KeyField!.Wire}`{within}): a sync writes it through `I{entity.Name}Store` (`FindByKeyAsync`, `Add`, `RemoveAsync`) in one unit of work; it has no create or update operation.";
        if (!File.Exists(guide) || !File.ReadAllText(guide).Contains(GuideBlockEnd, StringComparison.Ordinal))
        {
            if (session.DryRun && !File.Exists(guide))
            {
                session.Record(new ReportStep("edit", guide, "planned", "the mirror " + entity.Name + " in the module's guide"));
                return;
            }

            session.Skip("edit", guide, "the module's guide has no generated block (" + GuideBlockEnd + "): add this line to it by hand: " + line);
            return;
        }

        session.Edit(guide, "the mirror " + entity.Name + " in the module's guide", text => ModuleWiring.AddGuideLine(text, line));
    }

    /// <summary>Why <c>--ui</c> is refused for an entity with a secret.</summary>
    internal const string SecretUiProblem = "the web screens have no write-only input yet, so --ui cannot write the screens of an entity with a secret field; leave out --ui";

    /// <summary>Registers the secret columns of an entity in its module and lists them as sensitive in the manifest.</summary>
    internal static void AddSecrets(Session session, string moduleClass, string manifest, EntityDefinition entity)
    {
        if (entity.Secrets.Count == 0)
        {
            return;
        }

        var properties = entity.Secrets.Select(static f => f.Name).ToList();
        var wires = entity.Secrets.Select(static f => f.Wire).ToList();
        if (File.Exists(moduleClass) && File.Exists(manifest))
        {
            session.Edit(moduleClass, "the secret columns of " + entity.Name, code => ModuleWiring.AddSecretColumns(code, entity.Name, properties));
            var description = "the secrets of " + entity.Name + " are sensitive";
            if (session.DryRun && !File.ReadAllText(manifest).Contains($"\"name\": \"{entity.Name}\"", StringComparison.Ordinal))
            {
                // The entity that this run would add is not in the manifest yet.
                session.Record(new ReportStep("edit", manifest, "planned", description));
            }
            else
            {
                session.Edit(manifest, description, json => ModuleWiring.AddSensitiveProperties(json, entity.Name, wires));
            }
        }
        else
        {
            session.Record(new ReportStep("edit", moduleClass, "planned", "the secret columns of " + entity.Name));
            session.Record(new ReportStep("edit", manifest, "planned", "the secrets of " + entity.Name + " are sensitive"));
        }
    }

    /// <summary>The web project folder for <c>--ui</c>, or the problem (a command line that cannot work: exit 2) with the one-line fix.</summary>
    internal static string? WebProject(string root, string workingDirectory, string? given, out string? problem)
    {
        var folder = given is null ? Path.Combine(root, WebFolder) : Path.GetFullPath(given, workingDirectory);
        problem = File.Exists(Path.Combine(folder, "package.json")) && File.Exists(Path.Combine(folder, "src", "modules", "index.ts"))
            ? null
            : $"--ui needs the web project of the application, and {folder} is not one: create it with `eolent web add` (or `eolent new <Name> --web`), or name it with --web <folder>";
        return problem is null ? folder : null;
    }

    // The plural an entity that is there was written with: from its definition, or, where that has none, from the read permission in its endpoints.
    private static string? RecordedPlural(string moduleFolder, string prefix, string module, string entity)
    {
        if (!PascalName().IsMatch(entity))
        {
            return null;
        }

        var path = WebDefinition.PathOf(moduleFolder, entity);
        var endpoints = Path.Combine(moduleFolder, $"{prefix}.{module}.Api", entity + "Endpoints.cs");
        return (File.Exists(path) ? DefinedPlural(File.ReadAllText(path)) : null)
            ?? (File.Exists(endpoints) && ReadPermission(module, File.ReadAllText(endpoints)) is { Success: true } said ? said.Groups["plural"].Value : null);
    }

    private static string? DefinedPlural(string json)
    {
        try
        {
            using var definition = JsonDocument.Parse(json);
            return definition.RootElement.ValueKind == JsonValueKind.Object
                && definition.RootElement.TryGetProperty("plural", out var plural)
                && plural.ValueKind == JsonValueKind.String
                && plural.GetString() is { } said
                && PascalName().IsMatch(said) ? said : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // `RequirePermission("Module.Plural.Read")` in the endpoints of an entity.
    internal static Match ReadPermission(string module, string endpoints)
        => Regex.Match(endpoints, "RequirePermission\\(\"" + Regex.Escape(module) + "\\.(?<plural>[A-Z][A-Za-z0-9]*)\\.Read\"\\)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>
    /// Writes the entity's definition for <c>@eolent/web</c> (docs/plans/web-delegation.md). It is derived from the command line and the targets' definitions, so a repeat with other references (a target whose
    /// definition now exists) replaces it; the entity's own files are what is checked for another definition.
    /// </summary>
    internal static void WriteDefinition(Session session, string moduleFolder, string module, EntityDefinition entity, IReadOnlyDictionary<string, ReferenceTarget> targets, bool attachments = false, bool history = false, BulkShape? bulk = null)
    {
        var path = WebDefinition.PathOf(moduleFolder, entity.Name);
        // The module's folder is src/<Prefix>.<Module> under the application's root.
        var root = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(moduleFolder))) ?? moduleFolder;
        // A repeat without --attachments keeps what an earlier run said: the files are still there.
        // A list that is there from before has no search beside its filters and pages, so its definition does not say it has.
        var endpoints = Path.Combine(moduleFolder, Path.GetFileName(moduleFolder) + ".Api", entity.Name + "Endpoints.cs");
        var search = !File.Exists(endpoints) || File.ReadAllText(endpoints).Contains(entity.Name + "Order.Properties", StringComparison.Ordinal);
        var text = WebDefinition.Text(module, entity, targets, WebDefinition.VersionFor(WebTool.ApplicationVersion(root)), attachments || WebDefinition.HasAttachments(path), WebDefinition.HasImport(path), search: search, history: WebDefinition.HasHistory(path) || (history && WebTool.HistoryProblem(WebTool.ApplicationVersion(root)) is null),
            bulk: bulk is null ? WebDefinition.BulkOf(path) : WebDefinition.BulkFields(bulk, entity.ClientFields.Select(static f => f.Wire)));
        if (Session.Differs(path, text))
        {
            session.ReplaceFile(path, text, "the definition of " + entity.Name + " for the web project");
        }
        else
        {
            session.WriteFile(path, text);
        }
    }

    /// <summary>Writes the screens of an entity into the web project from its definition, with <c>@eolent/web screens</c> (which registers them and never overwrites a file that differs).</summary>
    internal static async Task AddWebScreensAsync(Session session, string root, string web, string moduleFolder, string entity)
    {
        ArgumentNullException.ThrowIfNull(session);
        var definition = WebDefinition.PathOf(moduleFolder, entity);
        if (await WebTool.RunAsync(session, root, WebTool.ApplicationVersion(root), "screens", "--definition", definition, "--web", web).ConfigureAwait(false))
        {
            const string sync = "eolent web sync   (the screens are typed against the host's API description)";
            if (!session.Next.Contains(sync))
            {
                session.Next.Add(sync);
                session.Next.Add("cd web && npm run typecheck && npm test");
            }
        }
    }

    private static (string Folder, string Prefix, string Module, string? Problem) FindModule(string root, string workingDirectory, string? module, string? prefix)
    {
        var src = Path.Combine(root, "src");
        var candidates = Directory.Exists(src)
            ? Directory.EnumerateDirectories(src).Where(static d => Directory.EnumerateDirectories(d, "*.Domain").Any()).ToList()
            : [];
        if (module is null)
        {
            // Inside a module folder the module is the one that holds the working directory.
            var inside = candidates.FirstOrDefault(c => Path.GetFullPath(workingDirectory).StartsWith(Path.GetFullPath(c) + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.GetFullPath(workingDirectory) == Path.GetFullPath(c));
            if (inside is null)
            {
                return ("", "", "", "give --module (the module to add the entity to), or run the command inside the module's folder");
            }

            var inName = Path.GetFileName(inside);
            var dot = inName.IndexOf('.', StringComparison.Ordinal);
            return (inside, inName[..dot], inName[(dot + 1)..], null);
        }

        var matches = candidates.Where(c => Path.GetFileName(c).EndsWith("." + module, StringComparison.Ordinal) && (prefix is null || Path.GetFileName(c) == prefix + "." + module)).ToList();
        if (matches.Count == 0)
        {
            return ("", "", "", $"no module \"{module}\" under src (a folder Prefix.{module} with its layer projects); create it with: eolent module add {module} --entity <Entity>");
        }

        if (matches.Count > 1)
        {
            return ("", "", "", $"more than one module is called \"{module}\"; choose with --prefix");
        }

        var folderName = Path.GetFileName(matches[0]);
        return (matches[0], folderName[..^(module.Length + 1)], module, null);
    }
}
