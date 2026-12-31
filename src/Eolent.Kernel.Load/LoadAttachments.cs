using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Data;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Loading;
using Eolent.Kernel.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Load;

// The old files (spec/load.md section 11.2): added to the loaded records through the files module, with its rules.

internal sealed class MappingFiles
{
    public string Entity { get; init; } = string.Empty;

    public string Table { get; init; } = string.Empty;

    public string From { get; init; } = string.Empty;

    public IReadOnlyList<string> Record { get; init; } = [];

    public string Path { get; init; } = string.Empty;

    public string? Name { get; init; }

    public string Folder { get; init; } = string.Empty;
}

internal sealed class PlanFiles
{
    public required MappingFiles Mapping { get; init; }

    // The entry that loads the records.
    public required PlanEntry Entry { get; init; }

    public required LoadRead Read { get; init; }

    public required IReadOnlyDictionary<string, int> Columns { get; init; }

    public string Entity => Entry.Entity;

    public static IReadOnlyList<PlanFiles> Build(LoadMapping source, IReadOnlyList<MappingFiles> parts, IReadOnlyList<PlanEntry> entries, List<string> problems)
    {
        var built = new List<PlanFiles>();
        foreach (var part in parts)
        {
            var where = $"files of {part.Entity} from {part.From}";
            var count = problems.Count;
            var entry = entries.FirstOrDefault(e => e.Entity == part.Entity && e.Mapping.Name == part.Table);
            if (entry is null)
            {
                problems.Add($"{where}: no entry writes {part.Entity} with the name \"{part.Table}\"");
                continue;
            }

            if ((source.Source + ":" + part.From + ":").Length > LegacyIds.MaxPrefixLength)
            {
                problems.Add($"{where}: \"{source.Source}:{part.From}:\" is longer than {LegacyIds.MaxPrefixLength} characters");
            }

            var columns = new List<LoadColumn>();
            var at = new Dictionary<string, int>(StringComparer.Ordinal);
            bool Secret(string column) => LoadPlan.IsSecretName(column) || source.SecretColumns.Contains(part.From + "." + column, StringComparer.Ordinal);
            void Column(string name)
            {
                var column = name.StartsWith(part.From + ".", StringComparison.Ordinal) ? name[(part.From.Length + 1)..] : name;
                if (column.Contains('.', StringComparison.Ordinal))
                {
                    problems.Add($"{where}: the column \"{name}\" is of another table; the files are read from one");
                }
                else if (Secret(column))
                {
                    problems.Add($"{where}: the column \"{name}\" is secret and is never read");
                }

                var found = columns.IndexOf(new LoadColumn(null, column));
                if (found < 0)
                {
                    found = columns.Count;
                    columns.Add(new LoadColumn(null, column));
                }

                at[name] = found;
            }

            foreach (var name in part.Record)
            {
                Column(name);
            }

            // Read in the order of the record and the path: the table needs no key of its own.
            Column(part.Path);
            var keyLength = columns.Count;
            if (part.Name is { } named)
            {
                Column(named);
            }

            if (problems.Count == count)
            {
                built.Add(new PlanFiles { Mapping = part, Entry = entry, Columns = at, Read = new LoadRead { From = part.From, Columns = columns, KeyLength = keyLength, IsSecret = Secret } });
            }
        }

        return built;
    }

    private static string? NoFilesModule(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        try
        {
            return scope.ServiceProvider.GetService<ILoadFiles>() is null ? "the load program needs the files module" : null;
        }
        catch (InvalidOperationException exception)
        {
            // A part that the files module needs and the load program does not register; the message names types, no data.
            return exception.Message;
        }
    }

