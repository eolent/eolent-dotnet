using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Eolent.Architecture.Tests;

/// <summary>
/// Code shown in a page is code that is compiled and tested. A fenced block that follows <c>&lt;!-- excerpt: file name --&gt;</c> is the text of that file
/// between the lines <c>// docs: begin name</c> and <c>// docs: end name</c>; this test fails when they differ.
/// </summary>
public sealed partial class DocumentExcerptTests
{
    private static readonly string Root = ProjectGraph.FindRoot("Eolent.sln");

    [Theory]
    [InlineData("docs/integrations.md", "tests/Shared/OutsideCallContract")]
    public void A_page_shows_its_code_as_it_is(string page, string folder)
    {
        var shown = new List<string>();
        var text = File.ReadAllText(Path.Combine(Root, page)).ReplaceLineEndings("\n");
        foreach (Match match in Block().Matches(text))
        {
            var (file, name) = (match.Groups["file"].Value, match.Groups["name"].Value);
            Assert.Equal(Excerpt(Path.Combine(Root, file), name), match.Groups["code"].Value.TrimEnd('\n'));
            shown.Add(file + " " + name);
        }

        // Nothing is marked for a page and left out of it.
        var marked = Directory.EnumerateFiles(Path.Combine(Root, folder), "*.cs")
            .SelectMany(file => Begin().Matches(File.ReadAllText(file)).Select(m => $"{folder}/{Path.GetFileName(file)} {m.Groups["name"].Value}"));
        Assert.Equal(marked.Order(StringComparer.Ordinal), shown.Order(StringComparer.Ordinal));
        Assert.NotEmpty(shown);
    }

    // The lines between the two markers, without their common indentation and without blank lines at either end.
    private static string Excerpt(string file, string name)
    {
        var lines = File.ReadAllLines(file).ToList();
        var begin = lines.FindIndex(l => l.Trim() == "// docs: begin " + name);
        var end = lines.FindIndex(l => l.Trim() == "// docs: end " + name);
        Assert.True(begin >= 0 && end > begin, $"{file} has no excerpt {name}");
        var block = lines.GetRange(begin + 1, end - begin - 1);
        var indent = block.Where(static l => l.Length > 0).Min(static l => l.Length - l.TrimStart().Length);
        return string.Join('\n', block.Select(l => l.Length > 0 ? l[indent..] : l)).Trim('\n');
    }

    [GeneratedRegex(@"<!-- excerpt: (?<file>\S+) (?<name>\S+) -->\n```csharp\n(?<code>.*?)\n```\n", RegexOptions.Singleline)]
    private static partial Regex Block();

    [GeneratedRegex(@"// docs: begin (?<name>\S+)")]
    private static partial Regex Begin();
}
