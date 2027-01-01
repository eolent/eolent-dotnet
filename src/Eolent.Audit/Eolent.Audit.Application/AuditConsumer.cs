using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Audit.Domain;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Events;
using Eolent.Kernel.Outbox;

namespace Eolent.Audit.Application;

/// <summary>Where entries are written. A store only appends: it has no update or delete (spec/audit.md section 7).</summary>
public interface IAuditStore
{
    /// <summary>Appends an entry of the current tenant. Returns false, and writes nothing, when an entry with the same id is already in the log (a redelivered event).</summary>
    Task<bool> AppendAsync(AuditEntry entry, CancellationToken cancellationToken);

    /// <summary>Appends an entry that has no tenant to the host store. Returns false when an entry with the same id is already there.</summary>
    Task<bool> AppendHostAsync(HostAuditEntry entry, CancellationToken cancellationToken);
}

/// <summary>
/// Consumes <c>audit.entry.recorded</c> and <c>audit.host-entry.recorded</c> and writes the entries to the log (spec/audit.md section 1.1). Delivery is at least once, so the write is idempotent
/// on the entry id. An event that is not a valid entry, or whose entry disagrees with its envelope, is refused with an exception: the dispatcher retries it and, after repeated attempts, keeps
/// it in the outbox as dead, which is the dead-letter store, and logs an error. The log accepts entries only from these events.
/// </summary>
public sealed class AuditConsumer : IEventSubscriber
{
    private static readonly string[] ActorTypes = ["user", "agent", "system"];
    private static readonly string[] Kinds = ["create", "update", "delete", "restore", "action", "read", "tenantSwitch"];
    private static readonly string[] Outcomes = ["succeeded", "denied"];

    // The schema of the specification (spec/audit-entry.schema.json), embedded: an entry is stored only when it conforms, whatever sent the event.
    private static readonly Lazy<LateApexEarlySpeed.Json.Schema.JsonValidator> Schema = new(static () =>
        new LateApexEarlySpeed.Json.Schema.JsonValidator(typeof(AuditConsumer).Assembly.GetManifestResourceStream("Eolent.Audit.audit-entry.schema.json")
            ?? throw new InvalidOperationException("The audit entry schema is missing from the audit module.")));

    private readonly IAuditStore _store;

    /// <summary>Creates the consumer.</summary>
    public AuditConsumer(IAuditStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
    }

    /// <inheritdoc />
    public IReadOnlyCollection<string> EventTypes { get; } = ["audit.entry.recorded", "audit.host-entry.recorded"];

