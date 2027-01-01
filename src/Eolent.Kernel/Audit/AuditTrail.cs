using System;
using System.Collections.Generic;
using System.Linq;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Outbox;

namespace Eolent.Kernel.Audit;

/// <summary>
/// Records the actions of spec/audit.md section 1: a custom action, or another mutating operation that changes no field of the entity itself, on an entity whose manifest has <c>auditing</c>. The entry
/// has <c>kind</c> <c>action</c> and the <c>action</c> name, and it is added to the outbox of the current unit of work, so it is committed with the changes of the action or not at all: an action that fails
/// before its commit leaves no entry. A module that records the changes of its resources itself (<see cref="IAuditedByModule"/>) adds their <c>update</c> entries the same way.
/// </summary>
public interface IAuditTrail
{
    /// <summary>
    /// Adds the entry of <paramref name="action"/> on the entity <paramref name="entity"/> of <paramref name="moduleName"/>; nothing when the entity's manifest turns auditing off. <paramref name="action"/> is the
    /// action name as in its path (<c>deactivate</c>), or the <c>operationId</c> of another mutating operation. The entry is saved when the unit of work commits.
    /// </summary>
    /// <exception cref="ArgumentException">The module or entity is not declared, or the action name is not a name.</exception>
    /// <exception cref="Tenants.TenantRequiredException">The entity is tenant-scoped and no tenant is established.</exception>
    void RecordAction(string moduleName, string entity, string? resourceId, string action);

    /// <summary>
    /// Adds an <c>update</c> entry with <paramref name="changes"/> for the resource <paramref name="resourceId"/> of the entity <paramref name="entity"/>; nothing when the entity's manifest turns auditing
    /// off. For a module whose rows implement <see cref="IAuditedByModule"/>: the entry is saved when the unit of work commits, together with the change.
    /// </summary>
    /// <exception cref="ArgumentException">The module or entity is not declared.</exception>
    /// <exception cref="Tenants.TenantRequiredException">The entity is tenant-scoped and no tenant is established.</exception>
    void RecordUpdate(string moduleName, string entity, string? resourceId, IReadOnlyList<AuditChange> changes)
        => throw new NotSupportedException("This audit trail does not record updates.");

    /// <summary>
    /// Adds the <c>create</c> entry of a resource with its values as <paramref name="changes"/>; nothing when the entity's manifest turns auditing off. For rows the data layer does not audit by itself,
    /// and for a record whose identifier the database gives: save the rows, read the identifier, record the entry and commit again, all in one transaction
    /// (<see cref="Persistence.IUnitOfWork.ExecuteInTransactionAsync{T}"/>).
    /// </summary>
    /// <exception cref="ArgumentException">The module or entity is not declared.</exception>
    /// <exception cref="Tenants.TenantRequiredException">The entity is tenant-scoped and no tenant is established.</exception>
    void RecordCreate(string moduleName, string entity, string resourceId, IReadOnlyList<AuditChange> changes)
        => throw new NotSupportedException("This audit trail does not record creates.");

    /// <summary>
    /// Adds the <c>delete</c> entry of a resource; nothing when the entity's manifest turns auditing off. For rows the data layer does not audit by itself: the entry is saved when the unit of work commits,
    /// together with the removal.
    /// </summary>
    /// <exception cref="ArgumentException">The module or entity is not declared.</exception>
    /// <exception cref="Tenants.TenantRequiredException">The entity is tenant-scoped and no tenant is established.</exception>
    void RecordDelete(string moduleName, string entity, string resourceId)
        => throw new NotSupportedException("This audit trail does not record deletes.");

    /// <summary>
    /// Adds the one entry of an import of <paramref name="count"/> records of the entity (<c>kind</c> <c>action</c>, <c>action</c> <c>import</c>, no resource id; spec/import.md section 6); nothing when the entity's
    /// manifest turns auditing off. The entry is saved when the unit of work commits.
    /// </summary>
    void RecordImport(string moduleName, string entity, int count)
        => throw new NotSupportedException("This audit trail does not record imports.");

