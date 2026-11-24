using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Parties.Contracts;

/// <summary>A membership as another module sees it: who is linked to which company, how, and since when.</summary>
/// <param name="Id">The identifier.</param>
/// <param name="CompanyId">The company.</param>
/// <param name="PersonId">The person.</param>
/// <param name="RelationshipCode">The code of the relationship name, for example <c>director</c>.</param>
/// <param name="Position">The position text.</param>
/// <param name="ValidFrom">The first day.</param>
/// <param name="ValidTo">The last day, or null while the membership goes on.</param>
/// <param name="ReportsToMembershipId">The membership this one reports to, or null.</param>
public sealed record MembershipInfo(Guid Id, Guid CompanyId, Guid PersonId, string RelationshipCode, string? Position, DateOnly ValidFrom, DateOnly? ValidTo, Guid? ReportsToMembershipId);

/// <summary>The lookups other modules use for memberships (PRD K1): the people of a company and the companies of a person.</summary>
public interface IMembershipLookup
{
    /// <summary>The most items a call returns.</summary>
    public const int MaxItems = 200;

    /// <summary>The memberships of a company that are in force on a day (today when null), at most <see cref="MaxItems"/>.</summary>
    Task<IReadOnlyList<MembershipInfo>> GetForCompanyAsync(Guid companyId, DateOnly? asOf, CancellationToken cancellationToken);

    /// <summary>The memberships of a person that are in force on a day (today when null), at most <see cref="MaxItems"/>.</summary>
    Task<IReadOnlyList<MembershipInfo>> GetForPersonAsync(Guid personId, DateOnly? asOf, CancellationToken cancellationToken);
}
