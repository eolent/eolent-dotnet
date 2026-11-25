using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Parties.Domain;

namespace Eolent.Parties.Application;

/// <summary>What the erased events carry: the identifier only. The record's personal facts are already placeholders.</summary>
/// <param name="Id">The company or the person.</param>
public sealed record ErasedEventData(Guid Id);

/// <summary>The keyed hash of a legacy identifier (PRD D3): an HMAC with a secret of the installation.</summary>
public interface ILegacyKeyHasher
{
    /// <summary>The hash of a legacy key of an entity type.</summary>
    string Hash(string entityType, string legacyId);
}

/// <summary>Persistence of the tombstones and of the pairs that erasure deletes.</summary>
public interface IErasureStore
{
    /// <summary>Adds a tombstone, unless the tenant already has one with this type and hash.</summary>
    Task AddTombstoneAsync(string entityType, string keyHash, DateTimeOffset erasedAt, CancellationToken cancellationToken);

    /// <summary>Whether a record with this legacy key was erased.</summary>
    Task<bool> HasTombstoneAsync(string entityType, string keyHash, CancellationToken cancellationToken);

    /// <summary>Stops the distinct pairs of a person (both directions) from existing.</summary>
    Task RemovePairsOfAsync(Guid personId, CancellationToken cancellationToken);
}

/// <summary>
/// Erasure in place (PRD D3, ERD section 4): personal facts become placeholders, the legacy identifier is removed and kept only as a keyed hash, the record is deactivated and keeps its id so that references stay
/// valid. A company of kind <c>naturalPerson</c> and the person it is linked to are the same human: erasing one erases the other in the same operation. Memberships are not changed. Erasure cannot be undone.
/// </summary>
public sealed class ErasureService
{
    private readonly ICompanyStore _companies;
    private readonly IPersonStore _people;
    private readonly IErasureStore _erasure;
    private readonly ILegacyKeyHasher _hasher;
    private readonly IUnitOfWork _unit;
    private readonly TimeProvider _time;
    private readonly IOutbox _outbox;

    /// <summary>Creates the service.</summary>
    public ErasureService(ICompanyStore companies, IPersonStore people, IErasureStore erasure, ILegacyKeyHasher hasher, IUnitOfWork unit, TimeProvider time, IOutbox outbox)
    {
        ArgumentNullException.ThrowIfNull(companies);
        ArgumentNullException.ThrowIfNull(people);
        ArgumentNullException.ThrowIfNull(erasure);
        ArgumentNullException.ThrowIfNull(hasher);
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(outbox);
        _companies = companies;
        _people = people;
        _erasure = erasure;
        _hasher = hasher;
        _unit = unit;
        _time = time;
        _outbox = outbox;
    }

    /// <summary>The event type of an erased company.</summary>
    public const string CompanyErased = "parties.company.erased";

    /// <summary>The event type of an erased person.</summary>
    public const string PersonErased = "parties.person.erased";

    /// <summary>Erases a company, and the person it is the same human as. Erasing an erased company changes nothing.</summary>
    public async Task EraseCompanyAsync(Company company, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(company);
        var person = company.PersonId is { } id ? await _people.GetAsync(id, cancellationToken).ConfigureAwait(false) : null;
        await EraseAsync(company, person, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Erases a person, and the company of kind <c>naturalPerson</c> that is the same human. Erasing an erased person changes nothing.</summary>
    public async Task ErasePersonAsync(Person person, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(person);
        var linked = await _people.FindLinkedCompanyAsync(person.Id, cancellationToken).ConfigureAwait(false);
        var company = linked is { } id ? await _companies.GetAsync(id, cancellationToken).ConfigureAwait(false) : null;
        await EraseAsync(company, person, cancellationToken).ConfigureAwait(false);
    }

    // Both records of one human are handled here, each at most once, and the link is nulled last: the pair never recurses.
    private async Task EraseAsync(Company? company, Person? person, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        if (company is { IsErased: false })
        {
            await TombstoneAsync(LegacyEntityTypes.Company, company.LegacyId, now, cancellationToken).ConfigureAwait(false);
            company.Name = "Erased company " + Short(company.Id);
            (company.RegistrationNumber, company.TaxNumber, company.Email, company.Phone, company.Language, company.Note, company.LegacyId) = (null, null, null, null, null, null, null);
            foreach (var address in company.Addresses.ToList())
            {
                company.Addresses.Remove(address);
                _companies.RemoveAddress(address);
            }

            company.Status = PartyStatuses.Deactivated;
            company.ErasedAt = now;
            company.UpdatedAt = now;
            _outbox.Publish(CompanyErased, new ErasedEventData(company.Id), company.Id.ToString());
        }

        if (person is { IsErased: false })
        {
            await TombstoneAsync(LegacyEntityTypes.Person, person.LegacyId, now, cancellationToken).ConfigureAwait(false);
            person.FirstName = "Erased";
            person.LastName = "person " + Short(person.Id);
            (person.Title, person.Email, person.Phone, person.Language, person.Note, person.LegacyId) = (null, null, null, null, null, null);
            person.NameKey = "erased-" + person.Id.ToString("N");
            person.Status = PartyStatuses.Deactivated;
            person.ErasedAt = now;
            person.UpdatedAt = now;
            await _erasure.RemovePairsOfAsync(person.Id, cancellationToken).ConfigureAwait(false);
            _outbox.Publish(PersonErased, new ErasedEventData(person.Id), person.Id.ToString());
        }

        if (company is { IsErased: true } && company.PersonId is not null && person is { IsErased: true })
        {
            company.PersonId = null;
        }

        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task TombstoneAsync(string entityType, string? legacyId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(legacyId))
        {
            await _erasure.AddTombstoneAsync(entityType, _hasher.Hash(entityType, legacyId), now, cancellationToken).ConfigureAwait(false);
        }
    }

    private static string Short(Guid id) => id.ToString("N")[^12..];
}
