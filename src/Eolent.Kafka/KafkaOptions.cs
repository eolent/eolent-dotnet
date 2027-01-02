using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Configuration;

namespace Eolent.Kafka;

/// <summary>A topic the application reads (spec/kafka.md section 1).</summary>
public sealed class KafkaTopicIn
{
    /// <summary>The topic's name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Whether the topic speaks for any tenant: its messages name their tenant in <c>tenantid</c>.</summary>
    public bool Trusted { get; set; }

    /// <summary>The one tenant the topic speaks for, when it is not trusted.</summary>
    public Guid? Tenant { get; set; }
}

/// <summary>The settings of the Kafka module (spec/kafka.md section 1), the deployment's, configuration section <c>Eolent:Kafka</c>. The SASL password is not here: it is the global secret setting <c>Kafka.Sasl.Password</c>.</summary>
public sealed class KafkaOptions
{
    /// <summary>The configuration section.</summary>
    public const string Section = "Eolent:Kafka";

    /// <summary>The brokers, <c>host:port</c> separated by commas. Empty: the module connects nowhere, which is only valid with no topic.</summary>
    public string Brokers { get; set; } = string.Empty;

    /// <summary><c>Ssl</c> (default), <c>SaslSsl</c>, or, in Development only, <c>Plaintext</c> or <c>SaslPlaintext</c>.</summary>
    public string SecurityProtocol { get; set; } = "Ssl";

    /// <summary><c>Plain</c>, <c>ScramSha256</c> or <c>ScramSha512</c>, with a SASL protocol.</summary>
    public string SaslMechanism { get; set; } = "ScramSha512";

    /// <summary>The SASL user name.</summary>
    public string? SaslUsername { get; set; }

    /// <summary>A file with the certificate authorities of the brokers, when the system's do not include theirs.</summary>
    public string? SslCaLocation { get; set; }

    /// <summary>The topic the application writes to; empty writes nothing.</summary>
    public string? TopicOut { get; set; }

    /// <summary>The event types written: exact names, or a prefix ending <c>.*</c>. Needed with <see cref="TopicOut"/>: there is no default.</summary>
    public IList<string> EventTypes { get; } = [];

    /// <summary>The topics read.</summary>
    public IList<KafkaTopicIn> TopicsIn { get; } = [];

    /// <summary>The name under which the application reads.</summary>
    public string? ConsumerGroup { get; set; }

    /// <summary>A larger message is refused. 256 KiB by default.</summary>
    public int MaxMessageBytes { get; set; } = 256 * 1024;

    /// <summary>How long a repeat of <c>source</c> and <c>id</c> has no effect. 7 days by default; keep it at least as long as the topics keep their messages.</summary>
    public TimeSpan DeduplicationWindow { get; set; } = TimeSpan.FromDays(7);

    /// <summary>How long one message may take to be written before the attempt fails. 30 seconds by default.</summary>
    public TimeSpan SendTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Reads the section <see cref="Section"/>.</summary>
    public static KafkaOptions From(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var section = configuration.GetSection(Section);
        var options = new KafkaOptions();
        options.Brokers = section["Brokers"] ?? options.Brokers;
        options.SecurityProtocol = section["SecurityProtocol"] ?? options.SecurityProtocol;
        options.SaslMechanism = section["SaslMechanism"] ?? options.SaslMechanism;
        options.SaslUsername = section["SaslUsername"];
        options.SslCaLocation = section["SslCaLocation"];
        options.TopicOut = section["TopicOut"];
        options.ConsumerGroup = section["ConsumerGroup"];
        foreach (var type in section.GetSection("EventTypes").GetChildren().Select(static c => c.Value))
        {
            options.EventTypes.Add(type ?? string.Empty);
        }

        foreach (var topic in section.GetSection("TopicsIn").GetChildren())
        {
            var tenant = topic["Tenant"];
            options.TopicsIn.Add(new KafkaTopicIn
            {
                Name = topic["Name"] ?? string.Empty,
                Trusted = bool.TryParse(topic["Trusted"], out var trusted) && trusted,
                Tenant = string.IsNullOrEmpty(tenant) ? null : Guid.TryParse(tenant, out var id) ? id : Guid.Empty,
            });
        }

        if (section["MaxMessageBytes"] is { } bytes)
        {
            options.MaxMessageBytes = int.Parse(bytes, System.Globalization.CultureInfo.InvariantCulture);
        }

        if (section["DeduplicationWindow"] is { } window)
        {
            options.DeduplicationWindow = Duration("DeduplicationWindow", window);
        }

        if (section["SendTimeout"] is { } timeout)
        {
            options.SendTimeout = Duration("SendTimeout", timeout);
        }

        return options;
    }

