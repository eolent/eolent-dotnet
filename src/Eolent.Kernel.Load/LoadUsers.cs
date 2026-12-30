using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Load;

/// <summary>
/// The users of the tenant of a run, for the users file of a load (spec/load.md section 11.1). The load program registers it over the identity module of the application, as a scoped service. It only reads: a load
/// creates no account and gives nobody a permission.
/// </summary>
public interface ILoadUserDirectory
{
    /// <summary>The users of the current tenant with this e-mail address, compared without case.</summary>
    Task<IReadOnlyList<Guid>> FindByEmailAsync(string email, CancellationToken cancellationToken);

    /// <summary>Whether the current tenant has the user.</summary>
    Task<bool> ExistsAsync(Guid userId, CancellationToken cancellationToken);
}

// users.csv: the old users and who each of them is here. A person completes it, and what they wrote is kept. It holds personal data, so only its owner can read it.
internal static class LoadUsers
{
    private static readonly string[] Header = ["oldId", "signInName", "email", "active", "userId"];

    // The user of each old user id, null for one that has none. Writes the file.
    public static async Task<Dictionary<string, Guid?>> ResolveAsync(
        ILoadSnapshot snapshot, MappingUsers mapping, IReadOnlyList<string> secretColumns, string path, IServiceProvider services, CancellationToken cancellationToken)
    {
        string?[] names = [mapping.Key, mapping.SignInName, mapping.Email, mapping.Active];
        bool Secret(string column) => LoadPlan.IsSecretName(column) || secretColumns.Contains(mapping.From + "." + column, StringComparer.Ordinal);
        if (names.OfType<string>().Any(Secret))
        {
            throw new LoadRefusedException("The \"users\" part of the mapping names a secret column, which is never read.");
        }

        var written = Read(path);
        var read = new LoadRead
        {
            From = mapping.From,
            Columns = [.. names.OfType<string>().Select(static n => new LoadColumn(null, n))],
            KeyLength = 1,
            IsSecret = Secret,
        };
        var rows = new List<string[]>();
        var users = new Dictionary<string, Guid?>(StringComparer.Ordinal);
        var scope = services.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var directory = scope.ServiceProvider.GetRequiredService<ILoadUserDirectory>();
            await foreach (var values in snapshot.ReadAsync(read, cancellationToken).ConfigureAwait(false))
            {
                var at = 0;
                var texts = new string[4];
                for (var i = 0; i < names.Length; i++)
                {
                    texts[i] = names[i] is null ? string.Empty : (values[at++] is { } value and not LoadBadValue ? LegacyIds.Text(value) ?? string.Empty : string.Empty).Trim();
                }

                if (LoadValues.Key(values.Take(1)) is not [var oldId] || users.ContainsKey(oldId))
                {
                    continue;
                }

                var userId = written.Remove(oldId, out var line) ? line[4].Trim() : string.Empty;
                if (userId.Length == 0 && texts[2].Length > 0 && await directory.FindByEmailAsync(texts[2], cancellationToken).ConfigureAwait(false) is [var match])
                {
                    userId = match.ToString("D");
                }

                // What a person wrote stays in the file as it is; it counts only when it is a user of this tenant.
                users[oldId] = Guid.TryParse(userId, out var id) && await directory.ExistsAsync(id, cancellationToken).ConfigureAwait(false) ? id : null;
                rows.Add([oldId, texts[1], texts[2], texts[3], userId]);
            }
        }

        // Old users that are gone keep their line.
        rows.AddRange(written.Values);
        Write(path, rows);
        return users;
    }

    private static Dictionary<string, string[]> Read(string path)
    {
        var lines = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (!File.Exists(path))
        {
            return lines;
        }

        var records = Parse(File.ReadAllText(path, Encoding.UTF8));
        if (records.Count == 0 || !records[0].SequenceEqual(Header))
        {
            throw new LoadRefusedException($"The users file does not begin with \"{string.Join(',', Header)}\"; it is left as it is.");
        }

        foreach (var record in records.Skip(1))
        {
            if (record.Length != Header.Length || !lines.TryAdd(record[0], record))
            {
                throw new LoadRefusedException("The users file has a line with another number of values, or two lines of one old user; it is left as it is.");
            }
        }

        return lines;
    }

    private static void Write(string path, List<string[]> rows)
    {
        var text = new StringBuilder().AppendJoin(',', Header).Append('\n');
        foreach (var row in rows)
        {
            text.AppendJoin(',', row.Select(Quote)).Append('\n');
        }

        var temporary = path + ".new";
        File.Delete(temporary);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using (var writer = new StreamWriter(temporary, new UTF8Encoding(false), options))
        {
            writer.Write(text);
        }

        File.Move(temporary, path, overwrite: true);
    }

    // A value that a spreadsheet would run as a formula is held back by an apostrophe, except in the columns that are read back.
    private static string Quote(string value, int column)
    {
        if (column is 1 or 2 && value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            value = "'" + value;
        }

        return value.AsSpan().IndexOfAny(",\"\r\n") < 0 ? value : "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    // RFC 4180; a spreadsheet may add a byte order mark and end lines with CR LF.
    private static List<string[]> Parse(string text)
    {
        var records = new List<string[]>();
        var values = new List<string>();
        var value = new StringBuilder();
        var quoted = false;
        for (var i = text.StartsWith('\uFEFF') ? 1 : 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c != '"')
                {
                    value.Append(c);
                }
                else if (i + 1 < text.Length && text[i + 1] == '"')
                {
                    value.Append(text[++i]);
                }
                else
                {
                    quoted = false;
                }
            }
            else if (c == '"')
            {
                quoted = true;
            }
            else if (c is ',' or '\n')
            {
                values.Add(value.ToString());
                value.Clear();
                if (c == '\n')
                {
                    records.Add([.. values]);
                    values.Clear();
                }
            }
            else if (c != '\r')
            {
                value.Append(c);
            }
        }

        if (value.Length > 0 || values.Count > 0)
        {
            values.Add(value.ToString());
            records.Add([.. values]);
        }

        return [.. records.Where(static r => r is not [""])];
    }
}
