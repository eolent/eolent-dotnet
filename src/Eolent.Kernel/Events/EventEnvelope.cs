using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Eolent.Kernel.Events;

/// <summary>Who caused an event: a person, an AI agent acting for a person, or the system itself (spec/events.md section 3).</summary>
public enum ActorType
{
    /// <summary>A person.</summary>
    User,

    /// <summary>An AI agent; the event also carries the person it acted for.</summary>
    Agent,

    /// <summary>The system itself, for example a job.</summary>
    System,
}

/// <summary>
/// An Eolent event in the shape of the CloudEvents 1.0 profile of spec/events.md. Create it with
/// <see cref="EventEnvelopeFactory"/>, which fills and checks it against the manifest.
/// </summary>
public sealed record EventEnvelope
{
    /// <summary>A UUID, unique per event; a redelivery carries the same id.</summary>
    public required Guid Id { get; init; }

    /// <summary><c>urn:eolent:module:</c> and the manifest name of the publishing module.</summary>
    public required string Source { get; init; }

    /// <summary>The event name declared in the publisher's manifest, for example <c>identity.user.created</c>.</summary>
    public required string Type { get; init; }

    /// <summary>When the change was committed, or when the action happened for an event with no change; UTC.</summary>
    public required DateTimeOffset Time { get; init; }

    /// <summary>The identifier of the entity the event is about, when there is one.</summary>
    public string? Subject { get; init; }

    /// <summary>An absolute URI of the schema of <see cref="Data"/>, when the manifest declares one.</summary>
    public string? DataSchema { get; init; }

    /// <summary>The payload: a JSON object.</summary>
    public required JsonElement Data { get; init; }

    /// <summary>The tenant the event concerns; null only for events about data that is not tenant-scoped.</summary>
    public Guid? TenantId { get; init; }

    /// <summary>The W3C trace context of the causing request or job.</summary>
    public required string TraceParent { get; init; }

    /// <summary>The W3C <c>tracestate</c> that accompanies <see cref="TraceParent"/>.</summary>
    public string? TraceState { get; init; }

    /// <summary>Who caused the event.</summary>
    public required ActorType ActorType { get; init; }

    /// <summary>The person or agent that caused the event; null for <see cref="ActorType.System"/>.</summary>
    public Guid? ActorId { get; init; }

    /// <summary>The person an agent acted for; set exactly when <see cref="ActorType"/> is <see cref="ActorType.Agent"/>.</summary>
    public Guid? OnBehalfOf { get; init; }

    /// <summary>The CloudEvents JSON structured mode (<c>application/cloudevents+json</c>) of the event.</summary>
    public string ToJson()
    {
        var node = new JsonObject
        {
            ["specversion"] = "1.0",
            ["id"] = Id.ToString("D", CultureInfo.InvariantCulture),
            ["source"] = Source,
            ["type"] = Type,
            ["time"] = Time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture),
            ["datacontenttype"] = "application/json",
        };
        if (DataSchema is not null)
        {
            node["dataschema"] = DataSchema;
        }

        if (Subject is not null)
        {
            node["subject"] = Subject;
        }

        if (TenantId is { } tenant)
        {
            node["tenantid"] = tenant.ToString("D", CultureInfo.InvariantCulture);
        }

        node["traceparent"] = TraceParent;
        if (TraceState is not null)
        {
            node["tracestate"] = TraceState;
        }

        node["actortype"] = ActorType.ToString().ToLowerInvariant();
        if (ActorId is { } actor)
        {
            node["actorid"] = actor.ToString("D", CultureInfo.InvariantCulture);
        }

        if (OnBehalfOf is { } onBehalfOf)
        {
            node["onbehalfof"] = onBehalfOf.ToString("D", CultureInfo.InvariantCulture);
        }

        node["data"] = JsonNode.Parse(Data.GetRawText());
        return node.ToJsonString();
    }

    /// <summary>Reads an event written by <see cref="ToJson"/>.</summary>
    /// <exception cref="FormatException">The text is not an Eolent event.</exception>
    public static EventEnvelope FromJson(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            string Required(string name) => root.GetProperty(name).GetString() ?? throw new FormatException($"\"{name}\" is null");
            string? Optional(string name) => root.TryGetProperty(name, out var value) ? value.GetString() : null;
            Guid? OptionalGuid(string name) => Optional(name) is { } text ? Guid.Parse(text) : null;

            return new EventEnvelope
            {
                Id = Guid.Parse(Required("id")),
                Source = Required("source"),
                Type = Required("type"),
                Time = DateTimeOffset.Parse(Required("time"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal),
                Subject = Optional("subject"),
                DataSchema = Optional("dataschema"),
                Data = root.GetProperty("data").Clone(),
                TenantId = OptionalGuid("tenantid"),
                TraceParent = Required("traceparent"),
                TraceState = Optional("tracestate"),
                ActorType = Enum.Parse<ActorType>(Required("actortype"), ignoreCase: true),
                ActorId = OptionalGuid("actorid"),
                OnBehalfOf = OptionalGuid("onbehalfof"),
            };
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException or FormatException)
        {
            throw new FormatException("The text is not an Eolent event: " + exception.Message, exception);
        }
    }
}
