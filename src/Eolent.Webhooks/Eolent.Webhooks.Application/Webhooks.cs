using System;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Jobs;

namespace Eolent.Webhooks.Application;

/// <summary>Settings of the webhooks module (configuration section <c>Webhooks</c>).</summary>
public sealed class WebhookOptions
{
    /// <summary>How often the dispatcher looks for due deliveries. Default 1 second.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>How long a receiver has to answer. Default 15 seconds (spec/events.md section 9).</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How long a delivery is retried, from its first attempt; then it is <c>failed</c> and only a resend tries again. At least the 24 hours of the specification, and not shorter than
    /// <see cref="PausePeriod"/> (a receiver that is down keeps getting attempts until its subscription is paused). Default 3 days.
    /// </summary>
    public TimeSpan DeliveryRetryPeriod { get; set; } = TimeSpan.FromDays(3);

    /// <summary>How long all attempts of a subscription may fail, from the first failure after its last success, before it is paused. Default 3 days.</summary>
    public TimeSpan PausePeriod { get; set; } = TimeSpan.FromDays(3);

    /// <summary>The first wait before a retry; it doubles with each attempt, up to <see cref="MaxRetryDelay"/>. Default 30 seconds.</summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The longest wait between attempts. Default 1 hour.</summary>
    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromHours(1);

    /// <summary>How long the previous secret stays valid after a rotation; requests carry both signatures meanwhile. Default 24 hours.</summary>
    public TimeSpan RotationOverlap { get; set; } = TimeSpan.FromHours(24);

    /// <summary>The most deliveries in flight in one instance, one per subscription at most. Default 8.</summary>
    public int MaxConcurrentDeliveries { get; set; } = 8;

    /// <summary>How long finished deliveries are kept before <c>Webhooks.Deliveries.Prune</c> removes them. Default 30 days.</summary>
    public TimeSpan DeliveryRetention { get; set; } = TimeSpan.FromDays(30);

    /// <summary>Checks the settings; called when the module is registered.</summary>
    public void Validate()
    {
        if (DeliveryRetryPeriod < TimeSpan.FromHours(24) || DeliveryRetryPeriod < PausePeriod)
        {
            throw new InvalidOperationException("Webhooks:DeliveryRetryPeriod must be at least 24 hours and at least Webhooks:PausePeriod, so a failing receiver gets attempts until its subscription is paused.");
        }

        if (PollInterval <= TimeSpan.Zero || RequestTimeout <= TimeSpan.Zero || RetryDelay <= TimeSpan.Zero || MaxRetryDelay < RetryDelay || MaxConcurrentDeliveries <= 0 || RotationOverlap < TimeSpan.Zero)
        {
            throw new InvalidOperationException("The Webhooks settings need positive intervals, a maximum retry delay at least the first, and at least one delivery in flight.");
        }
    }
}

/// <summary>Removes finished deliveries.</summary>
public interface IWebhookDeliveryPruner
{
    /// <summary>Removes at most <paramref name="batchSize"/> succeeded or failed deliveries last attempted before <paramref name="before"/>; returns how many.</summary>
    Task<int> PruneAsync(DateTimeOffset before, int batchSize, CancellationToken cancellationToken);
}

/// <summary><c>Webhooks.Deliveries.Prune</c> (host, daily): removes deliveries that ended longer ago than <see cref="WebhookOptions.DeliveryRetention"/>, in batches. Safe to repeat.</summary>
public sealed class PruneDeliveriesJob : IJob
{
    /// <summary>The job's manifest name.</summary>
    public const string Name = "Webhooks.Deliveries.Prune";

    private const int Batch = 1000;
    private readonly IWebhookDeliveryPruner _pruner;
    private readonly WebhookOptions _options;
    private readonly TimeProvider _time;

    /// <summary>Creates the job.</summary>
    public PruneDeliveriesJob(IWebhookDeliveryPruner pruner, WebhookOptions options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(pruner);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        _pruner = pruner;
        _options = options;
        _time = time;
    }

    /// <inheritdoc />
    public async Task RunAsync(JobContext context, CancellationToken cancellationToken)
    {
        var before = _time.GetUtcNow() - _options.DeliveryRetention;
        while (await _pruner.PruneAsync(before, Batch, cancellationToken).ConfigureAwait(false) == Batch)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
    }
}
