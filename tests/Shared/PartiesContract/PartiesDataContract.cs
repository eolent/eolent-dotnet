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
            await Assert.ThrowsAsync<DbUpdateException>(() => sameRegistration.SaveChangesAsync());

            await using var sameTax = Context(database);
            sameTax.Add(NewCompany("Duplicate tax", null, "CZ12345678", "CZ"));
            await Assert.ThrowsAsync<DbUpdateException>(() => sameTax.SaveChangesAsync());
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
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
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
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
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
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }

        await using (var db = Context(database))
        {
            var three = NewCompany("Nobody");
            three.PersonId = Guid.NewGuid();
            db.Add(three);
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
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
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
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
}
