using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Eolent.Cli.Db;

namespace Eolent.Cli;

/// <summary>
/// <c>eolent load add</c>: the load project of an application (spec/load.md) and its mapping, filled in from the description of the old database (<c>eolent db import</c>) and from the create records of the
/// application's modules. What cannot be filled in is a gap, listed in <c>load/gaps.md</c>. A file that exists is kept as it is.
/// </summary>
internal static partial class LoadAdd
{
    // What the application can create: the module, the entity, and the parameters of its Create record.
    internal sealed record AppEntity(string Module, string Name, string Namespace, IReadOnlyList<AppField> Fields)
    {
        // The name in module.json, which is what a writer gives.
        public required string Manifest { get; init; }

        public string Full => Module + "." + Name;

        // The module has a loading operation: its request is Load{Name}, and these fields are that request's.
        public bool Loads { get; init; }

        // The entity whose lines these are; null for any other.
        public string? LinesOf { get; init; }
    }

    internal sealed record AppField(string Type, string Name)
    {
        public string Wire => JsonNamingPolicy.CamelCase.ConvertName(Name);

        // A default in the record: the create does not need the value.
        public bool HasDefault { get; init; }

        public bool Required => !HasDefault && !Type.EndsWith('?');

        // The values a field of fixed values takes, as its create validator lists them; empty for any other field.
        public IReadOnlyList<string> Values { get; init; } = [];
    }

    // A Create record that the load cannot use.
    internal sealed record Unreadable(string Module, string Entity, string Reason);

    internal sealed record Draft(string Mapping, IReadOnlyList<AppEntity> Writers, IReadOnlyList<string> Gaps);

    [GeneratedRegex(@"public\s+(?:(?:sealed|partial)\s+)*(?:record(?:\s+(?:class|struct))?|class)\s+Create(?<name>[A-Z][A-Za-z0-9]*)\s*(?<open>[^\s])")]
    private static partial Regex CreateRecord();

