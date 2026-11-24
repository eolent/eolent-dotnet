using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Data;
using Eolent.Parties.Application;
using Eolent.Parties.Domain;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Parties.Infrastructure;

/// <summary>The tables of the module (ERD section 3). The application's migrations create them from the combined model (modules ship no migrations).</summary>
public sealed class PartiesModel : IModuleModel
{
    /// <inheritdoc />
    public void Configure(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.Entity<Company>(company =>
        {
            company.ToTable("parties_company");
            company.HasKey(static c => c.Id);
            company.Property(static c => c.Id).ValueGeneratedNever();
            company.Property(static c => c.Kind).HasMaxLength(20).IsRequired();
            company.Property(static c => c.Name).HasMaxLength(CompanyDraftValidator.NameLength).IsRequired();
            company.Property(static c => c.RegistrationNumber).HasMaxLength(50);
            company.Property(static c => c.TaxNumber).HasMaxLength(50);
            company.Property(static c => c.Country).HasMaxLength(2);
            company.Property(static c => c.Email).HasMaxLength(320);
            company.Property(static c => c.Phone).HasMaxLength(50);
            company.Property(static c => c.Language).HasMaxLength(10);
            company.Property(static c => c.Note).HasMaxLength(2000);
            company.Property(static c => c.Status).HasMaxLength(20).IsRequired();
            company.Property(static c => c.LegacyId).HasMaxLength(100);
            company.Ignore(static c => c.IsErased);
            company.Ignore(static c => c.IsActive);
            company.Ignore(static c => c.PrimaryAddress);

            // The key the addresses point at, so a foreign key can never cross a tenant (ERD section 2, C5).
            company.HasAlternateKey(static c => new { c.TenantId, c.Id });

            // A number is unique per country within a tenant (C3). A unique index treats nulls as different in PostgreSQL, and the SQL Server provider filters them out, so an unset number never collides.
            company.HasIndex(static c => new { c.TenantId, c.Country, c.RegistrationNumber }).IsUnique();
            company.HasIndex(static c => new { c.TenantId, c.Country, c.TaxNumber }).IsUnique();
            company.HasIndex(static c => new { c.TenantId, c.LegacyId }).IsUnique();

            // A person is linked to at most one company record (C4).
            company.HasIndex(static c => new { c.TenantId, c.PersonId }).IsUnique();
            company.HasOne<Person>().WithMany().HasForeignKey(static c => new { c.TenantId, c.PersonId }).HasPrincipalKey(static p => new { p.TenantId, p.Id }).OnDelete(DeleteBehavior.NoAction);
            company.HasIndex(static c => new { c.TenantId, c.Name });
            company.HasIndex(static c => new { c.TenantId, c.Email });
            company.HasIndex(static c => new { c.TenantId, c.CreatedAt });
            company.HasMany(static c => c.Addresses).WithOne().HasForeignKey(static a => new { a.TenantId, a.CompanyId }).HasPrincipalKey(static c => new { c.TenantId, c.Id }).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Person>(person =>
        {
            person.ToTable("parties_person");
            person.HasKey(static p => p.Id);
            person.Property(static p => p.Id).ValueGeneratedNever();
            person.Property(static p => p.FirstName).HasMaxLength(100).IsRequired();
            person.Property(static p => p.LastName).HasMaxLength(100).IsRequired();
            person.Property(static p => p.Title).HasMaxLength(50);
            person.Property(static p => p.Email).HasMaxLength(320);
            person.Property(static p => p.Phone).HasMaxLength(50);
            person.Property(static p => p.Language).HasMaxLength(10);
            person.Property(static p => p.Note).HasMaxLength(2000);
            person.Property(static p => p.NameKey).HasMaxLength(200).IsRequired();
            person.Property(static p => p.Status).HasMaxLength(20).IsRequired();
            person.Property(static p => p.LegacyId).HasMaxLength(100);
            person.Ignore(static p => p.IsErased);
            person.Ignore(static p => p.IsActive);
            person.HasAlternateKey(static p => new { p.TenantId, p.Id });
            person.HasIndex(static p => new { p.TenantId, p.Email }).IsUnique();
            person.HasIndex(static p => new { p.TenantId, p.LegacyId }).IsUnique();
            person.HasIndex(static p => new { p.TenantId, p.NameKey });
            person.HasIndex(static p => new { p.TenantId, p.LastName, p.FirstName });
            person.HasIndex(static p => new { p.TenantId, p.CreatedAt });
        });

        modelBuilder.Entity<PersonDistinctPair>(pair =>
        {
            pair.ToTable("parties_person_distinct_pair");
            pair.HasKey(static p => new { p.TenantId, p.PersonAId, p.PersonBId });
            pair.HasOne<Person>().WithMany().HasForeignKey(static p => new { p.TenantId, p.PersonAId }).HasPrincipalKey(static p => new { p.TenantId, p.Id }).OnDelete(DeleteBehavior.Cascade);
            pair.HasOne<Person>().WithMany().HasForeignKey(static p => new { p.TenantId, p.PersonBId }).HasPrincipalKey(static p => new { p.TenantId, p.Id }).OnDelete(DeleteBehavior.NoAction);
        });

        modelBuilder.Entity<RelationshipName>(name =>
        {
            name.ToTable("parties_relationship_name");
            name.HasKey(static n => n.Id);
            name.Property(static n => n.Id).ValueGeneratedNever();
            name.Property(static n => n.Code).HasMaxLength(50).IsRequired();
            name.Property(static n => n.LegacyId).HasMaxLength(100);
            name.HasAlternateKey(static n => new { n.TenantId, n.Id });
            name.HasIndex(static n => new { n.TenantId, n.Code }).IsUnique();
            name.HasIndex(static n => new { n.TenantId, n.LegacyId }).IsUnique();
            name.HasMany(static n => n.Texts).WithOne().HasForeignKey(static t => new { t.TenantId, t.RelationshipNameId }).HasPrincipalKey(static n => new { n.TenantId, n.Id }).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<RelationshipNameText>(text =>
        {
            text.ToTable("parties_relationship_name_text");
            text.HasKey(static t => new { t.TenantId, t.RelationshipNameId, t.Language });
            text.Property(static t => t.Language).HasMaxLength(10);
            text.Property(static t => t.Text).HasMaxLength(100).IsRequired();
        });

        modelBuilder.Entity<Membership>(membership =>
        {
            membership.ToTable("parties_membership");
            membership.HasKey(static m => m.Id);
            membership.Property(static m => m.Id).ValueGeneratedNever();
            membership.Property(static m => m.Position).HasMaxLength(100);
            membership.Property(static m => m.LegacyId).HasMaxLength(100);

            // The manager is a membership of the same company and the same tenant, enforced by the database: the key below and a composite foreign key onto it.
            // The key is a simple match, so a null manager (a root of the tree) skips the check (ERD section 3).
            membership.HasAlternateKey(static m => new { m.TenantId, m.CompanyId, m.Id });
            membership.HasOne<Membership>().WithMany().HasForeignKey(static m => new { m.TenantId, m.CompanyId, m.ReportsToMembershipId }).HasPrincipalKey(static m => new { m.TenantId, m.CompanyId, m.Id }).OnDelete(DeleteBehavior.NoAction);
            membership.HasOne<Company>().WithMany().HasForeignKey(static m => new { m.TenantId, m.CompanyId }).HasPrincipalKey(static c => new { c.TenantId, c.Id }).OnDelete(DeleteBehavior.NoAction);
            membership.HasOne<Person>().WithMany().HasForeignKey(static m => new { m.TenantId, m.PersonId }).HasPrincipalKey(static p => new { p.TenantId, p.Id }).OnDelete(DeleteBehavior.NoAction);
            membership.HasOne<RelationshipName>().WithMany().HasForeignKey(static m => new { m.TenantId, m.RelationshipNameId }).HasPrincipalKey(static n => new { n.TenantId, n.Id }).OnDelete(DeleteBehavior.NoAction);
            membership.ToTable(static t => t.HasCheckConstraint("ck_parties_membership_period", "\"ValidTo\" IS NULL OR \"ValidTo\" >= \"ValidFrom\""));
            membership.HasIndex(static m => new { m.TenantId, m.CompanyId });
            membership.HasIndex(static m => new { m.TenantId, m.PersonId });
            membership.HasIndex(static m => new { m.TenantId, m.ReportsToMembershipId });
            membership.HasIndex(static m => new { m.TenantId, m.RelationshipNameId });
            membership.HasIndex(static m => new { m.TenantId, m.LegacyId }).IsUnique();
            membership.HasIndex(static m => new { m.TenantId, m.CreatedAt });
        });

        modelBuilder.Entity<LegacyTombstone>(tombstone =>
        {
            tombstone.ToTable("parties_legacy_tombstone");
            tombstone.HasKey(static t => new { t.TenantId, t.EntityType, t.KeyHash });
            tombstone.Property(static t => t.EntityType).HasMaxLength(20);
            tombstone.Property(static t => t.KeyHash).HasMaxLength(100);
        });

        modelBuilder.Entity<CompanyAddress>(address =>
        {
            address.ToTable("parties_company_address");
            address.HasKey(static a => a.Id);
            address.Property(static a => a.Id).ValueGeneratedNever();
            address.Property(static a => a.Type).HasMaxLength(20).IsRequired();
            address.Property(static a => a.Line1).HasMaxLength(255).IsRequired();
            address.Property(static a => a.Line2).HasMaxLength(255);
            address.Property(static a => a.City).HasMaxLength(100).IsRequired();
            address.Property(static a => a.PostalCode).HasMaxLength(20);
            address.Property(static a => a.Region).HasMaxLength(100);
            address.Property(static a => a.Country).HasMaxLength(2).IsRequired();
            address.Property(static a => a.IsPrimary);
            address.Property(static a => a.PrimaryMarker);

            // At most one primary address per company (C2): the marker is true for the primary and null for the others.
            address.HasIndex(static a => new { a.TenantId, a.CompanyId, a.PrimaryMarker }).IsUnique();
            address.HasIndex(static a => new { a.TenantId, a.CompanyId });
        });
    }
}

/// <summary>Reads and adds companies through the application's context: the tenant filter of the data layer decides what exists.</summary>
public sealed class EfCompanyStore : ICompanyStore
{
    private readonly EolentDbContext _context;

    /// <summary>Creates the store; it lives as long as the request.</summary>
    public EfCompanyStore(EolentDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    private IQueryable<Company> Companies => _context.Set<Company>().Include(static c => c.Addresses);

    /// <inheritdoc />
    public Task<Company?> GetAsync(Guid id, CancellationToken cancellationToken)
        => Companies.SingleOrDefaultAsync(c => c.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Company>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var wanted = ids.ToList();
        return await Companies.AsNoTracking().Where(c => wanted.Contains(c.Id)).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Company>> SearchAsync(string text, int limit, bool includeDeactivated, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var number = PartyText.Number(text);
        var email = PartyText.Email(text);
        var lower = text.ToLowerInvariant();
        var query = Companies.AsNoTracking().Where(static c => c.ErasedAt == null);
        if (!includeDeactivated)
        {
            query = query.Where(static c => c.Status == PartyStatuses.Active);
        }

        if (text.Length > 0)
        {
#pragma warning disable CA1304, CA1311, CA1862 // ToLower() is what EF translates to the database's lower(); the comparison overloads do not translate. Lower-casing both sides gives the same answer on every database.
            query = query.Where(c => c.Name.ToLower().Contains(lower) || (number != null && (c.RegistrationNumber == number || c.TaxNumber == number)) || (email != null && c.Email != null && c.Email.Contains(email)));
#pragma warning restore CA1304, CA1311, CA1862
        }

        return await query.OrderBy(static c => c.Name).ThenBy(static c => c.Id).Take(limit).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<Guid?> FindByRegistrationNumberAsync(string country, string number, Guid? except, CancellationToken cancellationToken)
    {
        var found = await _context.Set<Company>().AsNoTracking().Where(c => c.Country == country && c.RegistrationNumber == number && c.Id != except).Select(static c => (Guid?)c.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return found;
    }

    /// <inheritdoc />
    public async Task<Guid?> FindByTaxNumberAsync(string country, string number, Guid? except, CancellationToken cancellationToken)
    {
        var found = await _context.Set<Company>().AsNoTracking().Where(c => c.Country == country && c.TaxNumber == number && c.Id != except).Select(static c => (Guid?)c.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return found;
    }

    /// <inheritdoc />
    public async Task<Guid?> FindByPersonAsync(Guid personId, Guid? except, CancellationToken cancellationToken)
        => await _context.Set<Company>().AsNoTracking().Where(c => c.PersonId == personId && c.Id != except).Select(static c => (Guid?)c.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<CompanyPage> ListAsync(int limit, CompanyPosition? after, bool includeDeactivated, CancellationToken cancellationToken)
    {
        // Keyset paging: stable under inserts, no offset to skip. The id breaks ties between items of the same instant.
        IQueryable<Company> items = Companies.AsNoTracking();
        if (!includeDeactivated)
        {
            items = items.Where(static c => c.Status == PartyStatuses.Active);
        }

        if (after is not null)
        {
            var (at, id) = (after.CreatedAt, after.Id);
            items = items.Where(c => c.CreatedAt < at || (c.CreatedAt == at && c.Id.CompareTo(id) < 0));
        }

        var rows = await items.OrderByDescending(static c => c.CreatedAt).ThenByDescending(static c => c.Id)
            .Take(limit + 1)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return new CompanyPage(rows.Take(limit).ToList(), rows.Count > limit);
    }

    /// <inheritdoc />
    public Task<int> CountAsync(bool includeDeactivated, CancellationToken cancellationToken)
        => includeDeactivated ? _context.Set<Company>().CountAsync(cancellationToken) : _context.Set<Company>().CountAsync(static c => c.Status == PartyStatuses.Active, cancellationToken);

    /// <inheritdoc />
    public void Add(Company company)
    {
        ArgumentNullException.ThrowIfNull(company);
        _context.Set<Company>().Add(company);
    }

    /// <inheritdoc />
    public void AddAddress(CompanyAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        _context.Set<CompanyAddress>().Add(address);
    }

    /// <inheritdoc />
    public void RemoveAddress(CompanyAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        _context.Set<CompanyAddress>().Remove(address);
    }
}

/// <summary>Reads and adds people through the application's context.</summary>
public sealed class EfPersonStore : IPersonStore
{
    private readonly EolentDbContext _context;

    /// <summary>Creates the store; it lives as long as the request.</summary>
    public EfPersonStore(EolentDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    /// <inheritdoc />
    public Task<Person?> GetAsync(Guid id, CancellationToken cancellationToken) => _context.Set<Person>().SingleOrDefaultAsync(p => p.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Person>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var wanted = ids.ToList();
        return await _context.Set<Person>().AsNoTracking().Where(p => wanted.Contains(p.Id)).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Person>> SearchAsync(string text, int limit, bool includeDeactivated, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(text);
        var query = _context.Set<Person>().AsNoTracking().Where(static p => p.ErasedAt == null);
        if (!includeDeactivated)
        {
            query = query.Where(static p => p.Status == PartyStatuses.Active);
        }

        var email = PartyText.Email(text);
        var words = PartyText.Plain(text).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
        {
            return [];
        }

        foreach (var word in words)
        {
            var w = word;
            query = query.Where(p => p.NameKey.Contains(w) || (p.Email != null && p.Email.Contains(email!)));
        }

        return await query.OrderBy(static p => p.LastName).ThenBy(static p => p.FirstName).ThenBy(static p => p.Id).Take(limit).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<Guid?> FindByEmailAsync(string email, Guid? except, CancellationToken cancellationToken)
        => await _context.Set<Person>().AsNoTracking().Where(p => p.Email == email && p.Id != except).Select(static p => (Guid?)p.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Person>> FindNamesakesAsync(string nameKey, Guid? except, CancellationToken cancellationToken)
        => await _context.Set<Person>().AsNoTracking().Where(p => p.NameKey == nameKey && p.ErasedAt == null && p.Id != except).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>> GetDistinctIdsAsync(Guid personId, CancellationToken cancellationToken)
        => await _context.Set<PersonDistinctPair>().AsNoTracking().Where(p => p.PersonAId == personId).Select(static p => p.PersonBId).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<PersonPage> ListAsync(int limit, PersonPosition? after, bool includeDeactivated, CancellationToken cancellationToken)
    {
        IQueryable<Person> items = _context.Set<Person>().AsNoTracking();
        if (!includeDeactivated)
        {
            items = items.Where(static p => p.Status == PartyStatuses.Active);
        }

        if (after is not null)
        {
            var (at, id) = (after.CreatedAt, after.Id);
            items = items.Where(p => p.CreatedAt < at || (p.CreatedAt == at && p.Id.CompareTo(id) < 0));
        }

        var rows = await items.OrderByDescending(static p => p.CreatedAt).ThenByDescending(static p => p.Id).Take(limit + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PersonPage(rows.Take(limit).ToList(), rows.Count > limit);
    }

    /// <inheritdoc />
    public Task<int> CountAsync(bool includeDeactivated, CancellationToken cancellationToken)
        => includeDeactivated ? _context.Set<Person>().CountAsync(cancellationToken) : _context.Set<Person>().CountAsync(static p => p.Status == PartyStatuses.Active, cancellationToken);

    /// <inheritdoc />
    public async Task<Guid?> FindLinkedCompanyAsync(Guid personId, CancellationToken cancellationToken)
        => await _context.Set<Company>().AsNoTracking().Where(c => c.PersonId == personId).Select(static c => (Guid?)c.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public void Add(Person person)
    {
        ArgumentNullException.ThrowIfNull(person);
        _context.Set<Person>().Add(person);
    }

    /// <inheritdoc />
    public void AddPair(PersonDistinctPair pair)
    {
        ArgumentNullException.ThrowIfNull(pair);
        _context.Set<PersonDistinctPair>().Add(pair);
    }
}

/// <summary>Reads and adds memberships through the application's context.</summary>
public sealed class EfMembershipStore : IMembershipStore
{
    private readonly EolentDbContext _context;

    /// <summary>Creates the store; it lives as long as the request.</summary>
    public EfMembershipStore(EolentDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    private IQueryable<Membership> Memberships => _context.Set<Membership>();

    /// <inheritdoc />
    public Task<Membership?> GetAsync(Guid id, CancellationToken cancellationToken) => Memberships.SingleOrDefaultAsync(m => m.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Membership>> ListForCompanyAsync(Guid companyId, CancellationToken cancellationToken)
        => await Memberships.AsNoTracking().Where(m => m.CompanyId == companyId).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Membership>> ListForPersonAsync(Guid personId, CancellationToken cancellationToken)
        => await Memberships.AsNoTracking().Where(m => m.PersonId == personId).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<Membership?> FindOverlappingAsync(Guid companyId, Guid personId, Guid relationshipNameId, DateOnly firstDay, DateOnly? lastDay, Guid? except, CancellationToken cancellationToken)
        => await Memberships.AsNoTracking()
            .Where(m => m.CompanyId == companyId && m.PersonId == personId && m.RelationshipNameId == relationshipNameId && m.Id != except
                && (lastDay == null || m.ValidFrom <= lastDay) && (m.ValidTo == null || m.ValidTo >= firstDay))
            .OrderBy(static m => m.CreatedAt).ThenBy(static m => m.Id)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Membership>> FindNamesakeOverlapsAsync(Guid companyId, Guid relationshipNameId, string nameKey, Guid personId, DateOnly firstDay, DateOnly? lastDay, Guid? except, CancellationToken cancellationToken)
        => await (from m in Memberships.AsNoTracking()
                  join p in _context.Set<Person>().AsNoTracking() on m.PersonId equals p.Id
                  where m.CompanyId == companyId && m.RelationshipNameId == relationshipNameId && m.Id != except
                      && p.NameKey == nameKey && p.ErasedAt == null && p.Id != personId
                      && (lastDay == null || m.ValidFrom <= lastDay) && (m.ValidTo == null || m.ValidTo >= firstDay)
                  orderby m.CreatedAt, m.Id
                  select m).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Membership>> GetSubordinatesAsync(Guid managerId, CancellationToken cancellationToken)
        => await Memberships.AsNoTracking().Where(m => m.ReportsToMembershipId == managerId).ToListAsync(cancellationToken).ConfigureAwait(false);

    private IQueryable<Membership> Filtered(MembershipFilter filter)
    {
        var query = Memberships.AsNoTracking();
        if (filter.CompanyId is { } company)
        {
            query = query.Where(m => m.CompanyId == company);
        }

        if (filter.PersonId is { } person)
        {
            query = query.Where(m => m.PersonId == person);
        }

        if (filter.RelationshipNameId is { } name)
        {
            query = query.Where(m => m.RelationshipNameId == name);
        }

        if (filter.AsOf is { } day)
        {
            query = query.Where(m => m.ValidFrom <= day && (m.ValidTo == null || m.ValidTo >= day));
        }

        return query;
    }

    /// <inheritdoc />
    public async Task<MembershipPage> ListAsync(int limit, MembershipPosition? after, MembershipFilter filter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var items = Filtered(filter);
        if (after is not null)
        {
            var (at, id) = (after.CreatedAt, after.Id);
            items = items.Where(m => m.CreatedAt < at || (m.CreatedAt == at && m.Id.CompareTo(id) < 0));
        }

        var rows = await items.OrderByDescending(static m => m.CreatedAt).ThenByDescending(static m => m.Id).Take(limit + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new MembershipPage(rows.Take(limit).ToList(), rows.Count > limit);
    }

    /// <inheritdoc />
    public Task<int> CountAsync(MembershipFilter filter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return Filtered(filter).CountAsync(cancellationToken);
    }

    /// <inheritdoc />
    public void Add(Membership membership)
    {
        ArgumentNullException.ThrowIfNull(membership);
        _context.Set<Membership>().Add(membership);
    }
}

/// <summary>Reads and adds relationship names through the application's context.</summary>
public sealed class EfRelationshipNameStore : IRelationshipNameStore
{
    private readonly EolentDbContext _context;

    /// <summary>Creates the store; it lives as long as the request.</summary>
    public EfRelationshipNameStore(EolentDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    private IQueryable<RelationshipName> Names => _context.Set<RelationshipName>().Include(static n => n.Texts);

    /// <inheritdoc />
    public Task<RelationshipName?> GetAsync(Guid id, CancellationToken cancellationToken) => Names.SingleOrDefaultAsync(n => n.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<RelationshipName>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var wanted = ids.ToList();
        return await Names.AsNoTracking().Where(n => wanted.Contains(n.Id)).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RelationshipName>> ListAsync(bool includeDeactivated, CancellationToken cancellationToken)
        => await Names.AsNoTracking().Where(n => includeDeactivated || n.IsActive).OrderBy(static n => n.Code).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<Guid?> FindByCodeAsync(string code, CancellationToken cancellationToken)
        => await _context.Set<RelationshipName>().AsNoTracking().Where(n => n.Code == code).Select(static n => (Guid?)n.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public Task<int> CountAsync(CancellationToken cancellationToken) => _context.Set<RelationshipName>().CountAsync(cancellationToken);

    /// <inheritdoc />
    public void Add(RelationshipName name)
    {
        ArgumentNullException.ThrowIfNull(name);
        _context.Set<RelationshipName>().Add(name);
    }

    /// <inheritdoc />
    public void AddText(RelationshipNameText text)
    {
        ArgumentNullException.ThrowIfNull(text);
        _context.Set<RelationshipNameText>().Add(text);
    }

    /// <inheritdoc />
    public void RemoveText(RelationshipNameText text)
    {
        ArgumentNullException.ThrowIfNull(text);
        _context.Set<RelationshipNameText>().Remove(text);
    }
}

/// <summary>The tombstones of erased legacy keys and the deletion of distinct pairs.</summary>
public sealed class EfErasureStore : IErasureStore
{
    private readonly EolentDbContext _context;

    /// <summary>Creates the store; it lives as long as the request.</summary>
    public EfErasureStore(EolentDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    /// <inheritdoc />
    public async Task AddTombstoneAsync(string entityType, string keyHash, DateTimeOffset erasedAt, CancellationToken cancellationToken)
    {
        if (!await HasTombstoneAsync(entityType, keyHash, cancellationToken).ConfigureAwait(false))
        {
            _context.Set<LegacyTombstone>().Add(new LegacyTombstone { EntityType = entityType, KeyHash = keyHash, ErasedAt = erasedAt });
        }
    }

    /// <inheritdoc />
    public async Task<bool> HasTombstoneAsync(string entityType, string keyHash, CancellationToken cancellationToken)
        => await _context.Set<LegacyTombstone>().AsNoTracking().AnyAsync(t => t.EntityType == entityType && t.KeyHash == keyHash, cancellationToken).ConfigureAwait(false)
            || _context.Set<LegacyTombstone>().Local.Any(t => t.EntityType == entityType && t.KeyHash == keyHash);

    /// <inheritdoc />
    public async Task RemovePairsOfAsync(Guid personId, CancellationToken cancellationToken)
    {
        var pairs = await _context.Set<PersonDistinctPair>().Where(p => p.PersonAId == personId || p.PersonBId == personId).ToListAsync(cancellationToken).ConfigureAwait(false);
        _context.Set<PersonDistinctPair>().RemoveRange(pairs);
    }
}

/// <summary>Finds and sets the legacy identifiers of the four entity types.</summary>
public sealed class EfLegacyStore : ILegacyStore
{
    private readonly EolentDbContext _context;

    /// <summary>Creates the store; it lives as long as the request.</summary>
    public EfLegacyStore(EolentDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    /// <inheritdoc />
    public async Task<Guid?> FindAsync(string entityType, string legacyId, CancellationToken cancellationToken) => entityType switch
    {
        LegacyEntityTypes.Company => await _context.Set<Company>().AsNoTracking().Where(e => e.LegacyId == legacyId).Select(static e => (Guid?)e.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false),
        LegacyEntityTypes.Person => await _context.Set<Person>().AsNoTracking().Where(e => e.LegacyId == legacyId).Select(static e => (Guid?)e.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false),
        LegacyEntityTypes.Membership => await _context.Set<Membership>().AsNoTracking().Where(e => e.LegacyId == legacyId).Select(static e => (Guid?)e.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false),
        LegacyEntityTypes.RelationshipName => await _context.Set<RelationshipName>().AsNoTracking().Where(e => e.LegacyId == legacyId).Select(static e => (Guid?)e.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false),
        _ => null,
    };

    /// <inheritdoc />
    public async Task<string?> GetAsync(string entityType, Guid id, CancellationToken cancellationToken)
    {
        var found = entityType switch
        {
            LegacyEntityTypes.Company => await _context.Set<Company>().AsNoTracking().Where(e => e.Id == id).Select(static e => new { e.LegacyId, Erased = e.ErasedAt != null }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false),
            LegacyEntityTypes.Person => await _context.Set<Person>().AsNoTracking().Where(e => e.Id == id).Select(static e => new { e.LegacyId, Erased = e.ErasedAt != null }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false),
            LegacyEntityTypes.Membership => await _context.Set<Membership>().AsNoTracking().Where(e => e.Id == id).Select(static e => new { e.LegacyId, Erased = false }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false),
            LegacyEntityTypes.RelationshipName => await _context.Set<RelationshipName>().AsNoTracking().Where(e => e.Id == id).Select(static e => new { e.LegacyId, Erased = false }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false),
            _ => null,
        };
        return found is null ? ILegacyStore.RecordMissing : found.Erased ? ILegacyStore.RecordErased : found.LegacyId;
    }

    /// <inheritdoc />
    public async Task SetAsync(string entityType, Guid id, string legacyId, CancellationToken cancellationToken)
    {
        switch (entityType)
        {
            case LegacyEntityTypes.Company:
                (await _context.Set<Company>().SingleAsync(e => e.Id == id, cancellationToken).ConfigureAwait(false)).LegacyId = legacyId;
                break;
            case LegacyEntityTypes.Person:
                (await _context.Set<Person>().SingleAsync(e => e.Id == id, cancellationToken).ConfigureAwait(false)).LegacyId = legacyId;
                break;
            case LegacyEntityTypes.Membership:
                (await _context.Set<Membership>().SingleAsync(e => e.Id == id, cancellationToken).ConfigureAwait(false)).LegacyId = legacyId;
                break;
            case LegacyEntityTypes.RelationshipName:
                (await _context.Set<RelationshipName>().SingleAsync(e => e.Id == id, cancellationToken).ConfigureAwait(false)).LegacyId = legacyId;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(entityType));
        }
    }
}
