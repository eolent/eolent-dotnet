using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using Eolent.Kernel.Domain;
using System.Text.Json.Serialization;
using System.Text.Json.Nodes;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Loading;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;

namespace Eolent.Kernel.Events;

/// <summary>
/// Creates event envelopes that conform to spec/events.md: the type must be an event the manifests declare as published,
/// the source is the publishing module, <c>tenantid</c> follows the tenancy of the event's entity, the actor rules hold,
/// and the data is a JSON object without a property the audit log redacts.
/// </summary>
public sealed class EventEnvelopeFactory
{
    private static readonly JsonSerializerOptions DataOptions = new(JsonSerializerDefaults.Web) { Converters = { new JsonFieldWithoutSecrets() } };

    private readonly IModuleCatalog _catalog;
    private readonly IIdGenerator _ids;
    private readonly TimeProvider _time;
    private readonly IEventContextAccessor _context;
    private readonly EventOptions _options;

    /// <summary>Creates the factory.</summary>
    public EventEnvelopeFactory(IModuleCatalog catalog, IIdGenerator ids, TimeProvider time, IEventContextAccessor context, EventOptions options)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        _catalog = catalog;
        _ids = ids;
        _time = time;
        _context = context;
        _options = options;
    }

    /// <summary>The problems of the manifests that make envelopes impossible to create: a relative <c>dataSchema</c> without a base URI.</summary>
    internal static IReadOnlyList<string> CheckManifests(IModuleCatalog catalog, EventOptions options)
    {
        if (options.SchemaBaseUri is not null)
        {
            return [];
        }

        return [.. catalog.Manifests
            .SelectMany(static m => m.Events.Where(static e => e.Direction == EventDirection.Publishes && e.DataSchema is not null && !Uri.TryCreate(e.DataSchema, UriKind.Absolute, out _))
                .Select(e => $"event \"{e.Name}\" of module \"{m.Name}\" has the relative dataSchema \"{e.DataSchema}\"; configure EventOptions.SchemaBaseUri (spec/events.md section 2)"))];
    }

    /// <summary>Creates the envelope of <paramref name="type"/> with <paramref name="data"/> serialised as camelCase JSON.</summary>
    /// <exception cref="InvalidOperationException">The event would not conform to the specification; the message says why.</exception>
    public EventEnvelope Create<TData>(string type, TData data, string? subject = null)
        where TData : notnull
    {
        return Create(type, JsonSerializer.SerializeToElement(data, DataOptions), subject);
    }

    /// <summary>Creates the envelope of <paramref name="type"/> with <paramref name="data"/> serialised as camelCase JSON, with the event id chosen by the caller and, when given, the context of the caller instead of the ambient one.</summary>
    public EventEnvelope CreateWithId<TData>(string type, TData data, string? subject, Guid id, EventContext? context = null)
        where TData : notnull
        => Create(type, JsonSerializer.SerializeToElement(data, DataOptions), subject, id, context);

    /// <summary>The context events are stamped with right now (the ambient one).</summary>
    public EventContext CurrentContext => _context.Current;

    /// <summary>Creates the envelope of <paramref name="type"/> with <paramref name="data"/>, a JSON object.</summary>
    /// <exception cref="InvalidOperationException">The event would not conform to the specification; the message says why.</exception>
    public EventEnvelope Create(string type, JsonElement data, string? subject = null) => Create(type, data, subject, null);

    /// <summary>Like <see cref="Create(string, JsonElement, string?)"/> with the event id chosen by the caller (an audit entry carries the id of its event).</summary>
    public EventEnvelope Create(string type, JsonElement data, string? subject, Guid? id) => Create(type, data, subject, id, null);

    /// <summary>
    /// Like <see cref="Create(string, JsonElement, string?, Guid?)"/> with the actor and tenant given by the caller instead of the ambient context: for an event about an attempt that is not the
    /// current request (the summary of an earlier window of an actor), whose tenant the current request must not decide.
    /// </summary>
    public EventEnvelope Create(string type, JsonElement data, string? subject, Guid? id, EventContext? context)
    {
        ArgumentException.ThrowIfNullOrEmpty(type);
        var (module, declared) = FindPublisher(type);
        var entity = module.Entities.FirstOrDefault(e => e.Name == declared.Entity);
        context ??= _context.Current;

        if (data.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException($"Event \"{type}\": data must be a JSON object, not {data.ValueKind}.");
        }

        var redacted = FindRedacted(data, entity?.SensitiveProperties ?? []);
        if (redacted is not null)
        {
            throw new InvalidOperationException($"Event \"{type}\": data contains the property \"{redacted}\", which the audit log redacts and events must not carry (spec/events.md section 4).");
        }

        // An entity the manifest does not declare is treated as tenant-scoped, so a mistake never drops tenantid from tenant data.
        var tenantScoped = entity is null || entity.Tenancy != Tenancy.None;
        if (tenantScoped && context.TenantId is null)
        {
            throw new InvalidOperationException($"Event \"{type}\" is about tenant-scoped data but no tenant is established; events never guess a tenant.");
        }

        CheckActor(type, context);
        var (traceParent, traceState) = Trace();
        return new EventEnvelope
        {
            // An event made inside a load is dropped, so it must not use up an identifier that belongs to a loaded record.
            Id = id ?? (LoadScope.IsActive ? Guid.CreateVersion7() : _ids.NewId()),
            Source = "urn:eolent:module:" + module.Name,
            Type = type,
            Time = _time.GetUtcNow(),
            Subject = subject,
            DataSchema = ResolveSchema(declared.DataSchema),
            Data = data.Clone(),
            TenantId = tenantScoped ? context.TenantId : null,
            TraceParent = traceParent,
            TraceState = traceState,
            ActorType = context.ActorType,
            ActorId = context.ActorId,
            OnBehalfOf = context.OnBehalfOf,
        };
    }

    private (ModuleManifest Module, ManifestEvent Event) FindPublisher(string type)
    {
        foreach (var manifest in _catalog.Manifests)
        {
            var declared = manifest.Events.FirstOrDefault(e => e.Direction == EventDirection.Publishes && e.Name == type);
            if (declared is not null)
            {
                return (manifest, declared);
            }
        }

        throw new InvalidOperationException($"No module declares \"{type}\" as a published event; an event type must be in the publisher's manifest (spec/events.md section 1).");
    }

    private static void CheckActor(string type, EventContext context)
    {
        var problem = context.ActorType switch
        {
            ActorType.System when context.ActorId is not null || context.OnBehalfOf is not null => "a system actor has no actor id and acts for no one",
            ActorType.User when context.ActorId is null => "a user actor needs an actor id",
            ActorType.User when context.OnBehalfOf is not null => "only an agent acts on behalf of a user",
            ActorType.Agent when context.ActorId is null || context.OnBehalfOf is null => "an agent actor needs an actor id and the user it acts for",
            _ => null,
        };
        if (problem is not null)
        {
            throw new InvalidOperationException($"Event \"{type}\": {problem} (spec/events.md section 3).");
        }
    }

    private static (string TraceParent, string? TraceState) Trace()
    {
        var activity = Activity.Current;
        if (activity is not null && activity.IdFormat == ActivityIdFormat.W3C && activity.Id is { } id)
        {
            return (id, activity.TraceStateString);
        }

        // No request or job trace: start a new trace, so the event still carries a valid traceparent.
        return ($"00-{ActivityTraceId.CreateRandom()}-{ActivitySpanId.CreateRandom()}-00", null);
    }

    private string? ResolveSchema(string? schema)
    {
        if (schema is null)
        {
            return null;
        }

        if (Uri.TryCreate(schema, UriKind.Absolute, out var absolute))
        {
            return absolute.ToString();
        }

        return _options.SchemaBaseUri is { } baseUri
            ? new Uri(baseUri, schema).ToString()
            : throw new InvalidOperationException($"The dataSchema \"{schema}\" is relative and EventOptions.SchemaBaseUri is not configured.");
    }

    private static string? FindRedacted(JsonElement element, IReadOnlyList<string> sensitive)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (Audit.AuditRedaction.IsSpecSecret(property.Name, sensitive))
                    {
                        return property.Name;
                    }

                    var inner = FindRedacted(property.Value, sensitive);
                    if (inner is not null)
                    {
                        return inner;
                    }
                }

                return null;
            case JsonValueKind.Array:
                return element.EnumerateArray().Select(item => FindRedacted(item, sensitive)).FirstOrDefault(static found => found is not null);
            default:
                return null;
        }
    }
}

// A JSON field in the data of an event goes without its secret members (spec/api-conventions.md section 4); a secret anywhere else still refuses the event.
internal sealed class JsonFieldWithoutSecrets : JsonConverter<JsonField>
{
    public override JsonField? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => throw new NotSupportedException("Events are written, not read, with these options.");

    public override void Write(Utf8JsonWriter writer, JsonField value, JsonSerializerOptions options)
        => Audit.AuditRedaction.WithoutSecrets(JsonNode.Parse(value.Text))!.WriteTo(writer);
}
