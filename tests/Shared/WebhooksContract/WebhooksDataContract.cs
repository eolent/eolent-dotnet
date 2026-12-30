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
using Eolent.Kernel.Settings;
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

        /// <summary><c>/hold/*</c> waits for this, when set, and answers <see cref="HoldStatus"/>.</summary>
        public TaskCompletionSource? Gate { get; set; }

        public int HoldStatus { get; set; } = StatusCodes.Status204NoContent;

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

                if (kind == "hold")
                {
                    var status = receiver.HoldStatus;
                    if (receiver.Gate is { } gate)
                    {
                        await gate.Task;
                        status = receiver.HoldStatus;
                    }

                    return Results.StatusCode(status);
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
            Gate?.TrySetResult();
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

    private sealed class Warnings : ILogger<LegacySecretCheck>
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Enqueue(formatter(state, exception));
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

    [Theory]
    [InlineData("load", 0)]
    [InlineData("importer", 1)]
    public async Task The_audit_entry_of_a_load_is_not_delivered(string component, int deliveries)
    {
        var database = Guid.NewGuid().ToString();
        var keys = Path.Combine(Path.GetTempPath(), "eolent-webhooks-contract-" + database);
        await using var host = Instance(database, 9, TimeProvider.System, keys);
        await SubscribeAsync(host, "http://127.0.0.1:9/audit", "audit.*");
        var envelope = new EventEnvelope
        {
            Id = Guid.CreateVersion7(),
            Source = "urn:eolent:module:audit",
            Type = "audit.entry.recorded",
            Time = DateTimeOffset.UtcNow,
            Subject = "1",
            Data = JsonDocument.Parse("{\"actor\":{\"type\":\"system\",\"x-component\":\"" + component + "\"}}").RootElement.Clone(),
            TenantId = TenantA,
            TraceParent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01",
            ActorType = ActorType.System,
        };
        using (AmbientTenantContext.Use(TenantA))
        {
            await using var scope = host.CreateAsyncScope();
            await scope.ServiceProvider.GetServices<Eolent.Kernel.Outbox.IEventSubscriber>().OfType<WebhookFanOut>().Single().HandleAsync(envelope, CancellationToken.None);
        }

        Assert.Equal(deliveries, (await DeliveriesAsync(host)).Count);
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

    private static async Task<WebhookDeliveryView> ResendAsync(ServiceProvider host, Guid delivery)
    {
        using var tenant = AmbientTenantContext.Use(TenantA);
        await using var scope = host.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<WebhookAdministration>().ResendAsync(false, delivery, CancellationToken.None);
    }

    private static async Task ReceivedAsync(Receiver receiver, int count)
    {
        for (var i = 0; i < 200 && receiver.Requests.Count < count; i++)
        {
            await Task.Delay(50);
        }

        Assert.Equal(count, receiver.Requests.Count);
    }

    // Whole seconds, which every database keeps exactly.
    private static ManualClock WholeSecondClock() => new(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));

    [Theory]
    [InlineData(204, false)] // the attempt succeeds
    [InlineData(500, false)] // it fails and would be retried later
    [InlineData(500, true)] // it fails as the last one of the retry period
    public async Task A_resend_during_an_attempt_queues_the_delivery_again(int status, bool periodEnds)
    {
        await using var receiver = await Receiver.StartAsync();
        var database = Guid.NewGuid().ToString();
        var clock = WholeSecondClock();
        await using var host = Instance(database, receiver.Port, clock, Path.Combine(Path.GetTempPath(), "eolent-webhooks-contract-" + database));
        await SubscribeAsync(host, receiver.Url("hold", "r"));
        await PublishAsync(host, "order-8");
        var dispatcher = host.GetRequiredService<WebhookDispatcher>();
        receiver.HoldStatus = status;
        receiver.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var round = dispatcher.RunOnceAsync(CancellationToken.None);
        await ReceivedAsync(receiver, 1);
        var delivery = Assert.Single(await DeliveriesAsync(host));

        clock.Advance(TimeSpan.FromSeconds(1));
        var resentAt = clock.GetUtcNow();
        // Twice during the same attempt: one more delivery, not two.
        Assert.Equal(WebhookDeliveryStatus.Delivering, (await ResendAsync(host, delivery.Id)).Status);
        Assert.Equal(WebhookDeliveryStatus.Delivering, (await ResendAsync(host, delivery.Id)).Status);
        // While it is in flight, no second attempt starts.
        Assert.Equal(0, await dispatcher.RunOnceAsync(CancellationToken.None));
        clock.Advance(periodEnds ? TimeSpan.FromDays(4) : TimeSpan.FromSeconds(1));
        receiver.Gate.SetResult();
        await round;
        receiver.Gate = null;

        var queued = Assert.Single(await DeliveriesAsync(host));
        Assert.Equal(WebhookDeliveryStatus.Pending, queued.Status);
        Assert.Equal(1, queued.Attempts);
        Assert.Equal(resentAt, queued.NextAttemptAt);
        // Moving the clock past the retry period also runs out the request's time limit, so that attempt ends without a status.
        Assert.Equal(periodEnds ? null : status, queued.LastStatus);
        Assert.Equal(status == 204, queued.LastError is null);

        // A subscription that had only just started to fail is not paused, so the resent delivery goes out now.
        receiver.HoldStatus = 204;
        Assert.Equal(1, await dispatcher.RunOnceAsync(CancellationToken.None));
        Assert.Equal(0, await dispatcher.RunOnceAsync(CancellationToken.None));
        Assert.Equal(2, receiver.Requests.Count);
        Assert.Single(receiver.Requests.Select(static r => r.Headers["webhook-id"].ToString()).Distinct());
        Assert.Equal(WebhookDeliveryStatus.Succeeded, Assert.Single(await DeliveriesAsync(host)).Status);
    }

    [Fact]
    public async Task A_resend_during_an_attempt_survives_the_takeover_of_a_stopped_instance()
    {
        await using var receiver = await Receiver.StartAsync();
        var database = Guid.NewGuid().ToString();
        var clock = WholeSecondClock();
        await using var host = Instance(database, receiver.Port, clock, Path.Combine(Path.GetTempPath(), "eolent-webhooks-contract-" + database));
        await SubscribeAsync(host, receiver.Url("hold", "s"));
        await PublishAsync(host, "order-9");
        var dispatcher = host.GetRequiredService<WebhookDispatcher>();
        receiver.HoldStatus = 500;
        Assert.Equal(1, await dispatcher.RunOnceAsync(CancellationToken.None));

        // Shortly before the retry period ends an attempt is in flight, the delivery is resent, and the instance stops.
        clock.Advance(TimeSpan.FromDays(3) - TimeSpan.FromHours(1));
        receiver.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stopping = new CancellationTokenSource();
        var round = dispatcher.RunOnceAsync(stopping.Token);
        await ReceivedAsync(receiver, 2);
        await ResendAsync(host, Assert.Single(await DeliveriesAsync(host)).Id);
        await stopping.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => round);
        receiver.Gate.SetResult();
        receiver.Gate = null;

        // The hold expires after the first retry period would have ended: the attempt that takes over fails, and the delivery has the new period that the resend gave it.
        clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal(1, await dispatcher.RunOnceAsync(CancellationToken.None));
        var after = Assert.Single(await DeliveriesAsync(host));
        Assert.Equal(WebhookDeliveryStatus.Pending, after.Status);
        Assert.Equal(2, after.Attempts);
        Assert.Equal(3, receiver.Requests.Count);
    }

    [Theory]
    [InlineData(204, false)]
    [InlineData(500, false)]
    [InlineData(204, true)] // resent during the attempt that took over
    public async Task The_late_end_of_a_taken_over_attempt_changes_nothing(int lateStatus, bool resend)
    {
        await using var receiver = await Receiver.StartAsync();
        var database = Guid.NewGuid().ToString();
        var keys = Path.Combine(Path.GetTempPath(), "eolent-webhooks-contract-" + database);
        // Two instances with clocks of their own: the first stalls (its time does not pass), the second is past the first one's hold. Ticks finer than a microsecond, which PostgreSql does not keep.
        var start = WholeSecondClock().GetUtcNow().AddTicks(7);
        var later = new ManualClock(start.AddSeconds(61));
        await using var stalled = Instance(database, receiver.Port, new ManualClock(start), keys);
        await using var other = Instance(database, receiver.Port, later, keys);
        await SubscribeAsync(other, receiver.Url("hold", "u"));
        await PublishAsync(stalled, "order-11");

        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.Gate = first;
        var late = stalled.GetRequiredService<WebhookDispatcher>().RunOnceAsync(CancellationToken.None);
        await ReceivedAsync(receiver, 1);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.Gate = second;
        var takeover = other.GetRequiredService<WebhookDispatcher>().RunOnceAsync(CancellationToken.None);
        await ReceivedAsync(receiver, 2);
        var delivery = Assert.Single(await DeliveriesAsync(other));
        if (resend)
        {
            await ResendAsync(other, delivery.Id);
        }

        receiver.HoldStatus = lateStatus;
        first.SetResult();
        Assert.Equal(1, await late);

        var untouched = Assert.Single(await DeliveriesAsync(other));
        int records;
        await using (var scope = other.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<EolentDbContext>();
            records = await context.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS \"Value\" FROM eolent_webhook_health").SingleAsync();
        }

        // Everything is read before the second attempt is let go, and asserted after it: a failed assertion must not leave a request in flight.
        receiver.HoldStatus = 500;
        second.SetResult();
        Assert.Equal(1, await takeover);
        receiver.Gate = null;

        Assert.Equal(WebhookDeliveryStatus.Delivering, untouched.Status);
        Assert.Equal(0, untouched.Attempts);
        Assert.Null(untouched.LastStatus);
        Assert.Equal(0, records);

        var ended = Assert.Single(await DeliveriesAsync(other));
        Assert.Equal(WebhookDeliveryStatus.Pending, ended.Status);
        Assert.Equal(1, ended.Attempts);
        Assert.Equal(500, ended.LastStatus);
        // Resent: due at the time of the resend. Else after the first wait.
        Assert.Equal(resend ? 0 : 60, Math.Round((ended.NextAttemptAt!.Value - later.GetUtcNow()).TotalSeconds));
    }

    [Fact]
    public async Task A_resend_of_a_failed_delivery_makes_it_due_at_once()
    {
        await using var receiver = await Receiver.StartAsync();
        var database = Guid.NewGuid().ToString();
        var clock = WholeSecondClock();
        await using var host = Instance(database, receiver.Port, clock, Path.Combine(Path.GetTempPath(), "eolent-webhooks-contract-" + database));
        await SubscribeAsync(host, receiver.Url("hold", "t"));
        await PublishAsync(host, "order-10");
        var dispatcher = host.GetRequiredService<WebhookDispatcher>();
        receiver.HoldStatus = 500;
        receiver.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var round = dispatcher.RunOnceAsync(CancellationToken.None);
        await ReceivedAsync(receiver, 1);
        clock.Advance(TimeSpan.FromDays(4));
        receiver.Gate.SetResult();
        await round;
        var failed = Assert.Single(await DeliveriesAsync(host));
        Assert.Equal(WebhookDeliveryStatus.Failed, failed.Status);

        var resent = await ResendAsync(host, failed.Id);

        Assert.Equal(WebhookDeliveryStatus.Pending, resent.Status);
        Assert.Equal(clock.GetUtcNow(), resent.NextAttemptAt);
        Assert.Equal(1, resent.Attempts);
    }

    [Fact]
    public async Task Secrets_written_under_the_old_purpose_are_moved_to_the_record_purpose()
    {
        await using var receiver = await Receiver.StartAsync();
        var database = Guid.NewGuid().ToString();
        await using var host = Instance(database, receiver.Port, TimeProvider.System, Path.Combine(Path.GetTempPath(), "eolent-webhooks-contract-" + database));
        var first = await SubscribeAsync(host, receiver.Url("ok", "f"));
        var second = await SubscribeAsync(host, receiver.Url("ok", "g"));
        receiver.Secrets["f"] = first.Secret;
        receiver.Secrets["g"] = second.Secret;
        var protector = host.GetRequiredService<ISecretProtector>();
        var column = WebhookSecrets.Current(host: false);

        // As the release before wrote them: one purpose for every row.
        using (AmbientTenantContext.Use(TenantA))
        {
            await using var scope = host.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<EolentDbContext>();
            foreach (var row in await context.Set<WebhookSubscription>().IgnoreQueryFilters().ToListAsync())
            {
                row.Secret = protector.Protect(SecretPurposes.WebhookSubscription, row.Id == first.Subscription.Id ? first.Secret : second.Secret);
            }

            await context.SaveChangesAsync();
        }

        var warnings = new Warnings();
        var startup = new LegacySecretCheck(host.GetRequiredService<IServiceScopeFactory>(), host.GetServices<SecretColumn>(), warnings);
        await startup.CheckAsync(CancellationToken.None);
        Assert.Contains(warnings.Lines, static l => l.StartsWith("2 values of the secret webhooks.WebhookSubscription.Secret are still on a legacy purpose", StringComparison.Ordinal));

        // While the legacy purpose is read, a legacy text is accepted in any column of any row: all of them had that purpose. A record text is not (below).
        var shared = protector.Protect(SecretPurposes.WebhookSubscription, first.Secret);
        Assert.Equal(first.Secret, host.GetRequiredService<RecordSecret>().Reveal(WebhookSecrets.Previous(host: false), first.Subscription.Id, shared));

        // Read through the fallback until the rows are rewritten.
        await PublishAsync(host, "order-6");
        await host.GetRequiredService<WebhookDispatcher>().RunOnceAsync(CancellationToken.None);
        Assert.Equal(["f", "g"], receiver.Verified.Order());

        await using var check = host.CreateAsyncScope();
        var rows = ActivatorUtilities.CreateInstance<SecretColumnRows>(check.ServiceProvider);
        Assert.Equal(new SecretColumnCount(2, 0), await rows.CountLegacyAsync(column, 1, CancellationToken.None));
        var versions = await check.ServiceProvider.GetRequiredService<EolentDbContext>().Set<WebhookSubscription>().IgnoreQueryFilters().AsNoTracking().ToDictionaryAsync(static s => s.Id, static s => s.Version);
        using (AmbientTenantContext.Use(TenantA))
        {
            Assert.Equal(new SecretColumnResult(2, 0), await rows.ReencryptAsync(column, 1, CancellationToken.None));
            Assert.Equal(new SecretColumnResult(0, 0), await rows.ReencryptAsync(column, 1, CancellationToken.None));
        }

        Assert.Equal(new SecretColumnCount(0, 0), await rows.CountLegacyAsync(column, 1, CancellationToken.None));
        var after = await check.ServiceProvider.GetRequiredService<EolentDbContext>().Set<WebhookSubscription>().IgnoreQueryFilters().AsNoTracking().ToListAsync();
        Assert.All(after, s => Assert.Equal(versions[s.Id], s.Version));
        var secrets = check.ServiceProvider.GetRequiredService<RecordSecret>();
        var one = after.Single(s => s.Id == first.Subscription.Id);
        var two = after.Single(s => s.Id == second.Subscription.Id);
        Assert.Equal(first.Secret, secrets.Reveal(column, one.Id, one.Secret));
        // A protected text copied to another row cannot be read there.
        Assert.Null(secrets.Reveal(column, two.Id, one.Secret));
        Assert.Null(secrets.Reveal(WebhookSecrets.Previous(host: false), one.Id, one.Secret));
        warnings.Lines.Clear();
        await startup.CheckAsync(CancellationToken.None);
        Assert.Empty(warnings.Lines);
    }

    [Fact]
    public async Task An_unreadable_current_secret_fails_the_delivery_although_the_previous_one_is_still_valid()
    {
        await using var receiver = await Receiver.StartAsync();
        var database = Guid.NewGuid().ToString();
        await using var host = Instance(database, receiver.Port, TimeProvider.System, Path.Combine(Path.GetTempPath(), "eolent-webhooks-contract-" + database));
        var created = await SubscribeAsync(host, receiver.Url("ok", "h"));
        using (AmbientTenantContext.Use(TenantA))
        {
            await using var scope = host.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<WebhookAdministration>().RotateAsync(false, created.Subscription.Id, CancellationToken.None);
            var context = scope.ServiceProvider.GetRequiredService<EolentDbContext>();
            var row = await context.Set<WebhookSubscription>().IgnoreQueryFilters().SingleAsync(s => s.Id == created.Subscription.Id);
            row.Secret = "damaged";
            await context.SaveChangesAsync();
        }

        await PublishAsync(host, "order-7");
        await host.GetRequiredService<WebhookDispatcher>().RunOnceAsync(CancellationToken.None);

        Assert.Empty(receiver.Requests);
        Assert.Contains("cannot be decrypted", Assert.Single(await DeliveriesAsync(host)).LastError!, StringComparison.Ordinal);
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