    /// <inheritdoc />
    public async Task HandleAsync(EventEnvelope envelope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var host = envelope.Type == "audit.host-entry.recorded";
        var entry = envelope.Data;
        if (entry.ValueKind != JsonValueKind.Object)
        {
            throw Invalid(envelope, "the data is not an object");
        }

        var result = Schema.Value.Validate(entry.GetRawText());
        if (!result.IsValid)
        {
            throw Invalid(envelope, "it does not conform to the audit entry schema: " + string.Join("; ", result.ValidationErrors.Select(static e => $"{e.InstanceLocation}: {e.ErrorMessage}").Distinct(StringComparer.Ordinal).Take(5)));
        }

        // The entry is the event: same id, same tenant. An entry that names another tenant than its envelope would be filed under the wrong one, so it is refused.
        var id = RequiredGuid(envelope, entry, "id");
        if (id != envelope.Id)
        {
            throw Invalid(envelope, "the entry id is not the event id");
        }

        var tenant = Tenant(envelope, entry);
        if (host != (tenant is null) || tenant != envelope.TenantId)
        {
            throw Invalid(envelope, host ? "a host entry has a tenant" : "the tenant of the entry is not the tenant of its event");
        }

        var actor = Object(envelope, entry, "actor");
        var actorType = OneOf(envelope, actor, "type", ActorTypes);
        var resource = entry.TryGetProperty("resource", out var found) && found.ValueKind == JsonValueKind.Object ? found : (JsonElement?)null;
        var record = host ? (AuditRecord)new HostAuditEntry() : new AuditEntry { TenantId = tenant!.Value };
        record.Id = id;
        record.OccurredAt = DateTimeOffset.Parse(RequiredString(envelope, entry, "occurredAt"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        record.ActorType = actorType;
        record.ActorId = OptionalGuid(envelope, actor, "id");
        record.OnBehalfOfId = entry.TryGetProperty("onBehalfOf", out var onBehalf) && onBehalf.ValueKind == JsonValueKind.Object ? OptionalGuid(envelope, onBehalf, "id") : null;
        record.Kind = OneOf(envelope, entry, "kind", Kinds);
        record.Outcome = OneOf(envelope, entry, "outcome", Outcomes);
        record.Operation = OptionalString(entry, "operation");
        record.ResourceType = resource is { } r ? OptionalString(r, "type") : null;
        record.ResourceId = resource is { } r2 ? OptionalString(r2, "id") : null;
        var parent = entry.TryGetProperty("parent", out var of) && of.ValueKind == JsonValueKind.Object ? of : (JsonElement?)null;
        record.ParentType = parent is { } p ? OptionalString(p, "type") : null;
        record.ParentId = parent is { } p2 ? OptionalString(p2, "id") : null;
        record.TraceId = RequiredString(envelope, entry, "traceId");
        record.Json = entry.GetRawText();
        Limit(envelope, "operation", record.Operation, AuditLimits.Operation);
        Limit(envelope, "resource.type", record.ResourceType, AuditLimits.ResourceType);
        Limit(envelope, "resource.id", record.ResourceId, AuditLimits.ResourceId);
        Limit(envelope, "parent.type", record.ParentType, AuditLimits.ResourceType);
        Limit(envelope, "parent.id", record.ParentId, AuditLimits.ResourceId);
        Limit(envelope, "traceId", record.TraceId, AuditLimits.TraceId);

        if (record is AuditEntry tenantEntry)
        {
            await _store.AppendAsync(tenantEntry, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await _store.AppendHostAsync((HostAuditEntry)record, cancellationToken).ConfigureAwait(false);
        }
    }

    // The columns the log filters on have a length; an entry beyond it is refused here with a clear reason, not by the database after every retry.
    private static void Limit(EventEnvelope envelope, string name, string? value, int max)
    {
        if (value is not null && value.Length > max)
        {
            throw Invalid(envelope, $"\"{name}\" is longer than {max} characters");
        }
    }

    private static InvalidOperationException Invalid(EventEnvelope envelope, string reason)
        => new($"The audit event {envelope.Id} ({envelope.Type}) is not a valid entry: {reason}.");

    private static JsonElement Property(EventEnvelope envelope, JsonElement from, string name)
        => from.TryGetProperty(name, out var value) ? value : throw Invalid(envelope, $"\"{name}\" is missing");

    private static JsonElement Object(EventEnvelope envelope, JsonElement from, string name)
        => Property(envelope, from, name) is { ValueKind: JsonValueKind.Object } value ? value : throw Invalid(envelope, $"\"{name}\" is not an object");

    private static string RequiredString(EventEnvelope envelope, JsonElement from, string name)
        => Property(envelope, from, name) is { ValueKind: JsonValueKind.String } value && value.GetString() is { Length: > 0 } text ? text : throw Invalid(envelope, $"\"{name}\" is not a string");

    private static Guid RequiredGuid(EventEnvelope envelope, JsonElement from, string name)
        => Guid.TryParse(RequiredString(envelope, from, name), out var id) ? id : throw Invalid(envelope, $"\"{name}\" is not a UUID");

    private static string? OptionalString(JsonElement from, string name)
        => from.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static Guid? OptionalGuid(EventEnvelope envelope, JsonElement from, string name)
        => OptionalString(from, name) is { } text ? (Guid.TryParse(text, out var id) ? id : throw Invalid(envelope, $"\"{name}\" is not a UUID")) : null;

    private static Guid? Tenant(EventEnvelope envelope, JsonElement entry)
    {
        var value = Property(envelope, entry, "tenantId");
        return value.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.String when Guid.TryParse(value.GetString(), out var id) => id,
            _ => throw Invalid(envelope, "\"tenantId\" is not a UUID or null"),
        };
    }

    private static string OneOf(EventEnvelope envelope, JsonElement from, string name, string[] allowed)
        => RequiredString(envelope, from, name) is var value && Array.IndexOf(allowed, value) >= 0 ? value : throw Invalid(envelope, $"\"{name}\" is not one of {string.Join(", ", allowed)}");
}
