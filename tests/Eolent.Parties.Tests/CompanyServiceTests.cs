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

/// <summary>The use cases of companies, with the store replaced by a list in memory: the rules of the module are tested without a database. Each test names the PRD requirement it proves.</summary>
public sealed class CompanyServiceTests
{
    internal sealed class MemoryStore : ICompanyStore
    {
        public List<Company> Rows { get; } = [];

        public Task<Company?> GetAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(Rows.SingleOrDefault(r => r.Id == id));

        public Task<IReadOnlyList<Company>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<Company>>([.. Rows.Where(r => ids.Contains(r.Id))]);

        public Task<IReadOnlyList<Company>> SearchAsync(string text, int limit, bool includeDeactivated, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<Company>>([.. Rows.Where(r => !r.IsErased && (includeDeactivated || r.IsActive) && r.Name.Contains(text, StringComparison.Ordinal)).Take(limit)]);

        public Task<Guid?> FindByRegistrationNumberAsync(string country, string number, Guid? except, CancellationToken cancellationToken)
            => Task.FromResult(Rows.FirstOrDefault(r => r.Country == country && r.RegistrationNumber == number && r.Id != except)?.Id);

        public Task<Guid?> FindByTaxNumberAsync(string country, string number, Guid? except, CancellationToken cancellationToken)
            => Task.FromResult(Rows.FirstOrDefault(r => r.Country == country && r.TaxNumber == number && r.Id != except)?.Id);

        public Task<Guid?> FindByPersonAsync(Guid personId, Guid? except, CancellationToken cancellationToken)
            => Task.FromResult(Rows.FirstOrDefault(r => r.PersonId == personId && r.Id != except)?.Id);

        public Task<CompanyPage> ListAsync(int limit, CompanyPosition? after, bool includeDeactivated, CancellationToken cancellationToken)
            => Task.FromResult(new CompanyPage([.. Rows.Where(r => includeDeactivated || r.IsActive).OrderByDescending(static r => r.CreatedAt).Take(limit)], Rows.Count > limit));

        public Task<int> CountAsync(bool includeDeactivated, CancellationToken cancellationToken) => Task.FromResult(Rows.Count(r => includeDeactivated || r.IsActive));

        public void Add(Company company) => Rows.Add(company);

        public void AddAddress(CompanyAddress address)
        {
            // Tracked through the company's collection, as in the real store.
        }

        public void RemoveAddress(CompanyAddress address)
        {
        }
    }

    private sealed class CountingUnit : IUnitOfWork
    {
        public int Commits { get; private set; }

        public Task CommitAsync(CancellationToken cancellationToken)
        {
            Commits++;
            return Task.CompletedTask;
        }
    }

    private sealed class Ids : IIdGenerator
    {
        public Guid NewId() => Guid.CreateVersion7();
    }

    private sealed class RecordingOutbox : IOutbox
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

    private static (CompanyService Service, MemoryStore Store, CountingUnit Unit, RecordingOutbox Outbox) Create(PersonServiceTests.MemoryPeople? people = null)
    {
        var store = new MemoryStore();
        var unit = new CountingUnit();
        var outbox = new RecordingOutbox();
        return (new CompanyService(store, unit, new Ids(), TimeProvider.System, outbox, people ?? new PersonServiceTests.MemoryPeople()), store, unit, outbox);
    }

    private static CreateAddress Address(bool primary = false, string city = "Brno") => new(AddressTypes.Postal, "Main street 1", null, city, "60200", null, "cz", primary);

    private static MergePatch Patch(string json, params string[] names)
        => MergePatch.Read(JsonDocument.Parse(json).RootElement, names.Length == 0 ? CompanyDraft.PatchNames : names, names.Contains("isPrimary") ? AddressDraft.PatchBooleans : null);

    private static async Task<EolentValidationException> RefusedAsync(Func<Task> action) => await Assert.ThrowsAsync<EolentValidationException>(action);

    [Fact]
    [Trait("requirement", "C1")]
    public async Task A_company_with_only_a_name_and_a_kind_is_stored_committed_once_and_announced()
    {
        var (service, store, unit, outbox) = Create();
        var created = await service.CreateAsync(new CreateCompany("  Acme  ", CompanyKinds.LegalEntity), CancellationToken.None);
        Assert.Equal("Acme", Assert.Single(store.Rows).Name);
        Assert.Equal(created.Id, store.Rows[0].Id);
        Assert.Equal(PartyStatuses.Active, created.Status);
        Assert.Equal(1, unit.Commits);
        Assert.Equal(["parties.company.created"], outbox.Types);
    }

