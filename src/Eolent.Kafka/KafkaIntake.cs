using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Data;
using Eolent.Kernel.Events;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kafka;

internal enum IntakeOutcome
{
    Accepted,
    Repeated,
    Refused,
}

internal sealed record IntakeResult(IntakeOutcome Outcome, string? Reason = null);

// The rules of spec/kafka.md section 3 for one message: refused with a reason (never its content), a repeat, or stored as an entry of Kafka.Messages.Handle with its claim, in one commit.
internal sealed class KafkaIntake(KafkaOptions options, IServiceScopeFactory scopes, IModuleCatalog modules, TimeProvider time)
{
    public async Task<IntakeResult> AcceptAsync(KafkaTopicIn topic, byte[]? value, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(topic);
        if (value is null || value.Length == 0)
        {
            return Refused("it is empty");
        }

        if (value.Length > options.MaxMessageBytes)
        {
            return Refused("it is larger than the limit");
        }

        JsonObject message;
        try
        {
            if (JsonNode.Parse(value, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false }) is not JsonObject parsed)
            {
                return Refused("it is not a JSON object");
            }

            message = parsed;
        }
        catch (JsonException)
        {
            return Refused("it is not JSON");
        }

        var id = Text(message, "id");
        var source = Text(message, "source");
        var type = Text(message, "type");
        if (Text(message, "specversion") != "1.0" || id is null || source is null || type is null)
        {
            return Refused("it lacks specversion 1.0, id, source or type");
        }

        // What the application says about itself cannot be said from outside.
        // In any letter case, and as a URI reads it: with its percent-encoded characters decoded.
        if (Uri.UnescapeDataString(source).StartsWith("urn:eolent:", StringComparison.OrdinalIgnoreCase))
        {
            return Refused("its source is the application's own");
        }

        if (modules.Manifests.Any(m => m.Events.Any(e => e.Direction == EventDirection.Publishes && string.Equals(e.Name, type, StringComparison.Ordinal))))
        {
            return Refused("its type is one the application publishes");
        }

        if (message.TryGetPropertyValue("data", out var data) && data is not (null or JsonObject))
        {
            return Refused("its data is not a JSON object");
        }

        // A binary payload has no place in an event of the application; taking the message without it would lose it unseen.
        if (message.TryGetPropertyValue("data_base64", out var encoded) && encoded is not null)
        {
            return Refused("it carries data_base64");
        }

        var named = message.TryGetPropertyValue("tenantid", out var given) && given is not null;
        Guid? claimed = named && Guid.TryParse(Text(message, "tenantid"), out var parsedTenant) ? parsedTenant : null;
        if (named && claimed is null)
        {
            return Refused("its tenantid is not a tenant's id");
        }

        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            Guid tenant;
            if (topic.Trusted)
            {
                if (claimed is null)
                {
                    return Refused("it has no tenantid on a trusted topic");
                }

                var info = await scope.ServiceProvider.GetRequiredService<ITenantDirectory>().FindByIdAsync(claimed.Value, cancellationToken).ConfigureAwait(false);
                if (info is null || info.Status != TenantStatus.Active)
                {
                    return Refused("its tenant does not exist or is suspended");
                }

                tenant = claimed.Value;
            }
            else
            {
                tenant = topic.Tenant!.Value;
                if (claimed is not null && claimed != tenant)
                {
                    return Refused("it names another tenant than the topic's");
                }
            }

