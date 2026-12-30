using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Data;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Http;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Eolent.Webhooks.Application;
using Eolent.Webhooks.Domain;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Webhooks.Infrastructure;

/// <summary>A delivery as the API shows it.</summary>
public sealed record WebhookDeliveryView(
    Guid Id,
    Guid SubscriptionId,
    Guid EventId,
    string EventType,
    WebhookDeliveryStatus Status,
    int Attempts,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastAttemptAt,
    DateTimeOffset? NextAttemptAt,
    int? LastStatus,
    string? LastError);

/// <summary>A page of deliveries, newest first.</summary>
public sealed record WebhookDeliveryPage(IReadOnlyList<WebhookDeliveryView> Items, bool HasMore);

/// <summary>A position in the list of deliveries (keyset paging on the time of creation and the id).</summary>
public sealed record WebhookDeliveryPosition(DateTimeOffset CreatedAt, Guid Id);

/// <summary>A subscription with the secret that was just generated: returned once, by create and rotate.</summary>
public sealed record SubscriptionWithSecret(IWebhookSubscription Subscription, string Secret);

/// <summary>
/// The use cases of the webhooks module (spec/events.md section 9): subscriptions of the current tenant (<c>host</c> false) or of the host, the rotation of their secrets, and the deliveries.
/// A secret is generated here, returned once and stored protected; an address is checked when it is stored.
/// </summary>
public sealed class WebhookAdministration
{
    private readonly EolentDbContext _context;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IIdGenerator _ids;
    private readonly TimeProvider _time;
    private readonly RecordSecret _secrets;
    private readonly OutgoingAddressGuard _guard;
    private readonly WebhookOptions _options;
    private readonly ITenantContext _tenant;

    /// <summary>Creates the use cases.</summary>
    public WebhookAdministration(EolentDbContext context, IUnitOfWork unitOfWork, IIdGenerator ids, TimeProvider time, RecordSecret secrets, OutgoingAddressGuard guard, WebhookOptions options, ITenantContext tenant)
    {
        _context = context;
        _unitOfWork = unitOfWork;
        _ids = ids;
        _time = time;
        _secrets = secrets;
        _guard = guard;
        _options = options;
        _tenant = tenant;
    }

    /// <summary>The subscriptions, oldest first (a tenant has few; one page).</summary>
    public async Task<IReadOnlyList<IWebhookSubscription>> ListAsync(bool host, CancellationToken cancellationToken)
        => host
            ? [.. await _context.Set<HostWebhookSubscription>().AsNoTracking().OrderBy(static s => s.CreatedAt).ThenBy(static s => s.Id).ToListAsync(cancellationToken).ConfigureAwait(false)]
            : [.. await _context.Set<WebhookSubscription>().AsNoTracking().OrderBy(static s => s.CreatedAt).ThenBy(static s => s.Id).ToListAsync(cancellationToken).ConfigureAwait(false)];

    /// <summary>One subscription, tracked, or <c>404</c>.</summary>
    public async Task<IWebhookSubscription> GetAsync(bool host, Guid id, CancellationToken cancellationToken)
        => (host
            ? await _context.Set<HostWebhookSubscription>().FirstOrDefaultAsync(s => s.Id == id, cancellationToken).ConfigureAwait(false) as IWebhookSubscription
            : await _context.Set<WebhookSubscription>().FirstOrDefaultAsync(s => s.Id == id, cancellationToken).ConfigureAwait(false))
            ?? throw EolentException.NotFound();

    /// <summary>Creates a subscription with a new secret.</summary>
    public async Task<SubscriptionWithSecret> CreateAsync(bool host, string? url, IReadOnlyList<string>? eventTypes, CancellationToken cancellationToken)
    {
        var checkedUrl = await CheckUrlAsync(url, cancellationToken).ConfigureAwait(false);
        var types = CheckTypes(eventTypes);
        var secret = NewSecret();
        var now = _time.GetUtcNow();
        IWebhookSubscription subscription = host
            ? new HostWebhookSubscription { Id = _ids.NewId(), CreatedAt = now }
            : new WebhookSubscription { Id = _ids.NewId(), CreatedAt = now };
        subscription.Url = checkedUrl;
        subscription.EventTypes = WebhookEventTypes.Write(types);
        subscription.Secret = _secrets.Protect(WebhookSecrets.Current(host), subscription.Id, secret);
        subscription.SecretSetAt = now;
        _context.Add(subscription);
        await _unitOfWork.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new SubscriptionWithSecret(subscription, secret);
    }

