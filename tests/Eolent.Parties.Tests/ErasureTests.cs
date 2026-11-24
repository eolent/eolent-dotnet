using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Events;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Parties.Application;
using Eolent.Parties.Contracts;
using Eolent.Parties.Domain;

namespace Eolent.Parties.Tests;

/// <summary>Erasure in place (PRD D3) and the migration side (PRD K3, G1 to G3), with the stores replaced by lists in memory.</summary>
public sealed class ErasureTests
{
    private sealed class Erasures : IErasureStore
    {
        public List<(string Type, string Hash)> Tombstones { get; } = [];

        public List<Guid> PairsRemovedFor { get; } = [];

        public Task AddTombstoneAsync(string entityType, string keyHash, DateTimeOffset erasedAt, CancellationToken cancellationToken)
        {
            if (!Tombstones.Contains((entityType, keyHash)))
            {
                Tombstones.Add((entityType, keyHash));
            }

            return Task.CompletedTask;
        }

        public Task<bool> HasTombstoneAsync(string entityType, string keyHash, CancellationToken cancellationToken) => Task.FromResult(Tombstones.Contains((entityType, keyHash)));

        public Task RemovePairsOfAsync(Guid personId, CancellationToken cancellationToken)
        {
            PairsRemovedFor.Add(personId);
            return Task.CompletedTask;
        }
    }

    private sealed class Hasher : ILegacyKeyHasher
    {
        public string Hash(string entityType, string legacyId) => "h(" + entityType + "," + legacyId + ")";
    }

    private sealed class Unit : IUnitOfWork
    {
        public int Commits { get; private set; }

        public Task CommitAsync(CancellationToken cancellationToken)
        {
            Commits++;
            return Task.CompletedTask;
        }
    }

    private sealed class Events : IOutbox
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

    private sealed class Guard(bool allowed) : IMigrationGuard
    {
        public Task RequireAsync(CancellationToken cancellationToken) => allowed ? Task.CompletedTask : throw EolentException.Forbidden();
    }

    private sealed class Legacy(CompanyServiceTests.MemoryStore companies, PersonServiceTests.MemoryPeople people) : ILegacyStore
    {
        public Task<Guid?> FindAsync(string entityType, string legacyId, CancellationToken cancellationToken) => Task.FromResult(entityType switch
        {
            LegacyEntityTypes.Company => companies.Rows.FirstOrDefault(r => r.LegacyId == legacyId)?.Id,
            LegacyEntityTypes.Person => people.Rows.FirstOrDefault(r => r.LegacyId == legacyId)?.Id,
            _ => null,
        });

        public Task<string?> GetAsync(string entityType, Guid id, CancellationToken cancellationToken) => Task.FromResult(entityType switch
        {
            LegacyEntityTypes.Company => companies.Rows.SingleOrDefault(r => r.Id == id) is { } c ? (c.IsErased ? ILegacyStore.RecordErased : c.LegacyId) : ILegacyStore.RecordMissing,
            LegacyEntityTypes.Person => people.Rows.SingleOrDefault(r => r.Id == id) is { } p ? (p.IsErased ? ILegacyStore.RecordErased : p.LegacyId) : ILegacyStore.RecordMissing,
            _ => ILegacyStore.RecordMissing,
        });

        public Task SetAsync(string entityType, Guid id, string legacyId, CancellationToken cancellationToken)
        {
            if (entityType == LegacyEntityTypes.Company)
            {
                companies.Rows.Single(r => r.Id == id).LegacyId = legacyId;
            }
            else
            {
                people.Rows.Single(r => r.Id == id).LegacyId = legacyId;
            }

            return Task.CompletedTask;
        }
    }

    private sealed class Fixture
    {
        public Fixture(bool migrationAllowed = true)
        {
            People.Linked = id => Companies.Rows.FirstOrDefault(c => c.PersonId == id)?.Id;
            Service = new ErasureService(Companies, People, Erasures, new Hasher(), Unit, TimeProvider.System, Events);
            Migration = new MigrationService(new Legacy(Companies, People), Erasures, new Hasher(), new Guard(migrationAllowed), Unit);
        }

        public CompanyServiceTests.MemoryStore Companies { get; } = new();

        public PersonServiceTests.MemoryPeople People { get; } = new();

        public Erasures Erasures { get; } = new();

        public Unit Unit { get; } = new();

        public Events Events { get; } = new();

        public ErasureService Service { get; }

        public MigrationService Migration { get; }

        public Person AddPerson(string legacy = "erp:p1")
        {
            var person = new Person { Id = Guid.CreateVersion7(), FirstName = "Jan", LastName = "Nowak", NameKey = "jan nowak", Email = "jan@example.com", Phone = "123", Title = "Ing.", Language = "cs", Note = "n", LegacyId = legacy };
            People.Rows.Add(person);
            return person;
        }

