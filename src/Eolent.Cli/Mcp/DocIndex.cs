using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Eolent.Cli.Mcp;

/// <summary>The documents the server can search and read: Markdown and text files only, found under the application root and in the packaged snapshot of the Eolent documents.</summary>
internal sealed partial class DocIndex
{
    private static readonly HashSet<string> Skipped = new(StringComparer.OrdinalIgnoreCase) { "bin", "obj", "node_modules", ".git", ".nuget", ".vs", ".idea", "packages" };
    private static readonly HashSet<string> Allowed = new(StringComparer.OrdinalIgnoreCase) { ".md", ".txt" };
    private const long MaxBytes = 1_000_000;

    private readonly Dictionary<string, string> _documents = new(StringComparer.Ordinal);
    private readonly List<Section> _sections = [];
    private readonly bool _hasSnapshot;
    private readonly bool _hasApi;
    private readonly double _average;
    private readonly Dictionary<string, int> _frequency = new(StringComparer.Ordinal);

    private sealed record Section(string Path, string Heading, string Body, Dictionary<string, int> Terms, int Length);

    [GeneratedRegex(@"[\p{L}\p{Nd}]+")]
    private static partial Regex Word();

    [GeneratedRegex(@"\]\(([^)#\s]+)(?:#[^)]*)?\)")]
    private static partial Regex Link();

    /// <summary>Indexes the documents under <paramref name="appRoot"/> (may be null) and the snapshot folder (may be null).</summary>
    public DocIndex(string? appRoot, string? snapshot)
    {
        if (appRoot is not null)
        {
            foreach (var path in Walk(appRoot).Where(static p => IsGuide(Path.GetFileName(p))))
            {
                Add(Path.GetRelativePath(appRoot, path).Replace('\\', '/'), path);
                if (string.Equals(Path.GetFileName(path), "llms.txt", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var link in LinkedFiles(path, appRoot))
                    {
                        Add(Path.GetRelativePath(appRoot, link).Replace('\\', '/'), link);
                    }
                }
            }

            AddKit(appRoot);
        }

        if (snapshot is not null && Directory.Exists(snapshot))
        {
            // the hub's documents (docs/docs, docs/spec): their presence is what the "snapshot" note is about
            foreach (var path in Walk(snapshot))
            {
                _hasSnapshot = true;
                Add("eolent-docs/" + Path.GetRelativePath(snapshot, path).Replace('\\', '/'), path);
            }

            // the JSON schemas the tool ships under docs/schema (the manifest's, as this version of the kernel checks it), one section per definition
            var schemas = Path.Combine(snapshot, "schema");
            if (Directory.Exists(schemas))
            {
                foreach (var file in Directory.EnumerateFiles(schemas, "*.schema.json").OrderBy(static f => f, StringComparer.Ordinal))
                {
                    AddSchema(file);
                }
            }

            // the API reference of the kernel packages: the XML documentation files the tool ships under docs/api
            var api = Path.Combine(snapshot, "api");
            if (Directory.Exists(api))
            {
                _hasApi = Directory.EnumerateFiles(api, "*.xml").Any();
                foreach (var file in Directory.EnumerateFiles(api, "*.xml").OrderBy(static f => f, StringComparer.Ordinal))
                {
                    AddApi(file);
                }
            }
        }

        foreach (var section in _sections)
        {
            foreach (var term in section.Terms.Keys)
            {
                _frequency[term] = _frequency.GetValueOrDefault(term) + 1;
            }
        }

        _average = _sections.Count == 0 ? 1 : _sections.Average(static s => s.Length);
    }

