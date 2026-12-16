using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Files.Application;
using Eolent.Kernel.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Eolent.Files.Infrastructure;

/// <summary>
/// Removes content that nobody can reach any more (spec/files.md section 4): that of a removed file, <see cref="FilesOptions.KeepRemoved"/> after the recorded time of its removal, and that of an upload that
/// failed, the same time after it was stored. Several hosts may run it at once.
/// </summary>
public sealed partial class FileCleanup(IServiceScopeFactory scopes, IFileStore store, FilesOptions options, TimeProvider time, ILogger<FileCleanup> logger)
{
    private const int Batch = 500;

    /// <summary>Runs one round and returns how many pieces of content were removed.</summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        var before = time.GetUtcNow() - options.KeepRemoved;
        var removed = await RemovedFilesAsync(before, cancellationToken).ConfigureAwait(false) + await FailedUploadsAsync(before, cancellationToken).ConfigureAwait(false);
        if (removed > 0)
        {
            LogRemoved(removed);
        }

        return removed;
    }

    private async Task<int> RemovedFilesAsync(DateTimeOffset before, CancellationToken cancellationToken)
    {
        var removed = 0;
        var failed = 0;
        while (true)
        {
            var scope = scopes.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var contents = scope.ServiceProvider.GetRequiredService<EolentDbContext>().Set<FileContentRow>();

                // Content that could not be removed keeps its row and its place at the front of the order, so it is stepped over and the rest still goes.
                var keys = await contents.AsNoTracking().Where(c => c.RemovedAt != null && c.RemovedAt < before).OrderBy(static c => c.RemovedAt).ThenBy(static c => c.StorageKey)
                    .Skip(failed).Take(Batch).Select(static c => c.StorageKey).ToListAsync(cancellationToken).ConfigureAwait(false);
                if (keys.Count == 0)
                {
                    return removed;
                }

                var gone = new List<string>(keys.Count);
                foreach (var key in keys)
                {
                    if (await DeleteAsync(key, cancellationToken).ConfigureAwait(false))
                    {
                        gone.Add(key);
                    }
                }

                // The row goes after the content, so a stop in between repeats the removal, which is harmless.
                await contents.Where(c => gone.Contains(c.StorageKey)).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
                removed += gone.Count;
                failed += keys.Count - gone.Count;
            }
        }
    }

    private async Task<int> FailedUploadsAsync(DateTimeOffset before, CancellationToken cancellationToken)
    {
        if (!await KnowsAnyContentAsync(cancellationToken).ConfigureAwait(false))
        {
            // A store with content and a database that knows none of it: more likely the wrong or a not yet restored database than failed uploads alone. Removing would empty the store.
            await foreach (var content in store.ListAsync(cancellationToken).ConfigureAwait(false))
            {
                if (content.StoredAt < before)
                {
                    LogUnknownStore();
                    break;
                }
            }

            return 0;
        }

        var removed = 0;
        var old = new List<string>(Batch);
        await foreach (var content in store.ListAsync(cancellationToken).ConfigureAwait(false))
        {
            if (content.StoredAt >= before)
            {
                continue;
            }

            old.Add(content.Key);
            if (old.Count == Batch)
            {
                removed += await WithoutRowAsync(old, cancellationToken).ConfigureAwait(false);
                old.Clear();
            }
        }

        return removed + await WithoutRowAsync(old, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> KnowsAnyContentAsync(CancellationToken cancellationToken)
    {
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            return await scope.ServiceProvider.GetRequiredService<EolentDbContext>().Set<FileContentRow>().AnyAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<int> WithoutRowAsync(List<string> keys, CancellationToken cancellationToken)
    {
        if (keys.Count == 0)
        {
            return 0;
        }

        HashSet<string> known;
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            known = await scope.ServiceProvider.GetRequiredService<EolentDbContext>().Set<FileContentRow>().AsNoTracking().Where(c => keys.Contains(c.StorageKey)).Select(static c => c.StorageKey)
                .ToHashSetAsync(cancellationToken).ConfigureAwait(false);
        }

        var removed = 0;
        foreach (var key in keys.Where(k => !known.Contains(k)))
        {
            removed += await DeleteAsync(key, cancellationToken).ConfigureAwait(false) ? 1 : 0;
        }

        return removed;
    }

    private async Task<bool> DeleteAsync(string key, CancellationToken cancellationToken)
    {
        try
        {
            await store.DeleteAsync(key, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (FileStoreException exception)
        {
            LogNotRemoved(exception);
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Removed {Count} pieces of content of files that were removed or never added")]
    private partial void LogRemoved(int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Content could not be removed from the store; the next round tries again")]
    private partial void LogNotRemoved(Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The store of the files holds content and the database knows none of it, so nothing was cleaned up: check that this application uses the right database and the right Eolent:Files:Folder")]
    private partial void LogUnknownStore();
}

/// <summary>Runs <see cref="FileCleanup"/> at start and then every <see cref="FilesOptions.CleanupInterval"/>.</summary>
public sealed partial class FileCleanupService(FileCleanup cleanup, FilesOptions options, TimeProvider time, ILogger<FileCleanupService> logger) : BackgroundService
{
    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await cleanup.RunAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                // The database may be down or not migrated yet; cleaning is housekeeping, so the host keeps running.
                LogFailed(exception);
            }

            try
            {
                await Task.Delay(options.CleanupInterval, time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The cleanup of the files failed; the next round tries again")]
    private partial void LogFailed(Exception exception);
}
