using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Jobs.Api;
using Eolent.Kernel.Data;
using Eolent.Kernel.Events;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Tenants;
using Eolent.Shared.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eolent.Kafka.DataContract;

/// <summary>
/// The Kafka module on a real database without a broker (spec/kafka.md): what goes out is stored with its entry and written by the job, what comes in is refused or stored once and handed to the
/// subscribers of its type in its tenant, and nothing of one tenant reaches another. The broker itself is covered by the conformance suite and the client tests.
/// </summary>
public abstract class KafkaDataContract
{
    private static readonly Guid TenantA = Guid.Parse("6b1f0f7e-0000-4000-8000-00000000000a");
    private static readonly Guid TenantB = Guid.Parse("c2d4e6f8-0000-4000-8000-00000000000b");
    private static readonly Guid Suspended = Guid.Parse("c2d4e6f8-0000-4000-8000-00000000000c");
    private static readonly DateTimeOffset Start = new(2026, 12, 30, 10, 0, 0, TimeSpan.Zero);

    private static readonly KafkaTopicIn Trusted = new() { Name = "probe.in", Trusted = true };
    private static readonly KafkaTopicIn OfTenantA = new() { Name = "probe.in.a", Tenant = TenantA };

    /// <summary>Configures the provider for the database called <paramref name="database"/>, creating the database and its schema when the provider needs it.</summary>
    protected abstract void UseProvider(DbContextOptionsBuilder builder, string database);

    [Fact]
    public async Task A_chosen_event_is_stored_once_and_written_by_the_job_with_its_key()
    {
        var sender = new Sender();
        await using var host = Instance(Guid.NewGuid().ToString(), new ManualClock(Start), sender, new Probe());
        var chosen = Envelope(TenantA, "shop.thing.changed", "thing-1");

        await PublishAsync(host, chosen);
        await PublishAsync(host, chosen);
        await PublishAsync(host, Envelope(TenantA, "other.thing.changed", "thing-2"));
        await PublishAsync(host, Envelope(null, "shop.thing.changed", "thing-3"));
        Assert.Single(await MessagesAsync(host));
        await TickAsync(host);

        var sent = Assert.Single(sender.Sent);
        Assert.Equal(("probe.out", $"{TenantA:D}/thing-1", chosen.ToJson()), (sent.Topic, sent.Key, sent.Value));
        Assert.Empty(await MessagesAsync(host));
    }

    [Fact]
    public async Task A_write_that_fails_every_attempt_keeps_the_message_as_long_as_ended_runs_are_kept()
    {
        var time = new ManualClock(Start);
        var sender = new Sender { Fails = true };
        await using var host = Instance(Guid.NewGuid().ToString(), time, sender, new Probe());
        await PublishAsync(host, Envelope(TenantA, "shop.thing.changed", null));

        for (var attempt = 0; attempt < 10; attempt++)
        {
            await TickAsync(host);
            time.Advance(TimeSpan.FromDays(1));
        }

        var row = Assert.Single(await MessagesAsync(host));
        Assert.NotNull(row.FailedAt);
        await PruneAsync(host);
        Assert.Single(await MessagesAsync(host));
        time.Advance(TimeSpan.FromDays(31));
        await PruneAsync(host);
        Assert.Empty(await MessagesAsync(host));
    }

    [Fact]
    public async Task An_accepted_message_is_handled_once_in_its_tenant_by_the_subscribers_of_its_type()
    {
        var probe = new Probe();
        await using var host = Instance(Guid.NewGuid().ToString(), new ManualClock(Start), new Sender(), probe);
        var message = Message(TenantA);

        Assert.Equal(IntakeOutcome.Accepted, (await AcceptAsync(host, Trusted, message)).Outcome);
        Assert.Equal(IntakeOutcome.Repeated, (await AcceptAsync(host, Trusted, message)).Outcome);
        await TickAsync(host);
        await TickAsync(host);

        var handled = Assert.Single(probe.Handled);
        Assert.Equal((TenantA, TenantA, ActorType.System, "kafka:probe.in"), (handled.Ambient, handled.Envelope.TenantId, handled.Envelope.ActorType, handled.Component));
        Assert.Null(handled.Envelope.ActorId);
        Assert.Equal(0, probe.ByEveryType);
        Assert.Empty(await MessagesAsync(host));
        Assert.Equal(IntakeOutcome.Repeated, (await AcceptAsync(host, Trusted, message)).Outcome);
    }

    [Fact]
    public async Task A_topic_of_one_tenant_refuses_a_message_of_another_tenant()
    {
        var probe = new Probe();
        await using var host = Instance(Guid.NewGuid().ToString(), new ManualClock(Start), new Sender(), probe);

        var result = await AcceptAsync(host, OfTenantA, Message(TenantB));
        await TickAsync(host);

        Assert.Equal((IntakeOutcome.Refused, "it names another tenant than the topic's"), (result.Outcome, result.Reason));
        Assert.Empty(await MessagesAsync(host));
        Assert.Empty(probe.Handled);

        // Without a tenant the message is the topic's tenant's.
        Assert.Equal(IntakeOutcome.Accepted, (await AcceptAsync(host, OfTenantA, Message(null))).Outcome);
        await TickAsync(host);
        Assert.Equal(TenantA, Assert.Single(probe.Handled).Ambient);
    }

