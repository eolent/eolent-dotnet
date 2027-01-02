using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Eolent.Kernel.Data;
using Eolent.Kernel.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Eolent.Kafka;

// Reads the topics in. A message's offset is recorded only after it was stored or refused, so nothing is lost when the database or the process stops; a repeat is caught by its claim.
internal sealed partial class KafkaConsumerService(KafkaOptions options, KafkaIntake intake, IServiceScopeFactory scopes, ILogger<KafkaConsumerService> logger) : BackgroundService
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);
    private static readonly Meter Meter = new("Eolent.Kafka");
    private static readonly Counter<long> Refusals = Meter.CreateCounter<long>("eolent.kafka.refused", description: "Messages refused by the rules of spec/kafka.md section 3.");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.TopicsIn.Count == 0)
        {
            return;
        }

        // The host's start never waits for a broker.
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ReadAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                LogStopped(exception);
                await Task.Delay(Wait, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    private async Task ReadAsync(CancellationToken stoppingToken)
    {
        var password = await KafkaConnection.PasswordAsync(scopes, options, stoppingToken).ConfigureAwait(false);
        var config = KafkaConnection.Apply(new ConsumerConfig(), options, password);
        config.GroupId = options.ConsumerGroup;
        config.EnableAutoCommit = false;
        config.AutoOffsetReset = AutoOffsetReset.Earliest;
        config.AllowAutoCreateTopics = false;
        using var consumer = new ConsumerBuilder<Ignore, byte[]>(config).Build();
        consumer.Subscribe(options.TopicsIn.Select(static t => t.Name));
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                ConsumeResult<Ignore, byte[]>? result;
                try
                {
                    result = await Task.Run(() => consumer.Consume(TimeSpan.FromMilliseconds(500)), stoppingToken).ConfigureAwait(false);
                }
                catch (ConsumeException exception) when (!exception.Error.IsFatal)
                {
                    // A topic that does not exist yet, or a broker that went away: the client keeps trying.
                    LogRead(exception.Error.Reason);
                    await Task.Delay(Wait, stoppingToken).ConfigureAwait(false);
                    continue;
                }

                if (result?.Message is null)
                {
                    continue;
                }

                try
                {
                    var topic = options.TopicsIn.Single(t => string.Equals(t.Name, result.Topic, StringComparison.Ordinal));
                    var outcome = await intake.AcceptAsync(topic, result.Message.Value, stoppingToken).ConfigureAwait(false);
                    if (outcome.Outcome == IntakeOutcome.Refused)
                    {
                        LogRefused(result.Topic, result.Partition.Value, result.Offset.Value, outcome.Reason!);
                        Refusals.Add(1, new KeyValuePair<string, object?>("topic", result.Topic));
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    // Not stored: the same message is read again.
                    LogNotStored(exception, result.Topic, result.Partition.Value, result.Offset.Value);
                    await Task.Delay(Wait, stoppingToken).ConfigureAwait(false);
                    consumer.Seek(result.TopicPartitionOffset);
                    continue;
                }

                consumer.Commit(result);
            }
        }
        finally
        {
            consumer.Close();
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Kafka message refused at {Topic}[{Partition}] offset {Offset}: {Reason}")]
    private partial void LogRefused(string topic, int partition, long offset, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Kafka message at {Topic}[{Partition}] offset {Offset} could not be stored and is read again")]
    private partial void LogNotStored(Exception exception, string topic, int partition, long offset);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Kafka could not be read: {Reason}")]
    private partial void LogRead(string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Reading Kafka stopped and starts again")]
    private partial void LogStopped(Exception exception);
}

// Removes claims older than the window, and failed messages older than ended runs are kept (their entry is gone then). A waiting message is never removed.
internal sealed class KafkaPruner(EolentDbContext context, KafkaOptions options, JobsOptions jobs, TimeProvider time)
{
    public async Task PruneAsync(CancellationToken cancellationToken)
    {
        var claims = time.GetUtcNow() - options.DeduplicationWindow;
        await context.Set<KafkaClaimRow>().Where(c => c.ReceivedAt < claims).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        var failed = time.GetUtcNow() - jobs.RunRetention;
        await context.Set<KafkaMessageRow>().Where(m => m.FailedAt < failed).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
    }
}

internal sealed partial class KafkaPruneService(IServiceScopeFactory scopes, ILogger<KafkaPruneService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                var scope = scopes.CreateAsyncScope();
                await using (scope.ConfigureAwait(false))
                {
                    await scope.ServiceProvider.GetRequiredService<KafkaPruner>().PruneAsync(stoppingToken).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                LogFailed(exception);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The old rows of the Kafka module could not be removed")]
    private partial void LogFailed(Exception exception);
}
