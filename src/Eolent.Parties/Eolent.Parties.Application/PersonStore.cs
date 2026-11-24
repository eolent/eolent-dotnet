using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Parties.Domain;

namespace Eolent.Parties.Application;

/// <summary>The position after which the next page of people starts.</summary>
/// <param name="CreatedAt">When the last item was created.</param>
/// <param name="Id">Its identifier, which breaks ties.</param>
public sealed record PersonPosition(DateTimeOffset CreatedAt, Guid Id);

/// <summary>A page of people, newest first.</summary>
/// <param name="Items">The items of the page.</param>
/// <param name="HasMore">Whether more items follow.</param>
public sealed record PersonPage(IReadOnlyList<Person> Items, bool HasMore);

/// <summary>The persistence the person use cases need.</summary>
public interface IPersonStore
{
    /// <summary>One tracked person of the current tenant, or null.</summary>
    Task<Person?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The people with these ids.</summary>
    Task<IReadOnlyList<Person>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>The people whose full name contains every word of the text (ignoring case and accents) or whose e-mail contains it; erased people never match.</summary>
    Task<IReadOnlyList<Person>> SearchAsync(string text, int limit, bool includeDeactivated, CancellationToken cancellationToken);

    /// <summary>The id of another person of the current tenant with this e-mail address, or null (P3).</summary>
    Task<Guid?> FindByEmailAsync(string email, Guid? except, CancellationToken cancellationToken);

    /// <summary>The people, not erased, whose normalised full name equals <paramref name="nameKey"/> (P3, M2a).</summary>
    Task<IReadOnlyList<Person>> FindNamesakesAsync(string nameKey, Guid? except, CancellationToken cancellationToken);

    /// <summary>The ids of the people confirmed as different humans from this one (both directions are stored).</summary>
    Task<IReadOnlyList<Guid>> GetDistinctIdsAsync(Guid personId, CancellationToken cancellationToken);

    /// <summary>A page of the current tenant's people, newest first.</summary>
    Task<PersonPage> ListAsync(int limit, PersonPosition? after, bool includeDeactivated, CancellationToken cancellationToken);

    /// <summary>How many people the current tenant has.</summary>
    Task<int> CountAsync(bool includeDeactivated, CancellationToken cancellationToken);

    /// <summary>The id of the company of kind <c>naturalPerson</c> linked to this person, or null (C4).</summary>
    Task<Guid?> FindLinkedCompanyAsync(Guid personId, CancellationToken cancellationToken);

    /// <summary>Starts tracking a new person.</summary>
    void Add(Person person);

    /// <summary>Starts tracking a confirmed pair (one direction).</summary>
    void AddPair(PersonDistinctPair pair);
}

/// <summary>Who may confirm that two people with the same name are different humans (P3): the user, when the caller holds the permission, otherwise null.</summary>
public interface IDistinctConfirmer
{
    /// <summary>The id of the user confirming, or null when the caller may not confirm.</summary>
    Task<Guid?> ConfirmerAsync(CancellationToken cancellationToken);
}