    public static async Task<string?> RunAsync(Session session, Args args)
    {
        var root = HostWiring.FindRoot(session.WorkingDirectory);
        var host = root is null ? null : HostWiring.FindHostProject(root, out _);
        if (root is null || host is null)
        {
            session.Fail("no application found here (a folder with a solution file and src/*.Host).");
            return null;
        }

        var source = args.Get("source") ?? "old";
        if (!SourceName().IsMatch(source))
        {
            return "--source is a short name of the old system: lower case letters, digits and -";
        }

        var description = args.Get("describe") is { } file ? Path.GetFullPath(file, session.WorkingDirectory) : null;
        var folder = Path.Combine(root, "import");
        var reports = Directory.Exists(folder) ? Directory.GetFiles(folder, "*.import.json").Order(StringComparer.Ordinal).ToList() : [];
        List<ImportReport> parsed;
        ImportDescription? names = null;
        try
        {
            parsed = [.. reports.Select(static path => ImportReport.Parse(File.ReadAllText(path), path))];
            if (description is not null)
            {
                names = JsonSerializer.Deserialize<ImportDescription>(await File.ReadAllTextAsync(description).ConfigureAwait(false), JsonSerializerOptions.Web)
                    ?? throw new ImportException($"{description} is empty");
            }
        }
        catch (Exception exception) when (exception is ImportException or JsonException or IOException)
        {
            session.Fail(exception.Message);
            return null;
        }

        if (parsed.Count == 0 && names is null)
        {
            session.Fail("there is no description of the old database: run `eolent db import --module <Name> --describe <names.json>` first (it writes import/<Name>.import.json), or give --describe <names.json>.");
            return null;
        }

        var app = Path.GetFileName(host)[..^".Host.csproj".Length];
        var hostProgramPath = Path.Combine(Path.GetDirectoryName(host)!, "Program.cs");
        var hostProgram = await File.ReadAllTextAsync(hostProgramPath).ConfigureAwait(false);
        var addOns = LoadAddOns.Installed(hostProgram);
        var (entities, unreadable) = AppEntities(root);
        if (entities.Count == 0 && addOns.Count == 0)
        {
            session.Fail(unreadable.Count == 0
                ? "the application's modules have no Create<Entity> record: add the entities first (`eolent module add`, `eolent entity add`)."
                : "no Create<Entity> record of the application's modules can be used: " + string.Join("; ", unreadable.Select(static u => u.Reason)) + ".");
            return null;
        }

        // With a description file alone, every name in it is a table of the old database.
        var unused = names is not null && parsed.Count > 0 ? Unmatched(names, parsed) : [];
        if (names is not null)
        {
            Undecided(names);
            Apply(names, parsed);
        }

        var filled = Fill(source, parsed.Count > 0 ? parsed : [FromDescription(names!)], entities, unreadable, parsed.Count == 0, addOns);
        var draft = filled with { Gaps = [.. unused, .. filled.Gaps] };
        // Tables whose names say no entity of the application: a person says which is which, in a file that is proposed to them.
        var proposal = Path.Combine(root, "load", "names.json");
        var proposed = names is null && parsed.Count > 0 ? Proposal(parsed, entities, addOns) : null;
        var record = Path.Combine(root, "load", "added.txt");
        var done = File.Exists(record)
            ? (await File.ReadAllLinesAsync(record).ConfigureAwait(false)).Where(static l => l.Length > 0 && l[0] != '#').ToHashSet(StringComparer.Ordinal)
            : [];
        // A proposal that the person removed is not made again.
        if (done.Contains("names file") && !File.Exists(proposal))
        {
            proposed = null;
        }

        if (proposed is not null && draft.Writers.Count == 0 && addOns.Count == 0)
        {
            Keep(session, proposal, proposed);
            done.Add("names file");
            session.Gaps.AddRange(draft.Gaps);
            WriteRecord(session, record, done);
            if (!session.Failed)
            {
                session.Next.Add("No table has the name of an entity of the application, so nothing else is written: in load/names.json fill each \"?\" with your entity and its field (what stays \"?\" is not loaded)");
                session.Next.Add("Then `eolent load add --describe load/names.json`");
            }

            return null;
        }

        if (draft.Writers.Count == 0 && addOns.Count == 0)
        {
            session.Fail("no table of the description matches an entity of the application: name the entities in the description file (--describe). " + string.Join(" ", draft.Gaps.Take(5)));
            return null;
        }

        var project = Path.Combine(root, "src", app + ".Load");
        var csproj = Path.Combine(project, app + ".Load.csproj");
        var created = !File.Exists(csproj);
        var program = Path.Combine(project, "Program.cs");
        var mapping = Path.Combine(root, "load", "mapping.json");
        var gaps = new List<string>(draft.Gaps);
        // What the mapping of the person names is written too, and what the draft has that theirs lacks is told.
        var mapped = File.Exists(mapping) ? Targets(await File.ReadAllTextAsync(mapping).ConfigureAwait(false)) : null;
        if (mapped is not null)
        {
            gaps.AddRange(draft.Writers.DistinctBy(static w => w.Full).Where(w => !mapped.Contains(w.Full)).Select(static w => $"load/mapping.json has no entry for {w.Full}: add one, or it is not loaded."));
        }

        var writers = draft.Writers.Concat(entities.Where(e => mapped?.Contains(e.Full) == true)).DistinctBy(static w => w.Full).ToList();
        // A package of an add-on that the person removed with its writers is not added again.
        var newAddOns = addOns.Where(a => !done.Contains("add-on " + a.Name)).ToList();
        if (File.Exists(csproj))
        {
            foreach (var addOn in newAddOns)
            {
                session.Edit(csproj, $"the load package of {addOn.Name}", text => HostWiring.AddPackageReference(text, $"Eolent.{addOn.Name}.Load"));
            }
        }
        else
        {
            session.WriteFile(csproj, ProjectFile(app, addOns));
        }

        var added = writers.Select(static w => (
            Probe: $@"\b{Regex.Escape(w.Namespace)}\.(?:Domain\.{w.Name}\b|Application\.(?:Load|Create){w.Name}\b)",
            Name: w.Full,
            Text: w.Loads ? LoadingWriter(w) : CreatingWriter(w))).ToList();
        string loadProgram;
        if (File.Exists(program))
        {
            var before = await File.ReadAllTextAsync(program).ConfigureAwait(false);
            loadProgram = before;
            session.Edit(program, "what the application got since: modules, add-ons and writers", text => loadProgram = LoadAddOns.Extend(text, hostProgram, addOns, added, done, gaps));
        }
        else
        {
            loadProgram = ProgramFile(app, hostProgram, writers, addOns);
            session.WriteFile(program, loadProgram);
            // Nothing is added to what was just written: this notes what it holds.
            _ = LoadAddOns.Extend(loadProgram, hostProgram, addOns, added, done, []);
        }

        // After a step that failed there is nothing to fill in yet.
        var propose = proposed is not null && !session.Failed;
        if (propose)
        {
            Keep(session, proposal, proposed!);
            done.Add("names file");
        }

        gaps.InsertRange(0, LoadAddOns.Setup(hostProgram, loadProgram, addOns));
        Keep(session, mapping, draft.Mapping);
        var gapsFile = Path.Combine(root, "load", "gaps.md");
        var repeated = File.Exists(gapsFile);
        var told = WriteGaps(session, gapsFile, [.. gaps.Distinct(StringComparer.Ordinal)], mapped is not null, done);
        WriteRecord(session, record, done);

        session.Edit(host, "lets the load project use the host's database context", text => text.Contains($"InternalsVisibleTo Include=\"{app}.Load\"", StringComparison.Ordinal)
            ? text
            : text.Replace("</Project>", $"  <ItemGroup>\n    <InternalsVisibleTo Include=\"{app}.Load\" />\n  </ItemGroup>\n\n</Project>", StringComparison.Ordinal));
        // The application owns the migrations, so it has the tables of the load too.
        session.Edit(Path.Combine(Path.GetDirectoryName(host)!, "Program.cs"), "the load map in the application's model", AddLoadMap);
        // A load program composes the modules like a host, which the application's architecture tests must know.
        var tests = Path.Combine(root, "tests");
        foreach (var rules in Directory.Exists(tests) ? Directory.GetFiles(tests, "ArchitectureTests.cs", SearchOption.AllDirectories) : [])
        {
            session.Edit(rules, "the load project is a composition root, like the host", text => text.Contains($"\"{app}.Load\"", StringComparison.Ordinal)
                ? text
                : text.Replace($"HostProjects = [\"{app}.Host\"", $"HostProjects = [\"{app}.Host\", \"{app}.Load\"", StringComparison.Ordinal));
        }

        var packages = Path.Combine(root, "Directory.Packages.props");
        if (File.Exists(packages))
        {
            // A project that is written anew references every add-on; in one that exists, only what is new needs a version.
            foreach (var package in (created ? addOns : newAddOns).Select(static a => $"Eolent.{a.Name}.Load").Prepend("Eolent.Kernel.Load"))
            {
                session.Edit(packages, "the version of " + package, xml => HostWiring.AddPackageVersion(xml, package));
            }
        }

        var ignore = Path.Combine(root, ".gitignore");
        if (!File.Exists(ignore))
        {
            Keep(session, ignore, IgnoreLines);
        }
        else
        {
            session.Edit(ignore, "keeps the files of a load that hold personal data or the key out of version control", static text
                => text.Contains("load/load-key.env", StringComparison.Ordinal) ? text : text.TrimEnd('\n') + "\n\n" + IgnoreLines);
        }

        WriteKey(session, Path.Combine(root, "load", "load-key.env"));
        if (created && !session.Failed)
        {
            var solution = Directory.EnumerateFiles(root).FirstOrDefault(static f => f.EndsWith(".slnx", StringComparison.Ordinal) || f.EndsWith(".sln", StringComparison.Ordinal));
            if (solution is null)
            {
                session.Skip("run", csproj, "no .slnx or .sln in the application's folder: add the load project to your solution by hand");
            }
            else
            {
                await session.RunAsync(root, "dotnet", "sln", solution, "add", csproj).ConfigureAwait(false);
            }
        }

        session.Gaps.AddRange(told);
        // After a step that failed there is nothing to apply or to plan yet.
        if (!session.Failed)
        {
            // Said here too: gaps.md may hold them since an earlier run, and then they are not told as new.
            foreach (var name in unused)
            {
                session.Next.Add(name);
            }

            if (propose)
            {
                session.Next.Add("Some tables have names of no entity: fill each \"?\" in load/names.json, delete load/mapping.json if you have not changed it, and run `eolent load add --describe load/names.json`");
            }

            session.Next.Add($"Read load/gaps.md ({told.Count}{(repeated ? " new" : string.Empty)}) and finish load/mapping.json and its checks");
            session.Next.Add("`eolent migrations add AddLoadMap`, then apply it to the database of the application");
            session.Next.Add("Set the variables: APP_CONNECTION (the application's database), EOLENT_LOAD_SOURCE (the old one, a user that only reads), and for a run `set -a; . load/load-key.env; set +a` (keep a copy of the key outside the repository)");
            session.Next.Add("Then `eolent load plan`");
        }

        return null;
    }

    private const string IgnoreLines = "# A load (spec/load.md): personal data and the key of the load.\nload/users.csv\nload/merge.csv\nload/report/\nload/load-key.env\n";

    [GeneratedRegex("^[a-z][a-z0-9-]{0,30}$")]
    private static partial Regex SourceName();

    internal static string AddLoadMap(string program)
    {
        if (program.Contains("AddEolentLoadMap()", StringComparison.Ordinal))
        {
            return program;
        }

        var lines = program.ReplaceLineEndings("\n").Split('\n').ToList();
        var at = lines.FindIndex(static l => l.StartsWith("builder.Services.AddEolentData<", StringComparison.Ordinal));
        if (at < 0)
        {
            throw new InvalidOperationException("no line builder.Services.AddEolentData<...>: add builder.Services.AddEolentLoadMap(); where the host registers its services.");
        }

        // After the whole statement: the registration may go over several lines.
        lines.Insert(StatementEnd(lines, at) + 1, "// The tables of a load from an old system (spec/load.md): in this application's migrations.\nbuilder.Services.AddEolentLoadMap();");
        return string.Join('\n', lines);
    }

    private const string Unknown = "?";

