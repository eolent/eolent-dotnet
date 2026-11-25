using System;
using System.IO;

namespace Eolent.Cli.Mcp;

/// <summary>What the read tools refuse: a file that is, or lies behind, a link (a symbolic link or a junction could lead outside the application a repository was cloned into).</summary>
internal static class Confinement
{
    /// <summary>Whether neither the file nor any folder from the root down to it is a link, and the file lies under the root.</summary>
    public static bool NoLinkBetween(string root, string file)
    {
        var top = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        var info = new FileInfo(Path.GetFullPath(file));
        if (!info.FullName.StartsWith(top + Path.DirectorySeparatorChar, StringComparison.Ordinal) || info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            return false;
        }

        for (var current = info.Directory; current is not null && current.FullName.Length >= top.Length; current = current.Parent)
        {
            if (current.LinkTarget is not null || current.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The text of a file when <see cref="NoLinkBetween"/> allows it, otherwise null.</summary>
    public static string? ReadText(string root, string file)
        => File.Exists(file) && NoLinkBetween(root, file) ? File.ReadAllText(file) : null;
}
