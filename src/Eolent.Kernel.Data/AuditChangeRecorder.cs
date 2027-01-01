using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Events;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Eolent.Kernel.Data;

/// <summary>
/// Turns the changes a context tracks into audit events (spec/audit.md sections 1 and 5): for each added, changed or deleted entity of an entity whose manifest has
/// <c>auditing</c> (the default), one entry with the kind, the resource, and the properties that changed named as in the API (camelCase), secrets redacted.
/// The unit of work saves the events in the outbox in the same transaction as the changes.
/// </summary>
public sealed class AuditChangeRecorder
{
    private static readonly JsonSerializerOptions ValueOptions = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private readonly IModuleCatalog _catalog;
    private readonly AuditEntryFactory _factory;
    private readonly ITenantContext _tenant;

    /// <summary>Creates the recorder.</summary>
    public AuditChangeRecorder(IModuleCatalog catalog, AuditEntryFactory factory, ITenantContext tenant)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(tenant);
        _catalog = catalog;
        _factory = factory;
        _tenant = tenant;
    }

    /// <summary>The audit events of everything the tracker holds as added, modified or deleted. Call after <c>DetectChanges</c>.</summary>
    public IReadOnlyList<EventEnvelope> Collect(ChangeTracker tracker)
    {
        ArgumentNullException.ThrowIfNull(tracker);
        var events = new List<EventEnvelope>();
        var entries = tracker.Entries().Where(static e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted && e.Entity is not IAuditedByModule).ToList();
        // The records that have an entry of their own, and the records whose lines changed: those get an update also when nothing else of them did (spec/lines.md section 8).
        var written = new HashSet<(Type, string)>();
        var withLines = new Dictionary<(Type, string), IReadOnlyEntityType>();
        foreach (var entry in entries)
        {
            var record = entry.Entity is IRecordLine ? LineRecords.RecordOf(entry.Metadata) : null;
            string? recordId = null;
            if (record is not null)
            {
                recordId = LineRecords.RecordId(entry, record).ToString("D");
                if (entry.State != EntityState.Modified || entry.Properties.Any(static p => p.IsModified && !Equals(p.OriginalValue, p.CurrentValue)))
                {
                    withLines[(record.PrincipalEntityType.ClrType, recordId)] = record.PrincipalEntityType;
                }

                // The lines of a purged record go without entries of their own.
                if (entry.State == EntityState.Deleted && Purged(tracker, record.PrincipalEntityType.ClrType, LineRecords.RecordId(entry, record)))
                {
                    continue;
                }
            }

            if (Find(entry.Metadata.ClrType) is not var (module, entity) || !entity.Auditing)
            {
                continue;
            }

            var resourceType = ManifestNaming.PascalModule(module.Name) + "." + entity.Name;
            var resourceId = ResourceId(entry);
            var tenantId = TenantOf(entry, entity);
            foreach (var (kind, changes, action) in Describe(entry, entity, record))
            {
                events.Add(record is null
                    ? _factory.CreateChange(kind, resourceType, resourceId, tenantId, changes, action)
                    : _factory.CreateLineChange(kind, resourceType, resourceId, tenantId, changes, (string)record.FindAnnotation(LinesModelConvention.Annotation)!.Value!, recordId!));
                if (resourceId is not null)
                {
                    written.Add((entry.Metadata.ClrType, resourceId));
                }
            }
        }

        foreach (var ((type, id), _) in withLines.Where(l => !written.Contains(l.Key)))
        {
            if (Find(type) is var (module, entity) && entity.Auditing)
            {
                events.Add(_factory.CreateChange(AuditKind.Update, ManifestNaming.PascalModule(module.Name) + "." + entity.Name, id, entity.Tenancy == Tenancy.TenantScoped ? _tenant.RequireTenantId() : null, []));
            }
        }

        return events;
    }

    private static bool Purged(ChangeTracker tracker, Type type, Guid id)
        => tracker.Entries<ISoftDeletable>().Any(e => e.State == EntityState.Deleted && e.Metadata.ClrType == type && e.Metadata.FindPrimaryKey() is { Properties: [var key] } && Equals(e.Property(key.Name).CurrentValue, id));

    // The same rule as the model check (ModuleNamespaces): a class named like a manifest entity in the namespace root of its module; an entity of no manifest is not audited.
    private (ModuleManifest Module, ManifestEntity Entity)? Find(Type type) => ModuleNamespaces.Find(_catalog, type);

    // The tenant of the entry: the current tenant, which is the one the save stamps on an added row and the only one a row may belong to (EnforceTenancy); no tenant at all is TenantRequiredException.
    private Guid? TenantOf(EntityEntry entry, ManifestEntity entity)
    {
        if (entity.Tenancy == Tenancy.None)
        {
            return null;
        }

        // The same refusal as the save would give, said before the entry is built, so the error names the row and its tenant.
        var current = _tenant.RequireTenantId();
        if (entry.Entity is ITenantScoped { TenantId: var own } && own != Guid.Empty && own != current)
        {
            throw new InvalidOperationException($"{entry.Metadata.DisplayName()} belongs to tenant {own}, not to the current tenant {current}. A row belongs to the tenant that creates it.");
        }

        return current;
    }

    // The key as text, whatever its type; a composite key names no single resource, so the entry has no id.
    private static string? ResourceId(EntityEntry entry)
    {
        // An imported row is named by its API identifier, never by the key of its table (hub ADR 0018); before the insert the database has not given it yet.
        var named = ImportedIdentifier(entry) ?? (entry.Metadata.FindPrimaryKey() is { Properties.Count: 1 } key ? key.Properties[0] : null);
        if (named is null)
        {
            return null;
        }

        var property = entry.Property(named.Name);
        var text = IsPlaceholder(entry, property) ? null : Convert.ToString(property.CurrentValue, System.Globalization.CultureInfo.InvariantCulture);

        // A key longer than the audit store keeps is left out like a composite key: the entry still names the type, and is never refused for its length.
        return text is { Length: > AuditLimits.ResourceId } ? null : text;
    }

    // The entry is written before the save, so a key the database generates (identity, sequence) has no value yet: only a temporary or default placeholder. Neither the resource id nor the
    // change set states it as a fact; keys the application assigns (Guid ids) are always known.
    private static IProperty? ImportedIdentifier(EntityEntry entry)
        => entry.Metadata.GetProperties().FirstOrDefault(static p => p.FindAnnotation(BoundTenantModelExtensions.Identifier) is not null);

    private static bool IsPlaceholder(EntityEntry entry, PropertyEntry property)
    {
        if (entry.State == EntityState.Added && property.Metadata.FindAnnotation(BoundTenantModelExtensions.Identifier) is not null)
        {
            return property.CurrentValue is Guid none && none == Guid.Empty;
        }

        if (entry.State != EntityState.Added || !property.Metadata.IsPrimaryKey())
        {
            return false;
        }

        var value = property.CurrentValue;
        var clrDefault = value is not null && value.GetType().IsValueType ? Activator.CreateInstance(value.GetType()) : null;
        return property.IsTemporary || (property.Metadata.ValueGenerated.HasFlag(ValueGenerated.OnAdd) && Equals(value, clrDefault));
    }

    private static List<(AuditKind Kind, List<AuditChange> Changes, string? Action)> Describe(EntityEntry entry, ManifestEntity entity, IReadOnlyForeignKey? record)
    {
        if (entry.State == EntityState.Deleted)
        {
            // A tracked delete of a soft-deletable row that stayed a delete is a purge (the scope of EolentDbContextSoftDelete.Purging).
            return [(AuditKind.Delete, [], entry.Entity is ISoftDeletable ? "purge" : null)];
        }

        var result = new List<(AuditKind, List<AuditChange>, string?)>();
        var skip = new HashSet<string>(StringComparer.Ordinal);
        if (entry.State == EntityState.Modified && entry.Entity is ISoftDeletable)
        {
            var was = (bool)entry.Property(nameof(ISoftDeletable.IsDeleted)).OriginalValue!;
            var now = (bool)entry.Property(nameof(ISoftDeletable.IsDeleted)).CurrentValue!;
            if (was != now)
            {
                // The flag is what the delete or restore entry says; any other property changed in the same save is an update of its own.
                result.Add((now ? AuditKind.Delete : AuditKind.Restore, [], null));
                skip.Add(nameof(ISoftDeletable.IsDeleted));
                skip.Add(nameof(ISoftDeletable.DeletedAt));
                skip.Add(nameof(ISoftDeletable.DeletedBy));
            }
        }

        // Of a line, the place is a change of its record and the id of the record is the entry's parent.
        if (record is not null)
        {
            skip.Add(nameof(IRecordLine.Position));
            skip.Add(record.Properties[0].Name);
        }

        var added = entry.State == EntityState.Added;
        var changes = new List<AuditChange>();
        var tableKey = ImportedIdentifier(entry) is null ? null : entry.Metadata.FindPrimaryKey();
        foreach (var property in entry.Properties.Where(p => !p.Metadata.IsShadowProperty() && !p.Metadata.IsConcurrencyToken && !skip.Contains(p.Metadata.Name) && tableKey?.Properties.Contains(p.Metadata) != true && p.Metadata.PropertyInfo?.GetCustomAttributes(typeof(AuditIgnoreAttribute), false).Length is null or 0))
        {
            var name = property.Metadata.Name;
            var path = "/" + Pointer(JsonNamingPolicy.CamelCase.ConvertName(name));
            var secret = AuditRedaction.IsSecret(name, entity.SensitiveProperties);
            if (added)
            {
                if (property.CurrentValue is not null && !IsPlaceholder(entry, property))
                {
                    changes.Add(secret ? AuditChange.Secret(path) : Created(path, property.CurrentValue));
                }
            }
            else if (property.IsModified && !Equals(property.OriginalValue, property.CurrentValue))
            {
                changes.Add(secret ? AuditChange.Secret(path) : Changed(path, property.OriginalValue, property.CurrentValue));
            }
        }

        // Modified with no property that changed (only the tenant stamp or a concurrency token): nothing to record.
        if (added || changes.Count > 0)
        {
            result.Add((added ? AuditKind.Create : AuditKind.Update, changes, null));
        }

        return result;
    }

    private static JsonNode? ToNode(object? value) => value is null ? null : JsonSerializer.SerializeToNode(value, value.GetType(), ValueOptions);

    // A value that is a JSON object or array can hold a secret under a key (a settings blob with an apiToken). The property is then recorded as changed without its values, like a secret property:
    // the entry must never carry the secret, and recording must never fail the save of an entity because of what it holds.
    private static bool HoldsSecret(JsonNode? node) => node switch
    {
        JsonObject o => o.Any(static p => AuditRedaction.IsSecret(p.Key, []) || HoldsSecret(p.Value)),
        JsonArray a => a.Any(static item => HoldsSecret(item)),
        _ => false,
    };

    private static AuditChange Created(string path, object value)
    {
        var node = ToNode(value);
        return HoldsSecret(node) ? AuditChange.Secret(path) : AuditChange.Created(path, node);
    }

    private static AuditChange Changed(string path, object? oldValue, object? newValue)
    {
        var (before, after) = (ToNode(oldValue), ToNode(newValue));
        return HoldsSecret(before) || HoldsSecret(after) ? AuditChange.Secret(path) : AuditChange.Changed(path, before, after);
    }

    private static string Pointer(string name) => name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
}
