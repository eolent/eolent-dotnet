using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Events;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Eolent.Kernel.Outbox;

/// <summary>Wakes the background service when a unit of work has saved new messages, so delivery does not wait for the next poll.</summary>
public sealed class OutboxSignal : IDisposable
{
    private readonly SemaphoreSlim _semaphore = new(0, 1);

    /// <summary>Called after a commit that saved events.</summary>
    public void Notify()
    {
        try
        {
            _semaphore.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already signalled; one wake-up covers every message saved so far.
        }
    }

    /// <inheritdoc />
    public void Dispose() => _semaphore.Dispose();

    internal Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken) => _semaphore.WaitAsync(timeout, cancellationToken);
}

/// <summary>
/// Delivers committed outbox messages to the in-process <see cref="IEventSubscriber"/>s: at least once, with the same event
/// id on a redelivery, with exponential backoff and a limit after which a message is marked dead.
/// </summary>
public sealed partial class OutboxDispatcher
{
    private readonly IServiceScopeFactory _scopes;
    private readonly OutboxOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<OutboxDispatcher> _logger;

    /// <summary>Creates the dispatcher.</summary>
    public OutboxDispatcher(IServiceScopeFactory scopes, OutboxOptions options, TimeProvider time, ILogger<OutboxDispatcher> logger)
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

    /// <summary>
    /// Delivers one batch of due messages. The store is resolved from a new scope for the round, because the data layer
    /// registers it scoped (it wraps a DbContext); nothing scoped is kept between rounds.
    /// </summary>
    /// <returns>How many messages were handled (delivered or failed).</returns>
    public async Task<int> DispatchDueAsync(CancellationToken cancellationToken)
    {
        var round = _scopes.CreateAsyncScope();
        await using (round.ConfigureAwait(false))
        {
            var store = round.ServiceProvider.GetRequiredService<IOutboxStore>();
            var due = await store.GetDueAsync(_options.BatchSize, _time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
            foreach (var message in due)
            {
                await DeliverAsync(store, message, cancellationToken).ConfigureAwait(false);
            }

            return due.Count;
        }
    }

    // Doubles the base delay with every failure, capped at MaxRetryDelay. Computed in double so a large base delay cannot overflow.
    private TimeSpan BackoffDelay(int attempts)
    {
        var ticks = _options.BaseRetryDelay.Ticks * Math.Pow(2, Math.Min(attempts - 1, 30));
        return TimeSpan.FromTicks((long)Math.Min(_options.MaxRetryDelay.Ticks, ticks));
    }

    private static string Describe(Exception exception) => exception.GetType().Name + ": " + exception.Message;

    [LoggerMessage(Level = LogLevel.Warning, Message = "Delivery of event {EventId} ({EventType}) failed on attempt {Attempt}; marked dead: {Dead}")]
    private partial void LogDeliveryFailed(Exception exception, Guid eventId, string eventType, int attempt, bool dead);

    // The alert of spec/audit.md section 1.1 and spec/events.md section 5: an event that could not be delivered after every attempt stays in the outbox as dead and is never dropped.
    [LoggerMessage(Level = LogLevel.Error, Message = "Event {EventId} ({EventType}) could not be delivered after {Attempt} attempts and is kept as dead for an operator")]
    private partial void LogDead(Exception exception, Guid eventId, string eventType, int attempt);

    private async Task DeliverAsync(IOutboxStore store, OutboxMessage message, CancellationToken cancellationToken)
    {
        try
        {
            var envelope = EventEnvelope.FromJson(message.Json);
            var scope = _scopes.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var subscribers = scope.ServiceProvider.GetServices<IEventSubscriber>().Where(s => s.EventTypes.Contains(envelope.Type) || s.EventTypes.Contains(OutboxSubscriptions.AllTypes)).ToList();
                var deliveryScopes = scope.ServiceProvider.GetServices<IEventDeliveryScope>().ToList();
                foreach (var subscriber in subscribers)
                {
                    var entered = new List<IDisposable>();
                    try
                    {
                        foreach (var deliveryScope in deliveryScopes)
                        {
                            entered.Add(deliveryScope.Enter(envelope));
                        }

                        await subscriber.HandleAsync(envelope, cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        for (var index = entered.Count - 1; index >= 0; index--)
                        {
                            entered[index].Dispose();
                        }
                    }
                }
            }

            await store.MarkDeliveredAsync(message.Id, _time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            var attempts = message.Attempts + 1;
            var dead = attempts >= _options.MaxAttempts;
            var delay = BackoffDelay(attempts);
            if (dead)
            {
                LogDead(exception, message.Id, message.Type, attempts);
            }
            else
            {
                LogDeliveryFailed(exception, message.Id, message.Type, attempts, dead);
            }

            await store.MarkFailedAsync(message.Id, Describe(exception), _time.GetUtcNow() + delay, dead, cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>Runs <see cref="OutboxDispatcher"/> in the background of the host.</summary>
public sealed partial class OutboxDispatcherService : BackgroundService
{
    private readonly OutboxDispatcher _dispatcher;
    private readonly OutboxSignal _signal;
    private readonly OutboxOptions _options;
    private readonly ILogger<OutboxDispatcherService> _logger;

    /// <summary>Creates the service.</summary>
    public OutboxDispatcherService(OutboxDispatcher dispatcher, OutboxSignal signal, OutboxOptions options, ILogger<OutboxDispatcherService> logger)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(signal);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        _dispatcher = dispatcher;
        _signal = signal;
        _options = options;
        _logger = logger;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The outbox dispatcher could not read the outbox")]
    private partial void LogStoreFailed(Exception exception);

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            int handled;
            try
            {
                handled = await _dispatcher.DispatchDueAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The store itself failed (for example the database is down). Keep running; the next round retries.
                LogStoreFailed(exception);
                handled = 0;
            }

            if (handled == 0)
            {
                try
                {
                    await _signal.WaitAsync(_options.PollInterval, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }
}
