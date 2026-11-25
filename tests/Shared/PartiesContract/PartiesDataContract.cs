using Eolent.Kernel.Data.Contract;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Data;
using Eolent.Kernel.Tenants;
using Eolent.Parties.Application;
using Eolent.Parties.Domain;
using Eolent.Parties.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Parties.DataContract;

/// <summary>
/// What the database itself enforces for Parties (ERD section 3), run on each real provider: the unique numbers of a company (C3), the one primary address (C2), and the store's queries
/// (search, paging) translating. The in-memory provider enforces no index, so these checks cannot run there.
/// </summary>
public abstract class PartiesDataContract
{
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");

    /// <summary>Configures the provider for the database called <paramref name="database"/>, creating the database and its schema when the provider needs it.</summary>
    protected abstract void UseProvider(DbContextOptionsBuilder builder, string database);

    private sealed class PartiesContext(DbContextOptions<PartiesContext> options, ITenantContext tenant, IEnumerable<IModuleModel> models)
        : EolentDbContext(options, tenant, null, models);

    private PartiesContext Context(string database)
    {
        var builder = new DbContextOptionsBuilder<PartiesContext>();
        UseProvider(builder, database);
        return new PartiesContext(builder.Options, new AmbientTenantContext(), [new PartiesModel()]);
    }

    private static Company NewCompany(string name, string? registration = null, string? tax = null, string? country = null)
    {
        var now = DateTimeOffset.UtcNow;
        return new Company { Id = Guid.CreateVersion7(), Name = name, RegistrationNumber = registration, TaxNumber = tax, Country = country, CreatedAt = now, UpdatedAt = now };
    }

    private static CompanyAddress NewAddress(Company company, bool primary)
    {
        var address = new CompanyAddress { Id = Guid.CreateVersion7(), CompanyId = company.Id, Type = AddressTypes.Postal, Line1 = "Main street 1", City = "Brno", Country = "CZ", CreatedAt = DateTimeOffset.UtcNow };
        address.SetPrimary(primary);
        return address;
    }

    [Fact]
    [Trait("requirement", "C3")]
    public async Task A_registration_number_and_a_tax_number_are_unique_per_country_and_tenant_and_a_missing_number_never_collides()
    {
        var database = Guid.NewGuid().ToString();
        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            db.Add(NewCompany("One", "12345678", "CZ12345678", "CZ"));
            db.Add(NewCompany("No numbers one"));
            db.Add(NewCompany("No numbers two"));
            db.Add(NewCompany("Other country", "12345678", "12345678", "SK"));
            await db.SaveChangesAsync();
        }

        using (AmbientTenantContext.Use(TenantB))
        {
            await using var db = Context(database);
            db.Add(NewCompany("Other tenant", "12345678", "CZ12345678", "CZ"));
            await db.SaveChangesAsync();
        }

