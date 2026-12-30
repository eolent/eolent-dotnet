using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Data;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Events;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Outgoing;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Eolent.Webhooks.Application;
using Eolent.Webhooks.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Eolent.Webhooks.Infrastructure;

/// <summary>
/// The webhook sink of the outbox: for each event, in the delivery scope of its tenant, a delivery row for each active subscription that matches it: the tenant's subscriptions for an event with
/// <c>tenantid</c>, host subscriptions only for an event without one (spec/events.md sections 5 and 9). It only writes rows, so a slow receiver never holds up the outbox; the row is unique on the
/// subscription and the event, so a redelivery of the outbox message adds nothing.
/// </summary>
public sealed class WebhookFanOut(EolentDbContext context, IIdGenerator ids, TimeProvider time) : IEventSubscriber
{
    /// <inheritdoc />
    public IReadOnlyCollection<string> EventTypes { get; } = [OutboxSubscriptions.AllTypes];

    /// <inheritdoc />
    public async Task HandleAsync(EventEnvelope envelope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        if (IsOfLoad(envelope))
        {
            return;
        }

        List<(Guid Id, string Types)> subscriptions;
        if (envelope.TenantId is not null)
        {
            // The delivery scope has set the event's tenant, so the tenant filter shows that tenant's subscriptions only.
            subscriptions = [.. (await context.Set<WebhookSubscription>().AsNoTracking().Where(static s => s.Active).Select(static s => new { s.Id, s.EventTypes }).ToListAsync(cancellationToken).ConfigureAwait(false))
                .Select(static s => (s.Id, s.EventTypes))];
        }
        else
        {
            subscriptions = [.. (await context.Set<HostWebhookSubscription>().AsNoTracking().Where(static s => s.Active).Select(static s => new { s.Id, s.EventTypes }).ToListAsync(cancellationToken).ConfigureAwait(false))
                .Select(static s => (s.Id, s.EventTypes))];
        }

        var matching = subscriptions.Where(s => WebhookEventTypes.Matches(WebhookEventTypes.Read(s.Types), envelope.Type)).Select(static s => s.Id).ToList();
        if (matching.Count == 0)
        {
            return;
        }

        var already = await context.Set<WebhookDeliveryRow>().AsNoTracking().Where(d => d.EventId == envelope.Id && matching.Contains(d.SubscriptionId))
            .Select(static d => d.SubscriptionId).ToListAsync(cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        var json = envelope.ToJson();
        foreach (var subscription in matching.Except(already))
        {
            context.Add(new WebhookDeliveryRow
            {
                Id = ids.NewId(),
                TenantKey = envelope.TenantId ?? Guid.Empty,
                SubscriptionId = subscription,
                EventId = envelope.Id,
                EventType = envelope.Type,
                EventJson = json,
                Status = WebhookDeliveryStatus.Pending,
                CreatedAt = now,
                NextAttemptAt = now,
            });
        }

        try
        {
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (UniqueViolationException)
        {
            // Another instance delivered the same outbox message at the same time and wrote the rows: they are the same.
            context.ChangeTracker.Clear();
        }
    }

    // The audit events of a load are not delivered to webhooks (spec/load.md section 6): their actor names the load.
    private static bool IsOfLoad(EventEnvelope envelope)
        => envelope.Type.StartsWith("audit.", StringComparison.Ordinal)
            && envelope.Data.ValueKind == System.Text.Json.JsonValueKind.Object
            && envelope.Data.TryGetProperty("actor", out var actor)
            && actor.TryGetProperty("x-component", out var component)
            && component.ValueEquals("load");
}

/// <summary>Sends one signed webhook request (Standard Webhooks over the CloudEvents structured mode).</summary>
public sealed class WebhookTransport(HttpClient http)
{
    /// <summary>The signature header value for <paramref name="secrets"/> (each <c>whsec_...</c>): <c>v1,&lt;base64&gt;</c> per secret, separated by spaces.</summary>
    public static string Sign(IEnumerable<string> secrets, string id, long timestamp, string body)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        var content = Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{id}.{timestamp}.{body}"));
        return string.Join(' ', secrets.Select(s => "v1," + Convert.ToBase64String(HMACSHA256.HashData(Convert.FromBase64String(s["whsec_".Length..]), content))));
    }

    /// <summary>POSTs <paramref name="body"/> to <paramref name="url"/>; the status code of the answer, or the failure.</summary>
    public async Task<(int? Status, string? Error)> SendAsync(Uri url, string id, IReadOnlyList<string> secrets, string body, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var timestamp = now.ToUnixTimeSeconds();
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body, Encoding.UTF8) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/cloudevents+json") { CharSet = "utf-8" };
        request.Headers.Add("webhook-id", id);
        request.Headers.Add("webhook-timestamp", timestamp.ToString(CultureInfo.InvariantCulture));
        request.Headers.Add("webhook-signature", Sign(secrets, id, timestamp, body));
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            return ((int)response.StatusCode, null);
        }
        catch (OutgoingCallException exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Every failure of the kernel's client is one of its kinds (the library's exception is inside it); the receiver's answer, whatever its status, is returned above.
            return (null, exception.Kind + ": " + exception.Message.Split('\n')[0]);
        }
    }
}