    // What the names file leaves as "?" is not said.
    private static void Undecided(ImportDescription names)
    {
        foreach (var table in names.Tables.Values)
        {
            table.Entity = table.Entity == Unknown ? null : table.Entity;
            foreach (var column in table.Columns.Values)
            {
                column.Property = column.Property == Unknown ? null : column.Property;
            }
        }
    }

    // What a names file says of no table and no column of the reports, each as a gap.
    private static List<string> Unmatched(ImportDescription names, List<ImportReport> reports)
    {
        var unused = new List<string>();
        foreach (var (key, described) in names.Tables)
        {
            // The tables the key is applied to: a plain name is of each module's table of that name, unless the file names that one with its module.
            var tables = reports.SelectMany(r => r.Tables
                    .Where(t => key == $"{r.Module}.{t.Table}" || (key == t.Table && !names.Tables.ContainsKey($"{r.Module}.{t.Table}")))
                    .Select(t => (r.Module, Table: t)))
                .ToList();
            if (tables.Count == 0)
            {
                if (!reports.Exists(r => r.Table(key) is not null))
                {
                    unused.Add($"names file: the reports have no table {key}, so what it says of it is not used.");
                }

                continue;
            }

            // A table that a report skips has no columns to speak of where another report imports it.
            var read = tables.Exists(static t => t.Table.Decision == "import") ? tables.FindAll(static t => t.Table.Decision == "import") : tables;
            foreach (var (module, table) in read)
            {
                var where = read.Count > 1 ? $"the report of {module}" : "the reports";
                unused.AddRange(described.Columns.Keys
                    .Where(column => !table.Columns.Exists(c => c.Column == column))
                    .Select(column => $"names file: the table {key} has no column {column} in {where}, so it is not used."));
            }
        }

        return unused;
    }

    // A names file over reports: what it says of a table or a column goes before what the report reads. A key is a table's name, or
    // <Module>.<table> where the reports of two modules have a table of one name.
    private static void Apply(ImportDescription names, List<ImportReport> reports)
    {
        foreach (var report in reports)
        {
            var prefix = report.Module + ".";
            foreach (var (key, described) in names.Tables)
            {
                var table = report.Table(key) is null && key.StartsWith(prefix, StringComparison.Ordinal) ? key[prefix.Length..] : key;
                // A name with the module goes before a plain one.
                if (table == key && names.Tables.ContainsKey(prefix + key))
                {
                    continue;
                }

                if (report.Table(table) is not { } read)
                {
                    continue;
                }

                if (described.Entity is { } entity)
                {
                    // As in `db import`: where several entities lie over the table, the name is of the one over the table alone, so that a
                    // names file that both commands read names one entity and not two.
                    var known = report.Entities.Find(e => e.Root == table && (e.RootOnly || e.RequiredParts.Count == 0))
                        ?? report.Entities.Find(e => e.Root == table);
                    if (known is null)
                    {
                        report.Entities.Add(new ReportEntity { Name = entity, Root = table });
                    }
                    else
                    {
                        known.Name = entity;
                    }
                }

                foreach (var (column, about) in described.Columns)
                {
                    if (read.Columns.Find(c => c.Column == column) is { } target)
                    {
                        target.Property = about.Property ?? target.Property;
                        // A code left as "?" keeps the name that the report has for it, and its value.
                        target.Codes = about.Codes.Count == 0 ? target.Codes : [.. about.Codes.Select(c => new ReportCode { Value = c.Key, Name = c.Value == Unknown ? target.Codes?.Find(r => r.Value == c.Key)?.Name : c.Value })];
                    }
                }
            }
        }
    }

    // The names file to fill in, in the form that --describe reads: the names as the tool reads them, and "?" where a person decides. Null when every table has its entity.
    private static string? Proposal(IReadOnlyList<ImportReport> reports, IReadOnlyList<AppEntity> entities, IReadOnlyList<LoadAddOns.AddOn> addOns)
    {
        var tables = new JsonObject();
        var open = false;
        // Table names are unique in a schema only: a name that two modules import is written with its module, also where one of the tables is
        // not the root of an entity, since a plain name is of every table of that name.
        var shared = reports.SelectMany(static r => r.Tables
                .Where(static t => t.Decision == "import")
                .Select(t => (r.Module, t.Table)))
            .Distinct()
            .GroupBy(static t => t.Table, StringComparer.Ordinal)
            .Where(static g => g.Count() > 1)
            .Select(static g => g.Key)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var report in reports)
        {
            foreach (var entity in report.Entities)
            {
                if (report.Table(entity.Root) is not { } table || table.Decision != "import")
                {
                    continue;
                }

                var key = shared.Contains(table.Table) ? $"{report.Module}.{table.Table}" : table.Table;
                if (tables.ContainsKey(key))
                {
                    continue;
                }

                var target = entities.FirstOrDefault(e => Plain(e.Name) == Plain(entity.Name));
                var ofAddOn = addOns.Any(a => a.Entities.Any(e => Plain(e) == Plain(entity.Name)));
                open |= target is null && !ofAddOn;
                var columns = new JsonObject();
                foreach (var column in table.Columns.Where(c => c.Use is not ("secret" or "skip" or "key" or "version") && c.Column != table.Key?.Column))
                {
                    var field = target?.Fields.FirstOrDefault(f => Plain(f.Name) == Plain(column.Property ?? column.Column) || Plain(f.Name) == Plain(column.Column));
                    columns[column.Column] = new JsonObject { ["property"] = field?.Wire ?? Unknown, ["readAs"] = column.Property ?? column.Column };
                }

                tables[key] = new JsonObject { ["entity"] = target?.Name ?? (ofAddOn ? entity.Name : Unknown), ["readAs"] = entity.Name, ["columns"] = columns };
            }
        }

        if (!open)
        {
            return null;
        }

