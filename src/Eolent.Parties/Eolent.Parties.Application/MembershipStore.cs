using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Parties.Domain;

namespace Eolent.Parties.Application;

/// <summary>The position after which the next page of memberships starts.</summary>
/// <param name="CreatedAt">When the last item was created.</param>
/// <param name="Id">Its identifier, which breaks ties.</param>
public sealed record MembershipPosition(DateTimeOffset CreatedAt, Guid Id);

/// <summary>A page of memberships, newest first.</summary>
/// <param name="Items">The items of the page.</param>
/// <param name="HasMore">Whether more items follow.</param>
public sealed record MembershipPage(IReadOnlyList<Membership> Items, bool HasMore);

/// <summary>What a membership list is narrowed to. <see cref="AsOf"/> keeps the memberships in force on that day; null keeps the whole history.</summary>
/// <param name="CompanyId">Only this company.</param>
/// <param name="PersonId">Only this person.</param>
/// <param name="RelationshipNameId">Only this relationship name.</param>
/// <param name="AsOf">The day the membership is in force, or null for all.</param>
public sealed record MembershipFilter(Guid? CompanyId, Guid? PersonId, Guid? RelationshipNameId, DateOnly? AsOf);

/// <summary>The persistence the membership use cases need.</summary>
public interface IMembershipStore
{
    /// <summary>One tracked membership of the current tenant, or null.</summary>
    Task<Membership?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Every membership of a company, the whole history, not tracked (the hierarchy and the loop check read the tree from it).</summary>
    Task<IReadOnlyList<Membership>> ListForCompanyAsync(Guid companyId, CancellationToken cancellationToken);

    /// <summary>Every membership of a person, not tracked.</summary>
    Task<IReadOnlyList<Membership>> ListForPersonAsync(Guid personId, CancellationToken cancellationToken);

    /// <summary>A membership of the same person, company and relationship name whose period shares a day with the given one (M2), or null.</summary>
    Task<Membership?> FindOverlappingAsync(Guid companyId, Guid personId, Guid relationshipNameId, DateOnly firstDay, DateOnly? lastDay, Guid? except, CancellationToken cancellationToken);

    /// <summary>
    /// The memberships in the same company with the same relationship name whose period shares a day with the given one and whose person is another record with the same <paramref name="nameKey"/>, not erased (M2a).
    /// </summary>
    Task<IReadOnlyList<Membership>> FindNamesakeOverlapsAsync(Guid companyId, Guid relationshipNameId, string nameKey, Guid personId, DateOnly firstDay, DateOnly? lastDay, Guid? except, CancellationToken cancellationToken);

    /// <summary>The memberships that report to this one, any period.</summary>
    Task<IReadOnlyList<Membership>> GetSubordinatesAsync(Guid managerId, CancellationToken cancellationToken);

    /// <summary>A page of memberships, newest first.</summary>
    Task<MembershipPage> ListAsync(int limit, MembershipPosition? after, MembershipFilter filter, CancellationToken cancellationToken);

    /// <summary>How many memberships match.</summary>
    Task<int> CountAsync(MembershipFilter filter, CancellationToken cancellationToken);

    /// <summary>Starts tracking a new membership.</summary>
    void Add(Membership membership);
}

/// <summary>The persistence the relationship-name use cases need.</summary>
public interface IRelationshipNameStore
{
    /// <summary>One tracked relationship name with its texts, or null.</summary>
    Task<RelationshipName?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The relationship names with these ids, with their texts, not tracked.</summary>
    Task<IReadOnlyList<RelationshipName>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>The relationship names of the tenant, by code; the deactivated ones only with <paramref name="includeDeactivated"/>.</summary>
    Task<IReadOnlyList<RelationshipName>> ListAsync(bool includeDeactivated, CancellationToken cancellationToken);

    /// <summary>The id of the relationship name with this code, or null.</summary>
    Task<Guid?> FindByCodeAsync(string code, CancellationToken cancellationToken);

    /// <summary>How many relationship names the tenant has (none means the starting set was not added yet).</summary>
    Task<int> CountAsync(CancellationToken cancellationToken);

    /// <summary>Starts tracking a new relationship name (its texts follow it).</summary>
    void Add(RelationshipName name);

    /// <summary>Starts tracking a new text.</summary>
    void AddText(RelationshipNameText text);

    /// <summary>Stops a text from existing.</summary>
    void RemoveText(RelationshipNameText text);
}