    // The web kit's packages are installed in the web projects of the application (<project>/node_modules/@eolent/<package>, a folder of the application root or the root itself) and the README of each is the kit's API reference:
    // it is indexed as eolent-docs/kit/<package>.md. node_modules is skipped everywhere else; a package or a README that is a link is skipped; a package found in more than one project is read from the first by folder name.
    private void AddKit(string appRoot)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        var projects = Directory.EnumerateDirectories(appRoot, "*", options).Where(d => !Skipped.Contains(Path.GetFileName(d))).OrderBy(static d => d, StringComparer.Ordinal).Prepend(appRoot);
        foreach (var project in projects)
        {
            var scope = Path.Combine(project, "node_modules", "@eolent");
            if (!Directory.Exists(scope) || (File.GetAttributes(scope) & FileAttributes.ReparsePoint) != 0)
            {
                continue;
            }

            foreach (var package in Directory.EnumerateDirectories(scope, "*", options).OrderBy(static d => d, StringComparer.Ordinal))
            {
                var readme = Path.Combine(package, "README.md");
                if (File.Exists(readme) && (File.GetAttributes(readme) & FileAttributes.ReparsePoint) == 0)
                {
                    Add("eolent-docs/kit/" + Path.GetFileName(package) + ".md", readme);
                }
            }
        }
    }

    private static bool IsGuide(string name)
        => name.Equals("AGENTS.md", StringComparison.OrdinalIgnoreCase) || name.Equals("llms.txt", StringComparison.OrdinalIgnoreCase) || name.Equals("README.md", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> Walk(string folder)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var file in Directory.EnumerateFiles(folder, "*", options))
        {
            if (Allowed.Contains(Path.GetExtension(file)))
            {
                yield return file;
            }
        }

        foreach (var directory in Directory.EnumerateDirectories(folder, "*", options).Where(d => !Skipped.Contains(Path.GetFileName(d))))
        {
            foreach (var file in Walk(directory))
            {
                yield return file;
            }
        }
    }

    // A link in an llms.txt is followed only when it names a .md or .txt file inside the application root.
    private static IEnumerable<string> LinkedFiles(string llms, string appRoot)
    {
        var root = Path.GetFullPath(appRoot) + Path.DirectorySeparatorChar;
        foreach (Match match in Link().Matches(File.ReadAllText(llms)))
        {
            var target = match.Groups[1].Value;
            if (target.Contains("://", StringComparison.Ordinal) || Uri.TryCreate(target, UriKind.Absolute, out _))
            {
                continue;
            }

            var full = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(llms)!, target));
            if (full.StartsWith(root, StringComparison.Ordinal) && Allowed.Contains(Path.GetExtension(full)) && File.Exists(full) && Confinement.NoLinkBetween(root, full))
            {
                yield return full;
            }
        }
    }

    private void AddApi(string file)
    {
        var name = Path.GetFileNameWithoutExtension(file);
        string markdown;
        try
        {
            markdown = ApiDocs.ToMarkdown(name, File.ReadAllText(file));
        }
        catch (System.Xml.XmlException)
        {
            return;
        }

        if (markdown.Length > 0)
        {
            AddText("eolent-docs/api/" + name + ".md", markdown);
        }
    }

    // A JSON schema as Markdown: its description, the top-level properties, then a section per definition with its properties and its JSON, so that search_docs finds "valueType" or
    // "arguments" in the section of the definition and read_doc returns the exact rules. Indexed as eolent-docs/schema/<name>.md.
    private void AddSchema(string file)
    {
        if (new FileInfo(file).Length > MaxBytes)
        {
            return;
        }

        JsonObject schema;
        try
        {
            if (JsonNode.Parse(File.ReadAllText(file)) is not JsonObject parsed)
            {
                return;
            }

            schema = parsed;
        }
        catch (JsonException)
        {
            return;
        }

        var name = Path.GetFileName(file);
        var title = Text(schema["title"]) ?? "JSON schema";
        var text = new StringBuilder();
        text.Append("# ").Append(title).Append(" (").Append(name).Append(")\n\n");
        if (Text(schema["description"]) is { } description)
        {
            text.Append(description).Append("\n\n");
        }

        text.Append("The JSON schema that this version checks the file against; each definition below has a section of its own with its JSON.\n\n");
        text.Append("## ").Append(title).Append(": top-level properties (").Append(name).Append(")\n\n");
        Properties(text, schema);
        foreach (var (definition, node) in (schema["$defs"] as JsonObject ?? []).OrderBy(static d => d.Key, StringComparer.Ordinal))
        {
            if (node is not JsonObject body)
            {
                continue;
            }

            text.Append("## ").Append(title).Append(": ").Append(definition).Append(" (").Append(name).Append(" $defs/").Append(definition).Append(")\n\n");
            if (Text(body["description"]) is { } about)
            {
                text.Append(about).Append("\n\n");
            }

            var users = (schema["properties"] as JsonObject ?? []).Where(p => p.Value is JsonObject rule && (Text(rule["$ref"]) ?? Text((rule["items"] as JsonObject)?["$ref"])) == "#/$defs/" + definition).Select(static p => "`" + p.Key + "`").ToList();
            if (users.Count > 0)
            {
                text.Append("The top-level property ").Append(string.Join(", ", users)).Append(" holds it.\n\n");
            }

            Properties(text, body);
            text.Append("```json\n").Append(body.ToJsonString(new JsonSerializerOptions { WriteIndented = true })).Append("\n```\n\n");
        }

        AddText("eolent-docs/schema/" + Path.GetFileNameWithoutExtension(file) + ".md", text.ToString());

        static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

        static void Properties(StringBuilder text, JsonObject owner)
        {
            if (owner["properties"] is not JsonObject properties)
            {
                return;
            }

            var required = (owner["required"] as JsonArray ?? []).Select(static r => r?.ToString()).ToHashSet(StringComparer.Ordinal);
            foreach (var (property, node) in properties)
            {
                if (node is not JsonObject rule)
                {
                    continue;
                }

                text.Append("- `").Append(property).Append("` (").Append(Kind(rule)).Append(required.Contains(property) ? ", required" : string.Empty).Append(')');
                if (Text(rule["description"]) is { } about)
                {
                    text.Append(": ").Append(about);
                }

                text.Append('\n');
            }

            text.Append('\n');
        }

        static string Kind(JsonObject rule)
        {
            if (rule["enum"] is JsonArray values)
            {
                return "one of " + string.Join(", ", values.Select(static v => v?.ToJsonString()));
            }

            if (Text(rule["$ref"]) is { } reference)
            {
                return "see " + reference.Split('/')[^1];
            }

            var type = rule["type"] is JsonArray types ? string.Join(" or ", types.Select(static t => t?.ToString())) : Text(rule["type"]) ?? "any";
            return type == "array" && rule["items"] is JsonObject items ? "array of " + Kind(items) : type;
        }
    }

    private void Add(string path, string file)
    {
        if (_documents.ContainsKey(path) || new FileInfo(file).Length > MaxBytes)
        {
            return;
        }

        AddText(path, File.ReadAllText(file));
    }

    private void AddText(string path, string text)
    {
        if (_documents.ContainsKey(path))
        {
            return;
        }

        _documents[path] = text;
        var heading = Path.GetFileName(path);
        var body = new List<string>();
        void Flush()
        {
            var joined = string.Join('\n', body).Trim();
            if (joined.Length > 0 || heading.Length > 0)
            {
                var terms = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (Match word in Word().Matches(joined))
                {
                    terms[word.Value.ToLowerInvariant()] = terms.GetValueOrDefault(word.Value.ToLowerInvariant()) + 1;
                }

                // The heading counts three times: a section about a thing outranks one that mentions it.
                foreach (Match word in Word().Matches(heading))
                {
                    terms[word.Value.ToLowerInvariant()] = terms.GetValueOrDefault(word.Value.ToLowerInvariant()) + 3;
                }

                _sections.Add(new Section(path, heading, joined, terms, Math.Max(1, terms.Values.Sum())));
            }

            body.Clear();
        }

        foreach (var line in text.ReplaceLineEndings("\n").Split('\n'))
        {
            if (line.StartsWith('#') && line.TrimStart('#').StartsWith(' '))
            {
                Flush();
                heading = line.TrimStart('#').Trim();
            }
            else
            {
                body.Add(line);
            }
        }

        Flush();
    }

    /// <summary>Ranked sections for the words of the query (BM25, the heading weighted above the body).</summary>
    public JsonObject Search(string query, int limit)
    {
        var terms = Word().Matches(query).Select(static m => m.Value.ToLowerInvariant()).Distinct().ToList();
        var scored = new List<(Section Section, double Score)>();
        const double K1 = 1.4;
        const double B = 0.75;
        foreach (var section in _sections)
        {
            var score = 0.0;
            foreach (var term in terms)
            {
                if (!section.Terms.TryGetValue(term, out var tf))
                {
                    continue;
                }

                var df = _frequency.GetValueOrDefault(term);
                var idf = Math.Log(1 + ((_sections.Count - df + 0.5) / (df + 0.5)));
                score += idf * (tf * (K1 + 1)) / (tf + (K1 * (1 - B + (B * section.Length / _average))));
            }

            if (score > 0)
            {
                scored.Add((section, score));
            }
        }

        var results = scored.OrderByDescending(static s => s.Score).ThenBy(static s => s.Section.Path, StringComparer.Ordinal).Take(limit)
            .Select(s => (JsonNode?)new JsonObject { ["path"] = s.Section.Path, ["heading"] = s.Section.Heading, ["snippet"] = Snippet(s.Section.Body, terms) }).ToArray();
        var answer = new JsonObject { ["results"] = new JsonArray(results) };
        if (!_hasSnapshot)
        {
            answer["note"] = _hasApi
                ? "This build has no snapshot of the Eolent specification documents; the documents of the application and the API reference of the kernel packages are searched."
                : "This build has no snapshot of the Eolent documents; only the documents of the application are searched.";
        }

        return answer;
    }

    private static string Snippet(string body, List<string> terms)
    {
        var lower = body.ToLowerInvariant();
        var at = terms.Select(t => lower.IndexOf(t, StringComparison.Ordinal)).Where(static i => i >= 0).DefaultIfEmpty(0).Min();
        var start = Math.Max(0, at - 60);
        var length = Math.Min(240, body.Length - start);
        return body.Substring(start, length).ReplaceLineEndings(" ").Trim();
    }

    /// <summary>The whole document or one section, for a path that the index holds; null otherwise.</summary>
    public string? Read(string path, string? heading)
    {
        if (!_documents.TryGetValue(path, out var text))
        {
            return null;
        }

        if (heading is null)
        {
            return text;
        }

        var section = _sections.FirstOrDefault(s => s.Path == path && string.Equals(s.Heading, heading, StringComparison.Ordinal));
        return section is null ? null : section.Heading + "\n\n" + section.Body;
    }
}
