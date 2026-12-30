using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Eolent.Architecture.Tests;

/// <summary>
/// The pointer of a refusal is a JSON Pointer (spec/error-format.md section 4) and the kernel sends it as it is given, so every
/// refusal of the sources, of the samples and of the code that is generated from the templates and by <c>eolent</c> is read here.
/// A pointer is a text that begins with "/", or a value whose name says it is a pointer and is made from such a text.
/// The pointers of the validators are made by the kernel.
/// </summary>
public sealed partial class RefusalPointerTests
{
    private static readonly string[] Folders = ["src", "samples", "templates"];

    [Fact]
    public void Every_pointer_of_a_refusal_begins_with_a_slash()
    {
        var root = ProjectGraph.FindRoot("Eolent.sln");
        var wrong = new List<string>();
        var seen = 0;
        var files = Folders
            .SelectMany(folder => Directory.EnumerateFiles(Path.Combine(root, folder), "*.cs", SearchOption.AllDirectories))
            .Where(file => !Path.GetRelativePath(root, file).Split(Path.DirectorySeparatorChar).Any(static part => part is "bin" or "obj"));
        foreach (var file in files)
        {
            // Code that eolent writes stands in texts of the generator, with its quotes escaped.
            var source = File.ReadAllText(file).Replace("\\\"", "\"", StringComparison.Ordinal);
            var name = Path.GetRelativePath(root, file);
            foreach (Match match in Refusal().Matches(source))
            {
                var arguments = Arguments(source, match.Index + match.Length);
                var position = match.Value.StartsWith("new", StringComparison.Ordinal) ? 1 : 0;
                if (arguments.Count > position)
                {
                    seen++;
                    if (!IsPointer(arguments[position]))
                    {
                        wrong.Add($"{name}: {arguments[position]}");
                    }
                }
            }

            // The pointers of the permissions that a caller does not hold are given as a list.
            wrong.AddRange(Guarded().Matches(source)
                .SelectMany(match => Arguments(source, match.Index + match.Length))
                .Where(static argument => argument.StartsWith('[') && Literal().Matches(argument).Any(static text => !text.Value.Contains("\"/", StringComparison.Ordinal)))
                .Select(argument => $"{name}: {argument}"));

            // The ways to make an item that the reading above does not see.
            wrong.AddRange(Unread().Matches(source).Select(m => $"{name}: {m.Value}"));
        }

        Assert.Empty(wrong);
        Assert.True(seen > 80, $"Only {seen} pointers were read.");
    }

    private static bool IsPointer(string expression)
    {
        if (expression == "null" || Pointer().IsMatch(expression))
        {
            return true;
        }

        var choice = Choice().Match(expression);
        return choice.Success && IsPointer(choice.Groups["then"].Value) && IsPointer(choice.Groups["else"].Value);
    }

    // The arguments of a call, from just behind its opening parenthesis; commas in texts and brackets do not separate.
    private static List<string> Arguments(string source, int start)
    {
        var arguments = new List<string>();
        var depth = 0;
        var text = false;
        for (var i = start; i < source.Length; i++)
        {
            var c = source[i];
            if (text)
            {
                i += c == '\\' ? 1 : 0;
                text = c != '"';
            }
            else if (c == '"')
            {
                text = true;
            }
            else if (c is '(' or '[' or '{')
            {
                depth++;
            }
            else if (depth > 0 && c is ')' or ']' or '}')
            {
                depth--;
            }
            else if (depth == 0 && c is ',' or ')')
            {
                arguments.Add(source[start..i].Trim());
                start = i + 1;
                if (c == ')')
                {
                    break;
                }
            }
        }

        return arguments;
    }

    [GeneratedRegex(@"new ValidationItem\(|ValidationItem\.(?:Invalid|Required)\(")]
    private static partial Regex Refusal();

    // A text that begins with "/" or with a pointer, or a value that is named a pointer (also a method that makes one).
    [GeneratedRegex(@"^(?:\$?""(?:/|\{\w*[Pp]ointer\}/)|(?:\w+\.)?\w*[Pp]ointer\w*(?:$|\?\[|\())")]
    private static partial Regex Pointer();

    [GeneratedRegex(@"^.+? \? (?<then>.+?) : (?<else>.+)$")]
    private static partial Regex Choice();

    [GeneratedRegex(@"RequireHeldAsync\(")]
    private static partial Regex Guarded();

    [GeneratedRegex(@"\$?""[^""]*""")]
    private static partial Regex Literal();

    // An item made without its type (kept in a variable, or anywhere when its pointer has no "/"), a pointer set afterwards that is not one, a method group, and a text without "/" given to a helper or a variable.
    [GeneratedRegex(@"\bBodyPath\s*=(?!=|\s*null\b|\s*\$?""/)|\bnew\s*\(\s*""\w+(?:\.\w+)+"",\s*\$?""(?!/|\{\w*[Pp]ointer\}/)[^""]*""|\bValidationItem\??\s+\w+\s*=\s*new\s*\(|ValidationItem\.(?:Invalid|Required)\b(?!\()|(?<![\w.])(?:Invalid\(|\w*[Pp]ointer = )\$?""(?!/|\{\w*[Pp]ointer\}/)[^""]*""")]
    private static partial Regex Unread();
}
