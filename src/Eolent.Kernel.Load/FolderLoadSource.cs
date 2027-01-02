using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Kernel.Load;

/// <summary>
/// A folder with one file <c>&lt;table&gt;.json</c> per table, an array of objects whose properties are the columns (spec/load.md section 4). For development and tests: a table is read whole into memory, and a
/// file that changes during a run is read once.
/// </summary>
public sealed class FolderLoadSource : ILoadSource
{
    private readonly string _folder;

    /// <summary>A source over <paramref name="folder"/>.</summary>
    public FolderLoadSource(string folder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        _folder = folder;
    }

    /// <inheritdoc />
    public Task<ILoadSnapshot> OpenAsync(CancellationToken cancellationToken) => Task.FromResult<ILoadSnapshot>(new Snapshot(_folder));

    private sealed class Snapshot(string folder) : ILoadSnapshot
    {
        private readonly Dictionary<string, List<Dictionary<string, object?>>> _tables = new(StringComparer.Ordinal);

        public DateTimeOffset ReadAt { get; } = DateTimeOffset.UtcNow;

        public Task<bool> CanWriteAsync(IReadOnlyList<string> tables, CancellationToken cancellationToken) => Task.FromResult(false);

        public async IAsyncEnumerable<object?[]> ReadAsync(LoadRead read, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (read.Query is not null)
            {
                throw new LoadRefusedException("A folder of files cannot run a query.");
            }

            var rows = await TableAsync(read.From, cancellationToken).ConfigureAwait(false);
            var joins = new List<ILookup<string, Dictionary<string, object?>>>();
            foreach (var join in read.Joins)
            {
                joins.Add((await TableAsync(join.Table, cancellationToken).ConfigureAwait(false))
                    .Select(r => (Key: Text(r, join.Column), Row: r)).Where(static r => r.Key is not null).ToLookup(static r => r.Key!, static r => r.Row, StringComparer.Ordinal));
            }

            var output = new List<object?[]>();
            foreach (var row in rows)
            {
                IEnumerable<Dictionary<string, object?>?[]> combined = [new Dictionary<string, object?>?[read.Joins.Count]];
                for (var i = 0; i < read.Joins.Count; i++)
                {
                    var at = i;
                    var matches = Text(row, read.Joins[i].Of) is { } value ? joins[i][value].ToList() : [];
                    combined = matches.Count == 0 ? combined : combined.SelectMany(c => matches.Select(m =>
                    {
                        var copy = (Dictionary<string, object?>?[])c.Clone();
                        copy[at] = m;
                        return copy;
                    })).ToList();
                }

                foreach (var joined in combined)
                {
                    output.Add([.. read.Columns.Select(c => c.Join is { } j ? joined[j]?.GetValueOrDefault(c.Name) : row.GetValueOrDefault(c.Name))]);
                }
            }

            // By the values of the key as they are read, since a column of the key may come from a joined table: rows with the same key follow one another, as from a database.
            foreach (var row in output.Order(Comparer<object?[]>.Create((a, b) => Enumerable.Range(0, read.KeyLength).Select(i => Compare(a[i], b[i])).FirstOrDefault(static x => x != 0))))
            {
                yield return row;
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private static string? Text(Dictionary<string, object?> row, string column) => row.GetValueOrDefault(column) is { } value ? LegacyIds.Text(value) : null;

        private static int Compare(object? a, object? b) => (a, b) switch
        {
            (decimal x, decimal y) => x.CompareTo(y),
            _ => string.CompareOrdinal(a is null ? null : LegacyIds.Text(a), b is null ? null : LegacyIds.Text(b)),
        };

        private async Task<List<Dictionary<string, object?>>> TableAsync(string table, CancellationToken cancellationToken)
        {
            if (_tables.TryGetValue(table, out var rows))
            {
                return rows;
            }

            var path = Path.Combine(folder, table + ".json");
            if (!File.Exists(path))
            {
                throw new LoadRefusedException($"The folder has no file {table}.json.");
            }

            try
            {
                var stream = File.OpenRead(path);
                await using (stream.ConfigureAwait(false))
                {
                    using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
                    rows = [.. document.RootElement.EnumerateArray().Select(static o => o.EnumerateObject().ToDictionary(static p => p.Name, static p => Value(p.Value), StringComparer.Ordinal))];
                }
            }
            catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentException)
            {
                throw new LoadRefusedException($"{table}.json is not an array of objects.");
            }

            _tables[table] = rows;
            return rows;
        }

        private static object? Value(JsonElement value)
        {
            try
            {
                return value.ValueKind switch
                {
                    JsonValueKind.Null => null,
                    JsonValueKind.String => value.GetString(),
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    JsonValueKind.Number => value.TryGetDecimal(out var number) ? number : LoadBadValue.Instance,
                    JsonValueKind.Object => new LoadJsonObject(value.GetRawText()),
                    _ => LoadBadValue.Instance,
                };
            }
            catch (InvalidOperationException)
            {
                // A text with half of a surrogate pair.
                return LoadBadValue.Instance;
            }
        }
    }
}

// An object written as a value of a column in a folder of JSON files: what a JSON field takes (spec/load.md section 3), and no other field.
internal sealed record LoadJsonObject(string Json);