    [Fact]
    public async Task What_the_rules_refuse_is_not_stored()
    {
        await using var host = Instance(Guid.NewGuid().ToString(), new ManualClock(Start), new Sender(), new Probe());
        var refused = new[]
        {
            Message(null),
            Message(Guid.NewGuid()),
            Message(Suspended),
            Message(TenantA, source: "urn:eolent:module:identity"),
            Message(TenantA, source: "URN:Eolent:module:identity"),
            Message(TenantA, source: "urn:eolent%3Amodule%3Aidentity"),
            Message(TenantA, source: "urn%3Aeolent%3Amodule:identity"),
            Message(TenantA, source: "%55rn:%45olent:module:identity"),
            With(Message(TenantA), "data_base64", "eyJtYXJrZXIiOiJtIn0="),
            With(Without(Message(TenantA), "data"), "data_base64", "eyJtYXJrZXIiOiJtIn0="),
            Message(TenantA, type: "shop.thing.changed"),
            Message(TenantA, id: ""),
            Encoding.UTF8.GetBytes("not json"),
            Encoding.UTF8.GetBytes("[1]"),
            new byte[300 * 1024],
        };

        foreach (var message in refused)
        {
            var result = await AcceptAsync(host, Trusted, message);
            Assert.True(result.Outcome == IntakeOutcome.Refused, Encoding.UTF8.GetString(message.AsSpan(0, Math.Min(message.Length, 200))));
        }

        Assert.Empty(await MessagesAsync(host));
    }

    [Fact]
    public async Task The_same_id_counts_as_new_after_the_window_and_from_another_source()
    {
        var time = new ManualClock(Start);
        await using var host = Instance(Guid.NewGuid().ToString(), time, new Sender(), new Probe());

        Assert.Equal(IntakeOutcome.Accepted, (await AcceptAsync(host, Trusted, Message(TenantA, id: "1"))).Outcome);
        Assert.Equal(IntakeOutcome.Accepted, (await AcceptAsync(host, Trusted, Message(TenantA, id: "1", source: "urn:example:other"))).Outcome);
        Assert.Equal(IntakeOutcome.Accepted, (await AcceptAsync(host, Trusted, Message(TenantB, id: "1"))).Outcome);
        await TickAsync(host);
        time.Advance(TimeSpan.FromDays(6));
        Assert.Equal(IntakeOutcome.Repeated, (await AcceptAsync(host, Trusted, Message(TenantA, id: "1"))).Outcome);
        time.Advance(TimeSpan.FromDays(2));
        Assert.Equal(IntakeOutcome.Accepted, (await AcceptAsync(host, Trusted, Message(TenantA, id: "1"))).Outcome);
    }

