using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.Kafka;

namespace Eolent.Kafka.Tests;

[Trait("Category", "Database")]
public sealed class KafkaBrokerTests
{
    [Fact]
    public async Task A_record_written_to_a_real_broker_has_its_key_value_and_content_type()
    {
        await using var broker = new KafkaBuilder("apache/kafka:4.1.1").Build();
        await broker.StartAsync();
        var options = new KafkaOptions { Brokers = broker.GetBootstrapAddress(), SecurityProtocol = "Plaintext" };
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = options.Brokers }).Build();
        await admin.CreateTopicsAsync([new TopicSpecification { Name = "out", NumPartitions = 1, ReplicationFactor = 1 }]);
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var sender = new ConfluentSender(options, services.GetRequiredService<IServiceScopeFactory>());

        await sender.SendAsync("out", "tenant/subject", Encoding.UTF8.GetBytes("{}"), CancellationToken.None);

        using var consumer = new ConsumerBuilder<string, string>(new ConsumerConfig { BootstrapServers = options.Brokers, GroupId = "check", AutoOffsetReset = AutoOffsetReset.Earliest }).Build();
        consumer.Subscribe("out");
        var record = consumer.Consume(TimeSpan.FromSeconds(60));
        Assert.NotNull(record);
        Assert.Equal(("tenant/subject", "{}"), (record.Message.Key, record.Message.Value));
        Assert.Equal("application/cloudevents+json", Encoding.UTF8.GetString(record.Message.Headers.GetLastBytes("content-type")));
    }
}
