using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Eolent.Cli.Mcp;

/// <summary>
/// Turns the XML documentation of an assembly (the file the compiler writes beside the dll and the package ships) into one Markdown document: a section for each type and a section for each member name
/// (overloads together), so that <c>search_docs</c> finds <c>ConflictRetry</c> or <c>RetriesOnConflict</c> by its name and <c>read_doc</c> returns the summary, the remarks and the signatures.
/// </summary>
internal static partial class ApiDocs
{
    [GeneratedRegex(@"\b(?:[A-Za-z_]\w*\.)+(?=[A-Za-z_])")]
    private static partial Regex Namespaces();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    private sealed record Member(string Kind, string Type, string Name, string Signature, string Summary, string Remarks, string Returns, List<(string Name, string Text)> Params);

    /// <summary>The Markdown of one documentation file; empty when it holds no member.</summary>
    public static string ToMarkdown(string assemblyName, string xml)
    {
        var document = XDocument.Parse(xml);
        var members = document.Descendants("member").Select(Parse).Where(static m => m is not null).Select(static m => m!).ToList();
        if (members.Count == 0)
        {
            return string.Empty;
        }

        // a member of a type that has no entry of its own (an undocumented type) still gets its section
        var known = members.Where(static m => m.Kind == "T").Select(static m => m.Type).ToHashSet(StringComparer.Ordinal);
        members.AddRange(members.Where(static m => m.Kind != "T").Select(static m => m.Type).Distinct(StringComparer.Ordinal).Where(t => !known.Contains(t)).ToList().Select(static t => new Member("T", t, Simple(t), t, string.Empty, string.Empty, string.Empty, [])));
        var text = new StringBuilder();
        text.Append("# ").Append(assemblyName).Append("\n\nThe public API of the package, from its XML documentation. A type's section lists its members; each member name has its own section.\n");
        var simpleNames = members.Where(static m => m.Kind == "T").GroupBy(static m => Simple(m.Type)).ToDictionary(static g => g.Key, static g => g.Count());
        foreach (var type in members.Where(static m => m.Kind == "T").OrderBy(static m => m.Type, StringComparer.Ordinal))
        {
            var typeHeading = simpleNames[Simple(type.Type)] > 1 ? type.Type : Simple(type.Type);
            text.Append("\n## ").Append(typeHeading).Append("\n\n`").Append(type.Type).Append("`\n");
            Paragraph(text, type.Summary);
            Paragraph(text, type.Remarks);
            var own = members.Where(m => m.Kind != "T" && m.Type == type.Type).OrderBy(static m => m.Name, StringComparer.Ordinal).ToList();
            if (own.Count > 0)
            {
                text.Append("\nMembers: ").Append(string.Join(", ", own.Select(static m => m.Name).Distinct(StringComparer.Ordinal).Select(static n => "`" + n + "`"))).Append('\n');
            }

            foreach (var group in own.GroupBy(static m => m.Name))
            {
                text.Append("\n### ").Append(Simple(type.Type)).Append('.').Append(group.Key).Append('\n');
                foreach (var member in group)
                {
                    text.Append("\n`").Append(member.Signature).Append("`\n");
                    Paragraph(text, member.Summary);
                    Paragraph(text, member.Remarks);
                    if (member.Params.Any(static p => p.Text.Length > 0) || member.Returns.Length > 0)
                    {
                        text.Append('\n');
                    }

                    foreach (var (name, doc) in member.Params.Where(static p => p.Text.Length > 0))
                    {
                        text.Append("- `").Append(name).Append("`: ").Append(doc).Append('\n');
                    }

                    if (member.Returns.Length > 0)
                    {
                        text.Append("- returns: ").Append(member.Returns).Append('\n');
                    }
                }
            }
        }

        return text.ToString();
    }

    private static void Paragraph(StringBuilder text, string paragraph)
    {
        if (paragraph.Length > 0)
        {
            text.Append('\n').Append(paragraph).Append('\n');
        }
    }

    private static string Simple(string full)
    {
        var generic = full.IndexOf('`', StringComparison.Ordinal);
        var name = generic < 0 ? full : full[..generic];
        return name[(name.LastIndexOf('.') + 1)..];
    }

