using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Load;

// load/merge.csv: the groups of rows that may be one thing, one line per row. A person says which row survives and confirms. It names old rows and what a person knows them by, so only its owner can read it.
// The name is there to be read by that person and by nothing else: it is never written to the tables of the load, a log or the report.
internal static class LoadMergeFile
{
    private static readonly string[] Header = ["entity", "group", "legacyId", "survivor", "confirmed", "name"];

    public sealed record Line(string Entity, string Group, string LegacyId, string Survivor, string Confirmed, string Name = "")
    {
        public bool IsSurvivor => Yes(Survivor);

        public bool IsConfirmed => Yes(Confirmed);

        private static bool Yes(string value) => string.Equals(value.Trim(), "yes", StringComparison.OrdinalIgnoreCase);
    }

    public static List<Line> Read(string path)
    {
        if (!File.Exists(path))
        {
            return [];
        }

        var records = LoadCsv.Parse(File.ReadAllText(path, Encoding.UTF8));
        // A file without the column of names is as good as one with it.
        var columns = records.Count == 0 ? 0 : records[0].Length;
        if (columns < Header.Length - 1 || columns > Header.Length || !records[0].SequenceEqual(Header.Take(columns)) || records.Any(r => r.Length != columns))
        {
            throw new LoadRefusedException($"The merge file does not have the columns \"{string.Join(',', Header)}\" in every line; it is left as it is.");
        }

        var lines = records.Skip(1).Select(static r => r.Select(LoadCsv.Unguard).ToArray()).Select(static r => new Line(r[0], r[1], r[2], r[3], r[4], r.Length > 5 ? r[5] : string.Empty)).ToList();
        return lines.DistinctBy(static l => (l.Entity, l.LegacyId)).Count() == lines.Count
            ? lines
            : throw new LoadRefusedException("The merge file has a row in two lines; it is left as it is.");
    }

    public static void Write(string path, IEnumerable<Line> lines)
    {
        var text = new StringBuilder(LoadCsv.Line(Header));
        foreach (var line in lines)
        {
            text.Append(LoadCsv.Line(new[] { line.Entity, line.Group, line.LegacyId, line.Survivor, line.Confirmed, line.Name }.Select(LoadCsv.Guard)));
        }

        LoadFiles.Write(path, text.ToString());
    }

    // The groups that a person has begun to confirm and that are not merged for the lines that are not confirmed yet.
    public static IReadOnlyList<LoadUnconfirmedGroup> Unfinished(IEnumerable<Line> lines)
        => [.. lines.GroupBy(static l => (l.Entity, l.Group)).Where(static g => g.Any(static l => l.IsConfirmed) && g.Any(static l => !l.IsConfirmed))
            .Select(static g => new LoadUnconfirmedGroup(g.Key.Entity, g.Key.Group, g.Count(static l => l.IsConfirmed), g.Count(static l => !l.IsConfirmed)))];

    // The merged rows of the confirmed groups, each with the survivor of its group.
    public static Dictionary<(string Entity, string LegacyId), string> Confirmed(IEnumerable<Line> lines)
    {
        var into = new Dictionary<(string Entity, string LegacyId), string>();
        foreach (var group in lines.GroupBy(static l => (l.Entity, l.Group)).Where(static g => g.All(static l => l.IsConfirmed)))
        {
            var survivors = group.Where(static l => l.IsSurvivor).ToList();
            if (survivors.Count != 1)
            {
                throw new LoadRefusedException($"The group \"{group.Key.Group}\" of {group.Key.Entity} in the merge file is confirmed and has {survivors.Count} survivors; it needs exactly one.");
            }

            foreach (var line in group.Where(static l => !l.IsSurvivor))
            {
                into[(line.Entity, line.LegacyId)] = survivors[0].LegacyId;
            }
        }

        return into;
    }
}

/// <summary>A group of the merge file with confirmed and unconfirmed rows: it is not merged until a person confirms every one.</summary>
/// <param name="Entity">The entity.</param>
/// <param name="Group">The group in the file.</param>
/// <param name="Confirmed">The rows that are confirmed.</param>
/// <param name="Unconfirmed">The rows that are not.</param>
public sealed record LoadUnconfirmedGroup(string Entity, string Group, int Confirmed, int Unconfirmed);

/// <summary>What a search for duplicates needs.</summary>
public sealed class LoadDuplicatesRequest
{
    /// <summary>The mapping; its <c>merge</c> says by what rows are one thing.</summary>
    public required LoadMapping Mapping { get; init; }

    /// <summary>The old system.</summary>
    public required ILoadSource Source { get; init; }

    /// <summary>The tenant the load is for.</summary>
    public required Guid TenantId { get; init; }

