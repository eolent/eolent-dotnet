using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Data;
using Eolent.Kernel.Events;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Kafka;

// The Kafka sink of the outbox: each chosen event of a tenant becomes a stored message and an entry of Kafka.Messages.Send, saved together, so a slow or absent broker never holds up the outbox.
internal sealed class KafkaSubscriber(KafkaOptions options, EolentDbContext context, IJobEntries entries, IUnitOfWork unit, IIdGenerator ids, TimeProvider time) : IEventSubscriber
{
    public IReadOnlyCollection<string> EventTypes { get; } = options.Writes ? [OutboxSubscriptions.AllTypes] : [];

    public async Task HandleAsync(EventEnvelope envelope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        if (envelope.TenantId is not { } tenant || !options.Chooses(envelope.Type) || IsOfLoad(envelope))
        {
            return;
        }

        var key = envelope.Id.ToString("D", CultureInfo.InvariantCulture);
        if (await context.Set<KafkaMessageRow>().AnyAsync(m => m.TenantKey == tenant && !m.Inbound && m.MessageKey == key, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        var row = new KafkaMessageRow { Id = ids.NewId(), TenantKey = tenant, MessageKey = key, Json = envelope.ToJson(), CreatedAt = time.GetUtcNow() };
        context.Add(row);
        entries.Add(SendJob.Name, row.Id.ToString("D", CultureInfo.InvariantCulture));
        try
        {
            await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (UniqueViolationException)
        {
            // Another instance handled the same outbox message at the same time: its row and entry are the same.
            context.ChangeTracker.Clear();
        }
    }

    // The audit events of a load are not sent out (spec/load.md section 6): their actor names the load.
    private static bool IsOfLoad(EventEnvelope envelope)
        => envelope.Type.StartsWith("audit.", StringComparison.Ordinal)
            && envelope.Data.ValueKind == JsonValueKind.Object
            && envelope.Data.TryGetProperty("actor", out var actor)
            && actor.TryGetProperty("x-component", out var component)
            && component.ValueEquals("load");
}

// The queued job Kafka.Messages.Send: one entry writes one stored event and removes it. A repeat after an interrupted attempt writes it again, with the same event id.
internal sealed class SendJob(KafkaOptions options, EolentDbContext context, IKafkaSender sender, TimeProvider time) : IJob
{
    public const string Name = "Kafka.Messages.Send";

    public Task RunAsync(JobContext job, CancellationToken cancellationToken)
        => StoredMessage.RunAsync(context, job, time, SendAsync, cancellationToken);

    private async Task SendAsync(KafkaMessageRow row, CancellationToken cancellationToken)
    {
        if (!options.Writes)
        {
            throw new InvalidOperationException("No topic out is configured.");
        }

        var envelope = EventEnvelope.FromJson(row.Json);
        var tenant = row.TenantKey.ToString("D", CultureInfo.InvariantCulture);
        var key = envelope.Subject is { Length: > 0 } subject ? tenant + "/" + subject : tenant;
        await sender.SendAsync(options.TopicOut!, key, Encoding.UTF8.GetBytes(row.Json), cancellationToken).ConfigureAwait(false);
    }
}

// What both jobs do with the stored message of their entry: nothing when it is gone, remove it when the work succeeded, and note a last failure, so that it goes when its run does.
internal static class StoredMessage
{
    public static async Task RunAsync(EolentDbContext context, JobContext job, TimeProvider time, Func<KafkaMessageRow, CancellationToken, Task> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var id = Guid.Parse(job.Key ?? throw new InvalidOperationException($"{job.Job} is a queued job: it runs one entry, which has a key."));
        var tenant = job.TenantId ?? throw new InvalidOperationException($"{job.Job} runs in a tenant.");
        var row = await context.Set<KafkaMessageRow>().AsNoTracking().SingleOrDefaultAsync(m => m.Id == id && m.TenantKey == tenant, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return;
        }

        try
        {
            await work(row, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (job.IsLastAttempt)
        {
            var now = time.GetUtcNow();
            await context.Set<KafkaMessageRow>().Where(m => m.Id == id).ExecuteUpdateAsync(set => set.SetProperty(m => m.FailedAt, now), CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        await context.Set<KafkaMessageRow>().Where(m => m.Id == id).ExecuteDeleteAsync(CancellationToken.None).ConfigureAwait(false);
    }
}
