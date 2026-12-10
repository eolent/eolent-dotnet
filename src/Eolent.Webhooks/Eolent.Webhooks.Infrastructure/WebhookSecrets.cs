using System.Collections.Generic;
using Eolent.Kernel.Settings;

namespace Eolent.Webhooks.Infrastructure;

/// <summary>
/// The secret columns of the webhooks module (spec/settings.md section 2a, ADR 0026): the current and the previous signing secret of a tenant's and of the host's subscriptions. Each was protected
/// under <see cref="SecretPurposes.WebhookSubscription"/> before, which is read as a legacy purpose until the re-encryption jobs have rewritten the rows.
/// </summary>
public static class WebhookSecrets
{
    private const string Module = "webhooks";
    private const string TenantTable = "eolent_webhook_subscriptions";
    private const string HostTable = "eolent_host_webhook_subscriptions";
    private static readonly IReadOnlyList<string> Legacy = [SecretPurposes.WebhookSubscription];

    private static readonly SecretColumn TenantCurrent = new(Module, "WebhookSubscription", "Secret", TenantTable, "Id", true, Legacy);
    private static readonly SecretColumn TenantPrevious = new(Module, "WebhookSubscription", "PreviousSecret", TenantTable, "Id", true, Legacy);
    private static readonly SecretColumn HostCurrent = new(Module, "HostWebhookSubscription", "Secret", HostTable, "Id", false, Legacy);
    private static readonly SecretColumn HostPrevious = new(Module, "HostWebhookSubscription", "PreviousSecret", HostTable, "Id", false, Legacy);

    /// <summary>Every column, for the registry.</summary>
    public static IReadOnlyList<SecretColumn> All { get; } = [TenantCurrent, TenantPrevious, HostCurrent, HostPrevious];

    /// <summary>The column of the current signing secret.</summary>
    public static SecretColumn Current(bool host) => host ? HostCurrent : TenantCurrent;

    /// <summary>The column of the secret before the last rotation.</summary>
    public static SecretColumn Previous(bool host) => host ? HostPrevious : TenantPrevious;
}
