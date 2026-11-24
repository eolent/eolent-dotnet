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
            company.HasIndex(static c => new { c.TenantId, c.Name });
            company.HasIndex(static c => new { c.TenantId, c.Email });
            company.HasIndex(static c => new { c.TenantId, c.CreatedAt });
            company.HasMany(static c => c.Addresses).WithOne().HasForeignKey(static a => new { a.TenantId, a.CompanyId }).HasPrincipalKey(static c => new { c.TenantId, c.Id }).OnDelete(DeleteBehavior.Cascade);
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
    public async Task<CompanyPage> ListAsync(int limit, CompanyPosition? after, bool includeDeactivated, CancellationToken cancellationToken)
    {
        // Keyset paging: stable under inserts, no offset to skip. The id breaks ties between items of the same instant.
        IQueryable<Company> items = _context.Set<Company>().AsNoTracking();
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
