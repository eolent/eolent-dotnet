using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Parties.Contracts;

/// <summary>An address of a company as another module sees it.</summary>
/// <param name="Id">The identifier of the address.</param>
/// <param name="Type">The type: <c>registeredOffice</c>, <c>postal</c>, <c>delivery</c> or <c>other</c>.</param>
/// <param name="Line1">The first line.</param>
/// <param name="Line2">The second line.</param>
/// <param name="City">The city.</param>
/// <param name="PostalCode">The postal code.</param>
/// <param name="Region">The region.</param>
/// <param name="Country">The country, ISO 3166-1 alpha-2.</param>
/// <param name="IsPrimary">Whether this is the primary address.</param>
public sealed record AddressInfo(Guid Id, string Type, string Line1, string? Line2, string City, string? PostalCode, string? Region, string Country, bool IsPrimary);

/// <summary>
/// What another module learns about a company: the facts it may keep a copy of in an issued document (ADR 0009, rule 4; PRD K2). Nothing else is promised. The legacy identifier is never part of it.
/// </summary>
/// <param name="Id">The identifier.</param>
/// <param name="Name">The name.</param>
/// <param name="Kind"><c>legalEntity</c> or <c>naturalPerson</c>.</param>
/// <param name="RegistrationNumber">The company registration number, without spaces and separators.</param>
/// <param name="TaxNumber">The tax (VAT) number, without spaces and separators.</param>
/// <param name="Country">The country, ISO 3166-1 alpha-2.</param>
/// <param name="Email">The general e-mail address.</param>
/// <param name="Language">The preferred language.</param>
/// <param name="Status"><c>active</c> or <c>deactivated</c>: a module checks it before it stores a new reference (K4).</param>
/// <param name="IsErased">Whether the company was erased (D3); its personal facts are placeholders.</param>
/// <param name="PrimaryAddress">The primary address, or null.</param>
/// <param name="OtherAddresses">The other addresses.</param>
public sealed record CompanyInfo(
    Guid Id,
    string Name,
    string Kind,
    string? RegistrationNumber,
    string? TaxNumber,
    string? Country,
    string? Email,
    string? Language,
    string Status,
    bool IsErased,
    AddressInfo? PrimaryAddress,
    IReadOnlyList<AddressInfo> OtherAddresses);

/// <summary>
/// The lookups other modules use instead of reading this module's tables (ADR 0009, rule 2; PRD K1): get by id, get many by ids, search. A module that stores a company id declares this module under
/// <c>dependencies</c> in its manifest. The lookup returns only what the current tenant owns.
/// </summary>
public interface ICompanyLookup
{
    /// <summary>The most ids <see cref="GetManyAsync"/> accepts and the most items <see cref="SearchAsync"/> returns: a larger request is refused, so no caller hands the database an unbounded query.</summary>
    public const int MaxItems = 200;

    /// <summary>One company by id, or null when the current tenant has none. A deactivated or erased company is returned with its state.</summary>
    Task<CompanyInfo?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The companies with these ids (at most <see cref="MaxItems"/> ids); an id the current tenant does not own is left out.</summary>
    Task<IReadOnlyList<CompanyInfo>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>
    /// The companies found by a name, a registration number, a tax number or an e-mail address (the text is compared to each), at most <paramref name="limit"/> (1 to <see cref="MaxItems"/>).
    /// Deactivated companies are left out unless <paramref name="includeDeactivated"/>; erased companies never match.
    /// </summary>
    Task<IReadOnlyList<CompanyInfo>> SearchAsync(string text, int limit, bool includeDeactivated, CancellationToken cancellationToken);
}
