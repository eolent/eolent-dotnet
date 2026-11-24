using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Events;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Parties.Application;
using Eolent.Parties.Domain;

namespace Eolent.Parties.Tests;

/// <summary>The use cases of relationship names and memberships with the stores replaced by lists in memory. Each test names the PRD requirement it proves.</summary>
public sealed class MembershipServiceTests
{
    private sealed class MemoryNames : IRelationshipNameStore
    {
        public List<RelationshipName> Rows { get; } = [];

        public Task<RelationshipName?> GetAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(Rows.SingleOrDefault(r => r.Id == id));

        public Task<IReadOnlyList<RelationshipName>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<RelationshipName>>([.. Rows.Where(r => ids.Contains(r.Id))]);

        public Task<IReadOnlyList<RelationshipName>> ListAsync(bool includeDeactivated, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<RelationshipName>>([.. Rows.Where(r => includeDeactivated || r.IsActive).OrderBy(static r => r.Code, StringComparer.Ordinal)]);

        public Task<Guid?> FindByCodeAsync(string code, CancellationToken cancellationToken) => Task.FromResult(Rows.FirstOrDefault(r => r.Code == code)?.Id);

        public Task<int> CountAsync(CancellationToken cancellationToken) => Task.FromResult(Rows.Count);

        public void Add(RelationshipName name) => Rows.Add(name);

        public void AddText(RelationshipNameText text)
        {
        }

        public void RemoveText(RelationshipNameText text)
        {
        }
    }

    private sealed class MemoryMemberships : IMembershipStore
    {
        public List<Membership> Rows { get; } = [];

        public Func<Guid, string?>? NameKeys { get; set; }

        public Task<Membership?> GetAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(Rows.SingleOrDefault(r => r.Id == id));

