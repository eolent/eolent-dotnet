using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Validation;
using Eolent.Parties.Contracts;
using Eolent.Parties.Domain;

namespace Eolent.Parties.Application;

/// <summary>
/// What the events of a company carry: the identifier and the kind. The name is left out because the name of a company of kind <c>naturalPerson</c> is the name of a human; a consumer that needs it asks the lookup
/// (PRD section 7).
/// </summary>
/// <param name="CompanyId">The company.</param>
/// <param name="Kind">The kind.</param>
public sealed record CompanyEventData(Guid CompanyId, string Kind);

/// <summary>The use cases of companies and their addresses (C1 to C4). A use case validates, changes the entity and commits through the unit of work; the Api layer only translates HTTP.</summary>
public sealed class CompanyService : ICompanyLookup
{
    /// <summary>The event type of a new company.</summary>
    public const string Created = "parties.company.created";

    /// <summary>The event type of a changed company, an address included.</summary>
    public const string Updated = "parties.company.updated";

    /// <summary>The event type of a deactivated company.</summary>
    public const string Deactivated = "parties.company.deactivated";

    /// <summary>The event type of a reactivated company.</summary>
    public const string Reactivated = "parties.company.reactivated";

    private readonly ICompanyStore _store;
    private readonly IUnitOfWork _unit;
    private readonly IIdGenerator _ids;
    private readonly TimeProvider _time;
    private readonly IOutbox _outbox;
    private readonly IPersonStore _people;

