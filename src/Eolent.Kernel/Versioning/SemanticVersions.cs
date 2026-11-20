namespace Eolent.Kernel.Versioning;

internal static class SemanticVersions
{
    public static bool IsValid(string text) => SemanticVersion.TryParse(text, out _);
}