/// <summary>
/// Works through due deliveries: claims each with a conditional update (so two instances never send the same attempt twice at once), at most one in flight per subscription and a bounded number in
/// all, so a slow receiver holds up only its own subscription; records the outcome; retries with a doubling backoff until the retry period ends; pauses a subscription whose attempts have all failed
/// for the pause period and publishes <c>webhooks.subscription.paused</c> or <c>webhooks.host-subscription.paused</c>.
/// </summary>
public sealed partial class WebhookDispatcher(IServiceScopeFactory scopes, WebhookOptions options, TimeProvider time, ILogger<WebhookDispatcher> logger)
{
    private readonly string _owner = Environment.MachineName + "/" + Guid.NewGuid().ToString("N")[..8];

    /// <summary>One round: the deliveries due now, sent in parallel. Returns how many were attempted.</summary>
    public async Task<int> RunOnceAsync(CancellationToken cancellationToken)
    {
        List<WebhookDeliveryRow> due;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<EolentDbContext>();
            var now = time.GetUtcNow();
            var busy = await context.Set<WebhookDeliveryRow>().AsNoTracking()
                .Where(d => d.Status == WebhookDeliveryStatus.Delivering && d.HeldUntil > now).Select(static d => d.SubscriptionId).Distinct().ToListAsync(cancellationToken).ConfigureAwait(false);
            // First the subscriptions that have something due and nothing in flight, then the oldest due delivery of each: a subscription with many due deliveries never crowds out the others.
            var subscriptions = await context.Set<WebhookDeliveryRow>().AsNoTracking()
                .Where(d => ((d.Status == WebhookDeliveryStatus.Pending && d.NextAttemptAt <= now) || (d.Status == WebhookDeliveryStatus.Delivering && d.HeldUntil <= now)) && !busy.Contains(d.SubscriptionId))
                .GroupBy(static d => d.SubscriptionId)
                .Select(static g => new { SubscriptionId = g.Key, Oldest = g.Min(static d => d.NextAttemptAt) })
                .OrderBy(static g => g.Oldest).Take(options.MaxConcurrentDeliveries).Select(static g => g.SubscriptionId)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            due = [];
            foreach (var subscription in subscriptions)
            {
                if (await context.Set<WebhookDeliveryRow>().AsNoTracking()
                    .Where(d => d.SubscriptionId == subscription && ((d.Status == WebhookDeliveryStatus.Pending && d.NextAttemptAt <= now) || (d.Status == WebhookDeliveryStatus.Delivering && d.HeldUntil <= now)))
                    .OrderBy(static d => d.NextAttemptAt).ThenBy(static d => d.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false) is { } oldest)
                {
                    due.Add(oldest);
                }
            }

            var claimed = new List<WebhookDeliveryRow>();
            foreach (var delivery in due)
            {
                // The hold names this claim: the attempt's end is conditional on it, and a takeover, which starts after it has expired, writes a later one. Whole microseconds, which every
                // database keeps exactly (PostgreSql keeps no more).
                var hold = now + (options.RequestTimeout * 2);
                hold = hold.AddTicks(-(hold.Ticks % TimeSpan.TicksPerMicrosecond));
                var taken = await context.Set<WebhookDeliveryRow>()
                    // Also on the hold that was read: of two instances taking over the same expired attempt, one gets it.
                    .Where(d => d.Id == delivery.Id && d.Status == delivery.Status && d.Attempts == delivery.Attempts && d.HeldUntil == delivery.HeldUntil)
                    .ExecuteUpdateAsync(
                        s => s.SetProperty(d => d.Status, WebhookDeliveryStatus.Delivering)
                            .SetProperty(d => d.HeldUntil, hold)
                            // Every claimed delivery has the time of its first attempt; a resend during the attempt takes it away (WebhookAdministration.ResendAsync).
                            .SetProperty(d => d.FirstAttemptAt, d => d.FirstAttemptAt ?? now),
                        cancellationToken).ConfigureAwait(false);
                if (taken == 1)
                {
                    delivery.HeldUntil = hold;
                    claimed.Add(delivery);
                }
            }

            due = claimed;
        }

