using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Manifests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eolent.Kafka.Tests;

public sealed class KafkaTests
{
    [Fact]
    public void The_manifest_declares_the_two_queued_jobs_and_the_password()
    {
        var manifest = new KafkaModule(new KafkaOptions()).LoadManifest(new ManifestOptions());

        Assert.Equal(["Kafka.Messages.Send", "Kafka.Messages.Handle"], manifest.Jobs.Select(static j => j.Name));
        Assert.All(manifest.Jobs, static j => Assert.Equal("Kafka.Messages.Retry", j.RunPermission));
        Assert.Equal("Kafka.Sasl.Password", Assert.Single(manifest.Settings).Name);
    }

    [Fact]
    public void Settings_are_read_from_their_section_and_inconsistent_ones_are_refused()
    {
        var tenant = Guid.NewGuid();
        var options = KafkaOptions.From(new ConfigurationBuilder().AddInMemoryCollection(new System.Collections.Generic.Dictionary<string, string?>
        {
            ["Eolent:Kafka:Brokers"] = "broker:9093",
            ["Eolent:Kafka:TopicOut"] = "out",
            ["Eolent:Kafka:EventTypes:0"] = "shop.*",
            ["Eolent:Kafka:ConsumerGroup"] = "app",
            ["Eolent:Kafka:TopicsIn:0:Name"] = "trusted",
            ["Eolent:Kafka:TopicsIn:0:Trusted"] = "true",
            ["Eolent:Kafka:TopicsIn:1:Name"] = "partner",
            ["Eolent:Kafka:TopicsIn:1:Tenant"] = tenant.ToString(),
        }).Build());

        Assert.Empty(options.Problems());
        Assert.True(options.Chooses("shop.order.created"));
        Assert.False(options.Chooses("shopping.order.created"));
        Assert.Equal(tenant, options.TopicsIn[1].Tenant);

        // Neither trusted nor of a tenant, both, a broken id, no event types, the topic out read back.
        options.TopicsIn.Add(new KafkaTopicIn { Name = "open" });
        options.TopicsIn.Add(new KafkaTopicIn { Name = "both", Trusted = true, Tenant = tenant });
        options.TopicsIn.Add(new KafkaTopicIn { Name = "out", Trusted = true });
        options.EventTypes.Clear();
        Assert.Equal(4, options.Problems().Count);
        Assert.Throws<InvalidOperationException>(() => new KafkaModule(options));
    }

    [Fact]
    public void Nothing_configured_is_consistent() => Assert.Empty(new KafkaOptions().Problems());

    [Fact]
    public async Task A_connection_without_tls_is_refused_outside_development()
    {
        var options = new KafkaOptions { Brokers = "broker:9092", SecurityProtocol = "Plaintext" };

        await Assert.ThrowsAsync<InvalidOperationException>(() => new KafkaProductionCheck(options, new Environment("Production")).StartAsync(CancellationToken.None));
        await new KafkaProductionCheck(options, new Environment("Development")).StartAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Reading_starts_and_stops_while_no_broker_answers()
    {
        var options = new KafkaOptions { Brokers = "127.0.0.1:1", SecurityProtocol = "Plaintext", ConsumerGroup = "test" };
        options.TopicsIn.Add(new KafkaTopicIn { Name = "in", Trusted = true });
        await using var services = new ServiceCollection().BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        using var reader = new KafkaConsumerService(options, null!, scopes, NullLogger<KafkaConsumerService>.Instance);

        await reader.StartAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(TimeSpan.FromSeconds(1));
        Assert.False(reader.ExecuteTask!.IsCompleted);
        await reader.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
    }

    // The licences of the client's native library are accepted for this package only (hub ADR 0005).
    [Fact]
    public void Only_the_Kafka_package_references_the_Kafka_client()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "Eolent.sln")))
        {
            folder = folder.Parent;
        }

        Assert.NotNull(folder);
        var referencing = Directory.EnumerateFiles(Path.Combine(folder.FullName, "src"), "*.csproj", SearchOption.AllDirectories)
            .Where(static f => File.ReadAllText(f) is var text && (text.Contains("\"Confluent.Kafka\"", StringComparison.Ordinal) || text.Contains("librdkafka", StringComparison.Ordinal)))
            .Select(static f => Path.GetFileNameWithoutExtension(f));
        Assert.Equal(["Eolent.Kafka"], referencing);
    }

    private sealed class Environment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;

        public string ApplicationName { get; set; } = "test";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
