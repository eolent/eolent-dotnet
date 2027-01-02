using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Events;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Loading;

namespace Eolent.Kernel.Audit;

/// <summary>A change of an old application, as <see cref="IAuditTrail.RecordCarried"/> adds it.</summary>
/// <param name="Id">The id of the entry, derived from the old change, so that it is stored once.</param>
/// <param name="OccurredAt">When the old change happened.</param>
/// <param name="Kind"><see cref="AuditKind.Create"/>, <see cref="AuditKind.Update"/> or <see cref="AuditKind.Delete"/>.</param>
/// <param name="Source">The short name of the old system.</param>
/// <param name="SourceUserId">The old user's id; never a name or an address.</param>
/// <param name="Changes">What changed.</param>
public sealed record CarriedAuditEntry(Guid Id, DateTimeOffset OccurredAt, AuditKind Kind, string Source, string? SourceUserId, IReadOnlyList<AuditChange> Changes);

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

/// <summary>
/// Keeps a property out of the change sets of audit entries: bookkeeping that changes with every change and says nothing about it (an <c>UpdatedAt</c> stamp, a row version). A change set then lists exactly the
/// properties a caller changed (spec/audit.md section 5).
/// </summary>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false)]
public sealed class AuditIgnoreAttribute : Attribute
{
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

    /// <summary>A property whose value was removed.</summary>
    public static AuditChange Removed(string path, JsonNode? oldValue) => new(path, true, oldValue, false, null, false);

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

/// <summary>The operation of the current request, for the <c>operation</c> field of its audit entries. The authorization middleware sets it from the endpoint's <c>operationId</c>.</summary>
public static class AmbientAuditOperation
{
    private static readonly AsyncLocal<string?> Value = new();

    /// <summary>The <c>operationId</c> of the current request, or null outside a request.</summary>
    public static string? Current => Value.Value;

    /// <summary>Makes <paramref name="operationId"/> current until the returned object is disposed.</summary>
    public static IDisposable Use(string? operationId)
    {
        var previous = Value.Value;
        Value.Value = operationId is { Length: > 0 and <= AuditLimits.Operation } ? operationId : null;
        return new Restore(previous);
    }

    private sealed class Restore(string? previous) : IDisposable
    {
        public void Dispose() => Value.Value = previous;
    }
}

/// <summary>Settings of audit recording.</summary>
public sealed class AuditOptions
{
    /// <summary>The most items one entry's change set holds; more are cut and the entry says so with <c>changesTruncated</c> (spec/audit.md section 5).</summary>
    public int MaxChanges { get; set; } = 100;

    /// <summary>How many denied attempts of one actor are recorded per minute, across all tenants (spec/audit.md section 1); more are counted and summarised.</summary>
    public int DeniedPerMinute { get; set; } = 30;

}

/// <summary>
/// An entity whose changes its module records itself with <see cref="IAuditTrail.RecordUpdate"/>, so the automatic recorder of the data layer skips its rows. For a resource whose audit entry
/// does not follow its rows: a stored setting value is audited as an <c>update</c> of the setting, named by the setting's name, whether a row is added, changed or emptied (spec/settings.md section 3).
/// </summary>
public interface IAuditedByModule
{
}

/// <summary>
/// Which properties are recorded as redacted (spec/audit.md section 5): names ending in a secret word, and the ones the manifest lists. The list adds <c>hash</c> to the specification's words
/// (the specification allows more), so a stored password hash, which can be attacked offline, is never recorded. Events keep the specification's rule (<see cref="IsSpecSecret"/>).
/// </summary>
public static class AuditRedaction
{
    /// <summary>
    /// Takes out of <paramref name="node"/>, at any depth, the members whose names would make a property secret: how the audit log and events carry the value of a JSON field (spec/audit.md section 5).
    /// Returns the node.
    /// </summary>
    public static JsonNode? WithoutSecrets(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject members:
                foreach (var name in members.Select(static m => m.Key).ToList())
                {
                    if (IsSecret(name, []))
                    {
                        members.Remove(name);
                    }
                    else
                    {
                        WithoutSecrets(members[name]);
                    }
                }

                break;
            case JsonArray items:
                foreach (var item in items)
                {
                    WithoutSecrets(item);
                }

                break;
        }

        return node;
    }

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
    private readonly Errors.Warnings? _warnings;

