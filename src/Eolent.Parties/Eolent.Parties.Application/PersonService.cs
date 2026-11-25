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
/// What the events of a person carry: the identifier only. The names of a person are sensitive (the manifest says so), so the platform refuses events that carry them; a consumer that needs the name asks the
/// lookup (PRD section 7 asked for "names and identifiers"; for people the names are left out).
/// </summary>
/// <param name="PersonId">The person.</param>
public sealed record PersonEventData(Guid PersonId);

/// <summary>The use cases of people (P1 to P3, D1). A person is not entered twice: the e-mail is unique and a namesake is refused unless a user with the permission confirms a different human.</summary>
public sealed class PersonService : IPersonLookup
{
    /// <summary>The event type of a new person.</summary>
    public const string Created = "parties.person.created";

    /// <summary>The event type of a changed person.</summary>
    public const string Updated = "parties.person.updated";

    /// <summary>The event type of a deactivated person.</summary>
    public const string Deactivated = "parties.person.deactivated";

    /// <summary>The event type of a reactivated person.</summary>
    public const string Reactivated = "parties.person.reactivated";

    private readonly IPersonStore _store;
    private readonly IUnitOfWork _unit;
    private readonly IIdGenerator _ids;
    private readonly TimeProvider _time;
    private readonly IOutbox _outbox;
    private readonly IDistinctConfirmer _confirmer;