        using (AmbientTenantContext.Use(TenantA))
        {
            await using var sameRegistration = Context(database);
            sameRegistration.Add(NewCompany("Duplicate", "12345678", null, "CZ"));
            await Rejects.SaveAsync(() => sameRegistration.SaveChangesAsync());

            await using var sameTax = Context(database);
            sameTax.Add(NewCompany("Duplicate tax", null, "CZ12345678", "CZ"));
            await Rejects.SaveAsync(() => sameTax.SaveChangesAsync());
        }
    }

    [Fact]
    [Trait("requirement", "C2")]
    public async Task A_company_has_at_most_one_primary_address_and_the_flag_moves_in_two_saves()
    {
        var database = Guid.NewGuid().ToString();
        using var _ = AmbientTenantContext.Use(TenantA);
        Company company = NewCompany("Acme");
        Company other = NewCompany("Other");
        CompanyAddress first, second;
        await using (var db = Context(database))
        {
            db.Add(company);
            db.Add(other);
            first = NewAddress(company, true);
            second = NewAddress(company, false);
            db.AddRange(first, second, NewAddress(company, false), NewAddress(other, true));
            await db.SaveChangesAsync();
        }

        await using (var db = Context(database))
        {
            db.Add(NewAddress(company, true));
            await Rejects.SaveAsync(() => db.SaveChangesAsync());
        }

        await using (var db = Context(database))
        {
            var loaded = await db.Set<CompanyAddress>().Where(a => a.CompanyId == company.Id).ToListAsync();
            loaded.Single(a => a.Id == first.Id).SetPrimary(false);
            await db.SaveChangesAsync();
            loaded.Single(a => a.Id == second.Id).SetPrimary(true);
            await db.SaveChangesAsync();
        }

        await using (var db = Context(database))
        {
            var primaries = await db.Set<CompanyAddress>().Where(a => a.CompanyId == company.Id && a.IsPrimary).Select(static a => a.Id).ToListAsync();
            Assert.Equal([second.Id], primaries);
        }
    }

    [Fact]
    [Trait("requirement", "K1")]
    public async Task Search_finds_a_company_by_name_number_and_e_mail_and_leaves_out_the_deactivated_and_the_erased()
    {
        var database = Guid.NewGuid().ToString();
        using var _ = AmbientTenantContext.Use(TenantA);
        await using (var db = Context(database))
        {
            var acme = NewCompany("Acme Corp", "11111111", "CZ11111111", "CZ");
            acme.Email = "info@acme.example";
            var closed = NewCompany("Acme Closed", null, null, null);
            closed.Status = PartyStatuses.Deactivated;
            var erased = NewCompany("Acme Gone", null, null, null);
            erased.Status = PartyStatuses.Deactivated;
            erased.ErasedAt = DateTimeOffset.UtcNow;
            db.AddRange(acme, closed, erased, NewCompany("Beta Ltd"));
            await db.SaveChangesAsync();
        }

        await using var read = Context(database);
        var store = new EfCompanyStore(read);
        Assert.Equal(["Acme Corp"], (await store.SearchAsync("Acme", 10, false, CancellationToken.None)).Select(static c => c.Name));
        Assert.Equal(["Acme Corp"], (await store.SearchAsync("ACME CO", 10, false, CancellationToken.None)).Select(static c => c.Name));
        Assert.Equal(["Acme Closed", "Acme Corp"], (await store.SearchAsync("Acme", 10, true, CancellationToken.None)).Select(static c => c.Name));
        Assert.Equal(["Acme Corp"], (await store.SearchAsync("11 111 111", 10, false, CancellationToken.None)).Select(static c => c.Name));
        Assert.Equal(["Acme Corp"], (await store.SearchAsync("INFO@ACME.EXAMPLE", 10, false, CancellationToken.None)).Select(static c => c.Name));
        Assert.Empty(await store.SearchAsync("  ", 10, false, CancellationToken.None));
        Assert.Equal(["Acme Corp", "Beta Ltd"], (await store.ListAsync(10, null, false, CancellationToken.None)).Items.Select(static c => c.Name).Order(StringComparer.Ordinal));
        var page = await store.ListAsync(1, null, false, CancellationToken.None);
        Assert.True(page.HasMore);
    }

    private static Person NewPerson(string first, string last, string? email = null)
    {
        var now = DateTimeOffset.UtcNow;
        return new Person { Id = Guid.CreateVersion7(), FirstName = first, LastName = last, Email = email, NameKey = PartyText.NameKey(first, last), CreatedAt = now, UpdatedAt = now };
    }

    [Fact]
    [Trait("requirement", "P3")]
    public async Task A_person_e_mail_is_unique_per_tenant_and_a_missing_e_mail_never_collides()
    {
        var database = Guid.NewGuid().ToString();
        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            db.AddRange(NewPerson("Jan", "Nowak", "jan@example.com"), NewPerson("Petr", "Svoboda"), NewPerson("Eva", "Svobodova"));
            await db.SaveChangesAsync();
        }

        using (AmbientTenantContext.Use(TenantB))
        {
            await using var db = Context(database);
            db.Add(NewPerson("Jan", "Nowak", "jan@example.com"));
            await db.SaveChangesAsync();
        }

        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            db.Add(NewPerson("Other", "Person", "jan@example.com"));
            await Rejects.SaveAsync(() => db.SaveChangesAsync());
        }
    }

    [Fact]
    [Trait("requirement", "C4")]
    public async Task A_person_is_linked_to_at_most_one_company_and_the_link_needs_a_real_person()
    {
        var database = Guid.NewGuid().ToString();
        using var _ = AmbientTenantContext.Use(TenantA);
        var person = NewPerson("Jan", "Nowak");
        await using (var db = Context(database))
        {
            var one = NewCompany("Jan one");
            one.Kind = CompanyKinds.NaturalPerson;
            one.PersonId = person.Id;
            db.AddRange(person, one);
            await db.SaveChangesAsync();
        }

        await using (var db = Context(database))
        {
            var two = NewCompany("Jan two");
            two.Kind = CompanyKinds.NaturalPerson;
            two.PersonId = person.Id;
            db.Add(two);
            await Rejects.SaveAsync(() => db.SaveChangesAsync());
        }

        await using (var db = Context(database))
        {
            var three = NewCompany("Nobody");
            three.PersonId = Guid.NewGuid();
            db.Add(three);
            await Rejects.SaveAsync(() => db.SaveChangesAsync());
        }
    }

    [Fact]
    [Trait("requirement", "P3")]
    public async Task A_distinct_pair_is_stored_in_both_directions_once_and_the_namesake_query_finds_the_name()
    {
        var database = Guid.NewGuid().ToString();
        using var _ = AmbientTenantContext.Use(TenantA);
        var first = NewPerson("Jan", "Nowak");
        var second = NewPerson("Nowák", "Ján");
        await using (var db = Context(database))
        {
            var now = DateTimeOffset.UtcNow;
            db.AddRange(first, second);
            db.AddRange(
                new PersonDistinctPair { PersonAId = first.Id, PersonBId = second.Id, ConfirmedBy = Guid.NewGuid(), ConfirmedAt = now },
                new PersonDistinctPair { PersonAId = second.Id, PersonBId = first.Id, ConfirmedBy = Guid.NewGuid(), ConfirmedAt = now });
            await db.SaveChangesAsync();
        }

        await using (var db = Context(database))
        {
            db.Add(new PersonDistinctPair { PersonAId = first.Id, PersonBId = second.Id, ConfirmedBy = Guid.NewGuid(), ConfirmedAt = DateTimeOffset.UtcNow });
            await Rejects.SaveAsync(() => db.SaveChangesAsync());
        }

        await using (var db = Context(database))
        {
            var store = new EfPersonStore(db);
            Assert.Equal(2, (await store.FindNamesakesAsync(first.NameKey, null, CancellationToken.None)).Count);
            Assert.Equal([second.Id], await store.GetDistinctIdsAsync(first.Id, CancellationToken.None));
            Assert.Equal(2, (await store.SearchAsync("NOWAK jan", 10, false, CancellationToken.None)).Count);
            Assert.Empty(await store.SearchAsync("svoboda", 10, false, CancellationToken.None));
        }
    }

    [Fact]
    [Trait("requirement", "C1")]
    public async Task The_company_list_pages_follow_each_other_without_a_gap_or_a_repeat_in_the_order_of_the_database()
    {
        var database = Guid.NewGuid().ToString();
        using var _ = AmbientTenantContext.Use(TenantA);
        var instant = DateTimeOffset.UtcNow;
        await using (var db = Context(database))
        {
            // Several companies share one creation instant, so the id has to break the ties.
            for (var i = 0; i < 9; i++)
            {
                var company = NewCompany("Company " + i);
                company.CreatedAt = instant.AddMinutes(i / 3);
                company.Id = Guid.NewGuid();
                db.Add(company);
            }

            await db.SaveChangesAsync();
        }

        await using var read = Context(database);
        var expected = await read.Set<Company>().AsNoTracking().OrderByDescending(static c => c.CreatedAt).ThenByDescending(static c => c.Id).Select(static c => c.Id).ToListAsync();
        var store = new EfCompanyStore(read);
        var seen = new List<Guid>();
        CompanyPosition? after = null;
        for (var page = 0; page < 10; page++)
        {
            var result = await store.ListAsync(2, after, false, CancellationToken.None);
            seen.AddRange(result.Items.Select(static c => c.Id));
            if (!result.HasMore)
            {
                break;
            }

            after = new CompanyPosition(result.Items[^1].CreatedAt, result.Items[^1].Id);
        }

        Assert.Equal(expected, seen);
    }

    private static Membership NewMembership(Guid company, Guid person, Guid name, string from, string? to = null, Guid? manager = null)
    {
        var now = DateTimeOffset.UtcNow;
        return new Membership
        {
            Id = Guid.CreateVersion7(),
            CompanyId = company,
            PersonId = person,
            RelationshipNameId = name,
            ValidFrom = DateOnly.Parse(from, System.Globalization.CultureInfo.InvariantCulture),
            ValidTo = to is null ? null : DateOnly.Parse(to, System.Globalization.CultureInfo.InvariantCulture),
            ReportsToMembershipId = manager,
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    [Fact]
    [Trait("requirement", "R1")]
    public async Task A_relationship_name_code_is_unique_per_tenant_and_a_text_per_language()
    {
        var database = Guid.NewGuid().ToString();
        var now = DateTimeOffset.UtcNow;
        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            var name = new RelationshipName { Id = Guid.CreateVersion7(), Code = "owner", CreatedAt = now, UpdatedAt = now };
            name.Texts.Add(new RelationshipNameText { RelationshipNameId = name.Id, Language = "en", Text = "Owner" });
            db.Add(name);
            await db.SaveChangesAsync();
        }

        using (AmbientTenantContext.Use(TenantB))
        {
            await using var db = Context(database);
            db.Add(new RelationshipName { Id = Guid.CreateVersion7(), Code = "owner", CreatedAt = now, UpdatedAt = now });
            await db.SaveChangesAsync();
        }

        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            db.Add(new RelationshipName { Id = Guid.CreateVersion7(), Code = "owner", CreatedAt = now, UpdatedAt = now });
            await Rejects.SaveAsync(() => db.SaveChangesAsync());
        }
    }

    [Fact]
    [Trait("requirement", "M3")]
    public async Task A_manager_must_be_a_membership_of_the_same_company_and_the_period_must_not_run_backwards()
    {
        var database = Guid.NewGuid().ToString();
        using var _ = AmbientTenantContext.Use(TenantA);
        var now = DateTimeOffset.UtcNow;
        var acme = NewCompany("Acme");
        var other = NewCompany("Other");
        var jan = NewPerson("Jan", "Nowak");
        var eva = NewPerson("Eva", "Svoboda");
        var role = new RelationshipName { Id = Guid.CreateVersion7(), Code = "employee", CreatedAt = now, UpdatedAt = now };
        var boss = NewMembership(acme.Id, jan.Id, role.Id, "2026-01-01");
        var foreign = NewMembership(other.Id, jan.Id, role.Id, "2026-01-01");
        await using (var db = Context(database))
        {
            db.AddRange(acme, other, jan, eva, role);
            await db.SaveChangesAsync();
            db.AddRange(boss, foreign);
            await db.SaveChangesAsync();
            db.Add(NewMembership(acme.Id, eva.Id, role.Id, "2026-02-01", manager: boss.Id));
            await db.SaveChangesAsync();
        }

        await using (var db = Context(database))
        {
            db.Add(NewMembership(acme.Id, eva.Id, role.Id, "2027-02-01", manager: foreign.Id));
            await Rejects.SaveAsync(() => db.SaveChangesAsync());
        }

        await using (var db = Context(database))
        {
            db.Add(NewMembership(acme.Id, eva.Id, role.Id, "2026-02-01", "2026-01-01"));
            await Rejects.SaveAsync(() => db.SaveChangesAsync());
        }
    }

    [Fact]
    [Trait("requirement", "M2")]
    public async Task The_overlap_and_current_queries_translate_and_agree_on_the_edges_of_a_period()
    {
        var database = Guid.NewGuid().ToString();
        using var _ = AmbientTenantContext.Use(TenantA);
        var now = DateTimeOffset.UtcNow;
        var acme = NewCompany("Acme");
        var jan = NewPerson("Jan", "Nowak");
        var twin = NewPerson("Nowák", "Ján");
        var role = new RelationshipName { Id = Guid.CreateVersion7(), Code = "director", CreatedAt = now, UpdatedAt = now };
        var first = NewMembership(acme.Id, jan.Id, role.Id, "2026-01-01", "2026-06-30");
        await using (var db = Context(database))
        {
            db.AddRange(acme, jan, twin, role);
            await db.SaveChangesAsync();
            db.Add(first);
            await db.SaveChangesAsync();
        }

        await using (var db = Context(database))
        {
            var store = new EfMembershipStore(db);
            var day = (string s) => DateOnly.Parse(s, System.Globalization.CultureInfo.InvariantCulture);
            Assert.NotNull(await store.FindOverlappingAsync(acme.Id, jan.Id, role.Id, day("2026-06-30"), null, null, CancellationToken.None));
            Assert.Null(await store.FindOverlappingAsync(acme.Id, jan.Id, role.Id, day("2026-07-01"), null, null, CancellationToken.None));
            Assert.Null(await store.FindOverlappingAsync(acme.Id, jan.Id, role.Id, day("2025-01-01"), day("2025-12-31"), null, CancellationToken.None));
            Assert.NotNull(await store.FindOverlappingAsync(acme.Id, jan.Id, role.Id, day("2025-01-01"), day("2026-01-01"), null, CancellationToken.None));
            Assert.Null(await store.FindOverlappingAsync(acme.Id, jan.Id, role.Id, day("2026-03-01"), day("2026-03-02"), first.Id, CancellationToken.None));
            Assert.Single(await store.FindNamesakeOverlapsAsync(acme.Id, role.Id, jan.NameKey, twin.Id, day("2026-06-01"), null, null, CancellationToken.None));
            Assert.Empty(await store.FindNamesakeOverlapsAsync(acme.Id, role.Id, jan.NameKey, twin.Id, day("2026-07-01"), null, null, CancellationToken.None));
            Assert.Single((await store.ListAsync(10, null, new MembershipFilter(acme.Id, null, null, day("2026-06-30")), CancellationToken.None)).Items);
            Assert.Empty((await store.ListAsync(10, null, new MembershipFilter(acme.Id, null, null, day("2026-07-01")), CancellationToken.None)).Items);
            Assert.Single((await store.ListAsync(10, null, new MembershipFilter(null, jan.Id, role.Id, null), CancellationToken.None)).Items);
            Assert.Equal(1, await store.CountAsync(new MembershipFilter(acme.Id, null, null, null), CancellationToken.None));
        }
    }

    [Fact]
    [Trait("requirement", "X4")]
    public async Task Every_unique_index_that_has_a_message_maps_to_its_own_code_by_the_name_the_database_reports()
    {
        var database = Guid.NewGuid().ToString();
        using var _ = AmbientTenantContext.Use(TenantA);
        var now = DateTimeOffset.UtcNow;
        await using (var db = Context(database))
        {
            db.AddRange(NewCompany("One", "12345678", "CZ12345678", "CZ"), NewPerson("Jan", "Nowak", "jan@example.com"), new RelationshipName { Id = Guid.CreateVersion7(), Code = "owner", CreatedAt = now, UpdatedAt = now });
            await db.SaveChangesAsync();
        }

        async Task<string> CodeAsync(Action<PartiesContext> add)
        {
            await using var db = Context(database);
            add(db);
            var error = await Assert.ThrowsAsync<Eolent.Kernel.Persistence.UniqueViolationException>(() => db.SaveChangesAsync());
            return Assert.Single(PartiesTransactions.Map(error).Items).Code;
        }

        Assert.Equal("Parties.Company.RegistrationNumberRaced", await CodeAsync(db => db.Add(NewCompany("Two", "12345678", null, "CZ"))));
        Assert.Equal("Parties.Company.TaxNumberRaced", await CodeAsync(db => db.Add(NewCompany("Three", null, "CZ12345678", "CZ"))));
        Assert.Equal("Parties.Person.EmailRaced", await CodeAsync(db => db.Add(NewPerson("Eva", "Svoboda", "jan@example.com"))));
        Assert.Equal("Parties.RelationshipName.CodeRaced", await CodeAsync(db => db.Add(new RelationshipName { Id = Guid.CreateVersion7(), Code = "owner", CreatedAt = now, UpdatedAt = now })));
    }

    private sealed class NewIds : Eolent.Kernel.Identifiers.IIdGenerator
    {
        public Guid NewId() => Guid.CreateVersion7();
    }

    private static Eolent.Kernel.Data.EfUnitOfWork<PartiesContext> RealUnit(PartiesContext db)
        => new(db, new Eolent.Kernel.Domain.DomainEventDispatcher(Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(new Microsoft.Extensions.DependencyInjection.ServiceCollection())), new Quiet(), TimeProvider.System);

    [Fact]
    [Trait("requirement", "X3")]
    public async Task Memberships_that_overlap_are_created_by_one_request_only_when_requests_race()
    {
        var database = Guid.NewGuid().ToString();
        using var _ = AmbientTenantContext.Use(TenantA);
        var now = DateTimeOffset.UtcNow;
        var acme = NewCompany("Acme");
        var jan = NewPerson("Jan", "Nowak");
        var role = new RelationshipName { Id = Guid.CreateVersion7(), Code = "employee", CreatedAt = now, UpdatedAt = now };
        await using (var db = Context(database))
        {
            db.AddRange(acme, jan, role);
            await db.SaveChangesAsync();
        }

        async Task<Exception?> TryAsync()
        {
            await using var db = Context(database);
            var unit = RealUnit(db);
            var names = new RelationshipNameService(new EfRelationshipNameStore(db), unit, new NewIds(), TimeProvider.System);
            var service = new MembershipService(new EfMembershipStore(db), new EfCompanyStore(db), new EfPersonStore(db), new EfRelationshipNameStore(db), names, unit, new NewIds(), TimeProvider.System, new Quiet());
            try
            {
                await service.CreateAsync(new CreateMembership(acme.Id, jan.Id, role.Id, new DateOnly(2026, 1, 1)), CancellationToken.None);
                return null;
            }
            catch (Exception exception)
            {
                return exception;
            }
        }

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => TryAsync()));

        Assert.Single(results, static r => r is null);
        Assert.All(results.Where(static r => r is not null), r => Assert.True(
            r is Eolent.Kernel.Errors.EolentValidationException v && v.Items.Any(i => i.Code == "Parties.Membership.Overlaps") || r is Eolent.Kernel.Errors.EolentUnavailableException,
            $"unexpected: {r}"));
        await using var check = Context(database);
        Assert.Equal(1, await check.Set<Membership>().CountAsync());
    }

    [Fact]
    [Trait("requirement", "X4")]
    public async Task Companies_created_with_the_same_registration_number_at_once_answer_all_but_one_with_the_validation_error()
    {
        var database = Guid.NewGuid().ToString();
        using var _ = AmbientTenantContext.Use(TenantA);
        await using (var init = Context(database))
        {
            await init.Database.EnsureCreatedAsync();
        }

        async Task<Exception?> TryAsync()
        {
            await using var db = Context(database);
            var service = new CompanyService(new EfCompanyStore(db), RealUnit(db), new NewIds(), TimeProvider.System, new Quiet(), new EfPersonStore(db));
            try
            {
                await service.CreateAsync(new CreateCompany("Acme", CompanyKinds.LegalEntity, "12345678", null, "CZ"), CancellationToken.None);
                return null;
            }
            catch (Exception exception)
            {
                return exception;
            }
        }

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => TryAsync()));

        Assert.Single(results, static r => r is null);
        Assert.All(results.Where(static r => r is not null), r => Assert.True(
            r is Eolent.Kernel.Errors.EolentValidationException v && v.Items.Any(i => i.Code == "Parties.Company.RegistrationNumberExists") || r is Eolent.Kernel.Errors.EolentUnavailableException,
            $"unexpected: {r}"));
        await using var check = Context(database);
        Assert.Equal(1, await check.Set<Company>().CountAsync());
    }

    private sealed class SaveUnit(DbContext context) : Eolent.Kernel.Persistence.IUnitOfWork
    {
        public Task CommitAsync(CancellationToken cancellationToken) => context.SaveChangesAsync(cancellationToken);
    }

    private sealed class Quiet : Eolent.Kernel.Outbox.IOutbox
    {
        public IReadOnlyList<Eolent.Kernel.Events.EventEnvelope> Pending => [];

        public void Add(Eolent.Kernel.Events.EventEnvelope envelope)
        {
        }

        public Eolent.Kernel.Events.EventEnvelope Publish<TData>(string type, TData data, string? subject = null)
            where TData : notnull => null!;

        public void Clear()
        {
        }
    }

    private sealed class FixedHasher : ILegacyKeyHasher
    {
        public string Hash(string entityType, string legacyId) => entityType + ":" + legacyId.Length + ":" + legacyId.GetHashCode(StringComparison.Ordinal);
    }

    [Fact]
    [Trait("requirement", "D3")]
    public async Task An_erased_company_frees_its_numbers_and_leaves_a_tombstone_that_the_migration_finds()
    {
        var database = Guid.NewGuid().ToString();
        using var _ = AmbientTenantContext.Use(TenantA);
        var company = NewCompany("Acme", "12345678", "CZ12345678", "CZ");
        company.LegacyId = "erp:1";
        await using (var db = Context(database))
        {
            db.Add(company);
            await db.SaveChangesAsync();
        }

        await using (var db = Context(database))
        {
            var companies = new EfCompanyStore(db);
            var loaded = (await companies.GetAsync(company.Id, CancellationToken.None))!;
            var service = new ErasureService(companies, new EfPersonStore(db), new EfErasureStore(db), new FixedHasher(), new SaveUnit(db), TimeProvider.System, new Quiet());
            await service.EraseCompanyAsync(loaded, CancellationToken.None);
        }

        await using (var db = Context(database))
        {
            var erased = await db.Set<Company>().SingleAsync(c => c.Id == company.Id);
            Assert.Null(erased.RegistrationNumber);
            Assert.Null(erased.LegacyId);
            Assert.NotNull(erased.ErasedAt);
            var hash = new FixedHasher().Hash(LegacyEntityTypes.Company, "erp:1");
            Assert.True(await new EfErasureStore(db).HasTombstoneAsync(LegacyEntityTypes.Company, hash, CancellationToken.None));
            Assert.False(await new EfErasureStore(db).HasTombstoneAsync(LegacyEntityTypes.Person, hash, CancellationToken.None));

            // The numbers are free again, and the legacy identifier too.
            var again = NewCompany("Acme again", "12345678", "CZ12345678", "CZ");
            again.LegacyId = "erp:1";
            db.Add(again);
            await db.SaveChangesAsync();
        }
    }

    [Fact]
    [Trait("requirement", "G1")]
    public async Task A_legacy_identifier_is_unique_per_tenant_and_entity_and_found_and_set_through_the_store()
    {
        var database = Guid.NewGuid().ToString();
        var person = NewPerson("Jan", "Nowak");
        person.LegacyId = "erp:1";
        var company = NewCompany("Acme");
        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            db.AddRange(person, company);
            await db.SaveChangesAsync();
        }

        using (AmbientTenantContext.Use(TenantB))
        {
            await using var db = Context(database);
            var other = NewPerson("Jan", "Nowak");
            other.LegacyId = "erp:1";
            db.Add(other);
            await db.SaveChangesAsync();
        }

        using (AmbientTenantContext.Use(TenantA))
        {
            await using (var db = Context(database))
            {
                var store = new EfLegacyStore(db);
                Assert.Equal(person.Id, await store.FindAsync(LegacyEntityTypes.Person, "erp:1", CancellationToken.None));
                Assert.Null(await store.FindAsync(LegacyEntityTypes.Company, "erp:1", CancellationToken.None));
                Assert.Equal(ILegacyStore.RecordMissing, await store.GetAsync(LegacyEntityTypes.Company, Guid.NewGuid(), CancellationToken.None));
                Assert.Null(await store.GetAsync(LegacyEntityTypes.Company, company.Id, CancellationToken.None));
                await store.SetAsync(LegacyEntityTypes.Company, company.Id, "erp:9", CancellationToken.None);
                await db.SaveChangesAsync();
            }

            await using (var db = Context(database))
            {
                Assert.Equal(company.Id, await new EfLegacyStore(db).FindAsync(LegacyEntityTypes.Company, "erp:9", CancellationToken.None));
                db.Add(NewPerson("Other", "Person"));
                var twin = NewPerson("Twin", "Person");
                twin.LegacyId = "erp:1";
                db.Add(twin);
                await Rejects.SaveAsync(() => db.SaveChangesAsync());
            }
        }
    }
}