    [Fact]
    public async Task Of_one_message_read_many_times_at_once_exactly_one_is_stored()
    {
        await using var host = Instance(Guid.NewGuid().ToString(), new ManualClock(Start), new Sender(), new Probe());
        var message = Message(TenantA);

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => AcceptAsync(host, Trusted, message))));

        Assert.Equal(1, results.Count(static r => r.Outcome == IntakeOutcome.Accepted));
        Assert.Single(await MessagesAsync(host));
    }

    private static byte[] Message(Guid? tenant, string? id = null, string source = "urn:example:partner", string type = "partner.thing.happened")
    {
        var message = new Dictionary<string, object> { ["specversion"] = "1.0", ["id"] = id ?? Guid.NewGuid().ToString(), ["source"] = source, ["type"] = type, ["data"] = new { marker = "m" }, ["actorid"] = Guid.NewGuid() };
        if (tenant is { } named)
        {
            message["tenantid"] = named;
        }

        return JsonSerializer.SerializeToUtf8Bytes(message);
    }

    private static byte[] With(byte[] message, string name, string value)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(message)!.AsObject();
        node[name] = value;
        return Encoding.UTF8.GetBytes(node.ToJsonString());
    }

    private static byte[] Without(byte[] message, string name)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(message)!.AsObject();
        node.Remove(name);
        return Encoding.UTF8.GetBytes(node.ToJsonString());
    }

    private static EventEnvelope Envelope(Guid? tenant, string type, string? subject) => new()
    {
        Id = Guid.CreateVersion7(),
        Source = "urn:eolent:module:shop",
        Type = type,
        Time = Start,
        Subject = subject,
        Data = JsonDocument.Parse("""{"name":"x"}""").RootElement.Clone(),
        TenantId = tenant,
        TraceParent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01",
        ActorType = ActorType.System,
    };

    private static async Task PublishAsync(ServiceProvider host, EventEnvelope envelope)
    {
        using var tenant = AmbientTenantContext.Use(envelope.TenantId);
        await using var scope = host.CreateAsyncScope();
        await scope.ServiceProvider.GetServices<IEventSubscriber>().OfType<KafkaSubscriber>().Single().HandleAsync(envelope, CancellationToken.None);
    }

    private static Task<IntakeResult> AcceptAsync(ServiceProvider host, KafkaTopicIn topic, byte[] message)
        => host.GetRequiredService<KafkaIntake>().AcceptAsync(topic, message, CancellationToken.None);

    private static async Task TickAsync(ServiceProvider host)
    {
        var scheduler = host.GetRequiredService<JobScheduler>();
        await scheduler.TickAsync(CancellationToken.None);
        await scheduler.WhenIdleAsync();
    }

    private static async Task PruneAsync(ServiceProvider host)
    {
        await using var scope = host.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<KafkaPruner>().PruneAsync(CancellationToken.None);
    }

    private static async Task<List<KafkaMessageRow>> MessagesAsync(ServiceProvider host)
    {
        await using var scope = host.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<EolentDbContext>().Set<KafkaMessageRow>().AsNoTracking().ToListAsync();
    }

    private ServiceProvider Instance(string database, TimeProvider time, Sender sender, Probe probe)
    {
        var options = new KafkaOptions { Brokers = "localhost:9092", SecurityProtocol = "Plaintext", TopicOut = "probe.out", ConsumerGroup = "probe" };
        options.EventTypes.Add("shop.*");
        options.TopicsIn.Add(Trusted);
        options.TopicsIn.Add(OfTenantA);
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<ILoggerFactory, NullLoggerFactory>();
        services.AddSingleton(time);
        services.AddSingleton<IKafkaSender>(sender);
        services.AddSingleton<ITenantDirectory, Tenants>();
        services.AddSingleton<IActiveTenantList, Tenants>();
        services.AddSingleton(probe);
        services.AddScoped<IEventSubscriber, ByType>();
        services.AddScoped<IEventSubscriber, ByEveryType>();
        services.AddEolent(modules =>
        {
            modules.AddModule(new JobsModule());
            modules.AddModule(new KafkaModule(options));
            modules.AddModule(new ShopModule());
        });
        services.AddEolentTenancy();
        services.AddEolentData<KafkaContractContext>((_, o) => UseProvider(o, database));
        services.AddEolentJobs();
        return services.BuildServiceProvider();
    }

    private sealed class KafkaContractContext(DbContextOptions<KafkaContractContext> options, ITenantContext tenant, IEnumerable<IModuleModel> models)
        : EolentDbContext(options, tenant, null, models);

    private sealed class Sender : IKafkaSender
    {
        public bool Fails { get; set; }

        public ConcurrentQueue<(string Topic, string Key, string Value)> Sent { get; } = new();

        public Task SendAsync(string topic, string key, byte[] value, CancellationToken cancellationToken)
        {
            if (Fails)
            {
                throw new InvalidOperationException("The broker does not answer.");
            }

            Sent.Enqueue((topic, key, Encoding.UTF8.GetString(value)));
            return Task.CompletedTask;
        }
    }

    private sealed class Probe
    {
        public ConcurrentQueue<(Guid? Ambient, EventEnvelope Envelope, string? Component)> Handled { get; } = new();

        public int ByEveryType;
    }

    private sealed class ByType(Probe probe, ITenantContext tenant, IEventContextAccessor context) : IEventSubscriber
    {
        public IReadOnlyCollection<string> EventTypes { get; } = ["partner.thing.happened"];

        public Task HandleAsync(EventEnvelope envelope, CancellationToken cancellationToken)
        {
            probe.Handled.Enqueue((tenant.CurrentTenantId, envelope, context.Current.ActorExtensions?["x-component"]));
            return Task.CompletedTask;
        }
    }

    private sealed class ByEveryType(Probe probe) : IEventSubscriber
    {
        public IReadOnlyCollection<string> EventTypes { get; } = [OutboxSubscriptions.AllTypes];

        public Task HandleAsync(EventEnvelope envelope, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref probe.ByEveryType);
            return Task.CompletedTask;
        }
    }

    private sealed class Tenants : ITenantDirectory, IActiveTenantList
    {
        public Task<TenantInfo?> FindByIdAsync(Guid id, CancellationToken cancellationToken)
            => Task.FromResult(id == TenantA || id == TenantB ? new TenantInfo(id, "t", TenantStatus.Active) : id == Suspended ? new TenantInfo(id, "s", TenantStatus.Suspended) : null);

        public Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(null);

        public Task<IReadOnlyList<Guid>> ListActiveAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Guid>>([TenantA, TenantB]);
    }

    private sealed class ShopModule : EolentModule
    {
        public override ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(
            """
            {
              "manifestVersion": "0.2",
              "name": "shop",
              "version": "0.1.0",
              "entities": [ { "name": "Thing", "tenancy": "tenantScoped", "auditing": false } ],
              "events": [ { "name": "shop.thing.changed", "direction": "publishes", "entity": "Thing" } ]
            }
            """,
            "shop",
            options);

        public override void ConfigureServices(IServiceCollection services)
        {
        }
    }
}