        public Task<IReadOnlyList<Membership>> ListForCompanyAsync(Guid companyId, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<Membership>>([.. Rows.Where(r => r.CompanyId == companyId)]);

        public Task<IReadOnlyList<Membership>> ListForPersonAsync(Guid personId, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<Membership>>([.. Rows.Where(r => r.PersonId == personId)]);

        public Task<Membership?> FindOverlappingAsync(Guid companyId, Guid personId, Guid relationshipNameId, DateOnly firstDay, DateOnly? lastDay, Guid? except, CancellationToken cancellationToken)
            => Task.FromResult(Rows.FirstOrDefault(r => r.CompanyId == companyId && r.PersonId == personId && r.RelationshipNameId == relationshipNameId && r.Id != except && r.Overlaps(firstDay, lastDay)));

        public Task<IReadOnlyList<Membership>> FindNamesakeOverlapsAsync(Guid companyId, Guid relationshipNameId, string nameKey, Guid personId, DateOnly firstDay, DateOnly? lastDay, Guid? except, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<Membership>>([.. Rows.Where(r => r.CompanyId == companyId && r.RelationshipNameId == relationshipNameId && r.PersonId != personId && r.Id != except && NameKeys!(r.PersonId) == nameKey && r.Overlaps(firstDay, lastDay))]);

        public Task<IReadOnlyList<Membership>> GetSubordinatesAsync(Guid managerId, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<Membership>>([.. Rows.Where(r => r.ReportsToMembershipId == managerId)]);

        public Task<MembershipPage> ListAsync(int limit, MembershipPosition? after, MembershipFilter filter, CancellationToken cancellationToken)
            => Task.FromResult(new MembershipPage([.. Rows.Take(limit)], Rows.Count > limit));

        public Task<int> CountAsync(MembershipFilter filter, CancellationToken cancellationToken) => Task.FromResult(Rows.Count);

        public void Add(Membership membership) => Rows.Add(membership);
    }

    private sealed class Unit : IUnitOfWork
    {
        public Task CommitAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class Ids : IIdGenerator
    {
        public Guid NewId() => Guid.CreateVersion7();
    }

    private sealed class Outbox : IOutbox
    {
        public List<string> Types { get; } = [];

        public IReadOnlyList<EventEnvelope> Pending => [];

        public void Add(EventEnvelope envelope)
        {
        }

        public EventEnvelope Publish<TData>(string type, TData data, string? subject = null)
            where TData : notnull
        {
            Types.Add(type);
            return null!;
        }

        public void Clear() => Types.Clear();
    }

    private sealed class Fixture
    {
        public Fixture()
        {
            Company = new Company { Id = Guid.CreateVersion7(), Name = "Acme" };
            Companies.Rows.Add(Company);
            Memberships.NameKeys = id => People.Rows.SingleOrDefault(p => p.Id == id)?.NameKey;
            var unit = new Unit();
            var names = new RelationshipNameService(Names, unit, new Ids(), TimeProvider.System);
            Service = new MembershipService(Memberships, Companies, People, Names, names, unit, new Ids(), TimeProvider.System, Events);
            Names2 = names;
        }

        public MemoryNames Names { get; } = new();

        public MemoryMemberships Memberships { get; } = new();

        public PersonServiceTests.MemoryPeople People { get; } = new();

        public MemoryCompanies Companies { get; } = new();

        public Outbox Events { get; } = new();

        public Company Company { get; }

        public MembershipService Service { get; }

        public RelationshipNameService Names2 { get; }

        public Person AddPerson(string first, string last, bool erased = false)
        {
            var person = new Person { Id = Guid.CreateVersion7(), FirstName = first, LastName = last, NameKey = PartyText.NameKey(first, last), ErasedAt = erased ? DateTimeOffset.UtcNow : null };
            People.Rows.Add(person);
            return person;
        }

        public async Task<Guid> NameIdAsync(string code)
        {
            await Names2.EnsureStartingSetAsync(CancellationToken.None);
            return Names.Rows.Single(n => n.Code == code).Id;
        }

        public async Task<Membership> LinkAsync(Person person, string role = "director", string from = "2026-01-01", string? to = null, Guid? reportsTo = null)
            => await Service.CreateAsync(new CreateMembership(Company.Id, person.Id, await NameIdAsync(role), DateOnly.Parse(from, System.Globalization.CultureInfo.InvariantCulture), "Head", to is null ? null : DateOnly.Parse(to, System.Globalization.CultureInfo.InvariantCulture), reportsTo), CancellationToken.None);
    }

    private sealed class MemoryCompanies : ICompanyStore
    {
        public List<Company> Rows { get; } = [];

        public Task<Company?> GetAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(Rows.SingleOrDefault(r => r.Id == id));

        public Task<IReadOnlyList<Company>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Company>>([]);

        public Task<IReadOnlyList<Company>> SearchAsync(string text, int limit, bool includeDeactivated, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Company>>([]);

        public Task<Guid?> FindByRegistrationNumberAsync(string country, string number, Guid? except, CancellationToken cancellationToken) => Task.FromResult<Guid?>(null);

        public Task<Guid?> FindByTaxNumberAsync(string country, string number, Guid? except, CancellationToken cancellationToken) => Task.FromResult<Guid?>(null);

        public Task<Guid?> FindByPersonAsync(Guid personId, Guid? except, CancellationToken cancellationToken) => Task.FromResult<Guid?>(null);

        public Task<CompanyPage> ListAsync(int limit, CompanyPosition? after, bool includeDeactivated, CancellationToken cancellationToken) => Task.FromResult(new CompanyPage([], false));

        public Task<int> CountAsync(bool includeDeactivated, CancellationToken cancellationToken) => Task.FromResult(0);

        public void Add(Company company) => Rows.Add(company);

        public void AddAddress(CompanyAddress address)
        {
        }

        public void RemoveAddress(CompanyAddress address)
        {
        }
    }

    private static async Task<EolentValidationException> RefusedAsync(Func<Task> action) => await Assert.ThrowsAsync<EolentValidationException>(action);

    private static MergePatch Patch(string json) => MergePatch.Read(JsonDocument.Parse(json).RootElement, MembershipDraft.PatchNames);

    [Fact]
    [Trait("requirement", "R2")]
    public async Task A_tenant_starts_with_owner_director_employee_contact_and_accountant()
    {
        var f = new Fixture();
        Assert.Empty(await f.Names2.ListAsync(false, CancellationToken.None));
        Assert.Empty(f.Names.Rows);
        var names = await f.Names2.SeedAsync(CancellationToken.None);
        Assert.Equal(["accountant", "contact", "director", "employee", "owner"], names.Select(static n => n.Code));
        await f.Names2.SeedAsync(CancellationToken.None);
        Assert.Equal(5, f.Names.Rows.Count);
    }

    [Fact]
    [Trait("requirement", "R1")]
    public async Task A_relationship_name_is_added_renamed_and_deactivated_and_a_code_is_unique()
    {
        var f = new Fixture();
        await f.Names2.SeedAsync(CancellationToken.None);
        var added = await f.Names2.CreateAsync(new CreateRelationshipName("board-member", new Dictionary<string, string> { ["en"] = "Board member", ["cs"] = "Člen představenstva" }), CancellationToken.None);
        Assert.Equal(2, added.Texts.Count);
        var refused = await RefusedAsync(() => f.Names2.CreateAsync(new CreateRelationshipName("board-member", new Dictionary<string, string> { ["en"] = "Again" }), CancellationToken.None));
        Assert.Equal("Parties.RelationshipName.CodeExists", Assert.Single(refused.Items).Code);
        await RefusedAsync(() => f.Names2.CreateAsync(new CreateRelationshipName("Bad Code", new Dictionary<string, string> { ["en"] = "x" }), CancellationToken.None));
        await RefusedAsync(() => f.Names2.CreateAsync(new CreateRelationshipName("no-texts", new Dictionary<string, string>()), CancellationToken.None));

        await RefusedAsync(() => f.Names2.CreateAsync(new CreateRelationshipName("twice", new Dictionary<string, string> { ["en"] = "A", ["EN"] = "B" }), CancellationToken.None));
        await f.Names2.RenameAsync(added, new Dictionary<string, string?> { ["EN"] = "Board", ["cs"] = null, ["De"] = "Vorstand" }, CancellationToken.None);
        Assert.Equal(["Vorstand", "Board"], added.Texts.OrderBy(static t => t.Language, StringComparer.Ordinal).Select(static t => t.Text));
        await RefusedAsync(() => f.Names2.RenameAsync(added, new Dictionary<string, string?> { ["en"] = null, ["de"] = null }, CancellationToken.None));

        await f.Names2.DeactivateAsync(added, CancellationToken.None);
        Assert.DoesNotContain(await f.Names2.ListAsync(false, CancellationToken.None), n => n.Id == added.Id);
        Assert.Contains(await f.Names2.ListAsync(true, CancellationToken.None), n => n.Id == added.Id);
        await f.Names2.ReactivateAsync(added, CancellationToken.None);
        Assert.True(added.IsActive);
    }

    [Fact]
    [Trait("requirement", "R1")]
    public async Task A_deactivated_name_is_not_offered_for_a_new_membership_but_stays_on_the_old_one()
    {
        var f = new Fixture();
        var person = f.AddPerson("Jan", "Nowak");
        var old = await f.LinkAsync(person);
        var director = f.Names.Rows.Single(n => n.Code == "director");
        await f.Names2.DeactivateAsync(director, CancellationToken.None);
        Assert.Equal(director.Id, old.RelationshipNameId);
        var refused = await RefusedAsync(() => f.LinkAsync(f.AddPerson("Eva", "Novakova")));
        Assert.Equal("Parties.Membership.RelationshipNameNotActive", Assert.Single(refused.Items).Code);
    }

    [Fact]
    [Trait("requirement", "M1")]
    public async Task A_membership_needs_a_company_a_person_a_name_and_a_first_day_that_exist_and_are_active()
    {
        var f = new Fixture();
        var person = f.AddPerson("Jan", "Nowak");
        var nameId = await f.NameIdAsync("employee");
        var from = new DateOnly(2026, 1, 1);
        await RefusedAsync(() => f.Service.CreateAsync(new CreateMembership(null, person.Id, nameId, from), CancellationToken.None));
        await RefusedAsync(() => f.Service.CreateAsync(new CreateMembership(f.Company.Id, person.Id, nameId, null), CancellationToken.None));
        await RefusedAsync(() => f.Service.CreateAsync(new CreateMembership(Guid.NewGuid(), person.Id, nameId, from), CancellationToken.None));
        await RefusedAsync(() => f.Service.CreateAsync(new CreateMembership(f.Company.Id, Guid.NewGuid(), nameId, from), CancellationToken.None));
        await RefusedAsync(() => f.Service.CreateAsync(new CreateMembership(f.Company.Id, person.Id, Guid.NewGuid(), from), CancellationToken.None));
        await RefusedAsync(() => f.Service.CreateAsync(new CreateMembership(f.Company.Id, person.Id, nameId, from, ValidTo: new DateOnly(2025, 12, 31)), CancellationToken.None));
        person.Status = PartyStatuses.Deactivated;
        await RefusedAsync(() => f.Service.CreateAsync(new CreateMembership(f.Company.Id, person.Id, nameId, from), CancellationToken.None));
        person.Status = PartyStatuses.Active;
        f.Company.Status = PartyStatuses.Deactivated;
        await RefusedAsync(() => f.Service.CreateAsync(new CreateMembership(f.Company.Id, person.Id, nameId, from), CancellationToken.None));
        f.Company.Status = PartyStatuses.Active;
        var created = await f.Service.CreateAsync(new CreateMembership(f.Company.Id, person.Id, nameId, from, "  Head of finance "), CancellationToken.None);
        Assert.Equal("Head of finance", created.Position);
        Assert.Equal(["parties.membership.created"], f.Events.Types);
    }

    [Fact]
    [Trait("requirement", "M2")]
    public async Task One_person_has_many_memberships_but_the_same_role_never_overlaps_with_itself()
    {
        var f = new Fixture();
        var jan = f.AddPerson("Jan", "Nowak");
        await f.LinkAsync(jan, "director", "2026-01-01", "2026-06-30");
        await f.LinkAsync(jan, "employee", "2026-01-01");
        await f.LinkAsync(jan, "director", "2026-07-01");
        var refused = await RefusedAsync(() => f.LinkAsync(jan, "director", "2026-06-30", "2026-07-15"));
        Assert.Equal("Parties.Membership.Overlaps", Assert.Single(refused.Items).Code);
        await RefusedAsync(() => f.LinkAsync(jan, "director", "2027-01-01"));
        Assert.Equal(3, f.Memberships.Rows.Count);
    }

    [Fact]
    [Trait("requirement", "M2a")]
    public async Task Two_records_with_the_same_name_cannot_hold_the_same_role_in_the_same_period_unless_confirmed_different()
    {
        var f = new Fixture();
        var first = f.AddPerson("Jan", "Nowak");
        var second = f.AddPerson("Nowák", "Ján");
        var other = f.AddPerson("Eva", "Svoboda");
        var existing = await f.LinkAsync(first, "director", "2026-01-01", "2026-12-31");
        var refused = await RefusedAsync(() => f.LinkAsync(second, "director", "2026-06-01"));
        var item = Assert.Single(refused.Items);
        Assert.Equal("Parties.Membership.NamesakeHoldsTheRole", item.Code);
        Assert.Equal(existing.Id, item.Arguments!["existingId"]);

        await f.LinkAsync(second, "director", "2027-01-01");
        await f.LinkAsync(second, "employee", "2026-06-01");
        await f.LinkAsync(other, "director", "2026-06-01");

        var third = f.AddPerson("Jan", "Nowak");
        f.People.Pairs.Add(new PersonDistinctPair { PersonAId = third.Id, PersonBId = first.Id });
        await f.LinkAsync(third, "director", "2026-06-01", "2026-09-30");
    }

    [Fact]
    [Trait("requirement", "M2a")]
    public async Task An_erased_namesake_does_not_block_the_role()
    {
        var f = new Fixture();
        var erased = f.AddPerson("Jan", "Nowak", erased: true);
        erased.NameKey = "erased-1";
        await f.LinkAsync(erased, "director", "2026-01-01");
        await f.LinkAsync(f.AddPerson("Jan", "Nowak"), "director", "2026-01-01");
        await RefusedAsync(() => f.LinkAsync(f.AddPerson("Jan", "Nowak"), "director", "2026-03-01"));
    }

    [Fact]
    [Trait("requirement", "M3")]
    public async Task A_membership_reports_to_another_membership_of_the_same_company_and_a_company_can_have_several_roots()
    {
        var f = new Fixture();
        var boss = await f.LinkAsync(f.AddPerson("Anna", "Boss"), "owner");
        var second = await f.LinkAsync(f.AddPerson("Bob", "Second"), "owner");
        var employee = await f.LinkAsync(f.AddPerson("Eva", "Worker"), "employee", reportsTo: boss.Id);
        Assert.Equal(boss.Id, employee.ReportsToMembershipId);
        Assert.Null(boss.ReportsToMembershipId);
        Assert.Null(second.ReportsToMembershipId);
        await RefusedAsync(() => f.LinkAsync(f.AddPerson("Zed", "Nobody"), "employee", reportsTo: Guid.NewGuid()));

        var otherCompany = new Company { Id = Guid.CreateVersion7(), Name = "Other" };
        f.Companies.Rows.Add(otherCompany);
        var foreign = await f.Service.CreateAsync(new CreateMembership(otherCompany.Id, f.People.Rows[0].Id, await f.NameIdAsync("owner"), new DateOnly(2026, 1, 1)), CancellationToken.None);
        var refused = await RefusedAsync(() => f.LinkAsync(f.AddPerson("Tom", "Tester"), "employee", reportsTo: foreign.Id));
        Assert.Equal("Parties.Membership.ManagerNotInCompany", Assert.Single(refused.Items).Code);
    }

    [Fact]
    [Trait("requirement", "M4")]
    public async Task A_membership_cannot_report_to_itself_or_through_a_chain_to_its_own_subordinate()
    {
        var f = new Fixture();
        var a = await f.LinkAsync(f.AddPerson("Anna", "A"), "owner");
        var b = await f.LinkAsync(f.AddPerson("Bob", "B"), "employee", reportsTo: a.Id);
        var c = await f.LinkAsync(f.AddPerson("Cyril", "C"), "employee", reportsTo: b.Id);
        var self = await RefusedAsync(() => f.Service.UpdateAsync(a, Patch($$"""{ "reportsToMembershipId": "{{a.Id}}" }"""), CancellationToken.None));
        Assert.Equal("Parties.Membership.ReportsToItself", Assert.Single(self.Items).Code);
        var loop = await RefusedAsync(() => f.Service.UpdateAsync(a, Patch($$"""{ "reportsToMembershipId": "{{c.Id}}" }"""), CancellationToken.None));
        Assert.Equal("Parties.Membership.ReportsToItsSubordinate", Assert.Single(loop.Items).Code);
        Assert.Null(a.ReportsToMembershipId);
        await f.Service.UpdateAsync(c, Patch($$"""{ "reportsToMembershipId": "{{a.Id}}" }"""), CancellationToken.None);
        Assert.Equal(a.Id, c.ReportsToMembershipId);
    }

    [Fact]
    [Trait("requirement", "M5")]
    public async Task The_tree_the_direct_reports_and_the_chain_of_managers_can_be_read()
    {
        var f = new Fixture();
        var a = await f.LinkAsync(f.AddPerson("Anna", "A"), "owner");
        var b = await f.LinkAsync(f.AddPerson("Bob", "B"), "employee", reportsTo: a.Id);
        var c = await f.LinkAsync(f.AddPerson("Cyril", "C"), "employee", reportsTo: b.Id);
        var d = await f.LinkAsync(f.AddPerson("Dana", "D"), "employee", reportsTo: b.Id);
        var tree = await f.Service.GetHierarchyAsync(f.Company.Id, new DateOnly(2026, 6, 1), false, CancellationToken.None);
        Assert.Equal(4, tree.Count);
        Assert.Equal(new[] { c.Id, d.Id }.Order(), (await f.Service.GetDirectReportsAsync(b, new DateOnly(2026, 6, 1), false, CancellationToken.None)).Select(static m => m.Id).Order());
        Assert.Equal([b.Id, a.Id], (await f.Service.GetManagerChainAsync(c, CancellationToken.None)).Select(static m => m.Id));
        Assert.Empty(await f.Service.GetManagerChainAsync(a, CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "M6")]
    public async Task A_membership_is_ended_not_deleted_and_not_while_subordinates_stay()
    {
        var f = new Fixture();
        var boss = await f.LinkAsync(f.AddPerson("Anna", "A"), "owner");
        var worker = await f.LinkAsync(f.AddPerson("Bob", "B"), "employee", reportsTo: boss.Id);
        var refused = await RefusedAsync(() => f.Service.EndAsync(boss, new EndMembership(new DateOnly(2026, 6, 30)), CancellationToken.None));
        var item = Assert.Single(refused.Items);
        Assert.Equal("Parties.Membership.HasCurrentSubordinates", item.Code);
        Assert.Equal([worker.Id], (List<Guid>)item.Arguments!["subordinateIds"]!);
        Assert.Null(boss.ValidTo);

        await f.Service.EndAsync(worker, new EndMembership(new DateOnly(2026, 6, 30)), CancellationToken.None);
        await f.Service.EndAsync(boss, new EndMembership(new DateOnly(2026, 6, 30)), CancellationToken.None);
        Assert.Equal(new DateOnly(2026, 6, 30), boss.ValidTo);
        Assert.Equal(2, f.Memberships.Rows.Count);
        Assert.Contains("parties.membership.ended", f.Events.Types);
        await RefusedAsync(() => f.Service.EndAsync(worker, new EndMembership(new DateOnly(2025, 1, 1)), CancellationToken.None));
        await RefusedAsync(() => f.Service.EndAsync(worker, new EndMembership(null), CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "M6")]
    public async Task A_membership_whose_subordinate_ends_before_it_can_end()
    {
        var f = new Fixture();
        var boss = await f.LinkAsync(f.AddPerson("Anna", "A"), "owner");
        await f.LinkAsync(f.AddPerson("Bob", "B"), "employee", "2026-01-01", "2026-03-31", boss.Id);
        await f.Service.EndAsync(boss, new EndMembership(new DateOnly(2026, 6, 30)), CancellationToken.None);
        Assert.NotNull(boss.ValidTo);
    }

    [Fact]
    [Trait("requirement", "M6")]
    public async Task Reopening_a_membership_needs_the_overlap_rule_to_hold_again()
    {
        var f = new Fixture();
        var jan = f.AddPerson("Jan", "Nowak");
        var first = await f.LinkAsync(jan, "director", "2026-01-01", "2026-06-30");
        await f.LinkAsync(jan, "director", "2026-07-01");
        await RefusedAsync(() => f.Service.ReopenAsync(first, CancellationToken.None));
        Assert.NotNull(first.ValidTo);
        var alone = await f.LinkAsync(f.AddPerson("Eva", "Svoboda"), "director", "2026-01-01", "2026-06-30");
        await f.Service.ReopenAsync(alone, CancellationToken.None);
        Assert.Null(alone.ValidTo);
    }

    [Fact]
    [Trait("requirement", "M7")]
    public async Task Memberships_can_be_read_as_of_a_day_or_as_a_whole_history()
    {
        var f = new Fixture();
        var jan = f.AddPerson("Jan", "Nowak");
        await f.LinkAsync(jan, "director", "2025-01-01", "2025-12-31");
        await f.LinkAsync(jan, "employee", "2026-01-01");
        Assert.Single(await f.Service.GetHierarchyAsync(f.Company.Id, new DateOnly(2025, 6, 1), false, CancellationToken.None));
        Assert.Equal("employee", (await f.Service.GetForCompanyAsync(f.Company.Id, new DateOnly(2026, 6, 1), CancellationToken.None))[0].RelationshipCode);
        Assert.Equal(2, (await f.Service.GetHierarchyAsync(f.Company.Id, null, true, CancellationToken.None)).Count);
        Assert.Single(await f.Service.GetForPersonAsync(jan.Id, new DateOnly(2025, 6, 1), CancellationToken.None));
        Assert.Empty(await f.Service.GetForPersonAsync(jan.Id, new DateOnly(2024, 6, 1), CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "M1")]
    public async Task A_patch_changes_the_position_and_the_first_day_and_clears_the_manager()
    {
        var f = new Fixture();
        var boss = await f.LinkAsync(f.AddPerson("Anna", "A"), "owner");
        var worker = await f.LinkAsync(f.AddPerson("Bob", "B"), "employee", reportsTo: boss.Id);
        await f.Service.UpdateAsync(worker, Patch("""{ "position": "Analyst", "validFrom": "2026-02-01", "reportsToMembershipId": null }"""), CancellationToken.None);
        Assert.Equal("Analyst", worker.Position);
        Assert.Equal(new DateOnly(2026, 2, 1), worker.ValidFrom);
        Assert.Null(worker.ReportsToMembershipId);
        await RefusedAsync(() => f.Service.UpdateAsync(worker, Patch("""{ "validFrom": "tomorrow" }"""), CancellationToken.None));
        await RefusedAsync(() => f.Service.UpdateAsync(worker, Patch("""{ "validFrom": null }"""), CancellationToken.None));
    }
}