    // Why the files cannot be added by this load program, or null.
    public static IEnumerable<string> Missing(IServiceProvider services, IReadOnlyList<PlanFiles> parts, string? mappingFolder)
    {
        if (parts.Count == 0)
        {
            yield break;
        }

        if (NoFilesModule(services) is { } why)
        {
            yield return "the mapping has \"files\": " + why;
            yield break;
        }

        using var scope = services.CreateScope();
        var files = scope.ServiceProvider.GetRequiredService<ILoadFiles>();
        foreach (var part in parts)
        {
            if (!files.Takes(part.Entity))
            {
                yield return $"the records of {part.Entity} have no files: its module has to register AddRecordFiles";
            }

            if (!Directory.Exists(LoadFolder.Root(mappingFolder, part.Mapping.Folder)))
            {
                yield return $"there is no folder \"{part.Mapping.Folder}\" of the files of {part.Entity}";
            }
        }
    }
}

// Paths of the old files: nothing outside the folder of its part is read, whatever a row or a link says.
internal static class LoadFolder
{
    public static string Root(string? mappingFolder, string folder) => Path.GetFullPath(folder, Path.GetFullPath(mappingFolder ?? Directory.GetCurrentDirectory()));

    // The file of the path; null when it does not resolve inside the folder.
    public static string? Resolve(string root, string path)
    {
        string full;
        try
        {
            // An old system on Windows wrote its paths with backslashes.
            full = Path.GetFullPath(path.Replace('\\', '/'), root);
            var (real, inside) = (Real(full, 0), Real(root, 0));
            return real is not null && inside is not null && real.StartsWith(Path.TrimEndingDirectorySeparator(inside) + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? real : null;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // The path with every link in it followed; null for links that go round.
    private static string? Real(string full, int depth)
    {
        var current = Path.GetPathRoot(full)!;
        foreach (var segment in full[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (info.LinkTarget is null)
            {
                continue;
            }

            if (depth > 16 || info.ResolveLinkTarget(returnFinalTarget: true) is not { } target || Real(target.FullName, depth + 1) is not { } real)
            {
                return null;
            }

            current = real;
        }

        return current;
    }
}

public static partial class LoadRunner
{
    private sealed partial class Run
    {
        private readonly List<LoadFileResult> _files = [];

        private async Task AddFilesAsync(ILoadSnapshot snapshot, CancellationToken cancellationToken)
        {
            foreach (var part in plan.Files)
            {
                var result = new LoadFileResult { Entity = part.Entity, From = part.Mapping.From };
                _files.Add(result);
                var root = LoadFolder.Root(request.MappingFolder, part.Mapping.Folder);
                await foreach (var row in snapshot.ReadAsync(part.Read, cancellationToken).ConfigureAwait(false))
                {
                    result.Read++;
                    await AddFileAsync(part, result, root, row, cancellationToken).ConfigureAwait(false);
                }
            }

            await CountFilesAsync(cancellationToken).ConfigureAwait(false);
        }

        private async Task AddFileAsync(PlanFiles part, LoadFileResult result, string root, object?[] row, CancellationToken cancellationToken)
        {
            var entity = part.Entity;
            string[]? record;
            string? path;
            try
            {
                record = LoadValues.Key(part.Mapping.Record.Select(c => row[part.Columns[c]]));
                path = LoadValues.Key([row[part.Columns[part.Mapping.Path]]])?[0];
            }
            catch (LoadRowException rejection)
            {
                result.Rejected++;
                _rejected.Add(new LoadRejection(entity, null, rejection.Field, rejection.Code));
                LogRejected(logger, entity, rejection.Code, rejection.Field, null);
                return;
            }

            if (path is null)
            {
                result.NoFile++;
                return;
            }

            if (record is null)
            {
                result.NotLoaded++;
                return;
            }

            var recordId = LegacyIds.Of(request.Mapping.Source, part.Mapping.Table, record).LegacyId;
            var scope = services.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var db = scope.ServiceProvider.GetRequiredService<EolentDbContext>();
                var key = LegacyIds.Sha256(recordId);
                var map = (await MapAsync(db, entity, [key], cancellationToken).ConfigureAwait(false)).GetValueOrDefault(key);
                if (map is null)
                {
                    if (await db.Set<LoadTombstoneRow>().AnyAsync(t => t.Entity == entity && t.LegacyKey == key, cancellationToken).ConfigureAwait(false))
                    {
                        result.Erased++;
                    }
                    else
                    {
                        result.NotLoaded++;
                    }

                    return;
                }

                var records = await LoadRecords.ReadAsync(db, part.Entry.Writer.RecordType, [map.NewId], cancellationToken).ConfigureAwait(false);
                if (!records.TryGetValue(map.NewId, out var state) || state.Deleted)
                {
                    result.Deleted++;
                    return;
                }

                var file = LoadFolder.Resolve(root, path);
                if (file is null)
                {
                    Refuse();
                    return;
                }

                if (!File.Exists(file))
                {
                    result.Missing++;
                    _listed.Add(new LoadListed(entity, recordId, "missing-file"));
                    return;
                }

                // A file that cannot be opened or read, such as one another program holds, is refused like any other.
                FileStream content;
                string checksum;
                try
                {
                    content = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
                    try
                    {
                        checksum = Convert.ToHexStringLower(await SHA256.HashDataAsync(content, cancellationToken).ConfigureAwait(false));
                        content.Position = 0;
                    }
                    catch
                    {
                        await content.DisposeAsync().ConfigureAwait(false);
                        throw;
                    }
                }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
                {
                    Refuse();
                    return;
                }

                try
                {
                    await using (content.ConfigureAwait(false))
                    {
                        // The same path with the same content on the same record, also one that a person removed since.
                        var known = LegacyIds.Sha256(map.NewId.ToString("D") + "\n" + path + "\n" + checksum);
                        var carried = "file:" + entity;
                        if (await db.Set<LoadMapRow>().AnyAsync(r => r.Entity == carried && r.LegacyKey == known, cancellationToken).ConfigureAwait(false))
                        {
                            result.Unchanged++;
                            return;
                        }

                        var name = part.Mapping.Name is { } column && row[part.Columns[column]] is string given && given.Trim().Length > 0 ? given : Path.GetFileName(path.Replace('\\', '/'));
                        using (LoadScope.Enter())
                        {
                            // A batch of one: its commit is not repeated when its answer was lost.
                            var unit = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
                            await unit.ExecuteBatchAsync(
                                async (_, token) =>
                                {
                                    content.Position = 0;
                                    var added = await scope.ServiceProvider.GetRequiredService<ILoadFiles>().AddAsync(entity, map.NewId, name, content, token).ConfigureAwait(false);
                                    db.Set<LoadMapRow>().Add(new LoadMapRow { Entity = carried, LegacyKey = known, LegacyId = request.Mapping.Source + ":" + part.Mapping.From + ":" + known, NewId = map.NewId, State = "file" });
                                    await unit.CommitAsync(token).ConfigureAwait(false);
                                    return true;
                                },
                                static _ => true,
                                cancellationToken).ConfigureAwait(false);
                        }

                        result.Added++;
                    }
                }
                catch (EolentException refused) when (refused.Status is >= 400 and < 500)
                {
                    Refuse();
                }
                catch (UnauthorizedAccessException)
                {
                    Refuse();
                }
            }

            void Refuse()
            {
                result.Refused++;
                _listed.Add(new LoadListed(entity, recordId, "refused-file"));
            }
        }

        // The one entry of the files that loads added and no entry has counted: they have no entry of their own.
        private async Task CountFilesAsync(CancellationToken cancellationToken)
        {
            var carried = plan.Files.Select(static p => "file:" + p.Entity).Distinct(StringComparer.Ordinal).ToList();
            if (carried.Count == 0)
            {
                return;
            }

            var scope = services.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var db = scope.ServiceProvider.GetRequiredService<EolentDbContext>();
                var unit = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
                var audit = scope.ServiceProvider.GetService<IAuditTrail>();
                await unit.ExecuteBatchAsync(
                    async (_, token) =>
                    {
                        var count = await db.Set<LoadMapRow>().Where(r => carried.Contains(r.Entity) && !r.Counted).ExecuteUpdateAsync(set => set.SetProperty(r => r.Counted, true), token).ConfigureAwait(false);
                        if (count > 0 && audit is not null)
                        {
                            audit.RecordLoad("files", "StoredFile", count);
                            await unit.CommitAsync(token).ConfigureAwait(false);
                        }

                        return count;
                    },
                    static _ => true,
                    cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