    private static Member? Parse(XElement element)
    {
        var id = (string?)element.Attribute("name");
        if (id is null || id.Length < 3 || id[1] != ':')
        {
            return null;
        }

        var kind = id[0].ToString();
        var rest = id[2..];
        var parameters = string.Empty;
        var open = rest.IndexOf('(', StringComparison.Ordinal);
        if (open >= 0)
        {
            parameters = rest[(open + 1)..rest.LastIndexOf(')')];
            rest = rest[..open];
        }

        if (kind is not ("T" or "M" or "P" or "F" or "E"))
        {
            return null;
        }

        var summary = Render(element.Element("summary"));
        var remarks = Render(element.Element("remarks"));
        var returns = Render(element.Element("returns"));
        var documented = element.Elements("param").Select(static p => ((string?)p.Attribute("name") ?? string.Empty, Render(p))).ToList();
        if (kind == "T")
        {
            return new Member(kind, rest, Simple(rest), rest, summary, remarks, string.Empty, []);
        }

        var dot = rest.LastIndexOf('.');
        if (dot < 0)
        {
            return null;
        }

        var type = rest[..dot];
        var name = rest[(dot + 1)..].Replace("#ctor", "constructor", StringComparison.Ordinal).Replace("#cctor", "static constructor", StringComparison.Ordinal);
        var display = Generic(name);
        var single = name.Contains("``1", StringComparison.Ordinal) && !name.Contains("``2", StringComparison.Ordinal);
        var signature = kind == "M" ? display + "(" + Types(parameters, single, TypeArity(type)) + ")" : display;
        return new Member(kind, type, display, signature, summary, remarks, returns, documented);
    }

    // ``1 is the first type parameter of a method, `1 of a type: shown as <T>, <T1, T2>.
    private static string Generic(string name)
    {
        var tick = name.IndexOf('`', StringComparison.Ordinal);
        if (tick < 0)
        {
            return name;
        }

        var count = int.TryParse(name[(name.LastIndexOf('`') + 1)..], out var n) ? n : 1;
        return name[..tick] + "<" + (count == 1 ? "T" : string.Join(", ", Enumerable.Range(1, count).Select(static i => "T" + i))) + ">";
    }

    // The number of type parameters of a documented type id: Thing`2 has two.
    private static int TypeArity(string type)
    {
        var tick = type.LastIndexOf('`');
        return tick >= 0 && int.TryParse(type[(tick + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : 0;
    }

    // ``0 is a type parameter of the method, `0 one of the containing type; both are shown as T when there is one, T1, T2 ... when there are several.
    private static string Types(string parameters, bool singleMethodParameter, int typeArity)
    {
        var shortened = Namespaces().Replace(parameters, string.Empty).Replace('{', '<').Replace('}', '>');
        shortened = Regex.Replace(shortened, @"``(\d+)", m => singleMethodParameter ? "T" : "T" + (int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) + 1));
        return Regex.Replace(shortened, @"`(\d+)", m => typeArity == 1 ? "T" : "T" + (int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) + 1));
    }

    // The text of an element with its markup: <see cref> and <paramref> as the name, <c> in backticks, <para> as a paragraph, <list> items as lines; the white space collapsed.
    private static string Render(XElement? element)
    {
        if (element is null)
        {
            return string.Empty;
        }

        var text = new StringBuilder();
        Walk(element, text);
        var paragraphs = text.ToString().Split("\n\n", StringSplitOptions.RemoveEmptyEntries).Select(static p => Spaces().Replace(p, " ").Trim()).Where(static p => p.Length > 0);
        return string.Join("\n\n", paragraphs);
    }

    private static void Walk(XElement element, StringBuilder text)
    {
        foreach (var node in element.Nodes())
        {
            switch (node)
            {
                case XText t:
                    text.Append(t.Value);
                    break;
                case XElement e:
                    switch (e.Name.LocalName)
                    {
                        case "see" or "seealso":
                            text.Append('`').Append(CrefName((string?)e.Attribute("cref") ?? (string?)e.Attribute("langword") ?? e.Value)).Append('`');
                            break;
                        case "paramref" or "typeparamref":
                            text.Append('`').Append((string?)e.Attribute("name")).Append('`');
                            break;
                        case "c" or "code":
                            text.Append('`').Append(e.Value.Trim()).Append('`');
                            break;
                        case "para":
                            text.Append("\n\n");
                            Walk(e, text);
                            text.Append("\n\n");
                            break;
                        case "item":
                            text.Append("\n\n- ");
                            Walk(e, text);
                            break;
                        case "inheritdoc":
                            break;
                        default:
                            Walk(e, text);
                            break;
                    }

                    break;
            }
        }
    }

    private static string CrefName(string cref)
    {
        var name = cref.Length > 2 && cref[1] == ':' ? cref[2..] : cref;
        var open = name.IndexOf('(', StringComparison.Ordinal);
        if (open >= 0)
        {
            name = name[..open];
        }

        var parts = name.Split('.');
        // a member is shown with its type (Type.Member), a type by its own name
        return cref.Length > 1 && cref[1] == ':' && cref[0] != 'T' && parts.Length >= 2 ? Generic(parts[^2]) + "." + Generic(parts[^1]) : Generic(parts[^1]);
    }
}