        await Task.WhenAll(due.Select(d => AttemptAsync(d, cancellationToken))).ConfigureAwait(false);
        return due.Count;
    }

    private async Task AttemptAsync(WebhookDeliveryRow delivery, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var context = services.GetRequiredService<EolentDbContext>();
            var tenant = delivery.TenantKey == Guid.Empty ? (Guid?)null : delivery.TenantKey;
            IWebhookSubscription? subscription;
            using (AmbientTenantContext.Use(tenant))
            {
                subscription = tenant is null
                    ? await context.Set<HostWebhookSubscription>().AsNoTracking().FirstOrDefaultAsync(s => s.Id == delivery.SubscriptionId, cancellationToken).ConfigureAwait(false)
                    : await context.Set<WebhookSubscription>().AsNoTracking().FirstOrDefaultAsync(s => s.Id == delivery.SubscriptionId, cancellationToken).ConfigureAwait(false);
            }

            var now = time.GetUtcNow();
            if (subscription is null || !subscription.Active)
            {
                await FinishAsync(context, delivery, WebhookDeliveryStatus.Failed, now, null, subscription is null ? "The subscription was removed." : "The subscription is paused.", now, cancellationToken).ConfigureAwait(false);
                return;
            }

            var records = services.GetRequiredService<RecordSecret>();
            var secrets = new List<string>();
            if (records.Reveal(WebhookSecrets.Current(tenant is null), subscription.Id, subscription.Secret) is { } current)
            {
                secrets.Add(current);
            }

            // The previous secret signs only next to the current one: the receiver was given the current one, so a request without it would be refused and nothing would say why.
            if (secrets.Count > 0 && subscription.PreviousSecret is { } previous && subscription.PreviousSecretUntil > now && records.Reveal(WebhookSecrets.Previous(tenant is null), subscription.Id, previous) is { } old)
            {
                secrets.Add(old);
            }

            (int? Status, string? Error) outcome = secrets.Count == 0
                ? (null, "The subscription's secret cannot be decrypted (its key is not in the key ring); rotate the secret.")
                : await services.GetRequiredService<WebhookTransport>().SendAsync(new Uri(subscription.Url), delivery.EventId.ToString(), secrets, delivery.EventJson, now, cancellationToken).ConfigureAwait(false);
            var ended = time.GetUtcNow();
            if (outcome.Status is >= 200 and < 300)
            {
                // An attempt that was taken over meanwhile (this instance stalled) is not recorded, and counts for nothing.
                if (await FinishAsync(context, delivery, WebhookDeliveryStatus.Succeeded, ended, outcome.Status, null, ended, cancellationToken).ConfigureAwait(false))
                {
                    await RecordHealthAsync(context, delivery, succeeded: true, ended, cancellationToken).ConfigureAwait(false);
                }

                return;
            }

            var first = delivery.FirstAttemptAt ?? now;
            var attempts = delivery.Attempts + 1;
            var wait = TimeSpan.FromTicks(Math.Min(options.MaxRetryDelay.Ticks, options.RetryDelay.Ticks * (long)Math.Pow(2, Math.Min(attempts - 1, 20))));
            // The last attempt is the first one made after the retry period has passed: by then all attempts of the subscription have failed for at least as long (the pause period is not
            // longer), so a receiver that stays down is always paused before its deliveries stop.
            var final = ended - first >= options.DeliveryRetryPeriod;
            var error = outcome.Error ?? $"The receiver answered {outcome.Status}.";
            if (!await FinishAsync(context, delivery, final ? WebhookDeliveryStatus.Failed : WebhookDeliveryStatus.Pending, ended, outcome.Status, error, ended + wait, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            var failingSince = await RecordHealthAsync(context, delivery, succeeded: false, ended, cancellationToken).ConfigureAwait(false);
            if (failingSince is { } since && ended - since >= options.PausePeriod)
            {
                await PauseAsync(services, delivery, tenant, since, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // The attempt counts, so a delivery that fails this way every time still reaches the end of its retry period; when even that cannot be recorded, the hold expires and a later
            // round takes the delivery over.
            LogAttemptFailed(exception, delivery.Id);
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var now = time.GetUtcNow();
                var first = delivery.FirstAttemptAt ?? now;
                var wait = TimeSpan.FromTicks(Math.Min(options.MaxRetryDelay.Ticks, options.RetryDelay.Ticks * (long)Math.Pow(2, Math.Min(delivery.Attempts, 20))));
                await FinishAsync(scope.ServiceProvider.GetRequiredService<EolentDbContext>(), delivery, now - first >= options.DeliveryRetryPeriod ? WebhookDeliveryStatus.Failed : WebhookDeliveryStatus.Pending, now, null, exception.GetType().Name, now + wait, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Nothing more to do: the hold expires.
            }
        }
    }

    // Ends the attempt that this claim started. False when it is no longer the delivery's (it was taken over): nothing changed, and the caller records nothing.
    private static async Task<bool> FinishAsync(EolentDbContext context, WebhookDeliveryRow delivery, WebhookDeliveryStatus newStatus, DateTimeOffset at, int? status, string? error, DateTimeOffset next, CancellationToken cancellationToken)
    {
        var cut = error is { Length: > 1000 } ? error[..1000] : error;
        return await context.Set<WebhookDeliveryRow>()
            .Where(d => d.Id == delivery.Id && d.Status == WebhookDeliveryStatus.Delivering && d.Attempts == delivery.Attempts && d.HeldUntil == delivery.HeldUntil)
            .ExecuteUpdateAsync(
                // No time of a first attempt: a resend arrived during this attempt, which wins over whatever the attempt would leave. Its status and error are recorded all the same.
                s => s.SetProperty(d => d.Status, d => d.FirstAttemptAt == null ? WebhookDeliveryStatus.Pending : newStatus)
                    .SetProperty(d => d.Attempts, delivery.Attempts + 1)
                    .SetProperty(d => d.LastAttemptAt, at)
                    .SetProperty(d => d.LastStatus, status)
                    .SetProperty(d => d.LastError, cut)
                    .SetProperty(d => d.NextAttemptAt, d => d.FirstAttemptAt == null ? d.NextAttemptAt : next)
                    .SetProperty(d => d.HeldUntil, (DateTimeOffset?)null),
                cancellationToken).ConfigureAwait(false) == 1;
    }

    // The subscription's failure record: a success clears it; a failure sets its start once. Returns since when all attempts have failed.
    private static async Task<DateTimeOffset?> RecordHealthAsync(EolentDbContext context, WebhookDeliveryRow delivery, bool succeeded, DateTimeOffset at, CancellationToken cancellationToken)
    {
        var row = await context.Set<WebhookHealthRow>().FirstOrDefaultAsync(h => h.SubscriptionId == delivery.SubscriptionId, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            row = new WebhookHealthRow { SubscriptionId = delivery.SubscriptionId, TenantKey = delivery.TenantKey };
            context.Add(row);
        }

        if (succeeded)
        {
            row.FailingSince = null;
            row.LastSuccessAt = at;
        }
        else
        {
            row.FailingSince ??= at;
        }

        try
        {
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (UniqueViolationException)
        {
            // Another instance created the record at the same moment; the next attempt updates it.
            context.ChangeTracker.Clear();
        }

        return row.FailingSince;
    }

    private async Task PauseAsync(IServiceProvider services, WebhookDeliveryRow delivery, Guid? tenant, DateTimeOffset failingSince, CancellationToken cancellationToken)
    {
        using var ambientTenant = AmbientTenantContext.Use(tenant);
        using var actor = AmbientEventContext.Use(new EventContext(tenant, ActorType.System, null)
        {
            ActorExtensions = new Dictionary<string, string> { ["x-component"] = "webhooks.dispatcher" },
        });
        await using var scope = services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<EolentDbContext>();
        IWebhookSubscription? subscription = tenant is null
            ? await context.Set<HostWebhookSubscription>().FirstOrDefaultAsync(s => s.Id == delivery.SubscriptionId, cancellationToken).ConfigureAwait(false)
            : await context.Set<WebhookSubscription>().FirstOrDefaultAsync(s => s.Id == delivery.SubscriptionId, cancellationToken).ConfigureAwait(false);
        if (subscription is not { Active: true })
        {
            return;
        }

        subscription.Active = false;
        scope.ServiceProvider.GetRequiredService<IOutbox>().Publish(
            tenant is null ? "webhooks.host-subscription.paused" : "webhooks.subscription.paused",
            new { subscriptionId = subscription.Id, failingSince },
            subscription.Id.ToString());
        try
        {
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(cancellationToken).ConfigureAwait(false);
            LogPaused(subscription.Id, failingSince);
        }
        catch (ConcurrencyConflictException)
        {
            // A person changed the subscription meanwhile; the next failure pauses it if it still fails.
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "An attempt of webhook delivery {DeliveryId} could not be recorded; a later round takes it over")]
    private partial void LogAttemptFailed(Exception exception, Guid deliveryId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Webhook subscription {SubscriptionId} was paused: all its deliveries have failed since {FailingSince}")]
    private partial void LogPaused(Guid subscriptionId, DateTimeOffset failingSince);
}

/// <summary>Runs <see cref="WebhookDispatcher"/> in the background, a round every <see cref="WebhookOptions.PollInterval"/>.</summary>
public sealed partial class WebhookDispatcherService(WebhookDispatcher dispatcher, WebhookOptions options, TimeProvider time, ILogger<WebhookDispatcherService> logger) : BackgroundService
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
                LogRoundFailed(exception);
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

    [LoggerMessage(Level = LogLevel.Error, Message = "A round of the webhook dispatcher failed; the next round tries again")]
    private partial void LogRoundFailed(Exception exception);
}