            message["tenantid"] = tenant.ToString("D", CultureInfo.InvariantCulture);
            using var ambientTenant = AmbientTenantContext.Use(tenant);
            using var ambientEvent = AmbientEventContext.Use(new EventContext(tenant, ActorType.System, null) { ActorExtensions = new Dictionary<string, string> { ["x-component"] = "kafka:" + topic.Name } });
            return await StoreAsync(scope.ServiceProvider, topic.Name, tenant, Hash(source, id), message.ToJsonString(), cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<IntakeResult> StoreAsync(IServiceProvider services, string topic, Guid tenant, string hash, string json, CancellationToken cancellationToken)
    {
        var context = services.GetRequiredService<EolentDbContext>();
        var now = time.GetUtcNow();
        var claim = await context.Set<KafkaClaimRow>().SingleOrDefaultAsync(c => c.TenantKey == tenant && c.Topic == topic && c.Hash == hash, cancellationToken).ConfigureAwait(false);
        if (claim is not null && claim.ReceivedAt > now - options.DeduplicationWindow)
        {
            return new IntakeResult(IntakeOutcome.Repeated);
        }

        if (claim is null)
        {
            context.Add(new KafkaClaimRow { TenantKey = tenant, Topic = topic, Hash = hash, ReceivedAt = now });
        }
        else
        {
            claim.ReceivedAt = now;
        }

        // A failed message of the same id that is older than the window makes way for the new one; a waiting one is left to run.
        if (await context.Set<KafkaMessageRow>().AnyAsync(m => m.TenantKey == tenant && m.Inbound && m.Topic == topic && m.MessageKey == hash && m.FailedAt == null, cancellationToken).ConfigureAwait(false))
        {
            return new IntakeResult(IntakeOutcome.Repeated);
        }

        // Only a failed one: a copy read at the same moment may have stored its entry since the look above, and that one must stay.
        await context.Set<KafkaMessageRow>().Where(m => m.TenantKey == tenant && m.Inbound && m.Topic == topic && m.MessageKey == hash && m.FailedAt != null).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        var row = new KafkaMessageRow { Id = services.GetRequiredService<IIdGenerator>().NewId(), TenantKey = tenant, Inbound = true, Topic = topic, MessageKey = hash, Json = json, CreatedAt = now };
        context.Add(row);
        services.GetRequiredService<IJobEntries>().Add(HandleJob.Name, row.Id.ToString("D", CultureInfo.InvariantCulture));
        try
        {
            await services.GetRequiredService<IUnitOfWork>().CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (UniqueViolationException)
        {
            return new IntakeResult(IntakeOutcome.Repeated);
        }

        return new IntakeResult(IntakeOutcome.Accepted);
    }

    private static IntakeResult Refused(string reason) => new(IntakeOutcome.Refused, reason);

    private static string? Text(JsonObject message, string name)
        => message.TryGetPropertyValue(name, out var node) && node is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0 ? text : null;

    // source and id together identify a message; the length keeps two pairs apart.
    private static string Hash(string source, string id)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{source.Length}:{source}{id}"))));
}

// The queued job Kafka.Messages.Handle: one entry hands one accepted message to the modules that subscribe to its type, in its tenant.
internal sealed class HandleJob(EolentDbContext context, IServiceProvider services, TimeProvider time) : IJob
{
    public const string Name = "Kafka.Messages.Handle";

    public Task RunAsync(JobContext job, CancellationToken cancellationToken)
        => StoredMessage.RunAsync(context, job, time, (row, token) => HandAsync(row, job, token), cancellationToken);

    private async Task HandAsync(KafkaMessageRow row, JobContext job, CancellationToken cancellationToken)
    {
        var envelope = Envelope(row);

        // Subscribers of a type by name only: a sink of every type (webhooks, this module) passes on what the application says, and a message from outside is not that.
        var subscribers = services.GetServices<IEventSubscriber>().Where(s => s.EventTypes.Contains(envelope.Type)).ToList();
        var deliveryScopes = services.GetServices<IEventDeliveryScope>().ToList();
        foreach (var subscriber in subscribers)
        {
            var entered = deliveryScopes.Select(s => s.Enter(envelope)).ToList();
            entered.Add(AmbientEventContext.Use(new EventContext(row.TenantKey, ActorType.System, null)
            {
                ActorExtensions = new Dictionary<string, string> { ["x-component"] = "kafka:" + row.Topic, ["x-jobRun"] = job.RunId.ToString() },
            }));
            try
            {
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

    // The envelope the subscribers get: the actor is the system, whatever the message says; an id that is no UUID becomes one derived from source and id, so a repeat has the same.
    internal static EventEnvelope Envelope(KafkaMessageRow row)
    {
        var message = JsonNode.Parse(row.Json)!.AsObject();
        string? Optional(string name) => message.TryGetPropertyValue(name, out var node) && node is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0 ? text : null;
        var id = Optional("id")!;
        var time = DateTimeOffset.TryParse(Optional("time"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var sent) ? sent : row.CreatedAt;
        var trace = Optional("traceparent") is { } parent && ActivityContext.TryParse(parent, Optional("tracestate"), out _)
            ? parent
            : $"00-{ActivityTraceId.CreateRandom()}-{ActivitySpanId.CreateRandom()}-00";
        using var data = JsonDocument.Parse(message["data"]?.ToJsonString() ?? "{}");
        return new EventEnvelope
        {
            Id = Guid.TryParse(id, out var uuid) ? uuid : new Guid(Convert.FromHexString(row.MessageKey).AsSpan(0, 16)),
            Source = Optional("source")!,
            Type = Optional("type")!,
            Time = time,
            Subject = Optional("subject"),
            DataSchema = Optional("dataschema"),
            Data = data.RootElement.Clone(),
            TenantId = row.TenantKey,
            TraceParent = trace,
            TraceState = Optional("tracestate"),
            ActorType = ActorType.System,
        };
    }
}