    /// <summary>Creates the factory.</summary>
    public AuditEntryFactory(EventEnvelopeFactory events, IEventContextAccessor context, IIdGenerator ids, TimeProvider time, AuditOptions options, ICallerAccessor? caller = null, Errors.Warnings? warnings = null)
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
        _warnings = warnings;
    }

    /// <summary>
    /// The audit event of a change of <paramref name="resourceType"/> (for example <c>Identity.User</c>). <paramref name="tenantId"/> is the tenant of the changed entity, or null for an
    /// entity that belongs to no tenant; it decides the event type and must be the tenant of the event context.
    /// </summary>
    /// <exception cref="InvalidOperationException">The audit module is not installed, or the actor or tenant of the context is not valid for an event.</exception>
    public EventEnvelope CreateChange(AuditKind kind, string resourceType, string? resourceId, Guid? tenantId, IReadOnlyList<AuditChange> changes, string? action = null)
        => Create(kind, resourceType, resourceId, tenantId, changes, action, count: null);

    /// <summary>The audit event of a change of a line (spec/lines.md section 8): like <see cref="CreateChange"/>, with <c>parent</c> naming the record the line belongs to.</summary>
    public EventEnvelope CreateLineChange(AuditKind kind, string resourceType, string? resourceId, Guid? tenantId, IReadOnlyList<AuditChange> changes, string recordType, string recordId)
    {
        ArgumentException.ThrowIfNullOrEmpty(recordType);
        ArgumentException.ThrowIfNullOrEmpty(recordId);
        return Create(kind, resourceType, resourceId, tenantId, changes, action: null, count: null, (recordType, recordId));
    }

    /// <summary>The audit event of an import: <c>kind</c> <c>action</c>, <c>action</c> <c>import</c>, the entity with no id, and <paramref name="count"/> records created (spec/import.md section 6).</summary>
    public EventEnvelope CreateImport(string resourceType, Guid? tenantId, int count)
        => Create(AuditKind.Action, resourceType, resourceId: null, tenantId, [], "import", count);

    /// <summary>The one entry of an operation over several records (spec/many-rows.md section 5): <c>kind</c> <c>action</c>, <paramref name="action"/>, no resource id, and <paramref name="count"/> records.</summary>
    public EventEnvelope CreateMany(string resourceType, Guid? tenantId, string action, int count)
    {
        ArgumentException.ThrowIfNullOrEmpty(action);
        return Create(AuditKind.Action, resourceType, resourceId: null, tenantId, [], action, count);
    }

    /// <summary>Creates the one entry of a load of <paramref name="count"/> records of an entity (spec/load.md section 7.1): <c>kind</c> <c>action</c>, <c>action</c> <c>load</c>, no resource id.</summary>
    public EventEnvelope CreateLoad(string resourceType, Guid? tenantId, int count)
        => Create(AuditKind.Action, resourceType, resourceId: null, tenantId, [], "load", count);

    /// <summary>
    /// The entry of a change carried from an old application (spec/load.md section 7.2): its id and time are the old change's, its actor is the system with <c>x-component</c> <c>load</c>, the source and, when
    /// known, the old user's id. It never names a person.
    /// </summary>
    public EventEnvelope CreateCarried(string resourceType, string resourceId, Guid? tenantId, CarriedAuditEntry carried)
    {
        ArgumentException.ThrowIfNullOrEmpty(resourceType);
        ArgumentException.ThrowIfNullOrEmpty(resourceId);
        ArgumentNullException.ThrowIfNull(carried);
        var actor = new JsonObject { ["type"] = "system", ["x-component"] = "load", ["x-source"] = carried.Source };
        if (carried.SourceUserId is { } user)
        {
            actor["x-sourceUserId"] = user;
        }

        var entry = new JsonObject
        {
            ["id"] = carried.Id,
            ["occurredAt"] = carried.OccurredAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture),
            ["tenantId"] = tenantId,
            ["actor"] = actor,
            ["kind"] = KindName(carried.Kind),
            ["outcome"] = "succeeded",
            ["resource"] = Resource(resourceType, resourceId),
            ["traceId"] = TraceId(),
        };
        AddChanges(entry, carried.Changes);
        return _events.Create(tenantId is null ? HostEntryEvent : EntryEvent, JsonSerializer.SerializeToElement(entry), subject: null, carried.Id);
    }

    private void AddChanges(JsonObject entry, IReadOnlyList<AuditChange> changes)
    {
        if (changes.Count == 0)
        {
            return;
        }

        var cap = _options.MaxChanges;
        entry["changes"] = new JsonArray([.. changes.Take(cap).Select(static c => (JsonNode)c.ToJson())]);
        if (changes.Count > cap)
        {
            entry["changesTruncated"] = true;
        }
    }

    private EventEnvelope Create(AuditKind kind, string resourceType, string? resourceId, Guid? tenantId, IReadOnlyList<AuditChange> changes, string? action, int? count, (string Type, string Id)? parent = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(resourceType);
        ArgumentNullException.ThrowIfNull(changes);
        var context = _context.Current;
        // As for events: an entry made inside a load is dropped.
        var id = LoadScope.IsActive ? Guid.CreateVersion7() : _ids.NewId();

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
        if (AmbientAuditOperation.Current is { } operation)
        {
            entry["operation"] = operation;
        }

        if (action is not null)
        {
            entry["action"] = action;
        }

        if (count is not null)
        {
            entry["count"] = count;
        }

        if (parent is { } record)
        {
            entry["parent"] = new JsonObject { ["type"] = record.Type, ["id"] = record.Id };
        }

        if (context.ActorType == ActorType.Agent)
        {
            entry["onBehalfOf"] = new JsonObject { ["type"] = "user", ["id"] = context.OnBehalfOf };
        }

        // The warnings that the change of this record passed (spec/warnings.md section 4).
        if (resourceId is not null && _warnings?.Take(resourceId) is { Count: > 0 } passed)
        {
            entry["confirmed"] = new JsonArray([.. passed.Select(static c => (JsonNode)new JsonObject { ["code"] = c })]);
        }

        AddChanges(entry, changes);
        return _events.Create(tenantId is null ? HostEntryEvent : EntryEvent, JsonSerializer.SerializeToElement(entry), subject: null, id);
    }

    // The entry of a numbered record is made before its number is taken: the data layer says its changes again once the record has it. All else of the entry stays as it was made.
    internal EventEnvelope WithChanges(EventEnvelope envelope, IReadOnlyList<AuditChange> changes)
    {
        var entry = JsonObject.Create(envelope.Data)!;
        entry.Remove("changes");
        entry.Remove("changesTruncated");
        AddChanges(entry, changes);
        return envelope with { Data = JsonSerializer.SerializeToElement(entry) };
    }

    /// <summary>
    /// The audit event of a denied attempt (spec/audit.md section 1): <paramref name="caller"/> lacked the permission of the operation or its feature was off. It has <c>outcome</c> <c>denied</c>,
    /// the <paramref name="kind"/> of the attempted operation, the resolved tenant (null for an operation that has none), and a resource that names the entity but never an id: whether an id is visible
    /// to the tenant is not looked up for a request that was refused, so the entry never reveals it. With <paramref name="suppressed"/> it is the summary of a rate-limit window: no resource,
    /// <c>suppressed</c> set.
    /// </summary>
    public EventEnvelope CreateDenied(Caller caller, Guid? tenantId, AuditKind kind, string? operation, string? resourceType, int? suppressed = null)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var id = _ids.NewId();
        var actorType = caller.Kind == PrincipalKind.Agent ? ActorType.Agent : ActorType.User;
        var actor = new JsonObject { ["type"] = actorType.ToString().ToLowerInvariant(), ["id"] = caller.Id };
        if (caller.Kind == PrincipalKind.Host)
        {
            actor["level"] = "host";
        }

        var entry = new JsonObject
        {
            ["id"] = id,
            ["occurredAt"] = _time.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture),
            ["tenantId"] = tenantId,
            ["actor"] = actor,
            ["kind"] = KindName(kind),
            ["outcome"] = "denied",
            ["traceId"] = TraceId(),
        };
        if (operation is { Length: > 0 and <= AuditLimits.Operation })
        {
            entry["operation"] = operation;
        }

        if (suppressed is null && resourceType is not null)
        {
            entry["resource"] = new JsonObject { ["type"] = resourceType };
        }

        if (caller.Kind == PrincipalKind.Agent)
        {
            entry["onBehalfOf"] = new JsonObject { ["type"] = "user", ["id"] = caller.OnBehalfOf };
        }

        if (suppressed is { } count)
        {
            entry["suppressed"] = count;
        }

        // The envelope is stamped with the actor and tenant of this attempt, given explicitly: the ambient context is the current request's (its tenant overrides), and a summary is about an earlier one.
        var context = new EventContext(tenantId, actorType, caller.Id, caller.Kind == PrincipalKind.Agent ? caller.OnBehalfOf : null);
        return _events.Create(tenantId is null ? HostEntryEvent : EntryEvent, JsonSerializer.SerializeToElement(entry), subject: null, id, context);
    }

    /// <summary>
    /// The audit event of an accepted tenant switch (spec/audit.md section 1): a host principal acts within <paramref name="tenantId"/> by the permission to switch tenants. Kind <c>tenantSwitch</c>,
    /// outcome <c>succeeded</c>, <c>actor.level</c> <c>host</c>, no resource; it records the switch, not the result of the request.
    /// </summary>
    public EventEnvelope CreateTenantSwitch(Caller host, Guid tenantId, string? operation)
    {
        ArgumentNullException.ThrowIfNull(host);
        var id = _ids.NewId();
        var entry = new JsonObject
        {
            ["id"] = id,
            ["occurredAt"] = _time.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture),
            ["tenantId"] = tenantId,
            ["actor"] = new JsonObject { ["type"] = "user", ["id"] = host.Id, ["level"] = "host" },
            ["kind"] = KindName(AuditKind.TenantSwitch),
            ["outcome"] = "succeeded",
            ["traceId"] = TraceId(),
        };
        if (operation is { Length: > 0 and <= AuditLimits.Operation })
        {
            entry["operation"] = operation;
        }

        return _events.Create(EntryEvent, JsonSerializer.SerializeToElement(entry), subject: null, id, new EventContext(tenantId, ActorType.User, host.Id));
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

        foreach (var (name, value) in context.ActorExtensions ?? new System.Collections.Generic.Dictionary<string, string>())
        {
            if (!name.StartsWith("x-", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"The actor extension \"{name}\" must start with x-.");
            }

            actor[name] = value;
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