    /// <summary>The path of <c>load/merge.csv</c>. It holds personal data: keep it out of version control.</summary>
    public required string MergeFile { get; init; }

    /// <summary>Counts the groups and writes no file.</summary>
    public bool DryRun { get; init; }
}

/// <summary>What a search for duplicates left in the file.</summary>
/// <param name="Groups">The groups.</param>
/// <param name="Unconfirmed">The groups that will not be merged until a person confirms every line of theirs.</param>
public sealed record LoadDuplicatesResult(int Groups, int Unconfirmed);

public static partial class LoadRunner
{
    /// <summary>
    /// Groups the old rows that the <c>merge</c> rules of the mapping take for one thing and writes them to the merge file (spec/load.md section 10). What the file already says is kept: a new row joins its group
    /// unconfirmed. It writes nothing to the database.
    /// </summary>
    /// <exception cref="LoadRefusedException">The mapping does not fit, or the file cannot be read.</exception>
    /// <exception cref="LoadFailedException">It stopped.</exception>
    public static async Task<LoadDuplicatesResult> DuplicatesAsync(IServiceProvider services, LoadDuplicatesRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(request);
        return await InTenantAsync(
            services,
            () =>
            {
                using var scope = services.CreateScope();
                return LoadPlan.Build(
                    request.Mapping, [.. services.GetServices<LoadWriter>()], [.. services.GetServices<LoadTransform>()], services.GetRequiredService<Modules.IModuleCatalog>(),
                    scope.ServiceProvider.GetRequiredService<EolentDbContext>().Model, [.. services.GetServices<LoadSeriesKey>()]);
            },
            request.TenantId,
            plan => FindAsync(request, plan, cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<LoadDuplicatesResult> FindAsync(LoadDuplicatesRequest request, LoadPlan plan, CancellationToken cancellationToken)
    {
        var lines = LoadMergeFile.Read(request.MergeFile);
        var snapshot = await request.Source.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (snapshot.ConfigureAwait(false))
        {
            foreach (var rule in request.Mapping.Merge)
            {
                var alike = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                var names = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var entry in plan.Entries.Where(e => e.Entity == rule.Entity))
                {
                    await foreach (var row in snapshot.ReadAsync(entry.Read, cancellationToken).ConfigureAwait(false))
                    {
                        if (!LoadValues.Keeps(entry, row))
                        {
                            continue;
                        }

                        var prepared = LoadValues.Prepare(plan, request.Mapping.Source, entry, row);
                        if (prepared.LegacyId is { } legacyId && prepared.Rejection is null && Alike(rule, prepared) is { } like)
                        {
                            if (!alike.TryGetValue(like, out var ids))
                            {
                                alike[like] = ids = [];
                            }

                            // Rows of one key are one row, which the run rejects.
                            if (!ids.Contains(legacyId))
                            {
                                ids.Add(legacyId);
                                names[legacyId] = NameOf(rule, prepared);
                            }
                        }
                    }
                }

                Join(lines, rule.Entity, alike.Values.Where(static ids => ids.Count > 1), names);
            }
        }

        var groups = lines.GroupBy(static l => (l.Entity, l.Group)).ToList();
        if (!request.DryRun)
        {
            LoadMergeFile.Write(request.MergeFile, groups.SelectMany(static g => g));
        }

        return new LoadDuplicatesResult(groups.Count, groups.Count(static g => !g.All(static l => l.IsConfirmed)));
    }

    // What two rows share when the rule takes them for one; null when a value of the rule is missing, which makes no two rows alike.
    private static string? Alike(MappingMerge rule, PreparedRow row)
    {
        var parts = new JsonArray();
        foreach (var by in rule.By)
        {
            var reference = row.References.Where(r => r.Field.Name == by.Field).Select(static r => r.LegacyId).FirstOrDefault();
            var text = reference ?? row.Values[by.Field]?.ToString();
            if (text is not null && by.Compare == "lowerCase")
            {
                text = text.ToLowerInvariant();
            }
            else if (text is not null && by.Compare == "lettersAndDigits")
            {
                text = string.Concat(text.Normalize(NormalizationForm.FormC).Where(char.IsLetterOrDigit)).ToLowerInvariant();
            }

            if (string.IsNullOrEmpty(text))
            {
                return null;
            }

            parts.Add((JsonNode)text);
        }

        return parts.ToJsonString();
    }

    // What a person knows the row by: its name, else what the rule compares.
    private static string NameOf(MappingMerge rule, PreparedRow row)
        => row.Values["name"]?.ToString() is { Length: > 0 } name
            ? name
            : string.Join(' ', rule.By.Select(by => row.Values[by.Field]?.ToString() ?? row.References.Where(r => r.Field.Name == by.Field).Select(static r => r.LegacyId).FirstOrDefault()));

    // Puts the groups found into the file. What a line says is never changed, only an empty name is filled in; a row that joins it is not confirmed.
    private static void Join(List<LoadMergeFile.Line> lines, string entity, IEnumerable<List<string>> found, Dictionary<string, string> names)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].Entity == entity && lines[i].Name.Length == 0 && names.TryGetValue(lines[i].LegacyId, out var now))
            {
                lines[i] = lines[i] with { Name = now };
            }
        }

        var there = lines.Where(l => l.Entity == entity).ToDictionary(static l => l.LegacyId, static l => l.Group, StringComparer.Ordinal);
        var taken = lines.Where(l => l.Entity == entity).Select(static l => l.Group).ToHashSet(StringComparer.Ordinal);
        var next = 1;
        foreach (var ids in found)
        {
            var group = ids.Select(id => there.GetValueOrDefault(id)).FirstOrDefault(static g => g is not null);
            var isNew = group is null;
            while (group is null)
            {
                group = FormattableString.Invariant($"g{next++}");
                group = taken.Contains(group) ? null : group;
            }

            foreach (var (id, at) in ids.Where(id => !there.ContainsKey(id)).Select(static (id, at) => (id, at)))
            {
                lines.Add(new LoadMergeFile.Line(entity, group, id, isNew && at == 0 ? "yes" : "no", string.Empty, names.GetValueOrDefault(id, string.Empty)));
            }
        }
    }

    private sealed partial class Run
    {
        // The merged rows and the survivor of each: those a person confirmed and those an earlier run merged.
        private readonly Dictionary<(string Entity, string LegacyId), string> _into = [];

        // The row of each survivor, to compare the rows merged into it with.
        private readonly Dictionary<(string Entity, string LegacyId), PreparedRow?> _survivors = [];

        private readonly List<(PlanEntry Entry, PreparedRow Row, LoadEntryResult Result)> _merging = [];

        private IReadOnlyList<LoadUnconfirmedGroup> _unfinished = [];

        private async Task PlanMergesAsync(CancellationToken cancellationToken)
        {
            var lines = request.MergeFile is { } path ? LoadMergeFile.Read(path) : [];
            _unfinished = LoadMergeFile.Unfinished(lines);
            var confirmed = LoadMergeFile.Confirmed(lines);
            var entities = plan.Entries.Select(static e => e.Entity).Distinct(StringComparer.Ordinal).ToList();
            if (confirmed.Keys.FirstOrDefault(k => !entities.Contains(k.Entity)) is { Entity: { } unknown })
            {
                throw new LoadRefusedException($"The merge file names {unknown}, which the mapping does not write.");
            }

            var prefix = request.Mapping.Source + ":";
            var scope = services.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var db = scope.ServiceProvider.GetRequiredService<EolentDbContext>();
                foreach (var entity in entities)
                {
                    // Only the rows that the file names and those that are merged: not the whole map of the entity.
                    var named = confirmed.Where(c => c.Key.Entity == entity).SelectMany(static c => new[] { c.Key.LegacyId, c.Value }).Where(id => id.StartsWith(prefix, StringComparison.Ordinal))
                        .Select(LegacyIds.Sha256).Distinct(StringComparer.Ordinal);
                    var map = new Dictionary<string, LoadMapRow>(StringComparer.Ordinal);
                    foreach (var keys in named.Chunk(request.BatchSize))
                    {
                        foreach (var row in (await MapAsync(db, entity, keys, cancellationToken).ConfigureAwait(false)).Values)
                        {
                            map[row.LegacyId] = row;
                        }
                    }

                    foreach (var ((_, merged), survivor) in confirmed.Where(c => c.Key.Entity == entity))
                    {
                        if (map.TryGetValue(merged, out var apart) && apart.State != "merged")
                        {
                            // It has a record of its own, so it stays a row of its own; the two are never made one.
                            if (!map.TryGetValue(survivor, out var other) || other.NewId != apart.NewId)
                            {
                                _listed.Add(new LoadListed(entity, merged, "merge-refused"));
                            }

                            continue;
                        }

                        _into[(entity, merged)] = survivor;
                    }

                    // What is merged stays merged, whatever the file says now. Page by page: the merged rows are as many as the old data has duplicates.
                    var after = string.Empty;
                    while (true)
                    {
                        var page = await db.Set<LoadMapRow>().AsNoTracking()
                            .Where(r => r.Entity == entity && r.State == "merged" && r.LegacyId.StartsWith(prefix) && r.LegacyKey.CompareTo(after) > 0)
                            .OrderBy(static r => r.LegacyKey).Take(request.BatchSize).ToListAsync(cancellationToken).ConfigureAwait(false);
                        // Compared here too: a database may compare text without case.
                        var already = page.Where(r => r.LegacyId.StartsWith(prefix, StringComparison.Ordinal)).ToList();
                        var ids = already.Select(static r => r.NewId).Distinct().ToList();
                        var rows = await db.Set<LoadMapRow>().AsNoTracking().Where(r => r.Entity == entity && r.State != "merged" && ids.Contains(r.NewId)).ToListAsync(cancellationToken).ConfigureAwait(false);
                        var creators = rows.Where(r => r.LegacyId.StartsWith(prefix, StringComparison.Ordinal)).GroupBy(static r => r.NewId).ToDictionary(static g => g.Key, static g => g.Min(static r => r.LegacyId)!);
                        foreach (var row in already)
                        {
                            if (creators.TryGetValue(row.NewId, out var survivor))
                            {
                                _into[(entity, row.LegacyId)] = survivor;
                            }
                        }

                        if (page.Count < request.BatchSize)
                        {
                            break;
                        }

                        after = page[^1].LegacyKey;
                    }
                }
            }

            foreach (var ((entity, _), survivor) in _into)
            {
                _survivors[(entity, survivor)] = null;
            }
        }

        // The merged rows of an entity get the record of their survivor in the map, so that the key of each is kept.
        private async Task MergeAsync(string entity, CancellationToken cancellationToken)
        {
            foreach (var chunk in _merging.Where(m => m.Entry.Entity == entity).Chunk(request.BatchSize))
            {
                var scope = services.CreateAsyncScope();
                await using (scope.ConfigureAwait(false))
                {
                    var db = scope.ServiceProvider.GetRequiredService<EolentDbContext>();
                    var keys = chunk.SelectMany(m => new[] { m.Row.LegacyKey!, LegacyIds.Sha256(_into[(entity, m.Row.LegacyId!)]) }).ToList();
                    var map = await MapAsync(db, entity, keys, cancellationToken).ConfigureAwait(false);
                    // The old rows that were erased, each with the record the erasure left behind.
                    var erased = await db.Set<LoadTombstoneRow>().AsNoTracking().Where(t => t.Entity == entity && keys.Contains(t.LegacyKey))
                        .ToDictionaryAsync(static t => t.LegacyKey, static t => t.RecordId, StringComparer.Ordinal, cancellationToken).ConfigureAwait(false);
                    foreach (var (entry, row, result) in chunk)
                    {
                        var survivor = _into[(entity, row.LegacyId!)];
                        var survivorKey = LegacyIds.Sha256(survivor);
                        if (erased.ContainsKey(row.LegacyKey!) || erased.ContainsKey(survivorKey))
                        {
                            // A row that is the same as an erased one is erased too.
                            var left = erased.GetValueOrDefault(survivorKey);
                            if (erased.TryAdd(row.LegacyKey!, left))
                            {
                                db.Add(new LoadTombstoneRow { Entity = entity, LegacyKey = row.LegacyKey!, RecordId = left });
                            }

                            result.Erased++;
                            _listed.Add(new LoadListed(entity, row.LegacyId!, "erased"));
                            continue;
                        }

                        if (!map.ContainsKey(row.LegacyKey!))
                        {
                            if (!map.TryGetValue(survivorKey, out var target))
                            {
                                Reject(entry, result, row, new LoadRowException(LoadRowException.UnknownValue));
                                continue;
                            }

                            db.Add(new LoadMapRow
                            {
                                Entity = entity,
                                LegacyKey = row.LegacyKey!,
                                LegacyId = row.LegacyId!,
                                FullKey = row.FullKey,
                                NewId = target.NewId,
                                Hash = row.Hash,
                                State = "merged",
                                // It made no record, so the audit entry of the load does not count it.
                                Counted = true,
                            });
                        }

                        result.Merged++;
                        if (_survivors.GetValueOrDefault((entity, survivor)) is { } kept && Differs(row, kept))
                        {
                            _listed.Add(new LoadListed(entity, row.LegacyId!, "merge-difference"));
                        }
                    }

                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                }
            }
        }

        // Whether a field that both rows map holds something else in the merged row than in its survivor.
        private bool Differs(PreparedRow merged, PreparedRow survivor)
        {
            string? Target(PreparedRow row, string field) => row.References.Where(r => r.Field.Name == field)
                .Select(r => _into.GetValueOrDefault((r.Field.Target!.Entity, r.LegacyId), r.LegacyId)).FirstOrDefault();

            return merged.Values.Any(v => v.Value is not null && survivor.Values.ContainsKey(v.Key) && !JsonNode.DeepEquals(v.Value, survivor.Values[v.Key]))
                || merged.References.Any(r => Target(survivor, r.Field.Name) != Target(merged, r.Field.Name));
        }
    }
}
