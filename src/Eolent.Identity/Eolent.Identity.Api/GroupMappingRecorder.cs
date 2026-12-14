using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Eolent.Identity.Application;
using Eolent.Identity.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Eolent.Identity.Api;

/// <summary>
/// Records what tokens carried and what the external source answered, for the report of the mapping (hub <c>spec/permissions.md</c> section 2, Checking the mapping). A request only puts a small update
/// into a bounded queue: a background service writes the updates, so the report adds no latency to the token path. At most one update per name is queued every five minutes per instance, so a count is a
/// lower bound; the memory of recent names holds at most 1000 names and forgets the oldest first. A full queue drops the update. The rows nobody touched for 90 days are dropped once an hour.
/// </summary>
public sealed partial class GroupMappingRecorder : BackgroundService, IGroupMappingRecorder
{
    private const int QueueSize = 1000;
    private const int MaxRemembered = 1000;
    private const int MaxGroupsPerToken = 200;
    private const int Attempts = 3;
    private static readonly TimeSpan Throttle = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan PruneEvery = TimeSpan.FromHours(1);

    private readonly IServiceScopeFactory _scopes;
    private readonly TimeProvider _time;
    private readonly ILogger<GroupMappingRecorder> _log;
    private readonly Channel<SightingUpdate> _queue = Channel.CreateBounded<SightingUpdate>(new BoundedChannelOptions(QueueSize) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
    private readonly SemaphoreSlim _writing = new(1, 1);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _recent = new(StringComparer.Ordinal);

    /// <summary>Creates the recorder.</summary>
    public GroupMappingRecorder(IServiceScopeFactory scopes, TimeProvider time, ILogger<GroupMappingRecorder> log)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(log);
        _scopes = scopes;
        _time = time;
        _log = log;
    }

    /// <inheritdoc />
    public void RecordToken(IReadOnlyList<string>? groups)
    {
        if (groups is null)
        {
            Offer(GroupSightingKinds.NoClaim, string.Empty, seen: true);
            return;
        }

        foreach (var name in groups.Where(static g => !string.IsNullOrEmpty(g)).Distinct(StringComparer.Ordinal).Take(MaxGroupsPerToken))
        {
            Offer(GroupSightingKinds.Group, name.Length > GroupSighting.MaxNameLength ? name[..GroupSighting.MaxNameLength] : name, seen: true);
        }
    }

    /// <inheritdoc />
    public void RecordExternal(string scope, ExternalCheck check, bool allowed)
    {
        ArgumentNullException.ThrowIfNull(check);
        Offer(GroupSightingKinds.External, GroupMappingReportService.ExternalKey(scope, check.Resource, check.Verb), allowed);
    }

    // Queues one update unless the same one was queued in the last five minutes by this instance.
    private void Offer(string kind, string name, bool seen)
    {
        var now = _time.GetUtcNow();
        var key = string.Concat(kind, "\n", seen ? "1" : "0", "\n", name);
        if (_recent.TryGetValue(key, out var last) && now - last < Throttle)
        {
            return;
        }

        if (_recent.Count >= MaxRemembered)
        {
            foreach (var old in _recent.OrderBy(static p => p.Value).Take(MaxRemembered / 2).ToList())
            {
                _recent.TryRemove(old.Key, out _);
            }
        }

        _recent[key] = now;
        _queue.Writer.TryWrite(new SightingUpdate(kind, name, 1, seen));
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var nextPrune = DateTimeOffset.MinValue;
        try
        {
            await foreach (var first in _queue.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                var batch = new List<SightingUpdate> { first };
                while (batch.Count < 100 && _queue.Reader.TryRead(out var more))
                {
                    batch.Add(more);
                }

                await WriteAsync(batch, stoppingToken).ConfigureAwait(false);
                if (_time.GetUtcNow() >= nextPrune)
                {
                    nextPrune = _time.GetUtcNow() + PruneEvery;
                    await PruneAsync(stoppingToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The host is stopping: what is still queued is bookkeeping and is dropped.
        }
    }

    /// <summary>Writes whatever is queued now; for tests and for a clean stop.</summary>
    public async Task FlushAsync(CancellationToken cancellationToken)
    {
        var batch = new List<SightingUpdate>();
        while (_queue.Reader.TryRead(out var update))
        {
            batch.Add(update);
        }

        if (batch.Count > 0)
        {
            await WriteAsync(batch, cancellationToken).ConfigureAwait(false);
        }
    }

    // One batch in a new scope, repeated when a parallel instance wrote the same row first; bookkeeping never fails a request, so a failure is logged.
    // The writes of this instance go one at a time (the background loop and FlushAsync may both have a batch): two writers of one instance adding the same row at once are not "a parallel instance",
    // and the in-memory provider refuses the second with an ArgumentException instead of the DbUpdateException that a database raises, which dropped the batch.
    private async Task WriteAsync(List<SightingUpdate> batch, CancellationToken cancellationToken)
    {
        await _writing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await WriteBatchAsync(batch, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writing.Release();
        }
    }

    private async Task WriteBatchAsync(List<SightingUpdate> batch, CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= Attempts; attempt++)
        {
            try
            {
                await using var scope = _scopes.CreateAsyncScope();
                var store = scope.ServiceProvider.GetRequiredService<IGroupSightingStore>();
                var now = _time.GetUtcNow();
                await store.EnsureSinceAsync(now, cancellationToken).ConfigureAwait(false);
                if (await store.UpsertAsync(batch, now, cancellationToken).ConfigureAwait(false))
                {
                    return;
                }
            }
            catch (Exception failure) when (failure is not OperationCanceledException)
            {
                LogFailed(_log, batch.Count, failure);
                return;
            }

            // A parallel writer won the row; the next attempt reads what it wrote.
            await Task.Delay(TimeSpan.FromMilliseconds(50 * attempt), cancellationToken).ConfigureAwait(false);
        }

        LogFailed(_log, batch.Count, null);
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        _writing.Dispose();
        base.Dispose();
    }

    private async Task PruneAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IGroupSightingStore>().PruneAsync(_time.GetUtcNow() - TimeSpan.FromDays(GroupMappingReport.WindowDays), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            LogPruneFailed(_log, failure);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Count} updates for the report of the mapping were not recorded.")]
    private static partial void LogFailed(ILogger logger, int count, Exception? failure);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The old rows of the report of the mapping could not be dropped.")]
    private static partial void LogPruneFailed(ILogger logger, Exception failure);
}
