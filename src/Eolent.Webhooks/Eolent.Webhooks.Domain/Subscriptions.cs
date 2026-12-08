using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Tenants;

namespace Eolent.Webhooks.Domain;

/// <summary>What the two kinds of subscription have in common (spec/events.md section 9).</summary>
public interface IWebhookSubscription : IVersioned
{
    /// <summary>The subscription's id.</summary>
    Guid Id { get; }

    /// <summary>The target address.</summary>
    string Url { get; set; }

    /// <summary>The event types it receives, one per line: exact types, or a prefix ending in <c>.*</c>.</summary>
    string EventTypes { get; set; }

    /// <summary>False when paused by a person or after its deliveries failed for the pause period.</summary>
    bool Active { get; set; }

    /// <summary>The current signing secret, protected with the key ring; recorded in the audit log only as redacted.</summary>
    string Secret { get; set; }

    /// <summary>The secret before the last rotation, protected, valid until <see cref="PreviousSecretUntil"/>.</summary>
    string? PreviousSecret { get; set; }

    /// <summary>The end of the rotation overlap.</summary>
    DateTimeOffset? PreviousSecretUntil { get; set; }

    /// <summary>When the current secret was generated.</summary>
    DateTimeOffset SecretSetAt { get; set; }

    /// <summary>When the subscription was created.</summary>
    DateTimeOffset CreatedAt { get; }
}

/// <summary>A tenant's subscription: it receives only events of its tenant.</summary>
public sealed class WebhookSubscription : IWebhookSubscription, ITenantScoped
{
    /// <inheritdoc />
    public Guid Id { get; set; }

    /// <inheritdoc />
    public Guid TenantId { get; set; }

    /// <inheritdoc />
    public string Url { get; set; } = string.Empty;

    /// <inheritdoc />
    public string EventTypes { get; set; } = string.Empty;

    /// <inheritdoc />
    public bool Active { get; set; } = true;

    /// <inheritdoc />
    public string Secret { get; set; } = string.Empty;

    /// <inheritdoc />
    public string? PreviousSecret { get; set; }

    /// <inheritdoc />
    public DateTimeOffset? PreviousSecretUntil { get; set; }

    /// <inheritdoc />
    public DateTimeOffset SecretSetAt { get; set; }

    /// <inheritdoc />
    public DateTimeOffset CreatedAt { get; set; }

    /// <inheritdoc />
    public string Version { get; set; } = string.Empty;
}

/// <summary>A subscription of the host: it receives only events without a tenant.</summary>
public sealed class HostWebhookSubscription : IWebhookSubscription
{
    /// <inheritdoc />
    public Guid Id { get; set; }

    /// <inheritdoc />
    public string Url { get; set; } = string.Empty;

    /// <inheritdoc />
    public string EventTypes { get; set; } = string.Empty;

    /// <inheritdoc />
    public bool Active { get; set; } = true;

    /// <inheritdoc />
    public string Secret { get; set; } = string.Empty;

    /// <inheritdoc />
    public string? PreviousSecret { get; set; }

    /// <inheritdoc />
    public DateTimeOffset? PreviousSecretUntil { get; set; }

    /// <inheritdoc />
    public DateTimeOffset SecretSetAt { get; set; }

    /// <inheritdoc />
    public DateTimeOffset CreatedAt { get; set; }

    /// <inheritdoc />
    public string Version { get; set; } = string.Empty;
}

/// <summary>The state of a delivery.</summary>
public enum WebhookDeliveryStatus
{
    /// <summary>Waiting for its next attempt.</summary>
    Pending,

    /// <summary>An attempt is being made.</summary>
    Delivering,

    /// <summary>A receiver answered 2xx.</summary>
    Succeeded,

    /// <summary>Every attempt failed for the retry period, or the subscription was paused or removed; a resend tries again.</summary>
    Failed,
}

/// <summary>The event types of a subscription: exact types, or a prefix ending in <c>.*</c>.</summary>
public static partial class WebhookEventTypes
{
    /// <summary>The most patterns a subscription holds.</summary>
    public const int MaxPatterns = 50;

    /// <summary>Whether <paramref name="pattern"/> is an event type (<c>billing.invoice.confirmed</c>) or a prefix (<c>billing.*</c>).</summary>
    public static bool IsValid(string pattern) => pattern is { Length: > 0 and <= 200 } && Grammar().IsMatch(pattern);

    /// <summary>Whether an event of type <paramref name="type"/> matches one of <paramref name="patterns"/>.</summary>
    public static bool Matches(IEnumerable<string> patterns, string type)
        => patterns.Any(p => p.EndsWith(".*", StringComparison.Ordinal) ? type.StartsWith(p[..^1], StringComparison.Ordinal) : string.Equals(p, type, StringComparison.Ordinal));

    /// <summary>The patterns stored in <see cref="IWebhookSubscription.EventTypes"/>.</summary>
    public static IReadOnlyList<string> Read(string stored) => stored.Split('\n', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The stored form of <paramref name="patterns"/>.</summary>
    public static string Write(IEnumerable<string> patterns) => string.Join('\n', patterns.Distinct(StringComparer.Ordinal));

    [GeneratedRegex("^[a-z0-9][a-z0-9-]*(\\.[a-z0-9][a-z0-9-]*)*(\\.\\*)?$", RegexOptions.CultureInvariant)]
    private static partial Regex Grammar();
}
