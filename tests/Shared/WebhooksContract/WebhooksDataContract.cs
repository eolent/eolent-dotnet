using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Data;
using Eolent.Kernel.Events;
using Eolent.Kernel.Http;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Tenants;
using Eolent.Shared.Testing;
using Eolent.Webhooks.Api;
using Eolent.Webhooks.Application;
using Eolent.Webhooks.Domain;
using Eolent.Webhooks.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using StandardWebhooks;

namespace Eolent.Webhooks.DataContract;

/// <summary>
/// The delivery of webhooks on a real database and to a real receiver (spec/events.md section 9, plan docs/plans/integrations-i3.md): a signed request that an existing Standard Webhooks library
/// verifies, one attempt per claim across two dispatchers, retries until the retry period ends, the pause and its event, a resend with the same <c>webhook-id</c>, and a slow receiver that holds up only
/// its own subscription.
/// </summary>
public abstract class WebhooksDataContract
{
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-0000000000a1");

    /// <summary>Configures the provider for the database called <paramref name="database"/>, creating the database and its schema when the provider needs it.</summary>
    protected abstract void UseProvider(DbContextOptionsBuilder builder, string database);

    private sealed record Received(string Path, IHeaderDictionary Headers, string Body);

    /// <summary>A receiver on loopback: <c>/ok/*</c> answers 204 after verifying with the subscription's secret, <c>/fail/*</c> 500, <c>/slow/*</c> after a pause.</summary>
    private sealed class Receiver : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private Receiver(WebApplication app, int port)
        {
            _app = app;
            Port = port;
        }

        public int Port { get; }

        public ConcurrentQueue<Received> Requests { get; } = new();

        public ConcurrentDictionary<string, string> Secrets { get; } = new();

