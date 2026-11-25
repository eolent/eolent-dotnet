using System.Text.RegularExpressions;

namespace Eolent.Cli.Mcp;

/// <summary>Takes secrets out of text the server returns: connection string values and authorization headers in the output of the programs it runs.</summary>
internal static partial class Redactor
{
    [GeneratedRegex(@"(?i)\b(password|pwd|user id|uid|accountkey|sharedaccesskey)\s*=\s*[^;""\\\r\n]*")]
    private static partial Regex Connection();

    [GeneratedRegex(@"(?i)\b(authorization|bearer)\b[:\s]+[^\s""\\]+(\s+[^\s""\\]+)?")]
    private static partial Regex Header();

    /// <summary>The text with every secret value replaced by <c>***</c>.</summary>
    public static string Redact(string text)
    {
        var withoutConnection = Connection().Replace(text, static m => m.Groups[1].Value + "=***");
        return Header().Replace(withoutConnection, static m => m.Groups[1].Value + ": ***");
    }
}
