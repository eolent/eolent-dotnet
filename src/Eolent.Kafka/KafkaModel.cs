using System;
using Eolent.Kernel.Data;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Kafka;

// An event on its way out, or an accepted message on its way to its handlers, until that is done. The key of the job entry is the row's id. The job runs in the tenant of its entry and every query names
// the tenant itself; the row is not ITenantScoped because the pruning reads across tenants.
internal sealed class KafkaMessageRow
{
    public Guid Id { get; set; }

    public Guid TenantKey { get; set; }

    public bool Inbound { get; set; }

    // The topic of an inbound message; empty for an event on its way out.
    public string Topic { get; set; } = string.Empty;

    // The event's id (out), or the claim's hash (in): with the tenant, direction and topic, one row per message.
    public string MessageKey { get; set; } = string.Empty;

    public string Json { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; }

    // When the last attempt of the last run of the entry failed; such a row lives as long as ended runs do.
    public DateTimeOffset? FailedAt { get; set; }
}

// That a source and id were read from a topic for a tenant (spec/kafka.md section 3, "Once"). It outlives the message, for the configured window.
internal sealed class KafkaClaimRow
{
    public Guid TenantKey { get; set; }

    public string Topic { get; set; } = string.Empty;

    public string Hash { get; set; } = string.Empty;

    public DateTimeOffset ReceivedAt { get; set; }
}

/// <summary>The tables of the Kafka module: <c>eolent_kafka_messages</c> and <c>eolent_kafka_claims</c>. The application's context applies it and the application's migrations create the tables.</summary>
public sealed class KafkaModel : IModuleModel
{
    /// <inheritdoc />
    public void Configure(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.Entity<KafkaMessageRow>(entity =>
        {
            entity.ToTable("eolent_kafka_messages");
            entity.HasKey(static m => m.Id);
            entity.Property(static m => m.Topic).HasMaxLength(249).IsRequired();
            entity.Property(static m => m.MessageKey).HasMaxLength(64).IsRequired();
            entity.Property(static m => m.Json).IsRequired();
            entity.HasIndex(static m => new { m.TenantKey, m.Inbound, m.Topic, m.MessageKey }).IsUnique().HasDatabaseName("ux_eolent_kafka_messages_message");
            entity.HasIndex(static m => m.FailedAt).HasDatabaseName("ix_eolent_kafka_messages_failed");
        });
        modelBuilder.Entity<KafkaClaimRow>(entity =>
        {
            entity.ToTable("eolent_kafka_claims");
            entity.HasKey(static c => new { c.TenantKey, c.Topic, c.Hash });
            entity.Property(static c => c.Topic).HasMaxLength(249).IsRequired();
            entity.Property(static c => c.Hash).HasMaxLength(64).IsRequired();
            entity.HasIndex(static c => c.ReceivedAt).HasDatabaseName("ix_eolent_kafka_claims_received");
        });
    }
}
