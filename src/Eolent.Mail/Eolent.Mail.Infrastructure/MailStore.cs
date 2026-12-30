using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Data;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Loading;
using Eolent.Kernel.Mail;
using Eolent.Kernel.Tenants;
using Eolent.Mail.Application;
using Eolent.Mail.Domain;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Mail.Infrastructure;

// A queued message. Tenant and host messages share the table under a tenant key (the nil UUID for the host) because the dispatcher reads them across tenants; so the row is not ITenantScoped and is
// internal. When a message ends, its addresses, subject and bodies are erased: what stays is the key, the status and the reason, so a key still blocks a repeat (spec/mail.md section 3).
internal sealed class MailMessageRow : IOutboundRow
{
    public Guid Id { get; set; }

    public Guid TenantKey { get; set; }

    public string Key { get; set; } = string.Empty;

    public string? RecipientsJson { get; set; }

    public string? Subject { get; set; }

    public string? Text { get; set; }

    public string? Html { get; set; }

    public string? ReplyTo { get; set; }

    public string? CcJson { get; set; }

    public string? BccJson { get; set; }

    public string? AttachmentsJson { get; set; }

    public MailStatus Status { get; set; }

    public int Attempts { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset NextAttemptAt { get; set; }

    public DateTimeOffset? HeldUntil { get; set; }

    public DateTimeOffset? EndedAt { get; set; }

    public string? LastReason { get; set; }

    public int RecipientCount { get; set; }
}

/// <summary>An attachment as it is held with a queued message, until the message ends.</summary>
internal sealed record StoredAttachment(string Name, string ContentType, string ContentBase64);

/// <summary>The table of the mail module: <c>eolent_mail_messages</c>, unique on tenant key and key.</summary>
public sealed class MailModel : IModuleModel
{
    /// <inheritdoc />
    public void Configure(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.Entity<MailMessageRow>(entity =>
        {
            entity.ToTable("eolent_mail_messages");
            entity.HasKey(static m => m.Id);
            entity.Property(static m => m.Key).HasMaxLength(MailLimits.MaxKeyLength).IsRequired();
            entity.Property(static m => m.Subject).HasMaxLength(MailLimits.MaxSubjectLength);
            entity.Property(static m => m.ReplyTo).HasMaxLength(254);
            entity.Property(static m => m.LastReason).HasMaxLength(40);
            entity.Property(static m => m.Status).HasConversion<string>().HasMaxLength(20);
            entity.Property(static m => m.Attempts).IsConcurrencyToken();
            entity.HasIndex(static m => new { m.TenantKey, m.Key }).IsUnique().HasDatabaseName("ux_eolent_mail_messages_key");
            entity.HasIndex(static m => new { m.Status, m.NextAttemptAt }).HasDatabaseName("ix_eolent_mail_messages_due");
            entity.HasIndex(static m => m.EndedAt).HasDatabaseName("ix_eolent_mail_messages_ended");
        });
    }
}

/// <summary>
/// The kernel's <see cref="IMailSender"/> once the mail module is installed: the message is added to the caller's unit of work, so it exists only if that commits (spec/mail.md section 3). A key
/// that is already queued for the tenant (or the host) in the retention period queues nothing.
/// </summary>
public sealed class EfMailSender(EolentDbContext context, ITenantContext tenants, IIdGenerator ids, TimeProvider time) : IMailSender
{
    /// <inheritdoc />
    public async Task<MailQueueResult> QueueAsync(MailMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        message.Validate();
        // A load sends nothing (spec/load.md section 6).
        if (LoadScope.IsActive)
        {
            return MailQueueResult.Queued;
        }

        var tenantKey = tenants.CurrentTenantId ?? Guid.Empty;
        var key = message.Key;
        var tracked = context.ChangeTracker.Entries<MailMessageRow>().Any(e => e.Entity.TenantKey == tenantKey && e.Entity.Key == key);
        if (tracked || await context.Set<MailMessageRow>().AsNoTracking().AnyAsync(m => m.TenantKey == tenantKey && m.Key == key, cancellationToken).ConfigureAwait(false))
        {
            return MailQueueResult.AlreadyQueued;
        }

        var now = time.GetUtcNow();
        context.Add(new MailMessageRow
        {
            Id = ids.NewId(),
            TenantKey = tenantKey,
            Key = key,
            RecipientsJson = JsonSerializer.Serialize(message.To),
            CcJson = message.Cc is { Count: > 0 } ? JsonSerializer.Serialize(message.Cc) : null,
            BccJson = message.Bcc is { Count: > 0 } ? JsonSerializer.Serialize(message.Bcc) : null,
            AttachmentsJson = message.Attachments is { Count: > 0 } ? JsonSerializer.Serialize(message.Attachments.Select(static a => new StoredAttachment(a.Name, a.ContentType, Convert.ToBase64String(a.Content)))) : null,
            RecipientCount = message.To.Count + (message.Cc?.Count ?? 0) + (message.Bcc?.Count ?? 0),
            Subject = message.Subject,
            Text = message.Text,
            Html = message.Html,
            ReplyTo = message.ReplyTo,
            Status = MailStatus.Pending,
            CreatedAt = now,
            NextAttemptAt = now,
        });
        return MailQueueResult.Queued;
    }
}

/// <summary>Removes messages that ended before a time.</summary>
public sealed class EfMailPruner(EolentDbContext context) : IMailPruner
{
    /// <inheritdoc />
    public async Task<int> PruneAsync(DateTimeOffset before, int batchSize, CancellationToken cancellationToken)
    {
        var ids = await context.Set<MailMessageRow>().AsNoTracking()
            .Where(m => (m.Status == MailStatus.Sent || m.Status == MailStatus.Failed) && m.EndedAt < before)
            .OrderBy(static m => m.EndedAt).Select(static m => m.Id).Take(batchSize).ToListAsync(cancellationToken).ConfigureAwait(false);
        return ids.Count == 0 ? 0 : await context.Set<MailMessageRow>().Where(m => ids.Contains(m.Id)).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
    }
}