        public Company AddCompany(string kind, Person? person = null, string legacy = "erp:c1")
        {
            var company = new Company
            {
                Id = Guid.CreateVersion7(),
                Kind = kind,
                Name = "Jan Nowak sole trader",
                RegistrationNumber = "123",
                TaxNumber = "CZ123",
                Country = "CZ",
                Email = "jan@example.com",
                Phone = "123",
                Language = "cs",
                Note = "n",
                PersonId = person?.Id,
                LegacyId = legacy,
            };
            var address = new CompanyAddress { Id = Guid.CreateVersion7(), CompanyId = company.Id, Line1 = "x", City = "y", Country = "CZ" };
            address.SetPrimary(true);
            company.Addresses.Add(address);
            Companies.Rows.Add(company);
            return company;
        }
    }

    [Fact]
    [Trait("requirement", "D3")]
    public async Task Erasing_a_company_clears_its_facts_in_place_removes_the_addresses_and_keeps_a_tombstone()
    {
        var f = new Fixture();
        var company = f.AddCompany(CompanyKinds.LegalEntity);
        var id = company.Id;
        await f.Service.EraseCompanyAsync(company, CancellationToken.None);
        Assert.Equal(id, company.Id);
        Assert.StartsWith("Erased company ", company.Name, StringComparison.Ordinal);
        Assert.Null(company.RegistrationNumber);
        Assert.Null(company.TaxNumber);
        Assert.Null(company.Email);
        Assert.Null(company.Phone);
        Assert.Null(company.Language);
        Assert.Null(company.Note);
        Assert.Null(company.LegacyId);
        Assert.Empty(company.Addresses);
        Assert.Equal(PartyStatuses.Deactivated, company.Status);
        Assert.NotNull(company.ErasedAt);
        Assert.Equal([(LegacyEntityTypes.Company, "h(company,erp:c1)")], f.Erasures.Tombstones);
        Assert.Equal(["parties.company.erased"], f.Events.Types);
        Assert.Equal(1, f.Unit.Commits);
    }

    [Fact]
    [Trait("requirement", "D3")]
    public async Task Each_erased_record_gets_a_placeholder_of_its_own()
    {
        var f = new Fixture();
        var one = f.AddCompany(CompanyKinds.LegalEntity, legacy: "erp:1");
        var two = f.AddCompany(CompanyKinds.LegalEntity, legacy: "erp:2");
        await f.Service.EraseCompanyAsync(one, CancellationToken.None);
        await f.Service.EraseCompanyAsync(two, CancellationToken.None);
        Assert.NotEqual(one.Name, two.Name);
        var a = f.AddPerson("erp:a");
        var b = f.AddPerson("erp:b");
        await f.Service.ErasePersonAsync(a, CancellationToken.None);
        await f.Service.ErasePersonAsync(b, CancellationToken.None);
        Assert.NotEqual(a.NameKey, b.NameKey);
        Assert.NotEqual(a.LastName, b.LastName);
    }

    [Fact]
    [Trait("requirement", "D3")]
    public async Task Erasing_a_person_clears_their_facts_and_their_distinct_pairs_and_the_linked_company_goes_with_them()
    {
        var f = new Fixture();
        var person = f.AddPerson();
        var company = f.AddCompany(CompanyKinds.NaturalPerson, person);
        await f.Service.ErasePersonAsync(person, CancellationToken.None);
        Assert.Equal("Erased", person.FirstName);
        Assert.Null(person.Email);
        Assert.Null(person.Phone);
        Assert.Null(person.Title);
        Assert.Null(person.LegacyId);
        Assert.StartsWith("erased-", person.NameKey, StringComparison.Ordinal);
        Assert.Equal([person.Id], f.Erasures.PairsRemovedFor);
        Assert.True(company.IsErased);
        Assert.Null(company.PersonId);
        Assert.Equal(2, f.Erasures.Tombstones.Count);
        Assert.Equal(["parties.company.erased", "parties.person.erased"], f.Events.Types.Order(StringComparer.Ordinal));
    }

    [Fact]
    [Trait("requirement", "D3")]
    public async Task Erasing_the_company_erases_the_person_too_and_erasing_twice_changes_nothing()
    {
        var f = new Fixture();
        var person = f.AddPerson();
        var company = f.AddCompany(CompanyKinds.NaturalPerson, person);
        await f.Service.EraseCompanyAsync(company, CancellationToken.None);
        Assert.True(person.IsErased);
        Assert.True(company.IsErased);
        Assert.Null(company.PersonId);
        var events = f.Events.Types.Count;
        await f.Service.EraseCompanyAsync(company, CancellationToken.None);
        await f.Service.ErasePersonAsync(person, CancellationToken.None);
        Assert.Equal(events, f.Events.Types.Count);
        Assert.Equal(2, f.Erasures.Tombstones.Count);
    }

    [Fact]
    [Trait("requirement", "D3")]
    public async Task A_record_without_a_legacy_identifier_leaves_no_tombstone()
    {
        var f = new Fixture();
        var person = f.AddPerson(legacy: string.Empty);
        person.LegacyId = null;
        await f.Service.ErasePersonAsync(person, CancellationToken.None);
        Assert.Empty(f.Erasures.Tombstones);
    }