    /// <summary>
    /// Adds the one entry of an operation over several records of the entity (<c>kind</c> <c>action</c>, <paramref name="action"/> <c>delete-many</c>, <c>change-many</c> or <c>restore-many</c>, no resource id;
    /// spec/many-rows.md section 5); nothing when the entity's manifest turns auditing off. The entry is saved when the unit of work commits.
    /// </summary>
    void RecordMany(string moduleName, string entity, string action, int count)
        => throw new NotSupportedException("This audit trail does not record operations over several records.");

    /// <summary>
    /// Adds the one entry of a load of <paramref name="count"/> records of the entity (<c>kind</c> <c>action</c>, <c>action</c> <c>load</c>, no resource id; spec/load.md section 7.1); nothing when the entity's
    /// manifest turns auditing off. The entry is saved when the unit of work commits.
    /// </summary>
    void RecordLoad(string moduleName, string entity, int count)
        => throw new NotSupportedException("This audit trail does not record loads.");

    /// <summary>
    /// Adds one change carried from the history of an old application to the resource <paramref name="resourceId"/> (spec/load.md section 7.2); nothing when the entity's manifest turns auditing off. Its actor is
    /// always the system with <c>x-component</c> <c>load</c>, so it cannot pass for an entry of something this application did. It is for a load: a caller's request cannot add one.
    /// </summary>
    /// <exception cref="InvalidOperationException">There is a caller, or the entry is added inside the scope of a load, where it would be lost.</exception>
    void RecordCarried(string moduleName, string entity, string resourceId, CarriedAuditEntry carried)
        => throw new NotSupportedException("This audit trail does not record carried history.");
}

/// <inheritdoc />
public sealed class AuditTrail : IAuditTrail
{
    private readonly IModuleCatalog _catalog;
    private readonly AuditEntryFactory _factory;
    private readonly IOutbox _outbox;
    private readonly Tenants.ITenantContext _tenant;

