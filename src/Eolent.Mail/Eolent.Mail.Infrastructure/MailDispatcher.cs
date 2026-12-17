using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Data;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Events;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Eolent.Mail.Application;
using Eolent.Mail.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Eolent.Mail.Infrastructure;

/// <summary>
/// Works through due messages: claims each with a conditional update (so two instances never send the same attempt at once), sends it through the transport, and records the outcome. A temporary
/// failure waits with a doubling backoff; a permanent one, or the last attempt, ends the message as failed. When a message ends its addresses, subject and bodies are erased, and the event
/// <c>mail.message.sent</c> or <c>mail.message.failed</c> (<c>mail.host-message.*</c> for the host) is published with the id, the key, the recipient count and the reason, never an address.
/// </summary>
public sealed partial class MailDispatcher(IServiceScopeFactory scopes, MailOptions options, TimeProvider time, ILogger<MailDispatcher> logger)
{
    /// <summary>One round: the messages due now, sent with at most <see cref="MailOptions.MaxConcurrentSends"/> at once. Returns how many were attempted.</summary>
    public async Task<int> RunOnceAsync(CancellationToken cancellationToken)
    {
        var claimed = new List<MailMessageRow>();
        await using (var scope = scopes.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<EolentDbContext>();
            var now = time.GetUtcNow();
            var due = await context.Set<MailMessageRow>().AsNoTracking()
                .Where(m => (m.Status == MailStatus.Pending && m.NextAttemptAt <= now) || (m.Status == MailStatus.Sending && m.HeldUntil <= now))
                .OrderBy(static m => m.NextAttemptAt).ThenBy(static m => m.Id).Take(options.MaxConcurrentSends * 4).ToListAsync(cancellationToken).ConfigureAwait(false);
            var hold = now + (options.SendTimeout * 2);
            foreach (var message in due)
            {
                var taken = await context.Set<MailMessageRow>()
                    .Where(m => m.Id == message.Id && m.Status == message.Status && m.Attempts == message.Attempts)
                    .ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, MailStatus.Sending).SetProperty(m => m.HeldUntil, hold), cancellationToken).ConfigureAwait(false);
                if (taken == 1)
                {
                    message.Status = MailStatus.Sending;
                    claimed.Add(message);
                }
            }
        }

        using var gate = new SemaphoreSlim(options.MaxConcurrentSends);
        await Task.WhenAll(claimed.Select(async m =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await AttemptAsync(m, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        })).ConfigureAwait(false);
        return claimed.Count;
    }

    private async Task AttemptAsync(MailMessageRow message, CancellationToken cancellationToken)
    {
        var tenant = message.TenantKey == Guid.Empty ? (Guid?)null : message.TenantKey;

        // Step 1: send. Whatever goes wrong here, the message was not accepted by the relay, so it is a temporary failure and the one rule below decides what happens next.
        MailSendResult result;
        try
        {
            result = await SendAsync(message, tenant, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // The type only: an exception's text may hold an address.
            LogAttemptFailed(exception.GetType().Name, message.Id);
            result = MailSendResult.Temporary(MailFailure.RelayUnavailable);
        }

        // Step 2: record the outcome with one rule for every path: an accepted message is recorded as sent and never rescheduled; a permanent failure, or the last attempt, ends it as failed;
        // anything else waits for the next attempt. A failure of the database here leaves the message held: it is taken over when the hold expires (the same Message-Id lets the relay see a repeat).
        var attempts = message.Attempts + 1;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;
            if (result.Sent)
            {
                await EndAsync(services, message, tenant, MailStatus.Sent, null, cancellationToken).ConfigureAwait(false);
            }
            else if (result.Permanent || attempts >= options.MaxAttempts)
            {
                await EndAsync(services, message, tenant, MailStatus.Failed, result.Reason ?? MailFailure.RelayUnavailable, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await RetryLaterAsync(services.GetRequiredService<EolentDbContext>(), message, result.Reason ?? MailFailure.RelayUnavailable, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogAttemptFailed(exception.GetType().Name, message.Id);
        }
    }

    private async Task<MailSendResult> SendAsync(MailMessageRow message, Guid? tenant, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        using var ambient = AmbientTenantContext.Use(tenant);
        var resolved = await services.GetRequiredService<MailSettingsResolver>().ResolveAsync(tenant, cancellationToken).ConfigureAwait(false);
        if (resolved.Mail is not { } settings)
        {
            return MailSendResult.Permanently(resolved.Failure ?? MailFailure.NotConfigured);
        }

        var to = JsonSerializer.Deserialize<List<string>>(message.RecipientsJson ?? "[]") ?? [];
        var cc = JsonSerializer.Deserialize<List<string>>(message.CcJson ?? "[]") ?? [];
        var bcc = JsonSerializer.Deserialize<List<string>>(message.BccJson ?? "[]") ?? [];
        var attachments = (JsonSerializer.Deserialize<List<StoredAttachment>>(message.AttachmentsJson ?? "[]") ?? [])
            .Select(static a => new Eolent.Kernel.Mail.MailAttachment(a.Name, a.ContentType, Convert.FromBase64String(a.ContentBase64))).ToList();
        var mail = new OutgoingMail(MessageIds.For(message.TenantKey, message.Key, settings.FromAddress), settings.FromAddress, settings.FromName, to, message.Subject ?? string.Empty, message.Text ?? string.Empty, message.Html, message.ReplyTo, cc, bcc, attachments);
        return await services.GetRequiredService<IMailTransport>().SendAsync(mail, settings.Smtp, cancellationToken).ConfigureAwait(false);
    }

    private async Task RetryLaterAsync(EolentDbContext context, MailMessageRow message, string reason, CancellationToken cancellationToken)
    {
        var wait = TimeSpan.FromTicks(Math.Min(options.MaxRetryDelay.Ticks, options.RetryDelay.Ticks * (long)Math.Pow(2, Math.Min(message.Attempts, 20))));
        var next = time.GetUtcNow() + wait;
        await context.Set<MailMessageRow>()
            .Where(m => m.Id == message.Id && m.Status == MailStatus.Sending && m.Attempts == message.Attempts)
            .ExecuteUpdateAsync(
                s => s.SetProperty(m => m.Status, MailStatus.Pending).SetProperty(m => m.Attempts, message.Attempts + 1).SetProperty(m => m.LastReason, reason).SetProperty(m => m.NextAttemptAt, next).SetProperty(m => m.HeldUntil, (DateTimeOffset?)null),
                cancellationToken).ConfigureAwait(false);
    }

    private async Task EndAsync(IServiceProvider services, MailMessageRow message, Guid? tenant, MailStatus status, string? reason, CancellationToken cancellationToken)
    {
        using var ambientTenant = AmbientTenantContext.Use(tenant);
        using var actor = AmbientEventContext.Use(new EventContext(tenant, ActorType.System, null)
        {
            ActorExtensions = new Dictionary<string, string> { ["x-component"] = "mail.dispatcher" },
        });
        var context = services.GetRequiredService<EolentDbContext>();
        var row = await context.Set<MailMessageRow>().FirstOrDefaultAsync(m => m.Id == message.Id && m.Status == MailStatus.Sending && m.Attempts == message.Attempts, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return;
        }

        var ended = time.GetUtcNow();
        row.Status = status;
        row.Attempts = message.Attempts + 1;
        row.LastReason = reason;
        row.EndedAt = ended;
        row.HeldUntil = null;
        row.RecipientsJson = null;
        row.Subject = null;
        row.Text = null;
        row.Html = null;
        row.ReplyTo = null;
        row.CcJson = null;
        row.BccJson = null;
        row.AttachmentsJson = null;
        var type = (tenant is null ? "mail.host-message." : "mail.message.") + (status == MailStatus.Sent ? "sent" : "failed");
        services.GetRequiredService<IOutbox>().Publish(
            type,
            status == MailStatus.Sent
                ? new { messageId = row.Id, key = row.Key, recipientCount = row.RecipientCount }
                : (object)new { messageId = row.Id, key = row.Key, recipientCount = row.RecipientCount, reason },
            row.Id.ToString());
        try
        {
            await services.GetRequiredService<IUnitOfWork>().CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ConcurrencyConflictException)
        {
            // Another instance took the message over after the hold expired and recorded its own outcome.
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "An attempt to send mail message {MessageId} could not be recorded ({ExceptionType}); a later round takes it over")]
    private partial void LogAttemptFailed(string exceptionType, Guid messageId);
}

/// <summary>Runs <see cref="MailDispatcher"/> in the background, a round every <see cref="MailOptions.PollInterval"/>.</summary>
public sealed partial class MailDispatcherService(MailDispatcher dispatcher, MailOptions options, TimeProvider time, ILogger<MailDispatcherService> logger) : BackgroundService
{
    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await dispatcher.RunOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                LogRoundFailed(exception.GetType().Name);
            }

            try
            {
                await Task.Delay(options.PollInterval, time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "A round of the mail dispatcher failed ({ExceptionType}); the next round tries again")]
    private partial void LogRoundFailed(string exceptionType);
}