    [Fact]
    [Trait("requirement", "K3")]
    public async Task The_migration_side_is_closed_to_a_caller_without_the_host_permission()
    {
        var f = new Fixture(migrationAllowed: false);
        await Assert.ThrowsAsync<EolentException>(() => f.Migration.ResolveAsync(LegacyEntityTypes.Company, "erp:1", CancellationToken.None));
        await Assert.ThrowsAsync<EolentException>(() => f.Migration.AttachLegacyIdAsync(LegacyEntityTypes.Company, Guid.NewGuid(), "erp:1", CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "G1")]
    [Trait("requirement", "G2")]
    public async Task A_legacy_identifier_is_attached_resolved_and_unique_per_type()
    {
        var f = new Fixture();
        var company = f.AddCompany(CompanyKinds.LegalEntity, legacy: string.Empty);
        company.LegacyId = null;
        var other = f.AddCompany(CompanyKinds.LegalEntity, legacy: string.Empty);
        other.LegacyId = null;
        await f.Migration.AttachLegacyIdAsync(LegacyEntityTypes.Company, company.Id, "erp:1234", CancellationToken.None);
        Assert.Equal("erp:1234", company.LegacyId);
        Assert.Equal(new LegacyResolution(company.Id, false), await f.Migration.ResolveAsync(LegacyEntityTypes.Company, "erp:1234", CancellationToken.None));
        Assert.Equal(LegacyResolution.NotFound, await f.Migration.ResolveAsync(LegacyEntityTypes.Company, "erp:999", CancellationToken.None));
        Assert.Equal(LegacyResolution.NotFound, await f.Migration.ResolveAsync(LegacyEntityTypes.Person, "erp:1234", CancellationToken.None));

        var commits = f.Unit.Commits;
        await f.Migration.AttachLegacyIdAsync(LegacyEntityTypes.Company, company.Id, "erp:1234", CancellationToken.None);
        Assert.Equal(commits, f.Unit.Commits);
        var refused = await Assert.ThrowsAsync<EolentValidationException>(() => f.Migration.AttachLegacyIdAsync(LegacyEntityTypes.Company, other.Id, "erp:1234", CancellationToken.None));
        Assert.Equal("Parties.Legacy.InUse", Assert.Single(refused.Items).Code);
        await Assert.ThrowsAsync<EolentException>(() => f.Migration.AttachLegacyIdAsync(LegacyEntityTypes.Company, Guid.NewGuid(), "erp:5", CancellationToken.None));
    }

    [Theory]
    [Trait("requirement", "G1")]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_legacy_identifier_has_text_and_a_known_entity_type(string legacyId)
    {
        var f = new Fixture();
        await Assert.ThrowsAsync<EolentValidationException>(() => f.Migration.ResolveAsync(LegacyEntityTypes.Company, legacyId, CancellationToken.None));
        await Assert.ThrowsAsync<EolentValidationException>(() => f.Migration.ResolveAsync("invoice", "erp:1", CancellationToken.None));
        await Assert.ThrowsAsync<EolentValidationException>(() => f.Migration.ResolveAsync(LegacyEntityTypes.Company, new string('x', 101), CancellationToken.None));

        // A control character is refused, so no identifier can look like the store's markers for a missing or an erased record.
        await Assert.ThrowsAsync<EolentValidationException>(() => f.Migration.ResolveAsync(LegacyEntityTypes.Company, ILegacyStore.RecordMissing, CancellationToken.None));
        await Assert.ThrowsAsync<EolentValidationException>(() => f.Migration.ResolveAsync(LegacyEntityTypes.Company, ILegacyStore.RecordErased, CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "G3")]
    public async Task A_legacy_key_of_an_erased_record_is_reported_as_erased_and_cannot_be_attached_again()
    {
        var f = new Fixture();
        var erased = f.AddCompany(CompanyKinds.LegalEntity, legacy: "erp:77");
        await f.Service.EraseCompanyAsync(erased, CancellationToken.None);
        Assert.Equal(new LegacyResolution(null, true), await f.Migration.ResolveAsync(LegacyEntityTypes.Company, "erp:77", CancellationToken.None));
        var fresh = f.AddCompany(CompanyKinds.LegalEntity, legacy: string.Empty);
        fresh.LegacyId = null;
        var refused = await Assert.ThrowsAsync<EolentValidationException>(() => f.Migration.AttachLegacyIdAsync(LegacyEntityTypes.Company, fresh.Id, "erp:77", CancellationToken.None));
        Assert.Equal("Parties.Legacy.Erased", Assert.Single(refused.Items).Code);
        Assert.Null(fresh.LegacyId);

        // An erased record takes no legacy identifier at all.
        var onErased = await Assert.ThrowsAsync<EolentValidationException>(() => f.Migration.AttachLegacyIdAsync(LegacyEntityTypes.Company, erased.Id, "erp:78", CancellationToken.None));
        Assert.Equal("Parties.Legacy.RecordErased", Assert.Single(onErased.Items).Code);
        Assert.Null(erased.LegacyId);
    }
}