    /// <summary>Creates the service.</summary>
    public CompanyService(ICompanyStore store, IUnitOfWork unit, IIdGenerator ids, TimeProvider time, IOutbox outbox, IPersonStore people)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(people);
        _people = people;
        _store = store;
        _unit = unit;
        _ids = ids;
        _time = time;
        _outbox = outbox;
    }

    /// <summary>Creates a company.</summary>
    public Task<Company> CreateAsync(CreateCompany request, CancellationToken cancellationToken)
        => InSerializableAsync(token => CreateCoreAsync(request, token), cancellationToken);

    /// <summary>Runs <paramref name="work"/> (its reads, checks and commit) in a serialisable transaction: the rules over rows hold when requests race (PRD X3), and a unique index that still refuses is answered like its check (PRD X4).</summary>
    public Task<T> InSerializableAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
        => PartiesTransactions.RunAsync(_unit, work, cancellationToken);

    private async Task<Company> CreateCoreAsync(CreateCompany request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var draft = CompanyDraft.From(request);
        new CompanyDraftValidator().Validate(draft).ThrowIfInvalid();
        var now = _time.GetUtcNow();
        var company = new Company { Id = _ids.NewId(), CreatedAt = now, UpdatedAt = now };
        draft.ApplyTo(company);
        await RefuseDuplicatesAsync(company, cancellationToken).ConfigureAwait(false);
        _store.Add(company);
        Publish(Created, company);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return company;
    }

    /// <summary>One company of the current tenant; <see cref="EolentException.NotFound"/> when there is none (an id of another tenant is the same 404).</summary>
    public async Task<Company> GetRequiredAsync(Guid id, CancellationToken cancellationToken)
        => await _store.GetAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();

    /// <summary>Applies a JSON Merge Patch to a loaded company and saves it. The caller has already checked the precondition of the version.</summary>
    public async Task UpdateAsync(Company company, MergePatch patch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(company);
        ArgumentNullException.ThrowIfNull(patch);
        patch.ThrowIfInvalid();
        var draft = CompanyDraft.From(company, patch);
        new CompanyDraftValidator().Validate(draft).ThrowIfInvalid();

        // The checks run on a copy, so a refused change leaves the loaded company as it was.
        var candidate = new Company { Id = company.Id };
        draft.ApplyTo(candidate);
        if (candidate.PersonId != company.PersonId && candidate.PersonId is { } linked)
        {
            await CheckPersonLinkAsync(candidate, linked, cancellationToken).ConfigureAwait(false);
        }

        if ((candidate.RegistrationNumber, candidate.TaxNumber, candidate.Country) != (company.RegistrationNumber, company.TaxNumber, company.Country))
        {
            await RefuseDuplicatesAsync(candidate, cancellationToken).ConfigureAwait(false);
        }

        draft.ApplyTo(company);

        company.UpdatedAt = _time.GetUtcNow();
        Publish(Updated, company);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deactivates a company (D1). Its memberships are not touched (D2). Deactivating a deactivated company changes nothing.</summary>
    public async Task DeactivateAsync(Company company, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(company);
        if (!company.IsActive)
        {
            return;
        }

        company.Status = PartyStatuses.Deactivated;
        company.UpdatedAt = _time.GetUtcNow();
        Publish(Deactivated, company);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reactivates a deactivated company. An erased company cannot be reactivated (D3: erasure cannot be undone).</summary>
    public async Task ReactivateAsync(Company company, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(company);
        if (company.IsErased)
        {
            throw new EolentValidationException([new ValidationItem("Parties.Company.Erased", "status")]);
        }

        if (company.IsActive)
        {
            return;
        }

        company.Status = PartyStatuses.Active;
        company.UpdatedAt = _time.GetUtcNow();
        Publish(Reactivated, company);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Adds an address (C2). The first address becomes primary; a later one only when asked to, and then it replaces the current primary.</summary>
    public async Task<CompanyAddress> AddAddressAsync(Company company, CreateAddress request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(company);
        ArgumentNullException.ThrowIfNull(request);
        var draft = AddressDraft.From(request);
        new AddressDraftValidator().Validate(draft).ThrowIfInvalid();
        var address = new CompanyAddress { Id = _ids.NewId(), CompanyId = company.Id, CreatedAt = _time.GetUtcNow() };
        draft.ApplyTo(address);
        var primary = company.Addresses.Count == 0 || request.IsPrimary;
        await ClearPrimaryAsync(company, primary, cancellationToken).ConfigureAwait(false);
        address.SetPrimary(primary);
        company.Addresses.Add(address);
        _store.AddAddress(address);
        await TouchAsync(company, cancellationToken).ConfigureAwait(false);
        return address;
    }

    /// <summary>Changes an address with a JSON Merge Patch; <c>isPrimary: true</c> moves the primary flag to it (<c>false</c> is refused: choose another address instead).</summary>
    public async Task UpdateAddressAsync(Company company, Guid addressId, MergePatch patch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(company);
        ArgumentNullException.ThrowIfNull(patch);
        var address = company.Addresses.SingleOrDefault(a => a.Id == addressId) ?? throw EolentException.NotFound();
        patch.ThrowIfInvalid();
        if (patch.Get("isPrimary") == "false" && address.IsPrimary)
        {
            throw new EolentValidationException([new ValidationItem("Parties.Address.PrimaryCannotBeCleared", "isPrimary")]);
        }

        var draft = AddressDraft.From(address, patch);
        new AddressDraftValidator().Validate(draft).ThrowIfInvalid();
        draft.ApplyTo(address);
        if (patch.Get("isPrimary") == "true" && !address.IsPrimary)
        {
            await ClearPrimaryAsync(company, true, cancellationToken).ConfigureAwait(false);
            address.SetPrimary(true);
        }

        await TouchAsync(company, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Removes an address. When it was the primary one, the oldest remaining address becomes primary.</summary>
    public async Task RemoveAddressAsync(Company company, Guid addressId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(company);
        var address = company.Addresses.SingleOrDefault(a => a.Id == addressId) ?? throw EolentException.NotFound();
        var wasPrimary = address.IsPrimary;
        company.Addresses.Remove(address);
        _store.RemoveAddress(address);
        if (wasPrimary && company.Addresses.Count > 0)
        {
            // The removal is saved first: the promoted address takes the flag only when the old row is gone.
            await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
            company.Addresses.OrderBy(static a => a.CreatedAt).ThenBy(static a => a.Id).First().SetPrimary(true);
        }

        await TouchAsync(company, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A page of the list.</summary>
    public Task<CompanyPage> ListAsync(int limit, CompanyPosition? after, bool includeDeactivated, CancellationToken cancellationToken)
        => _store.ListAsync(limit, after, includeDeactivated, cancellationToken);

    /// <summary>The companies found by a text, for the list operation (the lookup returns the facts other modules may keep instead).</summary>
    public Task<IReadOnlyList<Company>> SearchCompaniesAsync(string text, int limit, bool includeDeactivated, CancellationToken cancellationToken)
        => _store.SearchAsync(text, limit, includeDeactivated, cancellationToken);

    /// <summary>How many companies the current tenant has.</summary>
    public Task<int> CountAsync(bool includeDeactivated, CancellationToken cancellationToken) => _store.CountAsync(includeDeactivated, cancellationToken);

    /// <inheritdoc />
    public async Task<CompanyInfo?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var company = await _store.GetAsync(id, cancellationToken).ConfigureAwait(false);
        return company is null ? null : Info(company);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CompanyInfo>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(ids.Count, ICompanyLookup.MaxItems);
        var found = await _store.GetManyAsync(ids, cancellationToken).ConfigureAwait(false);
        return [.. found.Select(Info)];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CompanyInfo>> SearchAsync(string text, int limit, bool includeDeactivated, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, ICompanyLookup.MaxItems);
        var found = await _store.SearchAsync(text, limit, includeDeactivated, cancellationToken).ConfigureAwait(false);
        return [.. found.Select(Info)];
    }

    /// <summary>The facts other modules may keep (PRD K2).</summary>
    public static CompanyInfo Info(Company company)
    {
        ArgumentNullException.ThrowIfNull(company);
        var addresses = company.Addresses.OrderBy(static a => a.CreatedAt).ThenBy(static a => a.Id).Select(static a => new AddressInfo(a.Id, a.Type, a.Line1, a.Line2, a.City, a.PostalCode, a.Region, a.Country, a.IsPrimary)).ToList();
        return new CompanyInfo(
            company.Id, company.Name, company.Kind, company.RegistrationNumber, company.TaxNumber, company.Country, company.Email, company.Language, company.Status, company.IsErased,
            addresses.FirstOrDefault(static a => a.IsPrimary), [.. addresses.Where(static a => !a.IsPrimary)]);
    }

    // C4: the person exists and is not erased, and no other company is linked to them.
    private async Task CheckPersonLinkAsync(Company company, Guid personId, CancellationToken cancellationToken)
    {
        var person = await _people.GetAsync(personId, cancellationToken).ConfigureAwait(false);
        if (person is null || person.IsErased)
        {
            throw new EolentValidationException([new ValidationItem("Parties.Company.PersonNotFound", "personId")]);
        }

        if (!person.IsActive)
        {
            throw new EolentValidationException([new ValidationItem("Parties.Company.PersonNotActive", "personId")]);
        }

        if (await _store.FindByPersonAsync(personId, company.Id, cancellationToken).ConfigureAwait(false) is { } other)
        {
            throw new EolentValidationException([new ValidationItem("Parties.Company.PersonAlreadyLinked", "personId", null, new Dictionary<string, object?> { ["existingId"] = other })]);
        }
    }

    private async Task RefuseDuplicatesAsync(Company company, CancellationToken cancellationToken)
    {
        var items = new List<ValidationItem>();
        if (company.Country is not null && company.RegistrationNumber is not null
            && await _store.FindByRegistrationNumberAsync(company.Country, company.RegistrationNumber, company.Id, cancellationToken).ConfigureAwait(false) is { } sameRegistration)
        {
            items.Add(new ValidationItem("Parties.Company.RegistrationNumberExists", "registrationNumber", null, new Dictionary<string, object?> { ["existingId"] = sameRegistration }));
        }

        if (company.Country is not null && company.TaxNumber is not null
            && await _store.FindByTaxNumberAsync(company.Country, company.TaxNumber, company.Id, cancellationToken).ConfigureAwait(false) is { } sameTax)
        {
            items.Add(new ValidationItem("Parties.Company.TaxNumberExists", "taxNumber", null, new Dictionary<string, object?> { ["existingId"] = sameTax }));
        }

        if (items.Count > 0)
        {
            throw new EolentValidationException(items);
        }
    }

    // The unique index on the primary flag is checked per statement: the old primary is saved as "not primary" before another address takes the flag.
    private async Task ClearPrimaryAsync(Company company, bool needed, CancellationToken cancellationToken)
    {
        if (needed && company.PrimaryAddress is { } current)
        {
            current.SetPrimary(false);
            await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task TouchAsync(Company company, CancellationToken cancellationToken)
    {
        company.UpdatedAt = _time.GetUtcNow();
        Publish(Updated, company);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private void Publish(string type, Company company) => _outbox.Publish(type, new CompanyEventData(company.Id, company.Kind), company.Id.ToString());
}
