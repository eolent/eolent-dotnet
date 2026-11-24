using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Parties.Domain;

namespace Eolent.Parties.Application;

/// <summary>The position after which the next page starts: the last item of the previous page.</summary>
/// <param name="CreatedAt">When the last item was created.</param>
/// <param name="Id">Its identifier, which breaks ties between items of the same instant.</param>
public sealed record CompanyPosition(DateTimeOffset CreatedAt, Guid Id);

/// <summary>A page of a list, newest first.</summary>
/// <param name="Items">The items of the page, at most the limit.</param>
/// <param name="HasMore">Whether more items follow the last one.</param>
public sealed record CompanyPage(IReadOnlyList<Company> Items, bool HasMore);

/// <summary>The persistence the use cases need. The Infrastructure layer implements it; the application layer knows nothing of the database.</summary>
public interface ICompanyStore
{
    /// <summary>One tracked company of the current tenant with its addresses, or null.</summary>
    Task<Company?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The companies with these ids, with their addresses.</summary>
    Task<IReadOnlyList<Company>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>
    /// The companies whose name contains the text, or whose normalised registration number or tax number equals it, or whose e-mail contains it; at most <paramref name="limit"/>, with their addresses.
    /// Erased companies never match; deactivated ones only with <paramref name="includeDeactivated"/>.
    /// </summary>
    Task<IReadOnlyList<Company>> SearchAsync(string text, int limit, bool includeDeactivated, CancellationToken cancellationToken);

    /// <summary>The id of another company of the current tenant with this registration number in this country, or null (C3).</summary>
    Task<Guid?> FindByRegistrationNumberAsync(string country, string number, Guid? except, CancellationToken cancellationToken);

    /// <summary>The id of another company of the current tenant with this tax number in this country, or null (C3).</summary>
    Task<Guid?> FindByTaxNumberAsync(string country, string number, Guid? except, CancellationToken cancellationToken);

    /// <summary>The id of another company of the current tenant linked to this person, or null (C4).</summary>
    Task<Guid?> FindByPersonAsync(Guid personId, Guid? except, CancellationToken cancellationToken);

    /// <summary>A page of the current tenant's companies, newest first, after <paramref name="after"/> when given. Deactivated companies only with <paramref name="includeDeactivated"/>.</summary>
    Task<CompanyPage> ListAsync(int limit, CompanyPosition? after, bool includeDeactivated, CancellationToken cancellationToken);

    /// <summary>How many companies the current tenant has: the total of a list that was asked for it.</summary>
    Task<int> CountAsync(bool includeDeactivated, CancellationToken cancellationToken);

    /// <summary>Starts tracking a new company; the unit of work saves it.</summary>
    void Add(Company company);

    /// <summary>Starts tracking a new address; the unit of work saves it.</summary>
    void AddAddress(CompanyAddress address);

    /// <summary>Stops the address from existing; the unit of work saves it.</summary>
    void RemoveAddress(CompanyAddress address);
}