    /// <summary>Creates the trail.</summary>
    public AuditTrail(IModuleCatalog catalog, AuditEntryFactory factory, IOutbox outbox, Tenants.ITenantContext tenant)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(tenant);
        _catalog = catalog;
        _factory = factory;
        _outbox = outbox;
        _tenant = tenant;
    }

    /// <inheritdoc />
    public void RecordAction(string moduleName, string entity, string? resourceId, string action)
    {
        ArgumentException.ThrowIfNullOrEmpty(moduleName);
        ArgumentException.ThrowIfNullOrEmpty(entity);
        ArgumentException.ThrowIfNullOrEmpty(action);
        if (action.Length > 100 || !action.All(static c => char.IsAsciiLetterOrDigit(c) || c == '-'))
        {
            throw new ArgumentException($"\"{action}\" is not an action name: letters, digits and hyphens, at most 100 characters.", nameof(action));
        }

        Add(moduleName, entity, resourceId, AuditKind.Action, [], action);
    }

    /// <inheritdoc />
    public void RecordImport(string moduleName, string entity, int count)
    {
        ArgumentException.ThrowIfNullOrEmpty(moduleName);
        ArgumentException.ThrowIfNullOrEmpty(entity);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        Add(moduleName, entity, null, AuditKind.Action, [], "import", count);
    }

    /// <inheritdoc />
    public void RecordCreate(string moduleName, string entity, string resourceId, IReadOnlyList<AuditChange> changes)
    {
        ArgumentException.ThrowIfNullOrEmpty(moduleName);
        ArgumentException.ThrowIfNullOrEmpty(entity);
        ArgumentException.ThrowIfNullOrEmpty(resourceId);
        ArgumentNullException.ThrowIfNull(changes);
        Add(moduleName, entity, resourceId, AuditKind.Create, changes, null);
    }

    /// <inheritdoc />
    public void RecordDelete(string moduleName, string entity, string resourceId)
    {
        ArgumentException.ThrowIfNullOrEmpty(moduleName);
        ArgumentException.ThrowIfNullOrEmpty(entity);
        ArgumentException.ThrowIfNullOrEmpty(resourceId);
        Add(moduleName, entity, resourceId, AuditKind.Delete, [], null);
    }

    /// <inheritdoc />
    public void RecordMany(string moduleName, string entity, string action, int count)
    {
        ArgumentException.ThrowIfNullOrEmpty(moduleName);
        ArgumentException.ThrowIfNullOrEmpty(entity);
        ArgumentException.ThrowIfNullOrEmpty(action);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        Add(moduleName, entity, null, AuditKind.Action, [], action, count);
    }

    /// <inheritdoc />
    public void RecordLoad(string moduleName, string entity, int count)
    {
        ArgumentException.ThrowIfNullOrEmpty(moduleName);
        ArgumentException.ThrowIfNullOrEmpty(entity);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (Loading.LoadScope.IsActive)
        {
            throw new InvalidOperationException("The entry of a load is recorded after its scope is closed: inside it a unit of work publishes nothing, and the entry would be lost.");
        }

        Add(moduleName, entity, null, AuditKind.Action, [], "load", count);
    }

    /// <inheritdoc />
    public void RecordCarried(string moduleName, string entity, string resourceId, CarriedAuditEntry carried)
    {
        ArgumentException.ThrowIfNullOrEmpty(moduleName);
        ArgumentException.ThrowIfNullOrEmpty(entity);
        ArgumentException.ThrowIfNullOrEmpty(resourceId);
        ArgumentNullException.ThrowIfNull(carried);
        if (Loading.LoadScope.IsActive || new Authorization.AmbientCaller().Current is not null)
        {
            throw new InvalidOperationException("Carried history is added by a load, outside its scope and outside every request.");
        }

        var (type, tenantId) = Declared(moduleName, entity);
        if (type is not null)
        {
            _outbox.Add(_factory.CreateCarried(type, resourceId, tenantId, carried));
        }
    }

    /// <inheritdoc />
    public void RecordUpdate(string moduleName, string entity, string? resourceId, IReadOnlyList<AuditChange> changes)
    {
        ArgumentException.ThrowIfNullOrEmpty(moduleName);
        ArgumentException.ThrowIfNullOrEmpty(entity);
        ArgumentNullException.ThrowIfNull(changes);
        Add(moduleName, entity, resourceId, AuditKind.Update, changes, null);
    }

    private void Add(string moduleName, string entity, string? resourceId, AuditKind kind, IReadOnlyList<AuditChange> changes, string? action, int? count = null)
    {
        var (resourceType, tenantId) = Declared(moduleName, entity);
        if (resourceType is null)
        {
            return;
        }

        if (resourceId is { Length: > AuditLimits.ResourceId })
        {
            resourceId = null;
        }

        _outbox.Add(count is not { } records ? _factory.CreateChange(kind, resourceType, resourceId, tenantId, changes, action)
            : action == "load" ? _factory.CreateLoad(resourceType, tenantId, records)
            : action == "import" ? _factory.CreateImport(resourceType, tenantId, records)
            : _factory.CreateMany(resourceType, tenantId, action!, records));
    }

    // The resource type and tenant of an entry; no type when the entity is not audited.
    private (string? Type, Guid? TenantId) Declared(string moduleName, string entity)
    {
        var manifest = _catalog.Find(moduleName) ?? throw new ArgumentException($"The module \"{moduleName}\" is not installed.", nameof(moduleName));
        var declared = manifest.Entities.FirstOrDefault(e => e.Name == entity) ?? throw new ArgumentException($"The module \"{moduleName}\" declares no entity \"{entity}\".", nameof(entity));
        return !declared.Auditing ? (null, null)
            : (Manifests.ManifestNaming.PascalModule(manifest.Name) + "." + entity, declared.Tenancy != Manifests.Tenancy.None ? _tenant.RequireTenantId() : null);
    }
}
