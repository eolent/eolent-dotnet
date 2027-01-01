using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Eolent.Kernel.Settings;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kafka;

// Writing one record to a topic: all that the send job needs of the Kafka client.
internal interface IKafkaSender
{
    Task SendAsync(string topic, string key, byte[] value, CancellationToken cancellationToken);
}

// The connection settings of producer and consumer.
internal static class KafkaConnection
{
    public const string PasswordSetting = "Kafka.Sasl.Password";

    public static async Task<string?> PasswordAsync(IServiceScopeFactory scopes, KafkaOptions options, CancellationToken cancellationToken)
    {
        if (!options.UsesSasl)
        {
            return null;
        }

        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            return await scope.ServiceProvider.GetRequiredService<ISettings>().GetAsync<string>(PasswordSetting, null, cancellationToken).ConfigureAwait(false);
        }
    }

    public static T Apply<T>(T config, KafkaOptions options, string? password)
        where T : ClientConfig
    {
        config.BootstrapServers = options.Brokers;
        config.SecurityProtocol = Enum.Parse<SecurityProtocol>(options.SecurityProtocol, ignoreCase: true);
        config.SslCaLocation = string.IsNullOrEmpty(options.SslCaLocation) ? null : options.SslCaLocation;
        if (options.UsesSasl)
        {
            config.SaslMechanism = Enum.Parse<SaslMechanism>(options.SaslMechanism, ignoreCase: true);
            config.SaslUsername = options.SaslUsername;
            config.SaslPassword = password;
        }

        return config;
    }
}

// One producer for the process, made at the first send and again when the password changed.
internal sealed class ConfluentSender(KafkaOptions options, IServiceScopeFactory scopes) : IKafkaSender, IDisposable
{
    private readonly Lock _lock = new();
    private IProducer<string, byte[]>? _producer;
    private string? _password;

    public async Task SendAsync(string topic, string key, byte[] value, CancellationToken cancellationToken)
    {
        var producer = Producer(await KafkaConnection.PasswordAsync(scopes, options, cancellationToken).ConfigureAwait(false));
        var message = new Message<string, byte[]>
        {
            Key = key,
            Value = value,
            Headers = new Headers { { "content-type", Encoding.UTF8.GetBytes("application/cloudevents+json") } },
        };
        await producer.ProduceAsync(topic, message, cancellationToken).ConfigureAwait(false);
    }

    private IProducer<string, byte[]> Producer(string? password)
    {
        lock (_lock)
        {
            if (_producer is null || !string.Equals(password, _password, StringComparison.Ordinal))
            {
                _producer?.Dispose();
                var config = KafkaConnection.Apply(new ProducerConfig(), options, password);
                config.Acks = Acks.All;
                config.EnableIdempotence = true;
                config.MessageTimeoutMs = (int)options.SendTimeout.TotalMilliseconds;
                _producer = new ProducerBuilder<string, byte[]>(config).Build();
                _password = password;
            }

            return _producer;
        }
    }

    public void Dispose() => _producer?.Dispose();
}
