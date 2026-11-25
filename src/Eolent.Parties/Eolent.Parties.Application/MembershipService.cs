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

/// <summary>What the events of a membership carry: identifiers only (PRD section 7).</summary>
/// <param name="MembershipId">The membership.</param>
/// <param name="CompanyId">The company.</param>
/// <param name="PersonId">The person.</param>
public sealed record MembershipEventData(Guid MembershipId, Guid CompanyId, Guid PersonId);

/// <summary>
/// The use cases of memberships and the reporting tree (M1 to M7). The rules that span rows (overlap, namesakes, loops, subordinates) run here, in the application layer, because no database constraint
/// expresses them on both products (ERD section 3); the PRD asks for a serialisable transaction around them, which the unit of work of the platform does not offer yet.
/// </summary>
public sealed class MembershipService : IMembershipLookup
{
    /// <summary>The event type of a new membership.</summary>
    public const string Created = "parties.membership.created";

    /// <summary>The event type of a changed membership.</summary>
    public const string Updated = "parties.membership.updated";

    /// <summary>The event type of an ended membership.</summary>
    public const string Ended = "parties.membership.ended";

    private readonly IMembershipStore _store;
    private readonly ICompanyStore _companies;
    private readonly IPersonStore _people;
    private readonly IRelationshipNameStore _names;
    private readonly RelationshipNameService _nameService;
    private readonly IUnitOfWork _unit;
    private readonly IIdGenerator _ids;
    private readonly TimeProvider _time;
    private readonly IOutbox _outbox;

