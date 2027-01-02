using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Eolent.Cli;

/// <summary>
/// <c>eolent entity add &lt;Line&gt; --lines-of &lt;Record&gt;</c> (hub ADR 0046, spec/lines.md): the lines of a record that exists. It writes the files of the lines (<see cref="LinesGenerator"/>) and edits the
/// record's own files, each at the lines <c>entity add</c> wrote; every edit is computed before anything is written, so a record whose code was changed by hand is refused with the line that is missing.
/// </summary>
public sealed partial class CliApp
{
    // The options of entity add that do not fit lines, with why.
    private static readonly (string Option, string Why)[] NotForLines =
    [
        ("delete", "a line is removed by saving its record without it"),
        ("hard-delete", "a line is removed by saving its record without it"),
        ("delete-permission", "lines have no permissions of their own: the record's cover them"),
        ("no-create", "lines are created through their record"),
        ("no-update", "lines are changed through their record"),
        ("lookup", "a lookup is a list a tenant manages, not the lines of a record"),
        ("row", "a lookup is a list a tenant manages, not the lines of a record"),
        ("key", "a key with a unique index would refuse two lines that swap it; check a value that is unique among the lines in the record's service"),
        ("key-within", "a key with a unique index would refuse two lines that swap it; check a value that is unique among the lines in the record's service"),
        ("history", "the changes of lines are in the history of their record: give the record a history (eolent history add)"),
        ("attachments", "a line has no id that lasts beyond its record's saves and no operations of its own, so it has no files"),
        ("owned", "a line is owned as its record is"),
        ("bulk", "lines are changed and removed through their record"),
        ("import", "an import creates records, not their lines"),
        ("no-import", "an import creates records, not their lines"),
    ];

    // The files of a record's page: what @eolent/web screens writes again once they are deleted.
    private static readonly string[] PageFileEnds = [".tsx", ".messages.ts", ".test.tsx"];

