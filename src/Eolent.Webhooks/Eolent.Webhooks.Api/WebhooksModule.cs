using System;
using Eolent.Kernel.Data;
using Eolent.Kernel.Http;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Settings;
using Eolent.Webhooks.Application;
using Eolent.Webhooks.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Eolent.Webhooks.Api;

/// <summary>
/// The webhooks module (spec/events.md section 9, ADR 0021): subscriptions of tenants and of the host, the deliveries of the events that match them, signed with Standard Webhooks, retried, paused
/// after repeated failures, and resent on request. Add it with <c>builder.AddModule(new WebhooksModule())</c> together with <c>AddEolentData</c>, <c>AddEolentOutbox()</c> (its sink is an outbox
/// subscriber), <c>AddEolentDataProtection(configuration)</c> (the secrets are encrypted with the key ring), <c>AddEolentOutgoingAddresses(configuration)</c>, <c>AddEolentListQueries()</c> and
/// <c>AddEolentAudit()</c>; the application's context applies the module's model and its migrations create the tables. Map the operations with <c>endpoints.MapEolentWebhooks()</c>. Settings are in
/// <see cref="WebhookOptions"/>, configuration section <c>Webhooks</c> through <c>services.Configure</c> of the host or the constructor.
/// </summary>
public sealed class WebhooksModule : EolentModule
{
    private readonly WebhookOptions _options;

    /// <summary>Creates the module with the default settings.</summary>
    public WebhooksModule()
        : this(new WebhookOptions())
    {
    }

    /// <summary>Creates the module with <paramref name="options"/>.</summary>
    public WebhooksModule(WebhookOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _options = options;
    }

    /// <inheritdoc />
    public override void ConfigureServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(_options);

        // The signing secrets of the subscriptions are stored protected: a Production host keeps its key ring (AddEolentDataProtection refuses to start otherwise).
        // Registering the columns also marks the module as one that stores secrets, and lets the re-encryption jobs of the settings module reach them.
        foreach (var column in WebhookSecrets.All)
        {
            services.AddEolentSecretColumn(column);
        }

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IModuleModel, WebhooksModel>());
        services.TryAddScoped<WebhookAdministration>();
        services.TryAddScoped<IWebhookDeliveryPruner, EfWebhookDeliveryPruner>();
        services.AddScoped<IEventSubscriber, WebhookFanOut>();
        services.TryAddSingleton<WebhookDispatcher>();
        services.AddHostedService<WebhookDispatcherService>();
        services.AddEolentJob<PruneDeliveriesJob>(PruneDeliveriesJob.Name);

        // Every target is one a tenant or an operator set: checked addresses, no redirects, no retries inside one attempt (the dispatcher retries), and no shared circuit across receivers.
        services.AddEolentHttpClient<WebhookTransport, WebhookTransport>("Webhooks.Delivery", o =>
        {
            o.CheckAddresses = true;
            o.MaxRetries = 0;
            o.CircuitBreaker = false;
            o.AttemptTimeout = _options.RequestTimeout;
            o.TotalTimeout = _options.RequestTimeout;
        });
    }
}
