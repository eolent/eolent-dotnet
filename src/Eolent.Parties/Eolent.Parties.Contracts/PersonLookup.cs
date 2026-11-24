using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Parties.Contracts;

/// <summary>What another module learns about a person (PRD K1). The legacy identifier is never part of it.</summary>
/// <param name="Id">The identifier.</param>
/// <param name="FirstName">The first name (a placeholder when the person was erased).</param>
/// <param name="LastName">The last name (a placeholder when the person was erased).</param>
/// <param name="Title">The title.</param>
/// <param name="Email">The e-mail address.</param>
/// <param name="Language">The preferred language.</param>
/// <param name="Status"><c>active</c> or <c>deactivated</c>: a module checks it before it stores a new reference (K4).</param>
/// <param name="IsErased">Whether the person was erased (D3).</param>
public sealed record PersonInfo(Guid Id, string FirstName, string LastName, string? Title, string? Email, string? Language, string Status, bool IsErased);

/// <summary>The lookups other modules use for people (ADR 0009, rule 2; PRD K1): get by id, get many by ids, search by name and e-mail.</summary>
public interface IPersonLookup
{
    /// <summary>The most ids <see cref="GetManyAsync"/> accepts and the most items <see cref="SearchAsync"/> returns.</summary>
    public const int MaxItems = 200;

    /// <summary>One person by id, or null when the current tenant has none. A deactivated or erased person is returned with the state.</summary>
    Task<PersonInfo?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The people with these ids (at most <see cref="MaxItems"/>); an id the current tenant does not own is left out.</summary>
    Task<IReadOnlyList<PersonInfo>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>
    /// The people found by name (every word of the text is part of the full name, ignoring case and accents) or by e-mail, at most <paramref name="limit"/> (1 to <see cref="MaxItems"/>).
    /// Deactivated people are left out unless <paramref name="includeDeactivated"/>; erased people never match.
    /// </summary>
    Task<IReadOnlyList<PersonInfo>> SearchAsync(string text, int limit, bool includeDeactivated, CancellationToken cancellationToken);
}
