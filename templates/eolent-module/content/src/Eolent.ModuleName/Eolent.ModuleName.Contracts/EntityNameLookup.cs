using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.ModuleName.Contracts;

/// <summary>What another module learns about an entity: the facts it may keep a copy of in an issued document (ADR 0009, rule 4).</summary>
/// <param name="Id">The identifier.</param>
/// <param name="Name">The name.</param>
public sealed record EntityNameInfo(Guid Id, string Name);

/// <summary>
/// The lookups other modules use instead of reading this module's tables (ADR 0009, rule 2): get by id, get many by ids, search. A module that stores an id of this module declares it under
/// <c>dependencies</c> in its manifest. The lookup returns only what the current tenant owns.
/// </summary>
public interface IEntityNameLookup
{
    /// <summary>One entity by id, or null when the current tenant has none.</summary>
    Task<EntityNameInfo?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The entities with these ids; an id the current tenant does not own is left out.</summary>
    Task<IReadOnlyList<EntityNameInfo>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>The entities whose name contains the text, at most <paramref name="limit"/>.</summary>
    Task<IReadOnlyList<EntityNameInfo>> SearchAsync(string text, int limit, CancellationToken cancellationToken);
}
