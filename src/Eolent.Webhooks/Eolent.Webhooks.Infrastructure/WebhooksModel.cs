using System;
using Eolent.Kernel.Data;
using Eolent.Kernel.Loading;
using Eolent.Webhooks.Domain;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Webhooks.Infrastructure;

// A delivery of one event to one subscription. Tenant and host deliveries share the table under a tenant key (the nil UUID for the host), because the dispatcher reads them across tenants; so the row is
// not ITenantScoped and is internal: only this assembly reads it, and the API's reads filter by the tenant key (spec/events.md section 9). The event is kept exactly as published.
internal sealed class WebhookDeliveryRow : IOutboundRow
{
    public Guid Id { get; set; }

    public Guid TenantKey { get; set; }

    public Guid SubscriptionId { get; set; }

    public Guid EventId { get; set; }

    public string EventType { get; set; } = string.Empty;

    public string EventJson { get; set; } = string.Empty;

    public WebhookDeliveryStatus Status { get; set; }

    public int Attempts { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset NextAttemptAt { get; set; }

    public DateTimeOffset? FirstAttemptAt { get; set; }

    public DateTimeOffset? LastAttemptAt { get; set; }

    public int? LastStatus { get; set; }

    public string? LastError { get; set; }

    // While an attempt is in flight: until when this instance holds it. A delivery whose hold has expired (the instance stopped) is taken over.
    public DateTimeOffset? HeldUntil { get; set; }
}

// The failure record of a subscription: since when all its attempts have failed (null after a success). Kept apart from the subscription so a delivery does not change the subscription's version.
internal sealed class WebhookHealthRow
{
    public Guid SubscriptionId { get; set; }

    public Guid TenantKey { get; set; }

    public DateTimeOffset? FailingSince { get; set; }

    public DateTimeOffset? LastSuccessAt { get; set; }
}

/// <summary>
/// The tables of the webhooks module: <c>eolent_webhook_subscriptions</c> (tenant-scoped), <c>eolent_host_webhook_subscriptions</c>, <c>eolent_webhook_deliveries</c> (unique on subscription and event)
/// and <c>eolent_webhook_health</c>. The application's context applies it and the application's migrations create the tables.
/// </summary>
public sealed class WebhooksModel : IModuleModel
{
    /// <inheritdoc />
    public void Configure(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.Entity<WebhookSubscription>(entity =>
        {
            entity.ToTable("eolent_webhook_subscriptions");
            entity.HasKey(static s => s.Id);
            entity.Property(static s => s.Url).HasMaxLength(2048).IsRequired();
            entity.Property(static s => s.EventTypes).HasMaxLength(10400).IsRequired();
            entity.Property(static s => s.Secret).IsRequired();
        });
        modelBuilder.Entity<HostWebhookSubscription>(entity =>
        {
            entity.ToTable("eolent_host_webhook_subscriptions");
            entity.HasKey(static s => s.Id);
            entity.Property(static s => s.Url).HasMaxLength(2048).IsRequired();
            entity.Property(static s => s.EventTypes).HasMaxLength(10400).IsRequired();
            entity.Property(static s => s.Secret).IsRequired();
        });
        modelBuilder.Entity<WebhookDeliveryRow>(entity =>
        {
            entity.ToTable("eolent_webhook_deliveries");
            entity.HasKey(static d => d.Id);
            entity.Property(static d => d.EventType).HasMaxLength(200).IsRequired();
            entity.Property(static d => d.EventJson).IsRequired();
            entity.Property(static d => d.LastError).HasMaxLength(1000);
            entity.Property(static d => d.Status).HasConversion<string>().HasMaxLength(20);
            entity.Property(static d => d.Attempts).IsConcurrencyToken();
            entity.HasIndex(static d => new { d.SubscriptionId, d.EventId }).IsUnique().HasDatabaseName("ux_eolent_webhook_deliveries_event");
            entity.HasIndex(static d => new { d.Status, d.NextAttemptAt }).HasDatabaseName("ix_eolent_webhook_deliveries_due");
            entity.HasIndex(static d => new { d.TenantKey, d.CreatedAt, d.Id }).HasDatabaseName("ix_eolent_webhook_deliveries_list");
        });
        modelBuilder.Entity<WebhookHealthRow>(entity =>
        {
            entity.ToTable("eolent_webhook_health");
            entity.HasKey(static h => h.SubscriptionId);
        });
    }
}