    /// <summary>Changes the address, the event types or the state; a reactivated subscription starts its failure period again.</summary>
    public async Task<IWebhookSubscription> UpdateAsync(IWebhookSubscription subscription, string? url, IReadOnlyList<string>? eventTypes, bool? active, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        if (url is not null)
        {
            subscription.Url = await CheckUrlAsync(url, cancellationToken).ConfigureAwait(false);
        }

        if (eventTypes is not null)
        {
            subscription.EventTypes = WebhookEventTypes.Write(CheckTypes(eventTypes));
        }

        if (active is { } state && state != subscription.Active)
        {
            subscription.Active = state;
            if (state)
            {
                _context.RemoveRange(await _context.Set<WebhookHealthRow>().Where(h => h.SubscriptionId == subscription.Id).ToListAsync(cancellationToken).ConfigureAwait(false));
            }
        }

        await _unitOfWork.CommitAsync(cancellationToken).ConfigureAwait(false);
        return subscription;
    }

    /// <summary>Removes a subscription and its deliveries.</summary>
    public async Task DeleteAsync(bool host, Guid id, CancellationToken cancellationToken)
    {
        var subscription = await GetAsync(host, id, cancellationToken).ConfigureAwait(false);
        _context.Remove(subscription);
        _context.RemoveRange(await _context.Set<WebhookDeliveryRow>().Where(d => d.SubscriptionId == id).ToListAsync(cancellationToken).ConfigureAwait(false));
        _context.RemoveRange(await _context.Set<WebhookHealthRow>().Where(h => h.SubscriptionId == id).ToListAsync(cancellationToken).ConfigureAwait(false));
        await _unitOfWork.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Generates a new secret; the previous one stays valid for the rotation overlap, and requests carry both signatures meanwhile.</summary>
    public async Task<SubscriptionWithSecret> RotateAsync(bool host, Guid id, CancellationToken cancellationToken)
    {
        var subscription = await GetAsync(host, id, cancellationToken).ConfigureAwait(false);
        var secret = NewSecret();
        var now = _time.GetUtcNow();
        // Each column has its own purpose, so the old secret is protected again for the previous one. A secret that cannot be read cannot stay valid.
        var previous = _secrets.Reveal(WebhookSecrets.Current(host), id, subscription.Secret);
        subscription.PreviousSecret = previous is null ? null : _secrets.Protect(WebhookSecrets.Previous(host), id, previous);
        subscription.PreviousSecretUntil = previous is null ? null : now + _options.RotationOverlap;
        subscription.Secret = _secrets.Protect(WebhookSecrets.Current(host), id, secret);
        subscription.SecretSetAt = now;
        await _unitOfWork.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new SubscriptionWithSecret(subscription, secret);
    }

    /// <summary>The deliveries of the current tenant or of the host, newest first.</summary>
    public async Task<WebhookDeliveryPage> ListDeliveriesAsync(bool host, IReadOnlyList<Guid> subscriptions, IReadOnlyList<WebhookDeliveryStatus> statuses, int limit, WebhookDeliveryPosition? after, CancellationToken cancellationToken)
    {
        var key = Key(host);
        var query = _context.Set<WebhookDeliveryRow>().AsNoTracking().Where(d => d.TenantKey == key);
        if (subscriptions.Count > 0)
        {
            query = query.Where(d => subscriptions.Contains(d.SubscriptionId));
        }

        if (statuses.Count > 0)
        {
            query = query.Where(d => statuses.Contains(d.Status));
        }

        if (after is { } position)
        {
            query = query.Where(d => d.CreatedAt < position.CreatedAt || (d.CreatedAt == position.CreatedAt && d.Id.CompareTo(position.Id) < 0));
        }

        var rows = await query.OrderByDescending(static d => d.CreatedAt).ThenByDescending(static d => d.Id).Take(limit + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new WebhookDeliveryPage([.. rows.Take(limit).Select(View)], rows.Count > limit);
    }

    /// <summary>
    /// Queues a delivery again, with the same <c>webhook-id</c>; its retry period starts again. During an attempt the delivery stays <c>delivering</c> and is queued when that attempt ends or is
    /// taken over, whatever its outcome; more resends during one attempt add one delivery.
    /// </summary>
    public async Task<WebhookDeliveryView> ResendAsync(bool host, Guid id, CancellationToken cancellationToken)
    {
        var key = Key(host);
        var rows = _context.Set<WebhookDeliveryRow>().Where(d => d.Id == id && d.TenantKey == key);
        var now = _time.GetUtcNow();
        if (_context.Database.IsRelational())
        {
            // One statement, so it falls before the end of an attempt or after it, never between. During an attempt the row stays with that attempt and only records the wish: no time of a
            // first attempt, which every claimed delivery has. The dispatcher reads it when the attempt ends.
            await rows.ExecuteUpdateAsync(
                s => s.SetProperty(d => d.Status, d => d.Status == WebhookDeliveryStatus.Delivering ? d.Status : WebhookDeliveryStatus.Pending)
                    .SetProperty(d => d.HeldUntil, d => d.Status == WebhookDeliveryStatus.Delivering ? d.HeldUntil : null)
                    .SetProperty(d => d.NextAttemptAt, now)
                    .SetProperty(d => d.FirstAttemptAt, (DateTimeOffset?)null),
                cancellationToken).ConfigureAwait(false);
        }
        else if (await rows.FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false) is { } tracked)
        {
            // The in-memory provider of tests has no set-based update, and no dispatcher either (its claims are set-based), so nothing is ever in flight.
            tracked.Status = WebhookDeliveryStatus.Pending;
            tracked.NextAttemptAt = now;
            tracked.FirstAttemptAt = null;
            tracked.HeldUntil = null;
            await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        var row = await rows.AsNoTracking().FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();
        return View(row);
    }

    private Guid Key(bool host) => host ? Guid.Empty : _tenant.RequireTenantId();

    private static WebhookDeliveryView View(WebhookDeliveryRow row)
        => new(row.Id, row.SubscriptionId, row.EventId, row.EventType, row.Status, row.Attempts, row.CreatedAt, row.LastAttemptAt,
            row.Status == WebhookDeliveryStatus.Pending ? row.NextAttemptAt : null, row.LastStatus, row.LastError);

    private static string NewSecret() => "whsec_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private async Task<string> CheckUrlAsync(string? url, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            throw new EolentValidationException([new ValidationItem("Eolent.Validation.Required", "/url")]);
        }

        if (url.Length > 2048 || !Uri.TryCreate(url, UriKind.Absolute, out var target))
        {
            throw new EolentValidationException([new ValidationItem("Eolent.Validation.Invalid", "/url")]);
        }

        // A private, loopback or link-local target is refused when it is stored (and again before each request).
        var check = await _guard.CheckAsync(target, cancellationToken).ConfigureAwait(false);
        return check.Allowed ? target.ToString() : throw new EolentValidationException([new ValidationItem("Eolent.Validation.Invalid", "/url")]);
    }

