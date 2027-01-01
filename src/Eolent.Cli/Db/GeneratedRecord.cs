using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Eolent.Cli.Db;

/// <summary>
/// The hashes of one written file: of the text as the generator made it, and of the file as the command left it (the command may have edited it after). <see cref="Written"/> is empty when the file is a person's:
/// it is then never replaced or removed.
/// </summary>
internal sealed class GeneratedFile
{
    public string Generated { get; set; } = "";

    public string Written { get; set; } = "";
}

/// <summary>
/// <c>import/&lt;Module&gt;.generated.json</c>: what <c>db import --generate</c> wrote, and from which report, so that a second run can tell a file as it was written from one that a person changed, and can
/// say what changed in the database since.
/// </summary>
internal sealed class GeneratedRecord
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, NewLine = "\n" };

    public int FormatVersion { get; set; } = 1;

    public string Prefix { get; set; } = "";

    public bool External { get; set; }

    /// <summary>Whether the module serves <c>GET /api/v1/me/access</c> for the host.</summary>
    public bool Access { get; set; }

    public ImportReport Report { get; set; } = new();

    /// <summary>By the path from the application's root, with <c>/</c>.</summary>
    public SortedDictionary<string, GeneratedFile> Files { get; set; } = new(StringComparer.Ordinal);

    public static string PathOf(string importFolder, string module) => System.IO.Path.Combine(importFolder, module + ".generated.json");

    /// <summary>The hash of a text whatever its line endings are (a checkout may change them).</summary>
    public static string Hash(string text) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ReplaceLineEndings("\n"))));

    public string ToJson() => JsonSerializer.Serialize(this, Options) + "\n";

    public static GeneratedRecord Parse(string json, string file)
    {
        try
        {
            var record = JsonSerializer.Deserialize<GeneratedRecord>(json, Options);
            return record is { FormatVersion: 1, Files: not null, Report: not null } ? record : throw new ImportException($"{file} is not a record of this version of eolent");
        }
        catch (JsonException exception)
        {
            throw new ImportException($"{file} cannot be read: {exception.Message}");
        }
    }
}