    /// <summary>Creates the service.</summary>
    public MembershipService(IMembershipStore store, ICompanyStore companies, IPersonStore people, IRelationshipNameStore names, RelationshipNameService nameService, IUnitOfWork unit, IIdGenerator ids, TimeProvider time, IOutbox outbox)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(companies);
        ArgumentNullException.ThrowIfNull(people);
        ArgumentNullException.ThrowIfNull(names);
        ArgumentNullException.ThrowIfNull(nameService);
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(outbox);
        _store = store;
        _companies = companies;
        _people = people;
        _names = names;
        _nameService = nameService;
        _unit = unit;
        _ids = ids;
        _time = time;
        _outbox = outbox;
    }

    private DateOnly Today => DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime);

    /// <summary>Links a person to a company (M1).</summary>
    public Task<Membership> CreateAsync(CreateMembership request, CancellationToken cancellationToken)
        => InSerializableAsync(token => CreateCoreAsync(request, token), cancellationToken);

    /// <summary>Runs <paramref name="work"/> (its reads, checks and commit) in a serialisable transaction: the rules over rows hold when requests race (PRD X3), and a unique index that still refuses is answered like its check (PRD X4).</summary>
    public Task<T> InSerializableAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
        => PartiesTransactions.RunAsync(_unit, work, cancellationToken);

    private async Task<Membership> CreateCoreAsync(CreateMembership request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        new CreateMembershipValidator().Validate(request).ThrowIfInvalid();
        await _nameService.EnsureStartingSetAsync(cancellationToken).ConfigureAwait(false);
        var (companyId, personId, nameId, from, to) = (request.CompanyId!.Value, request.PersonId!.Value, request.RelationshipNameId!.Value, request.ValidFrom!.Value, request.ValidTo);

        var company = await _companies.GetAsync(companyId, cancellationToken).ConfigureAwait(false);
        if (company is null || !company.IsActive)
        {
            throw new EolentValidationException([new ValidationItem(company is null ? "Parties.Membership.CompanyNotFound" : "Parties.Membership.CompanyNotActive", "companyId")]);
        }

        var person = await _people.GetAsync(personId, cancellationToken).ConfigureAwait(false);
        if (person is null || !person.IsActive)
        {
            throw new EolentValidationException([new ValidationItem(person is null ? "Parties.Membership.PersonNotFound" : "Parties.Membership.PersonNotActive", "personId")]);
        }

        var name = await _names.GetAsync(nameId, cancellationToken).ConfigureAwait(false);
        if (name is null || !name.IsActive)
        {
            throw new EolentValidationException([new ValidationItem(name is null ? "Parties.Membership.RelationshipNameNotFound" : "Parties.Membership.RelationshipNameNotActive", "relationshipNameId")]);
        }

        await CheckOverlapsAsync(companyId, personId, nameId, person.NameKey, from, to, null, cancellationToken).ConfigureAwait(false);
        var now = _time.GetUtcNow();
        var membership = new Membership
        {
            Id = _ids.NewId(),
            CompanyId = companyId,
            PersonId = personId,
            RelationshipNameId = nameId,
            Position = PartyText.Clean(request.Position),
            ValidFrom = from,
            ValidTo = to,
            CreatedAt = now,
            UpdatedAt = now,
        };
        if (request.ReportsToMembershipId is { } manager)
        {
            await CheckManagerAsync(membership, manager, cancellationToken).ConfigureAwait(false);
            membership.ReportsToMembershipId = manager;
        }

        _store.Add(membership);
        Publish(Created, membership);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return membership;
    }

    /// <summary>One membership of the current tenant; <see cref="EolentException.NotFound"/> when there is none.</summary>
    public async Task<Membership> GetRequiredAsync(Guid id, CancellationToken cancellationToken)
        => await _store.GetAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();

    /// <summary>Changes the position, the first day or the manager with a JSON Merge Patch (M3, M4). The caller has already checked the precondition of the version.</summary>
    public async Task UpdateAsync(Membership membership, MergePatch patch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(membership);
        ArgumentNullException.ThrowIfNull(patch);
        patch.ThrowIfInvalid();
        var draft = MembershipDraft.From(membership, patch);
        new MembershipDraftValidator().Validate(draft).ThrowIfInvalid();
        var from = draft.ParsedValidFrom;
        if (membership.ValidTo is { } end && end < from)
        {
            throw new EolentValidationException([ValidationItem.Invalid("validFrom")]);
        }

        if (from != membership.ValidFrom)
        {
            var person = await _people.GetAsync(membership.PersonId, cancellationToken).ConfigureAwait(false);
            await CheckOverlapsAsync(membership.CompanyId, membership.PersonId, membership.RelationshipNameId, person?.NameKey, from, membership.ValidTo, membership.Id, cancellationToken).ConfigureAwait(false);
        }

        var manager = draft.ParsedReportsTo;
        if (manager != membership.ReportsToMembershipId && manager is { } next)
        {
            await CheckManagerAsync(membership, next, cancellationToken).ConfigureAwait(false);
        }

        membership.Position = PartyText.Clean(draft.Position);
        membership.ValidFrom = from;
        membership.ReportsToMembershipId = manager;
        membership.UpdatedAt = _time.GetUtcNow();
        Publish(Updated, membership);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Ends a membership on a day (M6). A membership whose subordinates are still in force after that day cannot be ended: the refusal lists them.</summary>
    public async Task EndAsync(Membership membership, EndMembership request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(membership);
        ArgumentNullException.ThrowIfNull(request);
        if (request.ValidTo is not { } end || end < membership.ValidFrom)
        {
            throw new EolentValidationException([ValidationItem.Invalid("validTo")]);
        }

        var staying = (await _store.GetSubordinatesAsync(membership.Id, cancellationToken).ConfigureAwait(false))
            .Where(s => s.ValidTo is null || s.ValidTo > end)
            .ToList();
        if (staying.Count > 0)
        {
            throw new EolentValidationException([new ValidationItem("Parties.Membership.HasCurrentSubordinates", "validTo", null, new Dictionary<string, object?> { ["subordinateIds"] = string.Join(", ", staying.Select(static s => s.Id)) })]);
        }

        membership.ValidTo = end;
        membership.UpdatedAt = _time.GetUtcNow();
        Publish(Ended, membership);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Clears the last day of a membership again; it is allowed only when the rules of overlap (M2, M2a) still hold.</summary>
    public async Task ReopenAsync(Membership membership, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(membership);
        if (membership.ValidTo is null)
        {
            return;
        }

        var person = await _people.GetAsync(membership.PersonId, cancellationToken).ConfigureAwait(false);
        await CheckOverlapsAsync(membership.CompanyId, membership.PersonId, membership.RelationshipNameId, person?.NameKey, membership.ValidFrom, null, membership.Id, cancellationToken).ConfigureAwait(false);
        membership.ValidTo = null;
        membership.UpdatedAt = _time.GetUtcNow();
        Publish(Updated, membership);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A page of memberships.</summary>
    public Task<MembershipPage> ListAsync(int limit, MembershipPosition? after, MembershipFilter filter, CancellationToken cancellationToken)
        => _store.ListAsync(limit, after, filter, cancellationToken);

    /// <summary>How many memberships match.</summary>
    public Task<int> CountAsync(MembershipFilter filter, CancellationToken cancellationToken) => _store.CountAsync(filter, cancellationToken);

    /// <summary>The memberships of a company in force on a day (today when null), or the whole history with <paramref name="history"/>: the nodes of the tree (M5, M7). Each knows its manager.</summary>
    public async Task<IReadOnlyList<Membership>> GetHierarchyAsync(Guid companyId, DateOnly? asOf, bool history, CancellationToken cancellationToken)
    {
        var all = await _store.ListForCompanyAsync(companyId, cancellationToken).ConfigureAwait(false);
        var day = asOf ?? Today;
        return [.. all.Where(m => history || m.IsCurrentOn(day)).OrderBy(static m => m.CreatedAt).ThenBy(static m => m.Id)];
    }

    /// <summary>The memberships that report directly to this one, in force on a day (today when null), or all of them with <paramref name="history"/> (M5).</summary>
    public async Task<IReadOnlyList<Membership>> GetDirectReportsAsync(Membership manager, DateOnly? asOf, bool history, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manager);
        var day = asOf ?? Today;
        var subordinates = await _store.GetSubordinatesAsync(manager.Id, cancellationToken).ConfigureAwait(false);
        return [.. subordinates.Where(m => history || m.IsCurrentOn(day)).OrderBy(static m => m.CreatedAt).ThenBy(static m => m.Id)];
    }

    /// <summary>The chain of managers above a membership, nearest first (M5). The chain never loops (M4); its length is bounded by the memberships of the company.</summary>
    public async Task<IReadOnlyList<Membership>> GetManagerChainAsync(Membership membership, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(membership);
        var all = (await _store.ListForCompanyAsync(membership.CompanyId, cancellationToken).ConfigureAwait(false)).ToDictionary(static m => m.Id);
        var chain = new List<Membership>();
        var seen = new HashSet<Guid> { membership.Id };
        for (var next = membership.ReportsToMembershipId; next is { } id && all.TryGetValue(id, out var manager) && seen.Add(id); next = manager.ReportsToMembershipId)
        {
            chain.Add(manager);
        }

        return chain;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MembershipInfo>> GetForCompanyAsync(Guid companyId, DateOnly? asOf, CancellationToken cancellationToken)
    {
        var found = await GetHierarchyAsync(companyId, asOf, false, cancellationToken).ConfigureAwait(false);
        return await InfosAsync(found.Take(IMembershipLookup.MaxItems).ToList(), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MembershipInfo>> GetForPersonAsync(Guid personId, DateOnly? asOf, CancellationToken cancellationToken)
    {
        var day = asOf ?? Today;
        var all = await _store.ListForPersonAsync(personId, cancellationToken).ConfigureAwait(false);
        return await InfosAsync([.. all.Where(m => m.IsCurrentOn(day)).OrderBy(static m => m.CreatedAt).ThenBy(static m => m.Id).Take(IMembershipLookup.MaxItems)], cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<MembershipInfo>> InfosAsync(IReadOnlyList<Membership> found, CancellationToken cancellationToken)
    {
        var codes = (await _names.GetManyAsync([.. found.Select(static m => m.RelationshipNameId).Distinct()], cancellationToken).ConfigureAwait(false)).ToDictionary(static n => n.Id, static n => n.Code);
        return [.. found.Select(m => new MembershipInfo(m.Id, m.CompanyId, m.PersonId, codes.GetValueOrDefault(m.RelationshipNameId, string.Empty), m.Position, m.ValidFrom, m.ValidTo, m.ReportsToMembershipId))];
    }

    // M2: the same person, company and relationship name never overlap. M2a: nor two different records with the same normalised name in the same role, unless a user confirmed they are different humans (P3).
    private async Task CheckOverlapsAsync(Guid companyId, Guid personId, Guid nameId, string? nameKey, DateOnly from, DateOnly? to, Guid? except, CancellationToken cancellationToken)
    {
        if (await _store.FindOverlappingAsync(companyId, personId, nameId, from, to, except, cancellationToken).ConfigureAwait(false) is { } same)
        {
            throw new EolentValidationException([new ValidationItem("Parties.Membership.Overlaps", "validFrom", null, new Dictionary<string, object?> { ["existingId"] = same.Id })]);
        }

        if (nameKey is null)
        {
            return;
        }

        var namesakes = await _store.FindNamesakeOverlapsAsync(companyId, nameId, nameKey, personId, from, to, except, cancellationToken).ConfigureAwait(false);
        if (namesakes.Count == 0)
        {
            return;
        }

        var distinct = await _people.GetDistinctIdsAsync(personId, cancellationToken).ConfigureAwait(false);
        if (namesakes.FirstOrDefault(m => !distinct.Contains(m.PersonId)) is { } clash)
        {
            throw new EolentValidationException([new ValidationItem("Parties.Membership.NamesakeHoldsTheRole", "personId", null, new Dictionary<string, object?> { ["existingId"] = clash.Id })]);
        }
    }

    // M3 and M4: the manager is a membership of the same company, not this one, and not below this one.
    private async Task CheckManagerAsync(Membership membership, Guid managerId, CancellationToken cancellationToken)
    {
        if (managerId == membership.Id)
        {
            throw new EolentValidationException([new ValidationItem("Parties.Membership.ReportsToItself", "reportsToMembershipId")]);
        }

        var all = (await _store.ListForCompanyAsync(membership.CompanyId, cancellationToken).ConfigureAwait(false)).ToDictionary(static m => m.Id);
        if (!all.ContainsKey(managerId))
        {
            throw new EolentValidationException([new ValidationItem("Parties.Membership.ManagerNotInCompany", "reportsToMembershipId")]);
        }

        var seen = new HashSet<Guid>();
        for (Guid? up = managerId; up is { } id && seen.Add(id); up = all.TryGetValue(id, out var above) ? above.ReportsToMembershipId : null)
        {
            if (id == membership.Id)
            {
                throw new EolentValidationException([new ValidationItem("Parties.Membership.ReportsToItsSubordinate", "reportsToMembershipId")]);
            }
        }
    }

    private void Publish(string type, Membership membership) => _outbox.Publish(type, new MembershipEventData(membership.Id, membership.CompanyId, membership.PersonId), membership.Id.ToString());
}