    // A number without a colon would be read as days: "30" meant as seconds is refused, not taken for a month.
    private static TimeSpan Duration(string name, string value)
        => value.Contains(':', StringComparison.Ordinal)
            ? TimeSpan.Parse(value, System.Globalization.CultureInfo.InvariantCulture)
            : throw new InvalidOperationException($"{Section}:{name} is a time written as hh:mm:ss or d.hh:mm:ss, such as 00:00:30.");

    internal bool Writes => !string.IsNullOrWhiteSpace(TopicOut);

    internal bool UsesSasl => SecurityProtocol.StartsWith("Sasl", StringComparison.OrdinalIgnoreCase);

    internal bool IsPlaintext => SecurityProtocol.EndsWith("Plaintext", StringComparison.OrdinalIgnoreCase);

    internal bool Chooses(string type)
        => EventTypes.Any(chosen => chosen.EndsWith(".*", StringComparison.Ordinal) ? type.StartsWith(chosen[..^1], StringComparison.Ordinal) : string.Equals(chosen, type, StringComparison.Ordinal));

    /// <summary>The problems of these settings, empty when they are consistent. The module refuses to start with any.</summary>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        var used = Writes || TopicsIn.Count > 0;
        if (used && string.IsNullOrWhiteSpace(Brokers))
        {
            problems.Add("Brokers are needed to write or read a topic.");
        }

        if (SecurityProtocol.ToUpperInvariant() is not ("SSL" or "SASLSSL" or "PLAINTEXT" or "SASLPLAINTEXT"))
        {
            problems.Add("SecurityProtocol is Ssl, SaslSsl, Plaintext or SaslPlaintext.");
        }

        if (UsesSasl && SaslMechanism.ToUpperInvariant() is not ("PLAIN" or "SCRAMSHA256" or "SCRAMSHA512"))
        {
            problems.Add("SaslMechanism is Plain, ScramSha256 or ScramSha512.");
        }

        if (UsesSasl && string.IsNullOrWhiteSpace(SaslUsername))
        {
            problems.Add("SaslUsername is needed with SASL.");
        }

        if (Writes && (EventTypes.Count == 0 || EventTypes.Any(static t => string.IsNullOrWhiteSpace(t) || t is "*" or ".*")))
        {
            problems.Add("EventTypes names what is written with TopicOut: exact names or prefixes ending \".*\"; there is no \"everything\".");
        }

        if (TopicsIn.Count > 0 && string.IsNullOrWhiteSpace(ConsumerGroup))
        {
            problems.Add("ConsumerGroup is needed to read a topic.");
        }

        foreach (var topic in TopicsIn)
        {
            if (string.IsNullOrWhiteSpace(topic.Name))
            {
                problems.Add("A topic in needs a Name.");
            }

            if (topic.Trusted == (topic.Tenant is not null) || topic.Tenant == Guid.Empty)
            {
                problems.Add($"The topic \"{topic.Name}\" is either Trusted or speaks for one Tenant (its id).");
            }
        }

        if (TopicsIn.Select(static t => t.Name).Distinct(StringComparer.Ordinal).Count() != TopicsIn.Count)
        {
            problems.Add("A topic in is listed once.");
        }

        if (Writes && TopicsIn.Any(t => string.Equals(t.Name, TopicOut, StringComparison.Ordinal)))
        {
            problems.Add("The topic out is not read.");
        }

        if (MaxMessageBytes <= 0 || DeduplicationWindow <= TimeSpan.Zero || SendTimeout <= TimeSpan.Zero)
        {
            problems.Add("MaxMessageBytes, DeduplicationWindow and SendTimeout are positive.");
        }

        return problems;
    }
}