    private static async Task<string?> LinesAddAsync(Session session, Args args)
    {
        foreach (var (option, why) in NotForLines)
        {
            if (args.Flag(option) || args.Get(option) is not null)
            {
                return $"--{option} does not fit --lines-of: {why}";
            }
        }

        var name = args.Positional[2];
        var plural = args.Get("plural") ?? name + "s";
        if (!PascalName().IsMatch(name) || !PascalName().IsMatch(plural))
        {
            return "give the entity name and --plural as one word starting with a capital letter (letters and digits only)";
        }

        var parent = args.Get("lines-of");
        if (parent is null)
        {
            return "--lines-of names the record the lines belong to (--lines-of Order, or --lines-of Sales.Order)";
        }

        var (fields, fieldProblem) = EntityDefinition.ParseFields(args.GetAll("field"));
        if (fieldProblem is not null)
        {
            return fieldProblem;
        }

        (fields, fieldProblem) = EntityDefinition.MarkServer(fields, args.GetAll("server"));
        if (fieldProblem is not null)
        {
            return fieldProblem;
        }

        if (EntityDefinition.CheckServerDefaults(fields, create: true) is { } serverProblem)
        {
            return serverProblem;
        }

        if (fields.All(static f => f.Server))
        {
            return "every field is server, so a line could say nothing: give at least one field a client writes";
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

        if (parent.Split('.') is [var parentModule, var parentName])
        {
            if (parentModule != module)
            {
                return $"--lines-of {parent}: the lines and their record are in one module, and this is {module}";
            }

            parent = parentName;
        }

        if (!PascalName().IsMatch(parent) || parent == name)
        {
            return "--lines-of names another entity of the module, in one word starting with a capital letter";
        }

        if (EntityNames.Problem(name, prefix, module) is { } unbuildable)
        {
            return unbuildable;
        }

        foreach (var f in fields)
        {
            if (f.IsSecret)
            {
                return $"{f.Name} is a secret: lines have none (their list and their record's read would show that it is set, and a line is sent whole at every save)";
            }

            if (f.Long)
            {
                return $"{f.Name} is a long text: a list never carries one, and lines are listed; give it a length (string:1000)";
            }

            if (f.IsJson)
            {
                return $"{f.Name} is a JSON field: a list never carries one, and lines are listed";
            }

            if (f.Group is not null)
            {
                return $"{f.Name} has group=, which names a section of a record's screens; lines have no screens of their own";
            }

            if (f.Reference == name || f.Reference == parent)
            {
                return $"{f.Name} is ref={f.Reference}: a line has {parent}Id already, and lines do not refer to each other";
            }

            if (f.Name.Equals("Position", StringComparison.OrdinalIgnoreCase) || f.Name.Equals(parent + "Id", StringComparison.OrdinalIgnoreCase) || f.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return $"\"{f.Name}\" is a name the line has already (Position, {parent}Id, its own name); choose another name";
            }
        }

        if (name == parent + "Lines")
        {
            return $"{name} is the name of the files that save the lines of {parent}; choose another";
        }

        var (total, totalProblem) = ParseTotal(args.Get("total"), fields);
        if (totalProblem is not null)
        {
            return totalProblem;
        }

        var ns = prefix + "." + module;
        var api = Path.Combine(moduleFolder, ns + ".Api");
        var moduleClass = Path.Combine(api, module + "Module.cs");
        var manifest = Path.Combine(api, "module.json");
        var endpointsFile = Path.Combine(api, parent + "Endpoints.cs");
        var serviceFile = Path.Combine(moduleFolder, ns + ".Application", parent + "Service.cs");
        var rulesFile = Path.Combine(moduleFolder, ns + ".Application", parent + "Rules.cs");
        var domainFile = Path.Combine(moduleFolder, ns + ".Domain", parent + ".cs");
        var modelFile = Path.Combine(moduleFolder, ns + ".Infrastructure", parent + "Store.cs");
        var testsFile = Path.GetFullPath(Path.Combine(moduleFolder, "..", "..", "tests", ns + ".Tests", parent + "ApiTests.cs"));
        if (!File.Exists(moduleClass) || !File.Exists(manifest))
        {
            session.Fail($"{(File.Exists(moduleClass) ? manifest : moduleClass)} does not exist: this does not look like a module made from the eolent-module template.");
            return null;
        }

        var missing = new[] { endpointsFile, serviceFile, rulesFile, domainFile, modelFile }.FirstOrDefault(static p => !File.Exists(p));
        if (missing is not null)
        {
            return $"the module {module} has no entity {parent} as eolent entity add writes it ({missing} does not exist): the record comes first (eolent entity add {parent} --module {module})";
        }

        string? web = null;
        if (args.Flag("ui"))
        {
            web = WebProject(root, session.WorkingDirectory, args.Get("web"), out var webProblem);
            if (webProblem is not null)
            {
                return webProblem;
            }

            if (WebTool.LinesProblem(WebTool.ApplicationVersion(root)) is { } versionProblem)
            {
                return versionProblem;
            }

            if (!File.Exists(WebDefinition.PathOf(moduleFolder, parent)))
            {
                return $"--ui writes the screens of {parent} from its definition, and {WebDefinition.PathOf(moduleFolder, parent)} does not exist: run eolent entity add of {parent} again to write one, then this command";
            }
        }

        var repeat = File.Exists(Path.Combine(api, parent + "Lines.cs"));
        if (LinesProblem(File.ReadAllText(manifest), api, module, parent, name) is { } lineProblem)
        {
            return lineProblem;
        }

        var endpoints = File.ReadAllText(endpointsFile);
        var service = File.ReadAllText(serviceFile);
        var parentPlural = Regex.Match(endpoints, "RequirePermission\\(\"" + Regex.Escape(module) + "\\.(?<plural>[A-Z][A-Za-z0-9]*)\\.Read\"\\)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)).Groups["plural"].Value;
        if (parentPlural.Length == 0 || !endpoints.Contains($"{parent}Response Show({parent} entity)", StringComparison.Ordinal))
        {
            return $"{endpointsFile} does not look like the endpoints of an entity made by eolent entity add (its Read permission and its Show method): write the lines by hand";
        }

        if (endpoints.Contains("ListInOrderAsync", StringComparison.Ordinal))
        {
            return $"{parent} is a lookup (a list a tenant manages): lines belong to a record";
        }

        if (!endpoints.Contains($"Accepts<Create{parent}>", StringComparison.Ordinal) || !endpoints.Contains($"Accepts<Update{parent}>", StringComparison.Ordinal))
        {
            return $"{parent} has no create or no update operation of the form eolent entity add writes: lines are saved through them";
        }

        var domain = File.ReadAllText(domainFile);
        if (total is not null && !repeat && Regex.IsMatch(domain, $@"public [^\n]*\s{total.Name} \{{", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
        {
            return $"{parent} has a property {total.Name} already: --total names a new one, which only the server writes";
        }

        if (!repeat && Regex.IsMatch(domain, @"public [^\n]*\sLines \{", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
        {
            return $"{parent} has a property Lines already, which is the name of the lines in its requests and answers";
        }

        var parentPluralSegment = ApiRoute.Read(endpoints, parent, parentPlural);
        if (ApiRoute.SegmentOf(plural) == parentPluralSegment.Segment)
        {
            return $"--plural {plural} gives the lines the path of {parent}; choose another";
        }

        var rules = File.ReadAllText(rulesFile);
        var parameters = Regex.Match(rules, $@"public sealed record Create{parent}\((?<p>.*)\)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)).Groups["p"].Value;
        if (parameters.Length == 0)
        {
            return $"{rulesFile} has no record Create{parent} as eolent entity add writes it: write the lines by hand";
        }

        var required = Regex.Matches(service, @"change\.Cleared\.Contains\(""(?<n>\w+)""\)\)\s*\{\s*throw new EolentValidationException\(\[ValidationItem\.Required", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))
            .Select(static m => m.Groups["n"].Value).Distinct(StringComparer.Ordinal).ToList();
        var line = new EntityDefinition(name, plural, fields) { Existing = ApiRoute.Of(api, name, plural) };
        var shape = new LinesShape(prefix, module, parent, parentPlural, parentPluralSegment, parameters, required, line, total);
        // Every reference of a line needs its target before anything is written.
        foreach (var target in shape.Targets)
        {
            if (!File.Exists(Path.Combine(api, target + "Endpoints.cs")))
            {
                return $"a field is ref={target}, and the module {module} has no entity {target}: ref= names an entity of the same module, so add it first";
            }
        }

        if (AddOnReference.Problem(root, api, name, fields, web is not null) is { } addOnProblem)
        {
            return addOnProblem;
        }

        if (web is not null)
        {
            // The pickers of a line's references are made from the targets' own definitions, as for a record with --ui.
            var (_, referenceProblem) = ReferenceTarget.ReadAll(moduleFolder, module, line);
            if (referenceProblem is not null)
            {
                return referenceProblem;
            }

            // --ui runs @eolent/web through npx: an old or missing Node stops the command before anything is written.
            if (!session.DryRun && await WebTool.ProblemAsync(session, root, WebTool.ApplicationVersion(root)).ConfigureAwait(false) is { } nodeProblem)
            {
                session.Fail(nodeProblem);
                return null;
            }
        }

        // The edits of the record's files, computed first: nothing is written when one of them cannot be made.
        var edits = new List<(string Path, string Description, string Text)>();
        try
        {
            void Plan(string path, string description, Func<string, string> change)
            {
                var text = File.ReadAllText(path);
                edits.Add((path, description, change(text)));
            }

            Plan(rulesFile, "the lines of the create and change requests", text => LineEdits.Rules(text, shape));
            Plan(serviceFile, "a create and a change that save the lines with the record", text => LineEdits.Service(text, shape));
            Plan(endpointsFile, "the operations of " + parent + " with its lines", text => LineEdits.Endpoints(text, shape));
            if (total is not null)
            {
                Plan(domainFile, "the property " + total.Name, text => LineEdits.Domain(text, shape));
                Plan(modelFile, "the column of " + total.Name, text => LineEdits.Model(text, shape));
            }

            if (File.Exists(testsFile))
            {
                Plan(testsFile, "the tests of the lines beside these", text => LineEdits.Tests(text, shape));
            }
        }
        catch (InvalidOperationException problem)
        {
            session.Fail(problem.Message);
            return null;
        }

        var files = LinesGenerator.Files(shape).Select(f => (Path: Path.GetFullPath(Path.Combine(moduleFolder, f.Path)), f.Text))
            .Where(f => File.Exists(testsFile) || !f.Path.EndsWith("LinesTests.cs", StringComparison.Ordinal)).ToList();
        var differing = files.FirstOrDefault(f => Session.Differs(f.Path, f.Text));
        if (differing.Path is not null)
        {
            session.Fail($"the lines already exist with another definition: {differing.Path} differs from what this command would write. Change it by hand, or delete it and run the command again.");
            return null;
        }

        foreach (var (path, text) in files)
        {
            session.WriteFile(path, text);
        }

        foreach (var (path, description, text) in edits)
        {
            session.Edit(path, description, _ => text);
        }

        // The actions the record has already answer it without the lines.
        foreach (var file in Directory.EnumerateFiles(api, parent + "*Endpoints.cs").Where(f => File.ReadAllText(f).Contains(LineEdits.ShownAnswer(parent), StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList())
        {
            session.Edit(file, "answer the record with its lines", code => code.Replace(LineEdits.ShownAnswer(parent), LineEdits.DocumentAnswer(parent), StringComparison.Ordinal));
        }

        session.Edit(moduleClass, "register " + name, code => LineEdits.Registration(code, shape));
        session.Edit(manifest, "the lines entity", json => LineEdits.Manifest(json, shape));
        // What the history file of the record would be before the definition names the lines.
        var history = HistoryBeforeLines(session, moduleFolder, shape);
        AddLinesDefinition(session, moduleFolder, shape);
        AddLinesToHistory(session, moduleFolder, shape, history);
        AddLinesNote(session, moduleFolder, shape);
        // A repeat that changes nothing of the backend is run to have the record's page written with its lines. The page does not wait for the tests then: what a person has added to the record since, such as a number from a series,
        // may fail tests that add its rows straight to the data layer. They still run, after the screens, and fail the command. A run that stopped before the manifest had its operations is not such a repeat.
        var nothingChanged = !session.Failed && !session.ChangedFiles && File.ReadAllText(manifest).Contains($"\"{shape.ModuleKey}{shape.ParentPlural}Preview\"", StringComparison.Ordinal);
        if (!nothingChanged)
        {
            await RunModuleTestsAsync(session, root, ns).ConfigureAwait(false);
        }

        if (!session.Failed)
        {
            session.Next.Add($"eolent migrations add Add{name}   (the table of the lines{(total is null ? string.Empty : $", and the column {total.Name} of {parent}: rows that are there start at 0")})");
            await AddLinesScreensAsync(session, root, web, moduleFolder, shape).ConfigureAwait(false);
        }

        if (nothingChanged)
        {
            var written = !session.Failed;
            await RunModuleTestsAsync(session, root, ns).ConfigureAwait(false);
            if (written && session.Failed)
            {
                session.Hint("Nothing of the backend changed in this run, and the screens were dealt with before the tests: what fails was there before.");
            }
        }

        return null;
    }

    // The screens of the record show its lines: written now when the record has no page yet, else the person is told how to have them written again (@eolent/web never overwrites a file).
    private static async Task AddLinesScreensAsync(Session session, string root, string? web, string moduleFolder, LinesShape shape)
    {
        var folder = web ?? Path.Combine(root, WebFolder);
        var file = ApiRoute.SegmentOf(shape.Parent);
        var pages = Path.Combine(folder, "src", "modules", ApiRoute.SegmentOf(shape.Module));
        var page = Path.Combine(pages, file + ".tsx");
        var written = File.Exists(page);
        if (written && File.ReadAllText(page).Contains("RecordLines<", StringComparison.Ordinal))
        {
            session.Next.Add("eolent web sync   (the typed client gets the lines)");
            return;
        }

        if (web is not null && !written)
        {
            await AddWebScreensAsync(session, root, web, moduleFolder, shape.Parent).ConfigureAwait(false);
            return;
        }

        session.Next.Add("eolent web sync   (the typed client gets the lines)");
        if (!written)
        {
            return;
        }

        var files = string.Join(", ", PageFileEnds.Select(end => Path.GetRelativePath(root, Path.Combine(pages, file + end)).Replace('\\', '/')));
        session.Next.Add($"the screens of {shape.Parent} do not show the lines: its page exists and is never overwritten. To have it written with the lines, delete {files} (what you changed in them is lost: keep a copy) and run this command again with --ui");
    }

    // Why these lines cannot be added, from the manifest and the files, or null.
    private static string? LinesProblem(string manifestJson, string api, string module, string parent, string name)
    {
        JsonArray entities;
        try
        {
            entities = JsonNode.Parse(manifestJson)?["entities"] as JsonArray ?? [];
        }
        catch (JsonException)
        {
            return "module.json is not JSON";
        }

        string? Of(JsonNode? node) => node?["linesOf"]?.GetValue<string>() is { } of ? of[(of.LastIndexOf('.') + 1)..] : null;
        string? Named(JsonNode? node) => node?["name"]?.GetValue<string>();
        if (entities.FirstOrDefault(e => Named(e) == parent) is { } record && Of(record) is { } above)
        {
            return $"{parent} is the lines of {above}: lines have no lines of their own";
        }

        if (entities.FirstOrDefault(e => Of(e) == parent && Named(e) != name) is { } other)
        {
            return $"{parent} has lines already ({Named(other)}): a record has one kind of lines";
        }

        var existing = entities.FirstOrDefault(e => Named(e) == name);
        if (existing is not null && Of(existing) == parent)
        {
            return null;
        }

        return existing is null && !File.Exists(Path.Combine(api, name + "Endpoints.cs"))
            ? null
            : $"{name} is an entity with operations of its own, and lines are written only through their record. To make it the lines of {parent} by hand: implement IRecordLine with {parent}Id and Position, remove its create, update, read and delete operations with their permissions, "
                + $"put \"linesOf\": \"{module}.{parent}\" into its manifest entry, and save its rows in the create and change of {parent} (spec/lines.md); a new entity under another name is the shorter way";
    }

    // --total total=quantity*unitPrice: one sum over the lines of the product of two required numbers of theirs.
    private static (LineTotal? Total, string? Problem) ParseTotal(string? text, IReadOnlyList<EntityField> fields)
    {
        if (text is null)
        {
            return (null, null);
        }

        var match = Regex.Match(text, "^(?<name>[a-z][A-Za-z0-9]*)=(?<a>[A-Za-z][A-Za-z0-9]*)\\*(?<b>[A-Za-z][A-Za-z0-9]*)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        var form = "--total is name=a*b, the sum over the lines of the product of two of their fields (--total total=quantity*unitPrice); anything else you write in the Totals function";
        if (!match.Success)
        {
            return (null, form);
        }

        var name = char.ToUpperInvariant(match.Groups["name"].Value[0]) + match.Groups["name"].Value[1..];
        if (name is "Id" or "TenantId" or "CreatedAt" or "UpdatedAt" or "Version" or "Cleared" or "Lines" or "IsDeleted" or "DeletedAt" or "DeletedBy")
        {
            return (null, $"--total {text}: \"{name}\" is a name the record has for something else");
        }

        var factors = new List<EntityField>();
        foreach (var group in new[] { "a", "b" })
        {
            var factor = fields.FirstOrDefault(f => string.Equals(f.Name, match.Groups[group].Value, StringComparison.OrdinalIgnoreCase));
            if (factor is null || factor.Type is not (FieldType.Int or FieldType.Long or FieldType.Decimal) || !factor.Required || factor.Server)
            {
                return (null, $"--total {text}: {match.Groups[group].Value} must be a required int, long or decimal field of the lines that a client writes (--field {match.Groups[group].Value}:decimal:required)");
            }

            factors.Add(factor);
        }

        return fields.Any(static f => f.Name.Equals(LineTotal.Amount, StringComparison.OrdinalIgnoreCase))
            ? (null, $"with --total every line has a property {LineTotal.Amount}, which the server computes: remove the --field amount")
            : (new LineTotal(name, factors[0], factors[1]), null);
    }

    // The definition of the record says what its lines are; a record with none (made before definitions) is told.
    private static void AddLinesDefinition(Session session, string moduleFolder, LinesShape shape)
    {
        var path = WebDefinition.PathOf(moduleFolder, shape.Parent);
        if (!File.Exists(path))
        {
            session.Skip("edit", path, "the definition of " + shape.Parent + " does not exist: run eolent entity add of it again to write one, then this command");
            return;
        }

        session.Edit(path, "the lines of " + shape.Parent + " in its definition", text => WebDefinition.AddLines(text, shape, moduleFolder));
    }

    private static void AddLinesNote(Session session, string moduleFolder, LinesShape shape)
    {
        var guide = Path.Combine(moduleFolder, "AGENTS.md");
        var total = shape.Total is null ? string.Empty : $"; `{shape.Total.Wire}` and each line's `amount` are computed by the server only";
        var line = $"- `{shape.Child}` is the lines of `{shape.Parent}` (spec/lines.md): saved whole through the create and change of `{shape.Parent}` (`{shape.Service}`), never on its own; `{shape.Totals}` in the Domain layer computes for the save and the preview{total}.";
        if (!File.Exists(guide) || !File.ReadAllText(guide).Contains(GuideBlockEnd, StringComparison.Ordinal))
        {
            session.Skip("edit", guide, "the module's guide has no generated block (" + GuideBlockEnd + "): add this line to it by hand: " + line);
            return;
        }

        session.Edit(guide, "the lines of " + shape.Parent + " in the module's guide", text => ModuleWiring.AddGuideLine(text, line));
    }
}
