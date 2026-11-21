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
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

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

    /// <summary>Creates the recorder.</summary>
    public AuditChangeRecorder(IModuleCatalog catalog, AuditEntryFactory factory)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(factory);
        _catalog = catalog;
        _factory = factory;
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

            var (kind, changes) = Describe(entry, entity);
            if (kind == AuditKind.Update && changes.Count == 0)
            {
                // Modified with no property that changed (only the tenant stamp or a concurrency token): nothing to record.
                continue;
            }

            events.Add(_factory.CreateChange(kind, ManifestNaming.PascalModule(module.Name) + "." + entity.Name, ResourceId(entry), entity.Tenancy == Tenancy.TenantScoped, changes));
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

    private static Guid? ResourceId(EntityEntry entry)
    {
        var key = entry.Metadata.FindPrimaryKey();
        return key is { Properties.Count: 1 } && key.Properties[0].ClrType == typeof(Guid) ? (Guid?)entry.Property(key.Properties[0].Name).CurrentValue : null;
    }

    private static (AuditKind Kind, List<AuditChange> Changes) Describe(EntityEntry entry, ManifestEntity entity)
    {
        if (entry.State == EntityState.Deleted)
        {
            return (AuditKind.Delete, []);
        }

        if (entry.State == EntityState.Modified && entry.Entity is ISoftDeletable)
        {
            var was = (bool)entry.Property(nameof(ISoftDeletable.IsDeleted)).OriginalValue!;
            var now = (bool)entry.Property(nameof(ISoftDeletable.IsDeleted)).CurrentValue!;
            if (was != now)
            {
                return (now ? AuditKind.Delete : AuditKind.Restore, []);
            }
        }

        var added = entry.State == EntityState.Added;
        var changes = new List<AuditChange>();
        foreach (var property in entry.Properties.Where(static p => !p.Metadata.IsShadowProperty() && !p.Metadata.IsConcurrencyToken))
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

        return (added ? AuditKind.Create : AuditKind.Update, changes);
    }

    private static JsonNode? ToNode(object? value) => value is null ? null : JsonSerializer.SerializeToNode(value, value.GetType(), ValueOptions);

    private static string Pointer(string name) => name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
}
