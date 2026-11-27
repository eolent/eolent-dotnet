using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Eolent.Kernel.Outbox;

/// <summary>
/// Deletes delivered outbox messages that are older than <see cref="OutboxOptions.RetainDelivered"/>, in batches, so the table does not grow for ever. It never deletes a message that is waiting, failed or dead:
/// a dead message is the operator's alert and stays until somebody deals with it.
/// </summary>
public sealed partial class OutboxPruner
{
    private readonly IServiceScopeFactory _scopes;
    private readonly OutboxOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<OutboxPruner> _logger;

    /// <summary>Creates the pruner.</summary>
    public OutboxPruner(IServiceScopeFactory scopes, OutboxOptions options, TimeProvider time, ILogger<OutboxPruner> logger)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _scopes = scopes;
        _options = options;
        _time = time;
        _logger = logger;
    }

    /// <summary>Whether pruning is on: a retention of zero or less keeps every delivered message.</summary>
    public bool Enabled => _options.RetainDelivered > TimeSpan.Zero;

    [LoggerMessage(Level = LogLevel.Information, Message = "Pruned {Count} delivered outbox messages that were delivered more than {Retain} ago")]
    private partial void LogPruned(int count, TimeSpan retain);

    /// <summary>Deletes every delivered message past the retention, batch after batch. A fresh scope serves each batch, because the store wraps a scoped context.</summary>
    /// <returns>How many messages were deleted.</returns>
    public async Task<int> PruneAsync(CancellationToken cancellationToken)
    {
        if (!Enabled)
        {
            return 0;
        }

        var before = _time.GetUtcNow() - _options.RetainDelivered;
        var total = 0;
        try
        {
            int deleted;
            do
            {
                var round = _scopes.CreateAsyncScope();
                await using (round.ConfigureAwait(false))
                {
                    var store = round.ServiceProvider.GetRequiredService<IOutboxStore>();
                    deleted = await store.PruneDeliveredAsync(before, _options.PruneBatchSize, cancellationToken).ConfigureAwait(false);
                }

                total += deleted;
            }
            while (deleted >= _options.PruneBatchSize);
        }
        finally
        {
            // Written even when a later batch throws: the batches that were committed before it are deleted for good, and the log says so.
            if (total > 0)
            {
                LogPruned(total, _options.RetainDelivered);
            }
        }

        return total;
    }
}

/// <summary>Runs <see cref="OutboxPruner"/> in the background of the host: once at start, then every <see cref="OutboxOptions.PruneInterval"/>.</summary>
public sealed partial class OutboxPruneService : BackgroundService
{
    private readonly OutboxPruner _pruner;
    private readonly OutboxOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<OutboxPruneService> _logger;

    /// <summary>Creates the service.</summary>
    public OutboxPruneService(OutboxPruner pruner, OutboxOptions options, TimeProvider time, ILogger<OutboxPruneService> logger)
    {
        ArgumentNullException.ThrowIfNull(pruner);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _pruner = pruner;
        _options = options;
        _time = time;
        _logger = logger;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Pruning of delivered outbox messages is off (Outbox:RetainDelivered is zero or less)")]
    private partial void LogOff();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pruning of the outbox failed; the next round tries again")]
    private partial void LogFailed(Exception exception);

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_pruner.Enabled)
        {
            LogOff();
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _pruner.PruneAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The database may be down or not migrated yet; pruning is housekeeping, so the host keeps running.
                LogFailed(exception);
            }

            try
            {
                await Task.Delay(_options.PruneInterval, _time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
