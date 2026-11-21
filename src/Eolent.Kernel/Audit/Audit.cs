using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Events;
using Eolent.Kernel.Identifiers;

namespace Eolent.Kernel.Audit;

/// <summary>The kind of an audit entry (spec/audit.md section 2).</summary>
public enum AuditKind
{
    /// <summary>An entity was created.</summary>
    Create,

    /// <summary>An entity was changed.</summary>
    Update,

    /// <summary>An entity was deleted (a soft delete included).</summary>
    Delete,

    /// <summary>A soft-deleted entity was restored.</summary>
    Restore,

    /// <summary>A custom action or another mutating operation.</summary>
    Action,

    /// <summary>A read of an entity that sets <c>auditReads</c>.</summary>
    Read,

    /// <summary>A host principal acted within a tenant.</summary>
    TenantSwitch,
}

/// <summary>One item of the change set of an entry (spec/audit.md section 5).</summary>
public sealed class AuditChange
{
    private AuditChange(string path, bool hasOld, JsonNode? oldValue, bool hasNew, JsonNode? newValue, bool redacted)
    {
        Path = path;
        HasOld = hasOld;
        Old = oldValue;
        HasNew = hasNew;
        New = newValue;
        Redacted = redacted;
    }

    /// <summary>A JSON Pointer into the API representation of the resource.</summary>
    public string Path { get; }

    /// <summary>Whether the property had a value before (a JSON null counts as a value).</summary>
    public bool HasOld { get; }

    /// <summary>The value before the change.</summary>
    public JsonNode? Old { get; }

    /// <summary>Whether the property has a value afterwards.</summary>
    public bool HasNew { get; }

    /// <summary>The value after the change.</summary>
    public JsonNode? New { get; }

    /// <summary>True when the property is sensitive: no value is recorded, only that it changed.</summary>
    public bool Redacted { get; }

    /// <summary>A property that has a value when the entity is created.</summary>
    public static AuditChange Created(string path, JsonNode? value) => new(path, false, null, true, value, false);

    /// <summary>A property whose value changed.</summary>
    public static AuditChange Changed(string path, JsonNode? oldValue, JsonNode? newValue) => new(path, true, oldValue, true, newValue, false);

    /// <summary>A sensitive property that was set or changed: only the fact is recorded.</summary>
    public static AuditChange Secret(string path) => new(path, false, null, false, null, true);

    internal JsonObject ToJson()
    {
        var item = new JsonObject { ["path"] = Path };
        if (Redacted)
        {
            item["redacted"] = true;
            return item;
        }

        if (HasOld)
        {
            item["old"] = Old?.DeepClone();
        }

        if (HasNew)
        {
            item["new"] = New?.DeepClone();
        }

        return item;
    }
}

/// <summary>
/// The longest values of the entry fields the audit store keeps in columns it filters on. The schema sets no limit, so the producer stays within them (a longer resource id is left out of the entry)
/// and the consumer refuses an entry that exceeds them with a clear message, instead of failing on the database.
/// </summary>
public static class AuditLimits
{
    /// <summary>The longest <c>resource.type</c>.</summary>
    public const int ResourceType = 200;

    /// <summary>The longest <c>resource.id</c>.</summary>
    public const int ResourceId = 200;

    /// <summary>The longest <c>operation</c>.</summary>
    public const int Operation = 200;

    /// <summary>The longest <c>traceId</c>.</summary>
    public const int TraceId = 64;
}

/// <summary>Settings of audit recording.</summary>
public sealed class AuditOptions
{
    /// <summary>The most items one entry's change set holds; more are cut and the entry says so with <c>changesTruncated</c> (spec/audit.md section 5).</summary>
    public int MaxChanges { get; set; } = 100;

}

/// <summary>
/// Which properties are recorded as redacted (spec/audit.md section 5): names ending in a secret word, and the ones the manifest lists. The list adds <c>hash</c> to the specification's words
/// (the specification allows more), so a stored password hash, which can be attacked offline, is never recorded. Events keep the specification's rule (<see cref="IsSpecSecret"/>).
/// </summary>
public static class AuditRedaction
{
    private static readonly string[] SpecSuffixes = ["password", "secret", "token", "apikey", "privatekey"];
    private static readonly string[] OwnSuffixes = ["hash"];

