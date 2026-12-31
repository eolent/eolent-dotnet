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
        var code = Comment().Replace(hostProgram, " ");
        return [.. Known.Where(a => Regex.IsMatch(code, $@"\bnew\s+(?:Eolent\.{a.Name}\.Api\.)?{a.Name}Module\b", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))
            && (code.Contains($"using Eolent.{a.Name}.Api;", StringComparison.Ordinal) || code.Contains($"Eolent.{a.Name}.Api.{a.Name}Module", StringComparison.Ordinal)))];
    }

    // What the host must say for the load of an add-on to run at all.
    public static List<string> Setup(string hostProgram, IReadOnlyList<AddOn> addOns)
    {
        var needs = new List<string>();
        if (addOns.Any(static a => a.Name == "Payments") && !PaymentState().IsMatch(Comment().Replace(hostProgram, " ")))
        {
            needs.Add("Before the first run: the load of Payments needs the Invoicing module to accept the payment state. In the host's Program.cs, and in the load project's, write `modules.AddModule(new InvoicingModule { AcceptsPaymentState = true });`.");
        }

        return needs;
    }

    public static string Using(AddOn addOn) => $"using Eolent.{addOn.Name}.Load;";

    public static string Call(AddOn addOn) => $"builder.Services.Add{addOn.Name}LoadWriters();";

    // Adds to a load program what it lacks of the host's registrations, of the add-ons and of the writers; what a person changed stays. What has no place to go to is told.
    public static string Extend(string program, string hostProgram, IReadOnlyList<AddOn> addOns, IReadOnlyList<(string Probe, string Name, string Text)> writers, List<string> unplaced)
    {
        var newline = program.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = program.ReplaceLineEndings("\n").Split('\n').ToList();
        var host = hostProgram.ReplaceLineEndings("\n").Split('\n');
        string Text() => string.Join('\n', lines);
        int Anchor(string start) => lines.FindIndex(l => l.TrimStart().StartsWith(start, StringComparison.Ordinal));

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
                unplaced.Add($"{what}: the load project's Program.cs has no line `{start}...` to put it before. Add it by hand: {text.Trim()}");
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
        foreach (var line in host.Where(static l => l.Contains("AddModule(new ", StringComparison.Ordinal) && !l.TrimStart().StartsWith("//", StringComparison.Ordinal)))
        {
            var module = Module().Match(line).Groups[1].Value;
            if (module.Length == 0 || Regex.IsMatch(Text(), $@"\bnew\s+(?:[\w.]+\.)?{module}\b", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
            {
                continue;
            }

            var at = lines.FindLastIndex(static l => l.Contains("AddModule(new ", StringComparison.Ordinal) && l.TrimEnd().EndsWith(';'));
            if (at < 0 || !line.TrimEnd().EndsWith(';'))
            {
                unplaced.Add($"{module}: register it in the load project's Program.cs as the host does, by hand.");
                continue;
            }

            var indent = lines[at][..(lines[at].Length - lines[at].TrimStart().Length)];
            lines.Insert(at + 1, indent + line.Trim());
            foreach (var use in host.Where(l => l.StartsWith("using ", StringComparison.Ordinal) && l.EndsWith(".Api;", StringComparison.Ordinal) && l.Contains(module[..^"Module".Length], StringComparison.Ordinal)))
            {
                Using(use);
            }
        }

        // Other registrations of the host that are new.
        foreach (var statement in Statements(LoadAdd.Registrations(hostProgram)))
        {
            var name = Registration().Match(statement);
            if (name.Success && name.Groups[1].Value is not ("AddEolent" or "AddEolentLoadMap") && !Text().Contains(name.Value, StringComparison.Ordinal))
            {
                Before("builder.Services.AddEolentLoad();", statement, name.Groups[1].Value);
            }
        }

        foreach (var addOn in addOns.Where(a => !Text().Contains($"Add{a.Name}LoadWriters(", StringComparison.Ordinal)))
        {
            if (Before("await using var app = builder.Build();", "        " + Call(addOn) + "\n", $"the writers of {addOn.Name}"))
            {
                Using(LoadAddOns.Using(addOn));
            }
        }

        foreach (var (probe, name, text) in writers)
        {
            if (!Regex.IsMatch(Text(), probe, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
            {
                Before("await using var app = builder.Build();", text, $"the writer of {name}");
            }
        }

        var result = string.Join(newline, lines);
        return result == program.ReplaceLineEndings(newline) ? program : result;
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

    [GeneratedRegex(@"//[^\n]*")]
    private static partial Regex Comment();

    [GeneratedRegex(@"new\s+InvoicingModule\s*(?:\(\s*\)\s*)?\{[^}]*\bAcceptsPaymentState\s*=\s*true\b")]
    private static partial Regex PaymentState();

    [GeneratedRegex(@"AddModule\(new\s+(?:[\w.]+\.)?(\w+Module)\b")]
    private static partial Regex Module();

    [GeneratedRegex(@"builder\.(?:Services\.)?(Add\w+)(?:<[^>(]*>)?")]
    private static partial Regex Registration();
}
