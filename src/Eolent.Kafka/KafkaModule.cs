using System;
using Eolent.Kernel.Data;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Outbox;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Eolent.Kafka;

/// <summary>
/// The Kafka module (spec/kafka.md, ADR 0049): writes chosen events of the application to one topic, and reads topics into events the modules handle. Add it with
/// <c>builder.AddModule(new KafkaModule(configuration))</c> together with <c>AddEolentData</c>, <c>AddEolentOutbox()</c>, the jobs module with <c>AddEolentJobs()</c>, and, with SASL, the settings module
/// and <c>AddEolentDataProtection(configuration)</c> for the password. The application's context applies the module's model and its migrations create the two tables. There are no operations: failed
/// messages are the failed entries of the queued jobs <c>Kafka.Messages.Send</c> and <c>Kafka.Messages.Handle</c>.
/// </summary>
public sealed class KafkaModule : EolentModule
{
    private readonly KafkaOptions _options;

    /// <summary>Creates the module with the settings of <paramref name="configuration"/> (<see cref="KafkaOptions.Section"/>).</summary>
    public KafkaModule(IConfiguration configuration)
        : this(KafkaOptions.From(configuration))
    {
    }

    /// <summary>Creates the module with <paramref name="options"/>.</summary>
    public KafkaModule(KafkaOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Problems() is { Count: > 0 } problems)
        {
            throw new InvalidOperationException("The Kafka settings (" + KafkaOptions.Section + ") are not consistent: " + string.Join(" ", problems));
        }

        _options = options;
    }

    /// <inheritdoc />
    public override void ConfigureServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(_options);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IModuleModel, KafkaModel>());
        services.TryAddSingleton<IKafkaSender, ConfluentSender>();
        services.AddScoped<IEventSubscriber, KafkaSubscriber>();
        services.AddEolentJob<SendJob>(SendJob.Name);
        services.AddEolentJob<HandleJob>(HandleJob.Name);
        services.TryAddSingleton<KafkaIntake>();
        services.TryAddScoped<KafkaPruner>();
        services.AddHostedService<KafkaProductionCheck>();
        services.AddHostedService<KafkaConsumerService>();
        services.AddHostedService<KafkaPruneService>();
    }
}

// Outside Development the connection is encrypted (spec/kafka.md section 1).
internal sealed class KafkaProductionCheck(KafkaOptions options, IHostEnvironment environment) : IHostedService
{
    public System.Threading.Tasks.Task StartAsync(System.Threading.CancellationToken cancellationToken)
        => options.IsPlaintext && !string.IsNullOrEmpty(options.Brokers) && !environment.IsDevelopment()
            ? throw new InvalidOperationException("Kafka without TLS is for Development only: set " + KafkaOptions.Section + ":SecurityProtocol to Ssl or SaslSsl.")
            : System.Threading.Tasks.Task.CompletedTask;

    public System.Threading.Tasks.Task StopAsync(System.Threading.CancellationToken cancellationToken) => System.Threading.Tasks.Task.CompletedTask;
}
