using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;

namespace Eolent.Cli.Hosting;

/// <summary>What was packed, and what was left out and why (a missing file is the first thing a failed build asks about).</summary>
/// <param name="Archive">The <c>.tar.gz</c>.</param>
/// <param name="Files">How many files are in it.</param>
/// <param name="Left">The paths left out, each with its reason.</param>
public sealed record PackedSource(byte[] Archive, int Files, IReadOnlyList<string> Left);

/// <summary>Packs an application's folder for <c>eolent deploy</c> (B8a, D6): the source and nothing that is a secret, built, or somebody's machine.</summary>
public static class SourcePacker
{
    /// <summary>The largest file packed without <c>--include-large</c>.</summary>
    public const long LargeFileBytes = 20L * 1024 * 1024;

    private static readonly HashSet<string> SkippedFolders = new(StringComparer.Ordinal) { ".git", "bin", "obj", "node_modules", ".vs", ".idea", "backups", "key-backups" };
    private static readonly string[] SecretExtensions = [".pem", ".key", ".sqlite", ".db", ".log", ".user"];
    private static readonly DateTimeOffset Fixed = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);


    /// <summary>Packs <paramref name="root"/>. The archive is the same bytes for the same files, so a repeat is recognised by the Console (U5).</summary>
    public static PackedSource Pack(string root, bool includeLarge)
    {
        ArgumentException.ThrowIfNullOrEmpty(root);
        var files = new List<(string Relative, string Full)>();
        var left = new List<string>();
        Walk(root, string.Empty, includeLarge, files, left);
        files.Sort(static (a, b) => string.CompareOrdinal(a.Relative, b.Relative));

        using var memory = new MemoryStream();
        using (var gzip = new GZipStream(memory, CompressionLevel.Optimal, leaveOpen: true))
        using (var tar = new TarWriter(gzip, TarEntryFormat.Gnu, leaveOpen: true))
        {
            foreach (var (relative, full) in files)
            {
                var mode = OperatingSystem.IsWindows() ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead : File.GetUnixFileMode(full);
                using var content = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
                // Not Pax: its extended header is an entry named after the process (PaxHeaders.<process id>/...), so two runs would never give the same bytes. A GNU entry has fixed names; its access and change times are the time of the run unless they are given.
                var entry = new GnuTarEntry(TarEntryType.RegularFile, relative) { DataStream = content, Mode = mode, ModificationTime = Fixed, AccessTime = Fixed, ChangeTime = Fixed };
                tar.WriteEntry(entry);
            }
        }

        return new PackedSource(memory.ToArray(), files.Count, left);
    }

    /// <summary>Why a file is not packed, or null when it is.</summary>
    public static string? Reason(string relativePath, long length, bool includeLarge)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        var name = relativePath[(relativePath.LastIndexOf('/') + 1)..];
        if (name.StartsWith("._", StringComparison.Ordinal) || name == ".DS_Store")
        {
            return "a Mac's hidden file";
        }

        if (name.StartsWith(".env", StringComparison.OrdinalIgnoreCase) && !name.EndsWith(".example", StringComparison.OrdinalIgnoreCase) && !name.EndsWith(".sample", StringComparison.OrdinalIgnoreCase))
        {
            return "an environment file (it may hold secrets)";
        }

        if (SecretExtensions.Any(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase)))
        {
            return "a key, a database file, a log or a user file";
        }

        if (!includeLarge && length > LargeFileBytes)
        {
            return $"larger than {LargeFileBytes / (1024 * 1024)} MB (--include-large packs it)";
        }

        return null;
    }

    private static void Walk(string root, string relative, bool includeLarge, List<(string, string)> files, List<string> left)
    {
        var folder = relative.Length == 0 ? root : Path.Combine(root, relative);
        foreach (var directory in Directory.EnumerateDirectories(folder).Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(directory);
            var path = relative.Length == 0 ? name : relative + "/" + name;
            if (new DirectoryInfo(directory).LinkTarget is not null)
            {
                left.Add(path + ": a link");
            }
            else if (SkippedFolders.Contains(name) || path == "web/dist")
            {
                left.Add(path + "/: not source (built, installed, a tool's folder or a backup)");
            }
            else
            {
                Walk(root, path, includeLarge, files, left);
            }
        }

        foreach (var file in Directory.EnumerateFiles(folder).Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(file);
            var path = relative.Length == 0 ? name : relative + "/" + name;
            var info = new FileInfo(file);
            if (info.LinkTarget is not null)
            {
                left.Add(path + ": a link");
            }
            else if (Reason(path, info.Length, includeLarge) is { } reason)
            {
                left.Add(path + ": " + reason);
            }
            else
            {
                files.Add((path, file));
            }
        }
    }
}
