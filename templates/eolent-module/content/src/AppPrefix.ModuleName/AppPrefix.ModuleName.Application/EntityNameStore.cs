using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AppPrefix.ModuleName.Domain;

namespace AppPrefix.ModuleName.Application;

/// <summary>The position after which the next page starts: the last item of the previous page.</summary>
/// <param name="CreatedAt">When the last item was created.</param>
/// <param name="Id">Its identifier, which breaks ties between items of the same instant.</param>
public sealed record EntityNamePosition(DateTimeOffset CreatedAt, Guid Id);

/// <summary>A page of a list, newest first.</summary>
/// <param name="Items">The items of the page, at most the limit.</param>
/// <param name="HasMore">Whether more items follow the last one.</param>
public sealed record EntityNamePage(IReadOnlyList<EntityName> Items, bool HasMore);

/// <summary>The persistence the use cases need. The Infrastructure layer implements it; the application layer knows nothing of the database.</summary>
public interface IEntityNameStore
{
    /// <summary>One tracked entity of the current tenant, or null.</summary>
    Task<EntityName?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The entities with these ids.</summary>
    Task<IReadOnlyList<EntityName>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>The entities whose name contains the text, at most <paramref name="limit"/>.</summary>
    Task<IReadOnlyList<EntityName>> SearchAsync(string text, int limit, CancellationToken cancellationToken);

    /// <summary>A page of the current tenant's entities, newest first, after <paramref name="after"/> when given; only those with one of <paramref name="ids"/> when given.</summary>
    Task<EntityNamePage> ListAsync(int limit, EntityNamePosition? after, IReadOnlyCollection<Guid>? ids, CancellationToken cancellationToken);

    /// <summary>How many entities the current tenant has, or how many of <paramref name="ids"/> when given: the total of a list that was asked for it.</summary>
    Task<int> CountAsync(IReadOnlyCollection<Guid>? ids, CancellationToken cancellationToken);

    /// <summary>Starts tracking a new entity; the unit of work saves it.</summary>
    void Add(EntityName entity);
}
