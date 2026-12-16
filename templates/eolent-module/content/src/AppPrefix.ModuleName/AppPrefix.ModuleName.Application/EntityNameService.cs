using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Validation;
using AppPrefix.ModuleName.Contracts;
using AppPrefix.ModuleName.Domain;

namespace AppPrefix.ModuleName.Application;

/// <summary>The use cases of the entity. A use case validates, changes the entity and commits through the unit of work; the Api layer only translates HTTP.</summary>
public sealed class EntityNameService : IEntityNameLookup
{
    private readonly IEntityNameStore _store;
    private readonly IUnitOfWork _unit;
    private readonly IIdGenerator _ids;
    private readonly TimeProvider _time;

    /// <summary>Creates the service.</summary>
    public EntityNameService(IEntityNameStore store, IUnitOfWork unit, IIdGenerator ids, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(time);
        _store = store;
        _unit = unit;
        _ids = ids;
        _time = time;
    }

    /// <summary>Creates an entity.</summary>
    public async Task<EntityName> CreateAsync(CreateEntityName request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        new CreateEntityNameValidator().Validate(request).ThrowIfInvalid();
        var now = _time.GetUtcNow();
        var entity = new EntityName { Id = _ids.NewId(), Name = request.Name, CreatedAt = now, UpdatedAt = now };
        _store.Add(entity);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return entity;
    }

    /// <summary>One entity of the current tenant; <see cref="EolentException.NotFound"/> when there is none (an id of another tenant is the same 404).</summary>
    public async Task<EntityName> GetRequiredAsync(Guid id, CancellationToken cancellationToken)
        => await _store.GetAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();

    /// <summary>Applies a change to a loaded entity and saves it. The caller has already checked the precondition of the version.</summary>
    public async Task UpdateAsync(EntityName entity, UpdateEntityName change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(change);
        new UpdateEntityNameValidator().Validate(change).ThrowIfInvalid();
        if (change.Name is not null)
        {
            entity.Name = change.Name;
            entity.UpdatedAt = _time.GetUtcNow();
        }

        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>How many entities the current tenant has, or how many of <paramref name="ids"/> when given.</summary>
    public Task<int> CountAsync(IReadOnlyCollection<Guid>? ids, CancellationToken cancellationToken) => _store.CountAsync(ids, cancellationToken);

    /// <summary>A page of the list; only the entities with one of <paramref name="ids"/> when given.</summary>
    public Task<EntityNamePage> ListAsync(int limit, EntityNamePosition? after, IReadOnlyCollection<Guid>? ids, CancellationToken cancellationToken)
        => _store.ListAsync(limit, after, ids, cancellationToken);

    /// <inheritdoc />
    public async Task<EntityNameInfo?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var entity = await _store.GetAsync(id, cancellationToken).ConfigureAwait(false);
        return entity is null ? null : Info(entity);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<EntityNameInfo>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(ids.Count, IEntityNameLookup.MaxItems);
        var found = await _store.GetManyAsync(ids, cancellationToken).ConfigureAwait(false);
        return [.. found.Select(Info)];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<EntityNameInfo>> SearchAsync(string text, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, IEntityNameLookup.MaxItems);
        var found = await _store.SearchAsync(text, limit, cancellationToken).ConfigureAwait(false);
        return [.. found.Select(Info)];
    }

    private static EntityNameInfo Info(EntityName entity) => new(entity.Id, entity.Name);
}