    [Theory]
    [Trait("requirement", "C1")]
    [InlineData("", "legalEntity")]
    [InlineData("   ", "legalEntity")]
    [InlineData("Acme", "")]
    [InlineData("Acme", "partnership")]
    public async Task A_company_without_a_name_or_with_a_wrong_kind_is_refused_and_nothing_is_stored(string name, string kind)
    {
        var (service, store, unit, _) = Create();
        await RefusedAsync(() => service.CreateAsync(new CreateCompany(name, kind), CancellationToken.None));
        Assert.Empty(store.Rows);
        Assert.Equal(0, unit.Commits);
    }

    [Fact]
    [Trait("requirement", "C1")]
    public async Task The_fields_are_normalised_and_checked()
    {
        var (service, _, _, _) = Create();
        var company = await service.CreateAsync(new CreateCompany("Acme", CompanyKinds.LegalEntity, "123 456-78", "cz 123/456", " cz ", " Info@Acme.EXAMPLE ", " ", "cs-CZ", "note"), CancellationToken.None);
        Assert.Equal("12345678", company.RegistrationNumber);
        Assert.Equal("CZ123456", company.TaxNumber);
        Assert.Equal("CZ", company.Country);
        Assert.Equal("info@acme.example", company.Email);
        Assert.Null(company.Phone);
        await RefusedAsync(() => service.CreateAsync(new CreateCompany("X", CompanyKinds.LegalEntity, Email: "no-at-sign"), CancellationToken.None));
        await RefusedAsync(() => service.CreateAsync(new CreateCompany("X", CompanyKinds.LegalEntity, Note: new string('x', 2001)), CancellationToken.None));
        await RefusedAsync(() => service.CreateAsync(new CreateCompany("X", CompanyKinds.LegalEntity, Country: "CZE"), CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "C3")]
    public async Task A_number_needs_a_country()
    {
        var (service, _, _, _) = Create();
        await RefusedAsync(() => service.CreateAsync(new CreateCompany("X", CompanyKinds.LegalEntity, "123"), CancellationToken.None));
        await RefusedAsync(() => service.CreateAsync(new CreateCompany("X", CompanyKinds.LegalEntity, TaxNumber: "123"), CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "C1")]
    public async Task A_patch_changes_what_it_names_clears_what_is_null_and_leaves_the_rest()
    {
        var (service, _, _, outbox) = Create();
        var company = await service.CreateAsync(new CreateCompany("Acme", CompanyKinds.LegalEntity, Phone: "123", Note: "keep"), CancellationToken.None);
        await service.UpdateAsync(company, Patch("""{ "name": "Acme Ltd", "phone": null }"""), CancellationToken.None);
        Assert.Equal("Acme Ltd", company.Name);
        Assert.Null(company.Phone);
        Assert.Equal("keep", company.Note);
        Assert.Contains("parties.company.updated", outbox.Types);
    }

    [Fact]
    [Trait("requirement", "C1")]
    public async Task A_patch_with_a_value_of_the_wrong_type_or_an_empty_name_is_refused()
    {
        var (service, _, _, _) = Create();
        var company = await service.CreateAsync(new CreateCompany("Acme", CompanyKinds.LegalEntity), CancellationToken.None);
        await RefusedAsync(() => service.UpdateAsync(company, Patch("""{ "name": 5 }"""), CancellationToken.None));
        await RefusedAsync(() => service.UpdateAsync(company, Patch("""{ "name": null }"""), CancellationToken.None));
        Assert.Equal("Acme", company.Name);
    }

    [Fact]
    [Trait("requirement", "C3")]
    public async Task A_second_company_with_the_same_number_in_the_same_country_is_refused_with_the_id_of_the_first()
    {
        var (service, _, _, _) = Create();
        var first = await service.CreateAsync(new CreateCompany("One", CompanyKinds.LegalEntity, "123 456", "CZ99", "CZ"), CancellationToken.None);
        var byRegistration = await RefusedAsync(() => service.CreateAsync(new CreateCompany("Two", CompanyKinds.LegalEntity, "123456", null, "CZ"), CancellationToken.None));
        var item = Assert.Single(byRegistration.Items);
        Assert.Equal("Parties.Company.RegistrationNumberExists", item.Code);
        Assert.Equal(first.Id, item.Arguments!["existingId"]);
        var byTax = await RefusedAsync(() => service.CreateAsync(new CreateCompany("Three", CompanyKinds.LegalEntity, null, "cz-99", "CZ"), CancellationToken.None));
        Assert.Equal("Parties.Company.TaxNumberExists", Assert.Single(byTax.Items).Code);
    }

    [Fact]
    [Trait("requirement", "C3")]
    public async Task The_same_number_in_another_country_and_companies_without_numbers_are_allowed()
    {
        var (service, store, _, _) = Create();
        await service.CreateAsync(new CreateCompany("One", CompanyKinds.LegalEntity, "123456", null, "CZ"), CancellationToken.None);
        await service.CreateAsync(new CreateCompany("Two", CompanyKinds.LegalEntity, "123456", null, "SK"), CancellationToken.None);
        await service.CreateAsync(new CreateCompany("Three", CompanyKinds.LegalEntity), CancellationToken.None);
        await service.CreateAsync(new CreateCompany("Four", CompanyKinds.LegalEntity), CancellationToken.None);
        Assert.Equal(4, store.Rows.Count);
    }

    [Fact]
    [Trait("requirement", "C3")]
    public async Task A_change_that_makes_a_number_collide_is_refused_and_a_change_that_keeps_it_is_not()
    {
        var (service, _, _, _) = Create();
        await service.CreateAsync(new CreateCompany("One", CompanyKinds.LegalEntity, "111", null, "CZ"), CancellationToken.None);
        var two = await service.CreateAsync(new CreateCompany("Two", CompanyKinds.LegalEntity, "222", null, "CZ"), CancellationToken.None);
        await RefusedAsync(() => service.UpdateAsync(two, Patch("""{ "registrationNumber": "111" }"""), CancellationToken.None));
        await service.UpdateAsync(two, Patch("""{ "name": "Two Ltd" }"""), CancellationToken.None);
        Assert.Equal("Two Ltd", two.Name);
    }

    [Fact]
    [Trait("requirement", "C2")]
    public async Task The_first_address_is_primary_and_a_later_one_only_when_asked_and_then_it_replaces_the_primary()
    {
        var (service, _, _, _) = Create();
        var company = await service.CreateAsync(new CreateCompany("Acme", CompanyKinds.LegalEntity), CancellationToken.None);
        var first = await service.AddAddressAsync(company, Address(), CancellationToken.None);
        var second = await service.AddAddressAsync(company, Address(city: "Praha"), CancellationToken.None);
        Assert.True(first.IsPrimary);
        Assert.False(second.IsPrimary);
        Assert.Equal("CZ", second.Country);
        var third = await service.AddAddressAsync(company, Address(primary: true, city: "Ostrava"), CancellationToken.None);
        Assert.Equal([third.Id], company.Addresses.Where(static a => a.IsPrimary).Select(static a => a.Id));
        Assert.False(first.IsPrimary);
    }

    [Fact]
    [Trait("requirement", "C2")]
    public async Task Moving_the_primary_flag_saves_the_old_primary_first()
    {
        var (service, _, unit, _) = Create();
        var company = await service.CreateAsync(new CreateCompany("Acme", CompanyKinds.LegalEntity), CancellationToken.None);
        await service.AddAddressAsync(company, Address(), CancellationToken.None);
        var second = await service.AddAddressAsync(company, Address(city: "Praha"), CancellationToken.None);
        var before = unit.Commits;
        await service.UpdateAddressAsync(company, second.Id, Patch("""{ "isPrimary": true }""", "isPrimary"), CancellationToken.None);
        Assert.True(second.IsPrimary);
        Assert.Single(company.Addresses, static a => a.IsPrimary);
        Assert.Equal(before + 2, unit.Commits);
    }

    [Fact]
    [Trait("requirement", "C2")]
    public async Task The_primary_flag_cannot_be_cleared_and_removing_the_primary_promotes_another()
    {
        var (service, _, _, _) = Create();
        var company = await service.CreateAsync(new CreateCompany("Acme", CompanyKinds.LegalEntity), CancellationToken.None);
        var first = await service.AddAddressAsync(company, Address(), CancellationToken.None);
        var second = await service.AddAddressAsync(company, Address(city: "Praha"), CancellationToken.None);
        await RefusedAsync(() => service.UpdateAddressAsync(company, first.Id, Patch("""{ "isPrimary": false }""", "isPrimary"), CancellationToken.None));
        await service.RemoveAddressAsync(company, first.Id, CancellationToken.None);
        Assert.Equal([second.Id], company.Addresses.Select(static a => a.Id));
        Assert.True(second.IsPrimary);
        await service.RemoveAddressAsync(company, second.Id, CancellationToken.None);
        Assert.Empty(company.Addresses);
        await Assert.ThrowsAsync<EolentException>(() => service.RemoveAddressAsync(company, Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "C2")]
    public async Task An_address_needs_a_type_a_street_a_city_and_a_country()
    {
        var (service, _, _, _) = Create();
        var company = await service.CreateAsync(new CreateCompany("Acme", CompanyKinds.LegalEntity), CancellationToken.None);
        await RefusedAsync(() => service.AddAddressAsync(company, new CreateAddress("home", "x", null, "y", null, null, "CZ"), CancellationToken.None));
        await RefusedAsync(() => service.AddAddressAsync(company, new CreateAddress(AddressTypes.Postal, "", null, "y", null, null, "CZ"), CancellationToken.None));
        await RefusedAsync(() => service.AddAddressAsync(company, new CreateAddress(AddressTypes.Postal, "x", null, "", null, null, "CZ"), CancellationToken.None));
        await RefusedAsync(() => service.AddAddressAsync(company, new CreateAddress(AddressTypes.Postal, "x", null, "y", null, null, "CZE"), CancellationToken.None));
        Assert.Empty(company.Addresses);
    }

    [Fact]
    [Trait("requirement", "D1")]
    public async Task A_company_is_deactivated_and_reactivated_and_stays_resolvable_by_id()
    {
        var (service, _, _, outbox) = Create();
        var company = await service.CreateAsync(new CreateCompany("Acme", CompanyKinds.LegalEntity), CancellationToken.None);
        await service.DeactivateAsync(company, CancellationToken.None);
        Assert.Equal(PartyStatuses.Deactivated, company.Status);
        var info = await service.GetAsync(company.Id, CancellationToken.None);
        Assert.Equal(PartyStatuses.Deactivated, info!.Status);
        Assert.False(info.IsErased);
        await service.ReactivateAsync(company, CancellationToken.None);
        Assert.True(company.IsActive);
        Assert.Equal(["parties.company.created", "parties.company.deactivated", "parties.company.reactivated"], outbox.Types);
    }

    [Fact]
    [Trait("requirement", "D1")]
    public async Task Deactivating_twice_changes_nothing_and_an_erased_company_cannot_come_back()
    {
        var (service, _, unit, _) = Create();
        var company = await service.CreateAsync(new CreateCompany("Acme", CompanyKinds.LegalEntity), CancellationToken.None);
        await service.DeactivateAsync(company, CancellationToken.None);
        var commits = unit.Commits;
        await service.DeactivateAsync(company, CancellationToken.None);
        Assert.Equal(commits, unit.Commits);
        company.ErasedAt = DateTimeOffset.UtcNow;
        await RefusedAsync(() => service.ReactivateAsync(company, CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "K1")]
    [Trait("requirement", "K2")]
    [Trait("requirement", "K4")]
    public async Task The_lookup_finds_by_id_by_many_ids_and_by_text_with_the_state_and_the_addresses_and_never_the_legacy_id()
    {
        var (service, store, _, _) = Create();
        var alpha = await service.CreateAsync(new CreateCompany("Alpha", CompanyKinds.LegalEntity, "1", null, "CZ"), CancellationToken.None);
        alpha.LegacyId = "erp:1";
        var beta = await service.CreateAsync(new CreateCompany("Beta", CompanyKinds.NaturalPerson), CancellationToken.None);
        await service.AddAddressAsync(alpha, Address(), CancellationToken.None);
        await service.AddAddressAsync(alpha, Address(city: "Praha"), CancellationToken.None);
        await service.DeactivateAsync(beta, CancellationToken.None);

        var info = await service.GetAsync(alpha.Id, CancellationToken.None);
        Assert.Equal("Brno", info!.PrimaryAddress!.City);
        Assert.Equal("Praha", Assert.Single(info.OtherAddresses).City);
        Assert.Equal("1", info.RegistrationNumber);
        Assert.DoesNotContain("erp:1", System.Text.Json.JsonSerializer.Serialize(info), StringComparison.Ordinal);
        Assert.Null(await service.GetAsync(Guid.NewGuid(), CancellationToken.None));
        Assert.Equal(2, (await service.GetManyAsync([alpha.Id, beta.Id, Guid.NewGuid()], CancellationToken.None)).Count);
        Assert.Equal(["Alpha"], (await service.SearchAsync("A", 10, false, CancellationToken.None)).Select(static c => c.Name));
        Assert.Equal(["Alpha", "Beta"], (await service.SearchAsync(string.Empty, 10, true, CancellationToken.None)).Select(static c => c.Name).Order(StringComparer.Ordinal));
        Assert.Equal(2, store.Rows.Count);
    }

    [Fact]
    [Trait("requirement", "K1")]
    public async Task The_lookup_refuses_an_unbounded_request()
    {
        var (service, _, _, _) = Create();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => service.GetManyAsync([.. Enumerable.Range(0, 201).Select(static _ => Guid.NewGuid())], CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => service.SearchAsync("x", 201, false, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => service.SearchAsync("x", 0, false, CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "C1")]
    public async Task A_company_that_does_not_exist_is_not_found()
    {
        var (service, _, _, _) = Create();
        await Assert.ThrowsAsync<EolentException>(() => service.GetRequiredAsync(Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "C4")]
    public async Task A_company_of_kind_natural_person_is_linked_to_a_person_and_a_person_has_one_company()
    {
        var people = new PersonServiceTests.MemoryPeople();
        var person = new Person { Id = Guid.CreateVersion7(), FirstName = "Jan", LastName = "Nowak" };
        people.Rows.Add(person);
        var (service, _, _, _) = Create(people);
        var one = await service.CreateAsync(new CreateCompany("Jan Nowak", CompanyKinds.NaturalPerson), CancellationToken.None);
        var two = await service.CreateAsync(new CreateCompany("Jan Nowak sole trader", CompanyKinds.NaturalPerson), CancellationToken.None);
        await service.UpdateAsync(one, Patch($$"""{ "personId": "{{person.Id}}" }"""), CancellationToken.None);
        Assert.Equal(person.Id, one.PersonId);
        var refused = await RefusedAsync(() => service.UpdateAsync(two, Patch($$"""{ "personId": "{{person.Id}}" }"""), CancellationToken.None));
        Assert.Equal("Parties.Company.PersonAlreadyLinked", Assert.Single(refused.Items).Code);
        await service.UpdateAsync(one, Patch("""{ "personId": null }"""), CancellationToken.None);
        Assert.Null(one.PersonId);
    }

    [Fact]
    [Trait("requirement", "C4")]
    public async Task A_legal_entity_cannot_be_linked_and_the_person_must_exist_and_not_be_erased()
    {
        var people = new PersonServiceTests.MemoryPeople();
        var erased = new Person { Id = Guid.CreateVersion7(), FirstName = "X", LastName = "Y", ErasedAt = DateTimeOffset.UtcNow };
        people.Rows.Add(erased);
        var (service, _, _, _) = Create(people);
        var legal = await service.CreateAsync(new CreateCompany("Acme", CompanyKinds.LegalEntity), CancellationToken.None);
        var natural = await service.CreateAsync(new CreateCompany("Jan", CompanyKinds.NaturalPerson), CancellationToken.None);
        await RefusedAsync(() => service.UpdateAsync(legal, Patch($$"""{ "personId": "{{erased.Id}}" }"""), CancellationToken.None));
        await RefusedAsync(() => service.UpdateAsync(natural, Patch($$"""{ "personId": "{{Guid.NewGuid()}}" }"""), CancellationToken.None));
        await RefusedAsync(() => service.UpdateAsync(natural, Patch($$"""{ "personId": "{{erased.Id}}" }"""), CancellationToken.None));
        await RefusedAsync(() => service.UpdateAsync(natural, Patch("""{ "personId": "not-an-id" }"""), CancellationToken.None));
        var deactivated = new Person { Id = Guid.CreateVersion7(), FirstName = "A", LastName = "B", Status = PartyStatuses.Deactivated };
        people.Rows.Add(deactivated);
        var refused = await RefusedAsync(() => service.UpdateAsync(natural, Patch($$"""{ "personId": "{{deactivated.Id}}" }"""), CancellationToken.None));
        Assert.Equal("Parties.Company.PersonNotActive", Assert.Single(refused.Items).Code);
    }
}