        public ConcurrentQueue<string> Verified { get; } = new();

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public static async Task<Receiver> StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            var app = builder.Build();
            Receiver? receiver = null;
            app.MapPost("/{kind}/{name}", async (string kind, string name, HttpContext context) =>
            {
                using var reader = new StreamReader(context.Request.Body);
                var body = await reader.ReadToEndAsync();
                receiver!.Requests.Enqueue(new Received(kind + "/" + name, new HeaderDictionary(context.Request.Headers.ToDictionary(static h => h.Key, static h => h.Value)), body));
                if (receiver.Secrets.TryGetValue(name, out var secret))
                {
                    new StandardWebhook(secret, WebhookConfigurationOptions.StandardWebhooks).Verify(body, context.Request.Headers);
                    receiver.Verified.Enqueue(name);
                }

                if (kind == "slow")
                {
                    await receiver.Release.Task;
                }

                return kind == "fail" ? Results.StatusCode(500) : Results.NoContent();
            });
            await app.StartAsync();
            var port = new Uri(app.Urls.First()).Port;
            receiver = new Receiver(app, port);
            return receiver;
        }

        public string Url(string kind, string name) => $"http://127.0.0.1:{Port}/{kind}/{name}";

        public async ValueTask DisposeAsync()
        {
            Release.TrySetResult();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    private sealed class Environment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";

        public string ApplicationName { get; set; } = "webhooks-contract";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class WebhooksContractContext(DbContextOptions<WebhooksContractContext> options, ITenantContext tenant, IEnumerable<IModuleModel> models)
        : EolentDbContext(options, tenant, null, models);

    private ServiceProvider Instance(string database, int receiverPort, TimeProvider time, string keys)
    {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<ILoggerFactory, NullLoggerFactory>();
        services.AddSingleton(time);
        services.AddSingleton<IHostEnvironment>(new Environment());
        services.AddEolent(b => b.AddModule(new WebhooksModule(new WebhookOptions { RetryDelay = TimeSpan.FromMinutes(1), RequestTimeout = TimeSpan.FromSeconds(30) })));
        services.AddEolentTenancy();
        services.AddEolentData<WebhooksContractContext>((_, o) => UseProvider(o, database));
        services.AddEolentDataProtection(new EolentDataProtectionOptions { ApplicationName = "webhooks-contract", KeysPath = keys });
        services.AddEolentOutgoingAddresses(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Eolent:OutgoingAddresses:Exempt:0"] = $"127.0.0.1:{receiverPort}",
            ["Eolent:OutgoingAddresses:AllowHttp"] = "true",
        }).Build());
        return services.BuildServiceProvider();
    }

    private static async Task<SubscriptionWithSecret> SubscribeAsync(ServiceProvider host, string url, params string[] types)
    {
        using var tenant = AmbientTenantContext.Use(TenantA);
        await using var scope = host.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<WebhookAdministration>().CreateAsync(false, url, types.Length == 0 ? ["shop.order.*"] : types, CancellationToken.None);
    }

    private static async Task<EventEnvelope> PublishAsync(ServiceProvider host, string subject)
    {
        var envelope = new EventEnvelope
        {
            Id = Guid.CreateVersion7(),
            Source = "urn:eolent:module:shop",
            Type = "shop.order.created",
            Time = DateTimeOffset.UtcNow,
            Subject = subject,
            Data = JsonDocument.Parse("""{"number":"2026-1"}""").RootElement.Clone(),
            TenantId = TenantA,
            TraceParent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01",
            ActorType = ActorType.System,
        };
        using var tenant = AmbientTenantContext.Use(TenantA);
        await using var scope = host.CreateAsyncScope();
        await scope.ServiceProvider.GetServices<Eolent.Kernel.Outbox.IEventSubscriber>().OfType<WebhookFanOut>().Single().HandleAsync(envelope, CancellationToken.None);
        return envelope;
    }

    private static async Task<List<WebhookDeliveryView>> DeliveriesAsync(ServiceProvider host)
    {
        using var tenant = AmbientTenantContext.Use(TenantA);
        await using var scope = host.CreateAsyncScope();
        return [.. (await scope.ServiceProvider.GetRequiredService<WebhookAdministration>().ListDeliveriesAsync(false, [], [], 100, null, CancellationToken.None)).Items];
    }

    [Fact]
    public async Task A_delivery_is_a_signed_cloudevent_that_a_standard_webhooks_library_verifies_and_two_dispatchers_send_it_once()
    {
        await using var receiver = await Receiver.StartAsync();
        var database = Guid.NewGuid().ToString();
        var keys = Path.Combine(Path.GetTempPath(), "eolent-webhooks-contract-" + database);
        await using var one = Instance(database, receiver.Port, TimeProvider.System, keys);
        await using var two = Instance(database, receiver.Port, TimeProvider.System, keys);
        var subscription = await SubscribeAsync(one, receiver.Url("ok", "a"));
        receiver.Secrets["a"] = subscription.Secret;
        var envelope = await PublishAsync(one, "order-1");

        await Task.WhenAll(one.GetRequiredService<WebhookDispatcher>().RunOnceAsync(CancellationToken.None), two.GetRequiredService<WebhookDispatcher>().RunOnceAsync(CancellationToken.None));

        var request = Assert.Single(receiver.Requests);
        Assert.Equal(["a"], receiver.Verified);
        Assert.Equal(envelope.Id.ToString(), request.Headers["webhook-id"].ToString());
        Assert.StartsWith("application/cloudevents+json", request.Headers.ContentType.ToString(), StringComparison.Ordinal);
        var body = JsonDocument.Parse(request.Body).RootElement;
        Assert.Equal("shop.order.created", body.GetProperty("type").GetString());
        Assert.Equal(TenantA.ToString(), body.GetProperty("tenantid").GetString());
        Assert.Equal(WebhookDeliveryStatus.Succeeded, Assert.Single(await DeliveriesAsync(one)).Status);
    }

    [Fact]
    public async Task A_failing_receiver_is_retried_until_the_period_ends_then_the_subscription_is_paused_with_its_event()
    {
        await using var receiver = await Receiver.StartAsync();
        var database = Guid.NewGuid().ToString();
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        await using var host = Instance(database, receiver.Port, clock, Path.Combine(Path.GetTempPath(), "eolent-webhooks-contract-" + database));
        var subscription = await SubscribeAsync(host, receiver.Url("fail", "b"));
        await PublishAsync(host, "order-2");
        var dispatcher = host.GetRequiredService<WebhookDispatcher>();

        Assert.Equal(1, await dispatcher.RunOnceAsync(CancellationToken.None));
        var after = Assert.Single(await DeliveriesAsync(host));
        Assert.Equal(WebhookDeliveryStatus.Pending, after.Status);
        Assert.Equal(1, after.Attempts);
        Assert.Equal(500, after.LastStatus);
        Assert.Equal(0, await dispatcher.RunOnceAsync(CancellationToken.None));

        // Each attempt waits longer (capped at one hour); within three days and a bit, the delivery ends as failed and the subscription is paused.
        for (var i = 0; i < 200 && (await DeliveriesAsync(host))[0].Status == WebhookDeliveryStatus.Pending; i++)
        {
            clock.Advance(TimeSpan.FromHours(1));
            await dispatcher.RunOnceAsync(CancellationToken.None);
        }

        var failed = Assert.Single(await DeliveriesAsync(host));
        Assert.Equal(WebhookDeliveryStatus.Failed, failed.Status);
        Assert.True(failed.Attempts > 3);
        Assert.All(receiver.Requests, r => Assert.Equal(receiver.Requests.First().Headers["webhook-id"].ToString(), r.Headers["webhook-id"].ToString()));
        await using var scope = host.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<EolentDbContext>();
        Assert.False((await context.Set<WebhookSubscription>().IgnoreQueryFilters().SingleAsync(s => s.Id == subscription.Subscription.Id)).Active);
        var paused = Assert.Single(await context.Outbox.AsNoTracking().ToListAsync(), static r => r.Json.Contains("webhooks.subscription.paused", StringComparison.Ordinal));
        Assert.Contains(subscription.Subscription.Id.ToString(), paused.Json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_resend_carries_the_same_webhook_id()
    {
        await using var receiver = await Receiver.StartAsync();
        var database = Guid.NewGuid().ToString();
        await using var host = Instance(database, receiver.Port, TimeProvider.System, Path.Combine(Path.GetTempPath(), "eolent-webhooks-contract-" + database));
        await SubscribeAsync(host, receiver.Url("ok", "c"));
        await PublishAsync(host, "order-3");
        await host.GetRequiredService<WebhookDispatcher>().RunOnceAsync(CancellationToken.None);
        var delivery = Assert.Single(await DeliveriesAsync(host));

        using (AmbientTenantContext.Use(TenantA))
        {
            await using var scope = host.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<WebhookAdministration>().ResendAsync(false, delivery.Id, CancellationToken.None);
        }

        await host.GetRequiredService<WebhookDispatcher>().RunOnceAsync(CancellationToken.None);

        Assert.Equal(2, receiver.Requests.Count);
        Assert.Single(receiver.Requests.Select(static r => r.Headers["webhook-id"].ToString()).Distinct());
    }

    [Fact]
    public async Task A_slow_receiver_holds_up_only_its_own_subscription()
    {
        await using var receiver = await Receiver.StartAsync();
        var database = Guid.NewGuid().ToString();
        await using var host = Instance(database, receiver.Port, TimeProvider.System, Path.Combine(Path.GetTempPath(), "eolent-webhooks-contract-" + database));
        await SubscribeAsync(host, receiver.Url("slow", "d"));
        await SubscribeAsync(host, receiver.Url("ok", "e"));
        await PublishAsync(host, "order-4");
        var dispatcher = host.GetRequiredService<WebhookDispatcher>();

        var round = dispatcher.RunOnceAsync(CancellationToken.None);
        for (var i = 0; i < 100 && !receiver.Requests.Any(static r => r.Path == "ok/e"); i++)
        {
            await Task.Delay(50);
        }

        Assert.Contains(receiver.Requests, static r => r.Path == "ok/e");
        Assert.False(round.IsCompleted);

        // While the slow one is in flight, a second round does not send another delivery of that subscription.
        await PublishAsync(host, "order-5");
        await dispatcher.RunOnceAsync(CancellationToken.None);
        Assert.Single(receiver.Requests, static r => r.Path == "slow/d");

        receiver.Release.TrySetResult();
        await round;
    }
}