    /// <summary>True when the property named <paramref name="name"/> (compared without case) is secret or listed in <paramref name="sensitive"/>.</summary>
    public static bool IsSecret(string name, IReadOnlyList<string> sensitive)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(sensitive);
        return IsSpecSecret(name, sensitive) || OwnSuffixes.Any(suffix => name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The rule of the specification alone (spec/audit.md section 5, spec/events.md section 4): the names ending in a secret word and the ones the manifest lists. Events refuse exactly
    /// these, so an event with a property such as <c>contentHash</c> is still accepted although the audit log would redact it.
    /// </summary>
    public static bool IsSpecSecret(string name, IReadOnlyList<string> sensitive)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(sensitive);
        return SpecSuffixes.Any(suffix => name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            || sensitive.Any(listed => string.Equals(listed, name, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>
/// Creates the audit events of changes (spec/audit.md section 1.1): an entry with the actor, the tenant, the resource and the change set, wrapped in the
/// event <c>audit.entry.recorded</c> (<c>audit.host-entry.recorded</c> when it has no tenant). The entry <c>id</c> is the event id, so the audit module's write is idempotent.
/// The audit module's manifest, which declares both events, must be installed.
/// </summary>
public sealed class AuditEntryFactory
{
    /// <summary>The event of an entry that has a tenant.</summary>
    public const string EntryEvent = "audit.entry.recorded";

    /// <summary>The event of an entry that has no tenant.</summary>
    public const string HostEntryEvent = "audit.host-entry.recorded";

    private readonly EventEnvelopeFactory _events;
    private readonly IEventContextAccessor _context;
    private readonly ICallerAccessor? _caller;
    private readonly IIdGenerator _ids;
    private readonly TimeProvider _time;
    private readonly AuditOptions _options;

    /// <summary>Creates the factory.</summary>
    public AuditEntryFactory(EventEnvelopeFactory events, IEventContextAccessor context, IIdGenerator ids, TimeProvider time, AuditOptions options, ICallerAccessor? caller = null)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(options);
        _events = events;
        _context = context;
        _ids = ids;
        _time = time;
        _options = options;
        _caller = caller;
    }

    /// <summary>
    /// The audit event of a change of <paramref name="resourceType"/> (for example <c>Identity.User</c>). <paramref name="tenantId"/> is the tenant of the changed entity, or null for an
    /// entity that belongs to no tenant; it decides the event type and must be the tenant of the event context.
    /// </summary>
    /// <exception cref="InvalidOperationException">The audit module is not installed, or the actor or tenant of the context is not valid for an event.</exception>
    public EventEnvelope CreateChange(AuditKind kind, string resourceType, string? resourceId, Guid? tenantId, IReadOnlyList<AuditChange> changes)
    {
        ArgumentException.ThrowIfNullOrEmpty(resourceType);
        ArgumentNullException.ThrowIfNull(changes);
        var context = _context.Current;
        var id = _ids.NewId();

        // The tenant of an entry is the tenant of the changed entity, never a guess from the context: an entry that belongs to a tenant must reach that tenant's log, and one that
        // names another tenant than its event would be filed under the wrong one.
        if (tenantId is not null && tenantId != context.TenantId)
        {
            throw new InvalidOperationException($"The audit entry is for tenant {tenantId} but the event context has tenant {context.TenantId?.ToString() ?? "none"}; an entry is never filed under a tenant other than its own.");
        }

        var entry = new JsonObject
        {
            ["id"] = id,
            ["occurredAt"] = _time.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture),
            ["tenantId"] = tenantId,
            ["actor"] = Actor(context),
            ["kind"] = KindName(kind),
            ["outcome"] = "succeeded",
            ["resource"] = Resource(resourceType, resourceId),
            ["traceId"] = TraceId(),
        };
        if (context.ActorType == ActorType.Agent)
        {
            entry["onBehalfOf"] = new JsonObject { ["type"] = "user", ["id"] = context.OnBehalfOf };
        }

        if (changes.Count > 0)
        {
            var cap = _options.MaxChanges;
            entry["changes"] = new JsonArray([.. changes.Take(cap).Select(static c => (JsonNode)c.ToJson())]);
            if (changes.Count > cap)
            {
                entry["changesTruncated"] = true;
            }
        }

        return _events.Create(tenantId is null ? HostEntryEvent : EntryEvent, JsonSerializer.SerializeToElement(entry), subject: null, id);
    }

    private static JsonObject Resource(string type, string? id)
    {
        var resource = new JsonObject { ["type"] = type };
        if (id is not null)
        {
            resource["id"] = id;
        }

        return resource;
    }

    private JsonObject Actor(EventContext context)
    {
        var actor = new JsonObject { ["type"] = context.ActorType.ToString().ToLowerInvariant() };
        if (context.ActorId is { } id)
        {
            actor["id"] = id;
        }

        if (_caller?.Current is { Kind: PrincipalKind.Host })
        {
            actor["level"] = "host";
        }

        return actor;
    }

    // The trace of the request or job, or a new one when the change is made outside both (the same rule as the event's traceparent).
    private static string TraceId()
        => Activity.Current is { IdFormat: ActivityIdFormat.W3C } activity ? activity.TraceId.ToString() : ActivityTraceId.CreateRandom().ToString();

    private static string KindName(AuditKind kind) => kind switch
    {
        AuditKind.TenantSwitch => "tenantSwitch",
        _ => kind.ToString().ToLowerInvariant(),
    };
}