    private static List<string> CheckTypes(IReadOnlyList<string>? eventTypes)
    {
        if (eventTypes is null || eventTypes.Count == 0)
        {
            throw new EolentValidationException([new ValidationItem("Eolent.Validation.Required", "/eventTypes")]);
        }

        if (eventTypes.Count > WebhookEventTypes.MaxPatterns)
        {
            throw new EolentValidationException([new ValidationItem("Eolent.Validation.TooLong", "/eventTypes")]);
        }

        var items = eventTypes.Select((t, i) => (t, i)).Where(static x => !WebhookEventTypes.IsValid(x.t)).Select(static x => new ValidationItem("Eolent.Validation.Invalid", "/eventTypes/" + x.i)).ToList();
        return items.Count > 0 ? throw new EolentValidationException(items) : [.. eventTypes];
    }
}

/// <summary>Removes finished deliveries for <see cref="PruneDeliveriesJob"/>.</summary>
public sealed class EfWebhookDeliveryPruner(EolentDbContext context) : IWebhookDeliveryPruner
{
    /// <inheritdoc />
    public async Task<int> PruneAsync(DateTimeOffset before, int batchSize, CancellationToken cancellationToken)
    {
        var ids = await context.Set<WebhookDeliveryRow>().AsNoTracking()
            .Where(d => (d.Status == WebhookDeliveryStatus.Succeeded || d.Status == WebhookDeliveryStatus.Failed) && d.LastAttemptAt < before)
            .OrderBy(static d => d.LastAttemptAt).Select(static d => d.Id).Take(batchSize).ToListAsync(cancellationToken).ConfigureAwait(false);
        return ids.Count == 0 ? 0 : await context.Set<WebhookDeliveryRow>().Where(d => ids.Contains(d.Id)).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
    }
}