        var json = new JsonObject
        {
            ["entitiesOfTheApplication"] = new JsonObject(entities.DistinctBy(static e => e.Full).Select(static e => KeyValuePair.Create(e.Full, (JsonNode?)new JsonArray([.. e.Fields.Select(static f => (JsonNode)JsonValue.Create(f.Wire))])))),
            ["tables"] = tables,
        };
        return json.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, NewLine = "\n" }) + "\n";
    }

    // The entities a mapping names, or null when it cannot be read: the load says why.
    private static HashSet<string>? Targets(string mapping)
    {
        try
        {
            using var json = JsonDocument.Parse(mapping, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            return json.RootElement.TryGetProperty("entities", out var entities) && entities.ValueKind == JsonValueKind.Array
                ? [.. entities.EnumerateArray().Select(static e => e.TryGetProperty("target", out var target) ? target.ToString() : string.Empty)]
                : [];
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // What has been put into the load project and listed as a gap, so that a repeat does not put back what a person removed.
    private static void WriteRecord(Session session, string path, HashSet<string> done)
    {
        const string Head = "# What `eolent load add` has put into the load project and listed in gaps.md. A line here is not added again: delete it to have it added.\n";
        var text = Head + string.Concat(done.Order(StringComparer.Ordinal).Select(static d => d + "\n"));
        if (File.Exists(path))
        {
            session.Edit(path, "what the load project got", _ => text);
        }
        else
        {
            session.WriteFile(path, text);
        }
    }

    // The list of what is left to a person. One that exists keeps what it says and gets what is new; an item of the command that no longer holds goes. An item that a person deleted stays deleted: done names what was listed.
    // Answers what it got.
    private static List<string> WriteGaps(Session session, string path, List<string> gaps, bool mappingRead, HashSet<string> done)
    {
        const string Head = "# What `eolent load add` could not fill in\n\n";
        const string Nothing = "Nothing.";
        // A gap of several lines, such as one with the writer to add by hand, is one item of the list.
        static string Item(string gap) => "- " + string.Join('\n', gap.Split('\n').Select(static (l, i) => i == 0 || l.Length == 0 ? l : "  " + l));

        // The first line names a gap; the code under it may change with the writer.
        static string Key(string gap) => "gap " + gap.Split('\n')[0];
        // An item that the command takes out when it no longer holds, so that it is listed again when it holds again.
        bool Passing(string line) => line == "- " + LoadAddOns.PaymentStateNeeded
            || (mappingRead && line.StartsWith("- load/mapping.json has no entry for ", StringComparison.Ordinal))
            || Unplaced().IsMatch(line);
        var current = gaps.Select(Key).ToHashSet(StringComparer.Ordinal);
        var listedBefore = done.ToHashSet(StringComparer.Ordinal);
        done.RemoveWhere(k => k.StartsWith("gap ", StringComparison.Ordinal) && Passing("- " + k[4..]) && !current.Contains(k));
        done.UnionWith(current);

        if (!File.Exists(path))
        {
            session.WriteFile(path, Head + (gaps.Count == 0 ? Nothing + "\n" : string.Concat(gaps.Select(static g => Item(g) + "\n"))));
            return gaps;
        }

        var added = new List<string>();
        session.Edit(path, "what is new since it was written", text =>
        {
            var lines = text.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n').ToList();
            var removed = 0;
            for (var i = lines.Count - 1; i >= 0; i--)
            {
                if (!Passing(lines[i]) || current.Contains(Key(lines[i][2..])))
                {
                    continue;
                }

                // The item and the lines under it, such as its block of code.
                var end = i + 1;
                while (end < lines.Count && (lines[end].Length == 0 || lines[end].StartsWith("  ", StringComparison.Ordinal)))
                {
                    end++;
                }

                lines.RemoveRange(i, end - i);
                removed++;
            }

            var known = "\n" + string.Join('\n', lines) + "\n";
            added = gaps.Where(g => !listedBefore.Contains(Key(g)) && !known.Contains("\n" + Item(g) + "\n", StringComparison.Ordinal)).ToList();
            if (added.Count == 0 && removed == 0)
            {
                return text;
            }

            lines.RemoveAll(static l => l == Nothing);
            lines.AddRange(added.Select(Item));
            var listed = lines.Any(static l => l.StartsWith("- ", StringComparison.Ordinal));
            return string.Join('\n', lines).TrimEnd('\n') + (listed ? "\n" : "\n\n" + Nothing + "\n");
        });
        return added;
    }

    // An item for a writer or a module that had no place to go to.
    [GeneratedRegex(@"^- (the writers? of [\w.]+: the load project's Program\.cs has no line |\w+Module: register it in the load project's Program\.cs )")]
    private static partial Regex Unplaced();

    // The line that ends the statement starting at `start`: one that closes it, outside any block it opened.
    private static int StatementEnd(IReadOnlyList<string> lines, int start)
    {
        var depth = 0;
        for (var i = start; i < lines.Count; i++)
        {
            depth += lines[i].Count(static c => c is '(' or '{') - lines[i].Count(static c => c is ')' or '}');
            if (depth <= 0 && lines[i].TrimEnd().EndsWith(';'))
            {
                return i;
            }
        }

        return start;
    }

    // A file the person has not got yet; one that exists is theirs.
    private static void Keep(Session session, string path, string text)
    {
        if (File.Exists(path))
        {
            session.Skip("create", path, "exists: kept as it is");
            return;
        }

        session.WriteFile(path, text);
    }

    // The key is made once, in a file only its owner reads; it is never printed.
    private static void WriteKey(Session session, string path)
    {
        if (File.Exists(path))
        {
            session.Skip("create", path, "exists: the load key is made once");
            return;
        }

        if (!session.DryRun)
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var writer = new StreamWriter(path, new UTF8Encoding(false), options);
            writer.Write("EOLENT_LOAD_KEY=" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) + "\n");
        }

        session.Record("create", path, "a new load key");
    }

    // The entities the load can write, and the ones that have a Create record it cannot use, with the reason.
    internal static (List<AppEntity> Entities, List<Unreadable> Unreadable) AppEntities(string root)
    {
        var src = Path.Combine(root, "src");
        var found = new List<AppEntity>();
        var unreadable = new List<Unreadable>();
        foreach (var folder in Directory.EnumerateDirectories(src, "*.Application", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var ns = Path.GetFileName(folder)[..^".Application".Length];
            var module = ns[(ns.LastIndexOf('.') + 1)..];
            var json = Path.Combine(Path.GetDirectoryName(folder)!, ns + ".Api", "module.json");
            var manifest = File.Exists(json) ? (string?)JsonNode.Parse(File.ReadAllText(json))?["name"] : null;
            foreach (var file in Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                var code = WithoutComments(File.ReadAllText(file));
                foreach (Match match in CreateRecord().Matches(code))
                {
                    var name = match.Groups["name"].Value;
                    // The service of the same name is what a writer calls.
                    var service = Directory.EnumerateFiles(folder, name + "Service.cs", SearchOption.AllDirectories).Any();
                    if (match.Groups["open"].Value != "(")
                    {
                        // Something else named Create..., such as a validator, unless a service of the entity says it is the request.
                        if (service)
                        {
                            unreadable.Add(new Unreadable(module, name, $"Create{name} has no parameters in parentheses, which is the only form that is read"));
                        }
                    }
                    else if (!service)
                    {
                        unreadable.Add(new Unreadable(module, name, $"there is no {name}Service.cs beside Create{name}"));
                    }
                    else if (Fields(code, match.Index + match.Length) is not { } fields)
                    {
                        unreadable.Add(new Unreadable(module, name, $"the parameters of Create{name} could not be read"));
                    }
                    else
                    {
                        var loading = LoadingFields(folder, name);
                        var valued = FixedValues(folder, name, loading ?? fields);
                        found.Add(new AppEntity(module, name, ns, valued) { Manifest = manifest ?? module.ToLowerInvariant(), Loads = loading is not null });
                    }
                }
            }
        }

        AddLines(src, found, unreadable);
        return (found, unreadable);
    }

    // The lines of a record have no Create record: the manifest names them, and what a load writes them with is their loading operation.
    private static void AddLines(string src, List<AppEntity> found, List<Unreadable> unreadable)
    {
        foreach (var folder in Directory.EnumerateDirectories(src, "*.Application", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var ns = Path.GetFileName(folder)[..^".Application".Length];
            var module = ns[(ns.LastIndexOf('.') + 1)..];
            var json = Path.Combine(Path.GetDirectoryName(folder)!, ns + ".Api", "module.json");
            if (!File.Exists(json) || JsonNode.Parse(File.ReadAllText(json)) is not JsonObject manifest)
            {
                continue;
            }

            foreach (var entity in manifest["entities"] as JsonArray ?? [])
            {
                if (entity?["name"]?.GetValue<string>() is not { } name || entity["linesOf"]?.GetValue<string>() is not { } linesOf)
                {
                    continue;
                }

                var parent = linesOf[(linesOf.LastIndexOf('.') + 1)..];
                if (LoadingFields(folder, name) is { } fields)
                {
                    found.Add(new AppEntity(module, name, ns, FixedValues(folder, name, fields)) { Manifest = (string?)manifest["name"] ?? module.ToLowerInvariant(), Loads = true, LinesOf = parent });
                }
                else
                {
                    unreadable.Add(new Unreadable(module, name, $"it is the lines of {parent} and has no loading operation: run `eolent entity add {name} --module {module} --lines-of {parent}` again, with the --field and --total of the first time, which adds it"));
                }
            }
        }
    }

    // The create validator of a generated entity lists the values of a field as "{Name}Values".
    private static List<AppField> FixedValues(string folder, string name, List<AppField> fields)
    {
        var values = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var code = WithoutComments(File.ReadAllText(file));
            var at = Regex.Match(code, $@"\bclass\s+(?:Create)?{Regex.Escape(name)}Validator\b", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            if (!at.Success)
            {
                continue;
            }

            var next = code.IndexOf(" class ", at.Index + at.Length, StringComparison.Ordinal);
            var body = code[at.Index..(next < 0 ? code.Length : next)];
            foreach (Match list in ValuesList().Matches(body))
            {
                values[list.Groups["name"].Value] = [.. Literal().Matches(list.Groups["values"].Value).Select(static m => m.Groups[1].Value)];
            }
        }

        return [.. fields.Select(f => values.TryGetValue(f.Name, out var takes) ? f with { Values = takes } : f)];
    }

    [GeneratedRegex(@"IReadOnlyList<string>\s+(?<name>\w+)Values\s*=\s*\[(?<values>(?>""[^""]*""|[^\]""])*)\]")]
    private static partial Regex ValuesList();

    [GeneratedRegex(@"""([^""]*)""")]
    private static partial Regex Literal();

    // The fields of the request of the module's loading operation: its service has LoadAsync(Load{name} ...) and ReloadAsync, and the record Load{name} is read like a create's. Null without one.
    private static List<AppField>? LoadingFields(string folder, string name)
    {
        var files = Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories).Order(StringComparer.Ordinal).Select(static f => (Name: Path.GetFileName(f), Code: WithoutComments(File.ReadAllText(f)))).ToList();
        if (!files.Any(f => f.Name == name + "Service.cs" && f.Code.Contains($"LoadAsync(Load{name} ", StringComparison.Ordinal) && f.Code.Contains("ReloadAsync(", StringComparison.Ordinal))
            || !files.Any(f => f.Code.Contains($"class {name}BusinessRules", StringComparison.Ordinal)))
        {
            return null;
        }

        var record = new Regex($@"record\s+Load{Regex.Escape(name)}\s*\(", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        return files.Select(f => (f.Code, Match: record.Match(f.Code))).Where(static f => f.Match.Success).Select(static f => Fields(f.Code, f.Match.Index + f.Match.Length)).FirstOrDefault();
    }

    // The code with its comments blanked; a string or a character literal is kept whole, whatever it holds.
    private static string WithoutComments(string code) => CommentOrLiteral().Replace(code, static m => m.Value.StartsWith('/') ? " " : m.Value);

    // The parameters from after the opening parenthesis to the one that closes it. A default, an attribute or a generic type may hold parentheses, brackets and commas of its own.
    private static List<AppField>? Fields(string code, int from)
    {
        // The literals go, so that nothing inside one is counted.
        var text = CommentOrLiteral().Replace(code[from..], "0");
        var parts = new List<string>();
        var part = new StringBuilder();
        var depth = 0;
        foreach (var c in text)
        {
            if (depth == 0 && c is ',' or ')')
            {
                parts.Add(part.ToString());
                part.Clear();
                if (c == ')')
                {
                    return Parse(parts);
                }

                continue;
            }

            depth += c is '(' or '[' or '<' or '{' ? 1 : c is ')' or ']' or '>' or '}' ? -1 : 0;
            part.Append(c);
        }

        return null;

        static List<AppField>? Parse(List<string> parts)
        {
            var fields = new List<AppField>();
            foreach (var each in parts.Where(static p => !string.IsNullOrWhiteSpace(p)))
            {
                var parameter = Attributes().Replace(each.Trim(), string.Empty);
                var equals = parameter.IndexOf('=', StringComparison.Ordinal);
                var declared = (equals < 0 ? parameter : parameter[..equals]).Trim();
                var space = declared.LastIndexOfAny([' ', '\n', '\t', '\r']);
                if (space < 0)
                {
                    return null;
                }

                var name = declared[(space + 1)..].TrimStart('@');
                if (!Identifier().IsMatch(name))
                {
                    return null;
                }

                fields.Add(new AppField(declared[..space].Trim(), name) { HasDefault = equals >= 0 });
            }

            return fields;
        }
    }

    [GeneratedRegex(@"//[^\n]*|/\*.*?\*/|@""(?:[^""]|"""")*""|""(?:\\.|[^""\\\n])*""|'(?:\\.|[^'\\\n])+'", RegexOptions.Singleline)]
    private static partial Regex CommentOrLiteral();

    // The attributes in front of a parameter, brackets within them included.
    [GeneratedRegex(@"^(?:\[(?>[^\[\]]+|\[(?<d>)|\](?<-d>))*(?(d)(?!))\]\s*)+")]
    private static partial Regex Attributes();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex Identifier();

    private static string Plain(string name) => string.Concat(name.Where(char.IsLetterOrDigit)).ToUpperInvariant();

    private static string Pascal(string name)
        => string.Concat(name.Split(['_', ' ', '-', '.'], StringSplitOptions.RemoveEmptyEntries).Select(static p => char.ToUpperInvariant(p[0]) + p[1..]));

    // A description file alone says names, not types or keys.
    private static ImportReport FromDescription(ImportDescription names)
    {
        var report = new ImportReport();
        foreach (var (table, described) in names.Tables.Where(static t => t.Value.PartOf is null).OrderBy(static t => t.Key, StringComparer.Ordinal))
        {
            report.Entities.Add(new ReportEntity { Name = described.Entity ?? Pascal(table), Root = table });
            var columns = new ReportTable { Table = table, Key = new ReportKey { Column = "id" } };
            foreach (var (column, about) in described.Columns)
            {
                columns.Columns.Add(new ReportColumn
                {
                    Column = column,
                    Property = about.Property,
                    Codes = about.Codes.Count == 0 ? null : [.. about.Codes.Select(static c => new ReportCode { Value = c.Key, Name = c.Value == Unknown ? null : c.Value })],
                });
            }

            report.Tables.Add(columns);
        }

        return report;
    }

    // An old column of codes or of free text in a field that takes only some values: the "map" is drafted with what is known, and "?" marks what a person says. A row with a value that is not mapped is rejected.
    private static void FixedMap(string where, string into, AppField field, ReportColumn column, JsonObject rule, List<string> gaps)
    {
        const string Fill = "?";
        var takes = string.Join(", ", field.Values);
        var map = new JsonObject();
        rule["map"] = map;
        if (column.Codes is { Count: > 0 } codes)
        {
            foreach (var code in codes)
            {
                map[code.Value] = code.Name ?? (field.Values.Contains(code.Value) ? code.Value : Fill);
            }

            if (map.Any(static e => e.Value!.GetValue<string>() == Fill))
            {
                gaps.Add($"{where} holds codes and {into} takes only {takes}: fill in each \"{Fill}\" of its \"map\" with one of these.");
            }

            var refused = codes.Where(c => c.Name is not null && !field.Values.Contains(c.Name)).Select(static c => c.Name).ToList();
            if (refused.Count > 0)
            {
                gaps.Add($"{where}: its codes are named {string.Join(", ", refused)}, which {into} does not take (it takes only {takes}): change them in its \"map\".");
            }
        }
        else if (column.Type is "int" or "long")
        {
            map[Fill] = Fill;
            gaps.Add($"{where} holds numbers and {into} takes only {takes}: no codes were read, so replace the \"{Fill}\" of its \"map\" by an entry for each old value.");
        }
        else
        {
            foreach (var value in field.Values)
            {
                map[value] = value;
            }

            gaps.Add($"{where} goes into {into}, which takes only {takes}, and no codes were read: its \"map\" passes these values as they are; add every other old value to it.");
        }
    }

    private sealed record Entry(AppEntity Target, ReportTable Table, string Key, List<(AppField Field, JsonObject Rule, string? RefTarget, ReportColumn Column)> Fields);

    internal static Draft Fill(string source, IReadOnlyList<ImportReport> reports, IReadOnlyList<AppEntity> app, IReadOnlyList<Unreadable> unreadable, bool namesOnly, IReadOnlyList<LoadAddOns.AddOn>? addOns = null)
    {
        // Named whether or not a table of the description is theirs: such an entity must not be silently missing.
        var gaps = unreadable.Select(static u => $"{u.Module}.{u.Entity} is not loaded: {u.Reason}.").ToList();
        var entries = new List<Entry>();
        var secrets = new SortedSet<string>(StringComparer.Ordinal);
        // The module of a report and a table of the old database, and the entity it becomes: two reports may have a table of one name.
        var targets = new Dictionary<(string Module, string Table), AppEntity>();
        var chosen = new List<(ImportReport Report, ReportEntity Entity, ReportTable Table, AppEntity Target)>();
        foreach (var report in reports)
        {
            foreach (var entity in report.Entities)
            {
                if (report.Table(entity.Root) is not { } table || table.Decision != "import")
                {
                    continue;
                }

                var matches = app.Where(a => Plain(a.Name) == Plain(entity.Name)).ToList();
                var target = matches.Find(a => a.Module == report.Module) ?? (matches.Count == 1 ? matches[0] : null);
                if (target is null && unreadable.FirstOrDefault(u => Plain(u.Entity) == Plain(entity.Name)) is { } known)
                {
                    gaps.Add($"table {table.Table}: {known.Module}.{known.Entity} cannot be loaded: {known.Reason}.");
                    continue;
                }

                if (target is null && matches.Count == 0 && addOns?.FirstOrDefault(a => a.Entities.Any(e => Plain(e) == Plain(entity.Name))) is { } addOn)
                {
                    gaps.Add($"table {table.Table}: {addOn.Name}.{addOn.Entities.First(e => Plain(e) == Plain(entity.Name))} is written by the {addOn.Name} add-on: add its entry to load/mapping.json by hand, with a count or a sum in \"checks\": load check compares only what a check names.");
                    continue;
                }

                if (target is null)
                {
                    gaps.Add($"table {table.Table}: {(matches.Count == 0 ? $"the application has no entity {entity.Name} with a create" : $"more than one module has an entity {entity.Name}")}; it is not loaded.");
                    continue;
                }

                if (entity.RequiredParts.Count > 0 || entity.OptionalParts.Count > 0)
                {
                    gaps.Add($"{target.Full}: the record lies over several tables; only {table.Table} is mapped. Add a \"join\" for the others.");
                }

                // Several entities of a report may lie over one table: two of one name would write its entry twice.
                if (chosen.Exists(c => c.Target == target && c.Table == table))
                {
                    continue;
                }

                targets[(report.Module, table.Table)] = target;
                chosen.Add((report, entity, table, target));
            }

            gaps.AddRange(report.Tables.Where(static t => t.Decision != "import").Select(static t => $"table {t.Table} is not loaded: the report skips it{(t.Reason is null ? "" : " (" + t.Reason + ")")}."));
        }

        foreach (var (report, _, table, target) in chosen)
        {
            var from = report.Schema is "" or "public" or "dbo" ? table.Table : report.Schema + "." + table.Table;
            var key = table.Key?.Column;
            if (key is null)
            {
                gaps.Add($"table {table.Table}: it has no key, so {target.Full} is not loaded.");
                continue;
            }

            if (namesOnly)
            {
                gaps.Add($"table {from}: the description names no key; \"{key}\" is assumed.");
            }

            var fields = new List<(AppField, JsonObject, string?, ReportColumn)>();
            var taken = new HashSet<AppField>();
            foreach (var column in table.Columns)
            {
                if (column.Use == "secret")
                {
                    secrets.Add(from + "." + column.Column);
                    gaps.Add($"column {from}.{column.Column} is a secret: it is never read.");
                    continue;
                }

                if (column.Use is "skip" or "key" or "version" || column.Column == key)
                {
                    continue;
                }

                var names = new[] { column.Property, column.Column, column.Column + "Id", column.Column.EndsWith("_id", StringComparison.OrdinalIgnoreCase) ? column.Column[..^3] : null, column.Property + "Id" }
                    .Where(static n => !string.IsNullOrEmpty(n)).Select(static n => Plain(n!)).ToList();
                var field = names.Select(n => target.Fields.FirstOrDefault(f => Plain(f.Name) == n && !taken.Contains(f))).FirstOrDefault(static f => f is not null);
                if (field is null)
                {
                    gaps.Add($"column {from}.{column.Column} is not loaded: {target.Full} has no field for it.");
                    continue;
                }

                var rule = new JsonObject();
                string? refTarget = null;
                // Without a reference in the report, the name of the field may say it: the table of this report before one of another.
                var guessed = column.References is null && field.Type.TrimEnd('?') == "Guid" && field.Name.EndsWith("Id", StringComparison.Ordinal)
                    ? chosen.Where(c => Plain(c.Target.Name) == Plain(field.Name[..^2])).OrderBy(c => c.Report == report ? 0 : 1).FirstOrDefault()
                    : default;
                var referred = column.References?.Table ?? guessed.Table?.Table;
                if (referred is not null)
                {
                    var other = guessed.Target ?? Referred(targets, report, column.References!);
                    if (other is null || chosen.TrueForAll(c => c.Target != other || c.Table.Key is null))
                    {
                        gaps.Add($"column {from}.{column.Column} refers to {referred}, which is not loaded: {target.Full}.{field.Wire} is left out.");
                        continue;
                    }

                    refTarget = other.Full;
                    rule["ref"] = refTarget;
                    rule["column"] = column.Column;
                }
                else
                {
                    rule["column"] = column.Column;
                    if (field.Type.TrimEnd('?') == "string" && field.Values.Count > 0 && column.Type is null or "" or "int" or "long" or "string")
                    {
                        FixedMap($"column {from}.{column.Column}", $"{target.Full}.{field.Wire}", field, column, rule, gaps);
                    }
                    else if (column.Codes is { Count: > 0 } codes)
                    {
                        if (codes.TrueForAll(static c => c.Name is not null))
                        {
                            rule["map"] = new JsonObject(codes.Select(static c => KeyValuePair.Create(c.Value, (JsonNode?)JsonValue.Create(c.Name))));
                        }
                        else
                        {
                            gaps.Add($"column {from}.{column.Column} holds codes without names: they are loaded as they are. Add a \"map\".");
                        }
                    }
                }

                taken.Add(field);
                fields.Add((field, rule, refTarget, column));
            }

            foreach (var field in target.Fields.Where(f => !taken.Contains(f)))
            {
                gaps.Add($"{target.Full}.{field.Wire} has no column{(field.Required ? " and the create requires it: give it a rule, or every row is rejected" : "")}.");
            }

            if (fields.Count == 0)
            {
                gaps.Add($"table {from}: no column matches a field, so {target.Full} is not loaded.");
                continue;
            }

            entries.Add(new Entry(target, table.Table == from ? table : new ReportTable { Table = from, Columns = table.Columns }, key, fields));
        }

        foreach (var lines in entries.Select(static e => e.Target).Where(static t => t.LinesOf is not null).Distinct())
        {
            gaps.Add($"{lines.Module}.{lines.LinesOf}: what is computed from its lines, such as a total, is computed by the load as by a save and never taken from the old data. Where the old data keeps a total of its own, add a sum of that column against it to \"checks\".");
        }

        var ordered = Order(entries, out var later);
        var aliases = Aliases(source, ordered);
        var json = new JsonObject { ["mappingVersion"] = "1", ["source"] = source, ["timeZone"] = "UTC" };
        gaps.Add("timeZone: \"UTC\" is assumed; set the zone that the old system's times without a zone are in.");
        if (secrets.Count > 0)
        {
            json["secretColumns"] = new JsonArray([.. secrets.Select(static s => (JsonNode)JsonValue.Create(s))]);
        }

        json["entities"] = new JsonArray([.. ordered.Select(e =>
        {
            var entry = new JsonObject
            {
                ["target"] = e.Target.Full,
                ["from"] = e.Table.Table,
                ["key"] = new JsonArray(e.Key),
                ["fields"] = new JsonObject(e.Fields.Select(static f => KeyValuePair.Create(f.Field.Wire, (JsonNode?)f.Rule))),
            };
            if (aliases.TryGetValue(e, out var alias))
            {
                entry.Insert(2, "alias", alias);
            }

            if (later.TryGetValue(e, out var names))
            {
                entry["later"] = new JsonArray([.. names.Select(static n => (JsonNode)JsonValue.Create(n))]);
            }

            return (JsonNode)entry;
        })]);
        var checks = new JsonArray();
        foreach (var e in ordered)
        {
            checks.Add(new JsonObject { ["id"] = $"{e.Target.Full} count", ["kind"] = "count", ["table"] = e.Table.Table, ["target"] = new JsonObject { ["entity"] = e.Target.Full } });
            var date = e.Fields.FirstOrDefault(static f => f.Field.Type.TrimEnd('?') is "DateOnly" or "DateTimeOffset");
            foreach (var (field, _, _, column) in e.Fields.Where(static f => f.Field.Type.TrimEnd('?') is "decimal"))
            {
                checks.Add(Sum($"{e.Target.Full} {field.Wire}", e, column.Column, field.Wire));
                if (date.Field is not null)
                {
                    var byMonth = Sum($"{e.Target.Full} {field.Wire} per month", e, column.Column, field.Wire);
                    byMonth["by"] = $"month({date.Column.Column})";
                    byMonth["target"]!["by"] = date.Field.Wire;
                    checks.Add(byMonth);
                }
            }
        }

        if (checks.Count > 0)
        {
            json["checks"] = checks;
        }

        var text = json.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, NewLine = "\n" }) + "\n";
        return new Draft(text, [.. ordered.Select(static e => e.Target)], gaps);

        static JsonObject Sum(string id, Entry e, string column, string field) => new()
        {
            ["id"] = id,
            ["kind"] = "sum",
            ["table"] = e.Table.Table,
            ["columns"] = new JsonArray(column),
            ["target"] = new JsonObject { ["entity"] = e.Target.Full, ["field"] = field },
        };
    }

    // The legacy identifiers of an entry start with "<source>:<table>:", and the load refuses a start over 35 characters (spec/load.md section 9.1): a longer one gets a short alias, made from the name of the
    // entity. Two entries of one entity get two names.
    private static Dictionary<Entry, string> Aliases(string source, IReadOnlyList<Entry> entries)
    {
        var room = LegacyPrefixLength - source.Length - 2;
        var aliases = new Dictionary<Entry, string>();
        var taken = new HashSet<(string, string)>(entries.Where(e => e.Table.Table.Length <= room).Select(static e => (e.Target.Full, e.Table.Table)));
        foreach (var entry in entries.Where(e => e.Table.Table.Length > room))
        {
            var name = entry.Target.Name.ToLowerInvariant();
            var alias = name[..Math.Min(name.Length, room)];
            for (var number = 2; !taken.Add((entry.Target.Full, alias)); number++)
            {
                var suffix = number.ToString(CultureInfo.InvariantCulture);
                alias = name[..Math.Min(name.Length, room - suffix.Length)] + suffix;
            }

            aliases[entry] = alias;
        }

        return aliases;
    }

    // LegacyIds.MaxPrefixLength of Eolent.Kernel.Load, which the CLI does not reference.
    private const int LegacyPrefixLength = 35;

    // The entity that a referred table becomes. A reference names the module when another one imported the table; else the table is
    // of this report, and only a table that the report does not list at all is looked for in the others, where one alone has it.
    private static AppEntity? Referred(Dictionary<(string Module, string Table), AppEntity> targets, ImportReport report, ReportReference reference)
    {
        if (targets.TryGetValue((reference.Module ?? report.Module, reference.Table), out var target))
        {
            return target;
        }

        if (reference.Module is not null || report.Table(reference.Table) is not null)
        {
            return null;
        }

        var others = targets.Where(t => t.Key.Table == reference.Table).Select(static t => t.Value).Take(2).ToList();
        return others.Count == 1 ? others[0] : null;
    }

    // Referred entities first. A reference that would close a circle, or to the entity itself, is set later.
    private static List<Entry> Order(List<Entry> entries, out Dictionary<Entry, List<string>> later)
    {
        var deferred = new Dictionary<Entry, List<string>>();
        var done = new List<Entry>();
        var open = new HashSet<Entry>();
        foreach (var entry in entries)
        {
            Visit(entry);
        }

        later = deferred;
        return done;

        void Visit(Entry entry)
        {
            if (done.Contains(entry) || !open.Add(entry))
            {
                return;
            }

            foreach (var (field, _, target, _) in entry.Fields.Where(static f => f.RefTarget is not null))
            {
                var other = entries.Find(e => e.Target.Full == target);
                if (other is null)
                {
                    continue;
                }

                if (open.Contains(other) && !done.Contains(other))
                {
                    (deferred.TryGetValue(entry, out var names) ? names : deferred[entry] = []).Add(field.Wire);
                }
                else
                {
                    Visit(other);
                }
            }

            open.Remove(entry);
            done.Add(entry);
        }
    }

    private static string ProjectFile(string app, IReadOnlyList<LoadAddOns.AddOn> addOns) => $"""
        <Project Sdk="Microsoft.NET.Sdk">

          <!-- The load program of this application (spec/load.md): run by a person or a build step, never by the web host. -->
          <PropertyGroup>
            <OutputType>Exe</OutputType>
            <RootNamespace>{app}.Load</RootNamespace>
            <IsPackable>false</IsPackable>
          </PropertyGroup>

          <ItemGroup>
            <FrameworkReference Include="Microsoft.AspNetCore.App" />
            <PackageReference Include="Eolent.Kernel.Load" />{string.Concat(addOns.Select(static a => $"\n    <PackageReference Include=\"Eolent.{a.Name}.Load\" />"))}
          </ItemGroup>

          <ItemGroup>
            <ProjectReference Include="../{app}.Host/{app}.Host.csproj" />
          </ItemGroup>

        </Project>

        """;

    // The statements of the host that register services, as they are, so the load writes through the same modules. Authentication, telemetry and the web pipeline are not part of a load.
    internal static string Registrations(string program)
    {
        var lines = program.ReplaceLineEndings("\n").Split('\n');
        var text = new StringBuilder();
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (!(line.StartsWith("builder.Services.Add", StringComparison.Ordinal) || line.StartsWith("builder.AddEolent", StringComparison.Ordinal))
                || line.Contains("AddAuthentication", StringComparison.Ordinal) || line.Contains("AddOpenTelemetry", StringComparison.Ordinal))
            {
                continue;
            }

            // A statement ends with a line that closes it, outside any block it opened.
            for (var end = StatementEnd(lines, i); i <= end; i++)
            {
                text.Append("        ").Append(lines[i]).Append('\n');
            }

            i--;
        }

        return string.Join('\n', text.ToString().Split('\n').Select(static l => l.TrimEnd()));
    }

    // A module with a loading operation: the writer calls it, and may mark the rules that the module names.
    private static string LoadingWriter(AppEntity w) => string.Create(CultureInfo.InvariantCulture, $$"""
                builder.Services.AddEolentLoadWriter(new LoadWriter<{{w.Namespace}}.Application.Load{{w.Name}}>
                {
                    Module = "{{w.Manifest}}",
                    Entity = "{{w.Name}}",
                    RecordType = typeof({{w.Namespace}}.Domain.{{w.Name}}),
                    MayMark = {{w.Namespace}}.Application.{{w.Name}}BusinessRules.LoadMayMark,
                    Create = static async (services, request, record, cancellationToken)
                        => (await services.GetRequiredService<{{w.Namespace}}.Application.{{w.Name}}Service>().LoadAsync(request, record.LegacyId, record.Mark, cancellationToken)).Id,
                    Update = static (services, request, record, cancellationToken)
                        => services.GetRequiredService<{{w.Namespace}}.Application.{{w.Name}}Service>().ReloadAsync(record.Id, request, record.Mark, cancellationToken),
                });

        """);

    // A module without one: its ordinary create, which refuses every row that breaks a rule.
    private static string CreatingWriter(AppEntity w) => string.Create(CultureInfo.InvariantCulture, $$"""
                builder.Services.AddEolentLoadWriter(new LoadWriter<{{w.Namespace}}.Application.Create{{w.Name}}>
                {
                    Module = "{{w.Manifest}}",
                    Entity = "{{w.Name}}",
                    RecordType = typeof({{w.Namespace}}.Domain.{{w.Name}}),
                    Create = static async (services, request, _, cancellationToken)
                        => (await services.GetRequiredService<{{w.Namespace}}.Application.{{w.Name}}Service>().CreateAsync(request, cancellationToken)).Id,
                });

        """);

    private static string ProgramFile(string app, string hostProgram, IReadOnlyList<AppEntity> writers, IReadOnlyList<LoadAddOns.AddOn> addOns)
    {
        var usings = hostProgram.ReplaceLineEndings("\n").Split('\n').Where(static l => l.StartsWith("using ", StringComparison.Ordinal) && l.EndsWith(';') && !l.Contains('('))
            .Concat([$"using {app}.Host;", "using Eolent.Kernel.Load;", "using System;", "using System.Threading.Tasks;", "using Microsoft.Extensions.DependencyInjection;", "using Microsoft.Extensions.Logging;", "using Microsoft.Extensions.Logging.Console;", "using Microsoft.Extensions.Configuration;", "using Microsoft.AspNetCore.Builder;"])
            .Concat(addOns.Select(LoadAddOns.Using))
            .Distinct(StringComparer.Ordinal);
        var registrations = Registrations(hostProgram);
        var entries = string.Concat(writers.Select(static w => w.Loads ? LoadingWriter(w) : CreatingWriter(w)))
            + string.Concat(addOns.Select(static a => "        " + LoadAddOns.Call(a) + "\n"));
        return $$"""
            // The load program of this application (spec/load.md), written by `eolent load add`. It registers what the host registers: keep the two alike.
            #pragma warning disable IDE0005
            {{CSharpUsings.Sort(string.Join('\n', usings))}}

            namespace {{app}}.Load;

            internal static class LoadProgram
            {
                public static async Task<int> Main(string[] args)
                {
                    try
                    {
                        return await RunAsync(args);
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        return await LoadCommandLine.CouldNotStartAsync(exception, args);
                    }
                }

                private static async Task<int> RunAsync(string[] args)
                {
                    var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
                    var connection = builder.Configuration["APP_CONNECTION"] ?? throw new InvalidOperationException("Set APP_CONNECTION to the database of the application.");
                    builder.Logging.ClearProviders();
                    if (Array.IndexOf(args, "--json") < 0)
                    {
                        builder.Logging.AddSimpleConsole();
                        // The host's appsettings.json does not decide what a load prints.
                        builder.Logging.AddFilter<ConsoleLoggerProvider>(null, LogLevel.Warning);
                        builder.Logging.AddFilter<ConsoleLoggerProvider>("Eolent.Kernel.Load", LogLevel.Information);
                        // An error of the database can repeat a value of a record: the command says what stopped it.
                        builder.Logging.AddFilter<ConsoleLoggerProvider>("Microsoft.EntityFrameworkCore", LogLevel.None);
                    }

            {{registrations.TrimEnd('\n')}}
                    builder.Services.AddEolentLoad();

                    // How each entity is written: the loading operation of its module, else its own create, which refuses every row that breaks a rule.
            {{entries.TrimEnd('\n')}}

                    await using var app = builder.Build();
                    return await LoadCommandLine.RunAsync(app.Services, args);
                }
            }

            """;
    }
}