    /// <summary>Creates the service.</summary>
    public PersonService(IPersonStore store, IUnitOfWork unit, IIdGenerator ids, TimeProvider time, IOutbox outbox, IDistinctConfirmer confirmer)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(confirmer);
        _store = store;
        _unit = unit;
        _ids = ids;
        _time = time;
        _outbox = outbox;
        _confirmer = confirmer;
    }

    /// <summary>Creates a person.</summary>
    public Task<Person> CreateAsync(CreatePerson request, CancellationToken cancellationToken)
        => InSerializableAsync(token => CreateCoreAsync(request, token), cancellationToken);

    /// <summary>Runs <paramref name="work"/> (its reads, checks and commit) in a serialisable transaction: the rules over rows hold when requests race (PRD X3), and a unique index that still refuses is answered like its check (PRD X4).</summary>
    public Task<T> InSerializableAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
        => PartiesTransactions.RunAsync(_unit, work, cancellationToken);

    private async Task<Person> CreateCoreAsync(CreatePerson request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var draft = PersonDraft.From(request);
        new PersonDraftValidator().Validate(draft).ThrowIfInvalid();
        var now = _time.GetUtcNow();
        var person = new Person { Id = _ids.NewId(), CreatedAt = now, UpdatedAt = now };
        draft.ApplyTo(person);
        await RefuseEmailAsync(person, cancellationToken).ConfigureAwait(false);
        await CheckNamesakesAsync(person, request.ConfirmDistinct, cancellationToken).ConfigureAwait(false);
        _store.Add(person);
        Publish(Created, person);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return person;
    }

    /// <summary>One person of the current tenant; <see cref="EolentException.NotFound"/> when there is none.</summary>
    public async Task<Person> GetRequiredAsync(Guid id, CancellationToken cancellationToken)
        => await _store.GetAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();

    /// <summary>Applies a JSON Merge Patch to a loaded person and saves it. <c>confirmDistinct: true</c> in the patch confirms a namesake as a different human, like in <see cref="CreateAsync"/>.</summary>
    public async Task UpdateAsync(Person person, MergePatch patch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(person);
        ArgumentNullException.ThrowIfNull(patch);
        patch.ThrowIfInvalid();
        var draft = PersonDraft.From(person, patch);
        new PersonDraftValidator().Validate(draft).ThrowIfInvalid();

        // The checks run on a copy, so a refused change leaves the loaded person as it was.
        var candidate = new Person { Id = person.Id };
        draft.ApplyTo(candidate);
        if (candidate.Email != person.Email)
        {
            await RefuseEmailAsync(candidate, cancellationToken).ConfigureAwait(false);
        }

        if (candidate.NameKey != person.NameKey)
        {
            await CheckNamesakesAsync(candidate, patch.Get("confirmDistinct") == "true", cancellationToken).ConfigureAwait(false);
        }

        draft.ApplyTo(person);
        person.UpdatedAt = _time.GetUtcNow();
        Publish(Updated, person);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deactivates a person (D1). Their memberships are not ended (D2).</summary>
    public async Task DeactivateAsync(Person person, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(person);
        if (!person.IsActive)
        {
            return;
        }

        person.Status = PartyStatuses.Deactivated;
        person.UpdatedAt = _time.GetUtcNow();
        Publish(Deactivated, person);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reactivates a deactivated person. An erased person cannot be reactivated (D3).</summary>
    public async Task ReactivateAsync(Person person, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(person);
        if (person.IsErased)
        {
            throw new EolentValidationException([new ValidationItem("Parties.Person.Erased", "status")]);
        }

        if (person.IsActive)
        {
            return;
        }

        person.Status = PartyStatuses.Active;
        person.UpdatedAt = _time.GetUtcNow();
        Publish(Reactivated, person);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A page of the list.</summary>
    public Task<PersonPage> ListAsync(int limit, PersonPosition? after, bool includeDeactivated, CancellationToken cancellationToken)
        => _store.ListAsync(limit, after, includeDeactivated, cancellationToken);

    /// <summary>How many people the current tenant has.</summary>
    public Task<int> CountAsync(bool includeDeactivated, CancellationToken cancellationToken) => _store.CountAsync(includeDeactivated, cancellationToken);

    /// <summary>The people found by a text, for the list operation.</summary>
    public Task<IReadOnlyList<Person>> SearchPeopleAsync(string text, int limit, bool includeDeactivated, CancellationToken cancellationToken)
        => _store.SearchAsync(text, limit, includeDeactivated, cancellationToken);

    /// <summary>The id of the company of kind <c>naturalPerson</c> that is the same human (C4), or null.</summary>
    public Task<Guid?> FindLinkedCompanyAsync(Guid personId, CancellationToken cancellationToken) => _store.FindLinkedCompanyAsync(personId, cancellationToken);

    /// <inheritdoc />
    public async Task<PersonInfo?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var person = await _store.GetAsync(id, cancellationToken).ConfigureAwait(false);
        return person is null ? null : Info(person);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PersonInfo>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(ids.Count, IPersonLookup.MaxItems);
        var found = await _store.GetManyAsync(ids, cancellationToken).ConfigureAwait(false);
        return [.. found.Select(Info)];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PersonInfo>> SearchAsync(string text, int limit, bool includeDeactivated, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, IPersonLookup.MaxItems);
        var found = await _store.SearchAsync(text, limit, includeDeactivated, cancellationToken).ConfigureAwait(false);
        return [.. found.Select(Info)];
    }

    /// <summary>The facts other modules may keep.</summary>
    public static PersonInfo Info(Person person)
    {
        ArgumentNullException.ThrowIfNull(person);
        return new PersonInfo(person.Id, person.FirstName, person.LastName, person.Title, person.Email, person.Language, person.Status, person.IsErased);
    }

    private async Task RefuseEmailAsync(Person person, CancellationToken cancellationToken)
    {
        if (person.Email is not null && await _store.FindByEmailAsync(person.Email, person.Id, cancellationToken).ConfigureAwait(false) is { } existing)
        {
            throw new EolentValidationException([new ValidationItem("Parties.Person.EmailExists", "email", null, new Dictionary<string, object?> { ["existingId"] = existing })]);
        }
    }

    // A namesake is refused unless the caller may confirm and did; a confirmed pair is stored in both directions with the user and the time, and the audit log records the rows (P3).
    private async Task CheckNamesakesAsync(Person person, bool confirm, CancellationToken cancellationToken)
    {
        var namesakes = await _store.FindNamesakesAsync(person.NameKey, person.Id, cancellationToken).ConfigureAwait(false);
        if (namesakes.Count == 0)
        {
            return;
        }

        var known = await _store.GetDistinctIdsAsync(person.Id, cancellationToken).ConfigureAwait(false);
        var unconfirmed = namesakes.Where(n => !known.Contains(n.Id)).ToList();
        if (unconfirmed.Count == 0)
        {
            return;
        }

        if (!confirm)
        {
            throw new EolentValidationException([new ValidationItem("Parties.Person.NameExists", "lastName", null, new Dictionary<string, object?> { ["existingId"] = unconfirmed[0].Id })]);
        }

        var user = await _confirmer.ConfirmerAsync(cancellationToken).ConfigureAwait(false) ?? throw EolentException.Forbidden();
        var now = _time.GetUtcNow();
        foreach (var other in unconfirmed)
        {
            _store.AddPair(new PersonDistinctPair { PersonAId = person.Id, PersonBId = other.Id, ConfirmedBy = user, ConfirmedAt = now });
            _store.AddPair(new PersonDistinctPair { PersonAId = other.Id, PersonBId = person.Id, ConfirmedBy = user, ConfirmedAt = now });
        }
    }

    private void Publish(string type, Person person) => _outbox.Publish(type, new PersonEventData(person.Id), person.Id.ToString());
}
