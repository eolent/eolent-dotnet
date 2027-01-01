using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kafka;
using Eolent.Kernel.Events;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Testing;
using Eolent.Widgets.Domain;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Samples.Minimal;

/// <summary>
/// The Kafka module of the conformance fixtures (categories "Kafka out" and "Kafka in", spec/kafka.md), added when <c>EOLENT_SAMPLE_KAFKA</c> names a broker: the widgets events go to
/// <c>eolent.out</c>, <c>eolent.in</c> is trusted, <c>eolent.in.a</c> is tenant A's, and a message of the conformance type creates a widget named by its <c>data.marker</c>. Sample only.
/// </summary>
internal static class KafkaConformance
{
    public static KafkaOptions Options(string brokers)
    {
        // No TLS: a broker of the developer's machine or of the CI run. The module refuses this outside Development.
        var options = new KafkaOptions { Brokers = brokers, SecurityProtocol = "Plaintext", TopicOut = "eolent.out", ConsumerGroup = "eolent-sample" };
        options.EventTypes.Add("widgets.*");
        options.TopicsIn.Add(new KafkaTopicIn { Name = "eolent.in", Trusted = true });
        options.TopicsIn.Add(new KafkaTopicIn { Name = "eolent.in.a", Tenant = ConformanceFixture.TenantA });
        return options;
    }

    /// <summary>The application's handler of a message from outside: a subscriber like any other, which saves its own change and, delivery being at least once, detects its repeat.</summary>
    internal sealed class MarkerWidgetHandler(SampleContext context, IIdGenerator ids, TimeProvider time) : IEventSubscriber
    {
        public IReadOnlyCollection<string> EventTypes { get; } = ["conformance.kafka.received"];

        public async Task HandleAsync(EventEnvelope envelope, CancellationToken cancellationToken)
        {
            if (!envelope.Data.TryGetProperty("marker", out var marker) || marker.ValueKind != JsonValueKind.String || marker.GetString() is not { Length: > 0 and <= 100 } name
                || await context.Widgets.AnyAsync(w => w.Name == name, cancellationToken))
            {
                return;
            }

            var now = time.GetUtcNow();
            context.Widgets.Add(new Widget { Id = ids.NewId(), Name = name, CreatedAt = now, UpdatedAt = now });
            await context.SaveChangesAsync(cancellationToken);
        }
    }
}
