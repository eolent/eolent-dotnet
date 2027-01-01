using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Eolent.Cli;

// The add-ons of an application that bring their own writers for a load, and what a load project that exists lacks of what was added since it was written.
internal static partial class LoadAddOns
{
    // In the order in which their writers are registered: each may need the ones before it.
    internal sealed record AddOn(string Name, IReadOnlyList<string> Entities);

    private static readonly AddOn[] Known =
    [
        new("Parties", ["Company", "CompanyAddress", "Person", "RelationshipName", "Membership"]),
        new("Invoicing", ["Seller", "TaxRate", "Invoice"]),
        new("Payments", ["Payment"]),
    ];

    public static List<AddOn> Installed(string hostProgram)
    {
        var code = Code(hostProgram);
        return [.. Known.Where(a => Regex.IsMatch(code, $@"\bnew\s+(?:Eolent\.{a.Name}\.Api\.)?{a.Name}Module\b", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))
            && (code.Contains($"using Eolent.{a.Name}.Api;", StringComparison.Ordinal) || code.Contains($"Eolent.{a.Name}.Api.{a.Name}Module", StringComparison.Ordinal)))];
    }

    // The text of a C# file without its comments, line by line as it was: what only a comment says is not there.
    public static string Code(string text)
        => CommentOrText().Replace(text.ReplaceLineEndings("\n"), static m => m.Groups["text"].Success ? m.Value : new string([.. m.Value.Select(static c => c == '\n' ? '\n' : ' ')]));

    public const string PaymentStateNeeded = "Before the first run: the load of Payments needs the Invoicing module to accept the payment state. In the host's Program.cs, and in the load project's, write `modules.AddModule(new InvoicingModule { AcceptsPaymentState = true });`.";

    // What the host and the load program must say for the load of an add-on to run at all.
    public static List<string> Setup(string hostProgram, string loadProgram, IReadOnlyList<AddOn> addOns)
        => addOns.Any(static a => a.Name == "Payments") && !(PaymentState().IsMatch(Code(hostProgram)) && PaymentState().IsMatch(Code(loadProgram)))
            ? [PaymentStateNeeded]
            : [];

    public static string Using(AddOn addOn) => $"using Eolent.{addOn.Name}.Load;";

    public static string Call(AddOn addOn) => $"builder.Services.Add{addOn.Name}LoadWriters();";

    // Adds to a load program what it lacks of the host's registrations, of the add-ons and of the writers; what a person changed stays. What has no place to go to is told.
    // done names what an earlier run has put there or found there: it is not added again, so what a person removed stays removed. It gets what is there after this run.
    public static string Extend(string program, string hostProgram, IReadOnlyList<AddOn> addOns, IReadOnlyList<(string Probe, string Name, string Text)> writers, ISet<string> done, List<string> unplaced)
    {
        var newline = program.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = program.ReplaceLineEndings("\n").Split('\n').ToList();
        var host = Code(hostProgram).Split('\n');
        string Text() => string.Join('\n', lines);
        // Where something goes is looked for outside comments.
        int Anchor(string start) => Array.FindIndex(Code(Text()).Split('\n'), l => l.TrimStart().StartsWith(start, StringComparison.Ordinal));

        // Whether the item is still to be added: not where an earlier run had it, or where the program says it already.
        bool Wanted(string key, string probe)
        {
            if (done.Contains(key))
            {
                return false;
            }

            // A line that is commented out does not say it.
            if (!Regex.IsMatch(Code(Text()), probe, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
            {
                return true;
            }

            done.Add(key);
            return false;
        }

        void Using(string line)
        {
            if (!lines.Contains(line))
            {
                var at = lines.FindLastIndex(static l => l.StartsWith("using ", StringComparison.Ordinal));
                lines.Insert(at + 1, line);
                var first = lines.FindIndex(static l => l.StartsWith("using ", StringComparison.Ordinal));
                var block = lines.Skip(first).TakeWhile(static l => l.StartsWith("using ", StringComparison.Ordinal)).ToList();
                lines.RemoveRange(first, block.Count);
                lines.InsertRange(first, CSharpUsings.Sort(string.Join('\n', block)).Split('\n'));
            }
        }

        // Before the line that starts so; without it the person adds the text.
        bool Before(string start, string text, string what)
        {
            var at = Anchor(start);
            if (at < 0)
            {
                unplaced.Add($"{what}: the load project's Program.cs has no line `{start}...` to put it before. Add it by hand:\n```csharp\n{Unindented(text)}\n```");
                return false;
            }

            // A comment above that line belongs to it.
            while (at > 0 && lines[at - 1].TrimStart().StartsWith("//", StringComparison.Ordinal))
            {
                at--;
            }

            lines.InsertRange(at, text.TrimEnd('\n').Split('\n'));
            return true;
        }

        // The modules of the host, which are lines inside AddEolent.
        foreach (var line in host.Where(static l => l.Contains("AddModule(new ", StringComparison.Ordinal)))
        {
            var module = Module().Match(line).Groups[1].Value;
            if (module.Length == 0 || !Wanted("module " + module, $@"\bnew\s+(?:[\w.]+\.)?{module}\b"))
            {
                continue;
            }

            var at = Array.FindLastIndex(Code(Text()).Split('\n'), static l => l.Contains("AddModule(new ", StringComparison.Ordinal) && l.TrimEnd().EndsWith(';'));
            if (at < 0 || !line.TrimEnd().EndsWith(';'))
            {
                unplaced.Add($"{module}: register it in the load project's Program.cs as the host does, by hand.");
                continue;
            }

            var indent = lines[at][..(lines[at].Length - lines[at].TrimStart().Length)];
            lines.Insert(at + 1, indent + line.Trim());
            done.Add("module " + module);
            foreach (var use in host.Select(static l => l.TrimEnd()).Where(l => l.StartsWith("using ", StringComparison.Ordinal) && l.EndsWith(".Api;", StringComparison.Ordinal) && l.Contains(module[..^"Module".Length], StringComparison.Ordinal)))
            {
                Using(use);
            }
        }

        // Other registrations of the host that are new.
        var hostCode = string.Join('\n', host);
        foreach (var statement in Statements(LoadAdd.Registrations(hostProgram)))
        {
            var name = Registration().Match(statement);
            if (!name.Success || name.Groups[1].Value is "AddEolent" or "AddEolentLoadMap" || !hostCode.Contains(name.Value, StringComparison.Ordinal))
            {
                continue;
            }

            // The whole name: AddEolentAudit is not said by AddEolentAuditLog.
            var key = "registration " + name.Value;
            if (Wanted(key, Regex.Escape(name.Value) + (name.Value.EndsWith('>') ? string.Empty : @"(?![\w<])")) && Before("builder.Services.AddEolentLoad();", statement, name.Groups[1].Value))
            {
                done.Add(key);
            }
        }

        foreach (var addOn in addOns)
        {
            var key = "add-on " + addOn.Name;
            if (Wanted(key, $@"\bAdd{addOn.Name}LoadWriters\(") && Before("await using var app = builder.Build();", "        " + Call(addOn) + "\n", $"the writers of {addOn.Name}"))
            {
                Using(LoadAddOns.Using(addOn));
                done.Add(key);
            }
        }

        foreach (var (probe, name, text) in writers)
        {
            var key = "writer " + name;
            if (Wanted(key, probe) && Before("await using var app = builder.Build();", text, $"the writer of {name}"))
            {
                done.Add(key);
            }
        }

        var result = string.Join(newline, lines);
        return result == program.ReplaceLineEndings(newline) ? program : result;
    }

    private static string Unindented(string text)
    {
        var lines = text.TrimEnd().Split('\n');
        var indent = lines.Where(static l => l.Trim().Length > 0).Min(static l => l.Length - l.TrimStart().Length);
        return string.Join('\n', lines.Select(l => l.Length > indent ? l[indent..] : string.Empty));
    }

    // The statements of a block of registrations, each with the lines that it spans.
    private static IEnumerable<string> Statements(string registrations)
    {
        var statement = new StringBuilder();
        var depth = 0;
        foreach (var line in registrations.Split('\n'))
        {
            statement.Append(line).Append('\n');
            depth += line.Count(static c => c is '(' or '{') - line.Count(static c => c is ')' or '}');
            if (depth <= 0 && line.TrimEnd().EndsWith(';'))
            {
                yield return statement.ToString();
                statement.Clear();
                depth = 0;
            }
        }
    }

    // Comments, and the texts that may hold what looks like one.
    [GeneratedRegex("""(?<text>@"(?:""|[^"])*"|"(?:\\.|[^"\\\n])*"|'(?:\\.|[^'\\\n])*')|//[^\n]*|/\*.*?\*/""", RegexOptions.Singleline)]
    private static partial Regex CommentOrText();

    [GeneratedRegex(@"new\s+InvoicingModule\s*(?:\(\s*\)\s*)?\{[^}]*\bAcceptsPaymentState\s*=\s*true\b")]
    private static partial Regex PaymentState();

    [GeneratedRegex(@"AddModule\(new\s+(?:[\w.]+\.)?(\w+Module)\b")]
    private static partial Regex Module();

    [GeneratedRegex(@"builder\.(?:Services\.)?(Add\w+)(?:<[^>(]*>)?")]
    private static partial Regex Registration();
}
