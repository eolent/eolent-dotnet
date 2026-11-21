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
        foreach (var entry in tracker.Entries().Where(static e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted).ToList())
        {
            if (Find(entry.Metadata.ClrType) is not var (module, entity) || !entity.Auditing)
            {
                continue;
            }

            var resourceType = ManifestNaming.PascalModule(module.Name) + "." + entity.Name;
            var resourceId = ResourceId(entry);
            var tenantId = TenantOf(entry, entity);
            foreach (var (kind, changes) in Describe(entry, entity))
            {
                events.Add(_factory.CreateChange(kind, resourceType, resourceId, tenantId, changes));
            }
        }

        return events;
    }

    // The same rule as the model check: a class named like a manifest entity in Eolent.<Module>.*; an entity of no manifest is not audited.
    private (ModuleManifest Module, ManifestEntity Entity)? Find(Type type)
    {
        foreach (var manifest in _catalog.Manifests)
        {
            var prefix = "Eolent." + ManifestNaming.PascalModule(manifest.Name) + ".";
            if (type.Namespace is { } ns && ns.StartsWith(prefix, StringComparison.Ordinal) && manifest.Entities.FirstOrDefault(e => e.Name == type.Name) is { } entity)
            {
                return (manifest, entity);
            }
        }

        return null;
    }

    // The entity's own tenant (a row that is added has it stamped only when it is saved, so a row with none yet belongs to the current tenant, which is the one the save will stamp).
    private Guid? TenantOf(EntityEntry entry, ManifestEntity entity)
    {
        if (entity.Tenancy != Tenancy.TenantScoped)
        {
            return null;
        }

        var tenant = entry.Entity is ITenantScoped scoped && scoped.TenantId != Guid.Empty ? scoped.TenantId : _tenant.RequireTenantId();
        return tenant;
    }

    // The key as text, whatever its type; a composite key names no single resource, so the entry has no id.
    private static string? ResourceId(EntityEntry entry)
    {
        var key = entry.Metadata.FindPrimaryKey();
        if (key is not { Properties.Count: 1 })
        {
            return null;
        }

        var property = entry.Property(key.Properties[0].Name);
        var value = property.CurrentValue;

        // The entry is written before the save, so a key the database generates (identity, sequence) has no value yet: only a temporary or default placeholder. The entry then names no id
        // rather than a wrong one; keys the application assigns (Guid ids) are always known.
        var clrDefault = value is not null && value.GetType().IsValueType ? Activator.CreateInstance(value.GetType()) : null;
        if (entry.State == EntityState.Added && (property.IsTemporary || (key.Properties[0].ValueGenerated.HasFlag(ValueGenerated.OnAdd) && Equals(value, clrDefault))))
        {
            return null;
        }

        return Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static List<(AuditKind Kind, List<AuditChange> Changes)> Describe(EntityEntry entry, ManifestEntity entity)
    {
        if (entry.State == EntityState.Deleted)
        {
            return [(AuditKind.Delete, [])];
        }

        var result = new List<(AuditKind, List<AuditChange>)>();
        var skip = new HashSet<string>(StringComparer.Ordinal);
        if (entry.State == EntityState.Modified && entry.Entity is ISoftDeletable)
        {
            var was = (bool)entry.Property(nameof(ISoftDeletable.IsDeleted)).OriginalValue!;
            var now = (bool)entry.Property(nameof(ISoftDeletable.IsDeleted)).CurrentValue!;
            if (was != now)
            {
                // The flag is what the delete or restore entry says; any other property changed in the same save is an update of its own.
                result.Add((now ? AuditKind.Delete : AuditKind.Restore, []));
                skip.Add(nameof(ISoftDeletable.IsDeleted));
            }
        }

        var added = entry.State == EntityState.Added;
        var changes = new List<AuditChange>();
        foreach (var property in entry.Properties.Where(p => !p.Metadata.IsShadowProperty() && !p.Metadata.IsConcurrencyToken && !skip.Contains(p.Metadata.Name)))
        {
            var name = property.Metadata.Name;
            var path = "/" + Pointer(JsonNamingPolicy.CamelCase.ConvertName(name));
            var secret = AuditRedaction.IsSecret(name, entity.SensitiveProperties);
            if (added)
            {
                if (property.CurrentValue is not null)
                {
                    changes.Add(secret ? AuditChange.Secret(path) : AuditChange.Created(path, ToNode(property.CurrentValue)));
                }
            }
            else if (property.IsModified && !Equals(property.OriginalValue, property.CurrentValue))
            {
                changes.Add(secret ? AuditChange.Secret(path) : AuditChange.Changed(path, ToNode(property.OriginalValue), ToNode(property.CurrentValue)));
            }
        }

        // Modified with no property that changed (only the tenant stamp or a concurrency token): nothing to record.
        if (added || changes.Count > 0)
        {
            result.Add((added ? AuditKind.Create : AuditKind.Update, changes));
        }

        return result;
    }

    private static JsonNode? ToNode(object? value) => value is null ? null : JsonSerializer.SerializeToNode(value, value.GetType(), ValueOptions);

    private static string Pointer(string name) => name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
}
