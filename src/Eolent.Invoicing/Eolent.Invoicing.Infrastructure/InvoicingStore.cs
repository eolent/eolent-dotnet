using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Data;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Invoicing.Infrastructure;

/// <summary>The tables of the module (ERD section 3). The application's migrations create them from the combined model (modules ship no migrations).</summary>
public sealed class InvoicingModel : IModuleModel
{
    /// <inheritdoc />
    public void Configure(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.Entity<PrintLink>(link =>
        {
            link.ToTable("invoicing_print_link");
            link.HasKey(static l => l.Id);
            link.Property(static l => l.Id).ValueGeneratedNever();
            link.Property(static l => l.TokenHash).HasMaxLength(32).IsRequired();
            link.HasIndex(static l => l.TokenHash).IsUnique();
            link.HasIndex(static l => l.ExpiresAt);
        });

        modelBuilder.Entity<Seller>(seller =>
        {
            seller.ToTable("invoicing_seller");
            seller.HasKey(static s => s.Id);
            seller.Property(static s => s.Id).ValueGeneratedNever();
            seller.Property(static s => s.DefaultCurrency).HasMaxLength(3).IsRequired();
            seller.Property(static s => s.AccountingCurrency).HasMaxLength(3).IsRequired();
            seller.Property(static s => s.DefaultPrintLanguage).HasMaxLength(10);
            seller.Property(static s => s.Status).HasMaxLength(20).IsRequired();
            seller.Property(static s => s.LegacyId).HasMaxLength(100);
            seller.Ignore(static s => s.IsActive);
            seller.Ignore(static s => s.ActiveInvoiceSeries);
            seller.HasAlternateKey(static s => new { s.TenantId, s.Id });
            seller.HasIndex(static s => new { s.TenantId, s.CompanyId }).IsUnique();
            seller.HasIndex(static s => new { s.TenantId, s.LegacyId }).IsUnique();
            seller.HasMany(static s => s.BankAccounts).WithOne().HasForeignKey(static a => new { a.TenantId, a.SellerId }).HasPrincipalKey(static s => new { s.TenantId, s.Id }).OnDelete(DeleteBehavior.NoAction);
            seller.HasMany(static s => s.Series).WithOne().HasForeignKey(static a => new { a.TenantId, a.SellerId }).HasPrincipalKey(static s => new { s.TenantId, s.Id }).OnDelete(DeleteBehavior.NoAction);
        });

        modelBuilder.Entity<SellerBankAccount>(account =>
        {
            account.ToTable("invoicing_seller_bank_account");
            account.HasKey(static a => a.Id);
            account.Property(static a => a.Id).ValueGeneratedNever();
            account.Property(static a => a.Name).HasMaxLength(100).IsRequired();
            account.Property(static a => a.Iban).HasMaxLength(34);
            account.Property(static a => a.Swift).HasMaxLength(11);
            account.Property(static a => a.AccountNumber).HasMaxLength(50);
            account.HasAlternateKey(static a => new { a.TenantId, a.SellerId, a.Id });
            account.HasIndex(static a => new { a.TenantId, a.SellerId, a.DefaultMarker }).IsUnique();
            account.ToTable(static t => t.HasCheckConstraint("ck_invoicing_bank_account_number", "\"Iban\" IS NOT NULL OR \"AccountNumber\" IS NOT NULL"));
        });

        modelBuilder.Entity<NumberSeries>(series =>
        {
            series.ToTable("invoicing_number_series");
            series.HasKey(static s => s.Id);
            series.Property(static s => s.Id).ValueGeneratedNever();
            series.Property(static s => s.DocumentType).HasMaxLength(20).IsRequired();
            series.Property(static s => s.Format).HasMaxLength(NumberFormat.MaxLength).IsRequired();
            series.Property(static s => s.Status).HasMaxLength(20).IsRequired();
            series.Ignore(static s => s.IsActive);
            series.HasIndex(static s => new { s.TenantId, s.SellerId, s.DocumentType, s.ActiveMarker }).IsUnique();
            series.ToTable(static t => t.HasCheckConstraint("ck_invoicing_series_first_counter", "\"FirstCounter\" >= 1"));
        });

        modelBuilder.Entity<TaxRate>(rate =>
        {
            rate.ToTable("invoicing_tax_rate");
            rate.HasKey(static r => r.Id);
            rate.Property(static r => r.Id).ValueGeneratedNever();
            rate.Property(static r => r.Name).HasMaxLength(100).IsRequired();
            rate.Property(static r => r.RatePercent).HasPrecision(5, 2);
            rate.Property(static r => r.Status).HasMaxLength(20).IsRequired();
            rate.Property(static r => r.LegacyId).HasMaxLength(100);
            rate.Ignore(static r => r.IsActive);
            rate.HasAlternateKey(static r => new { r.TenantId, r.Id });
            rate.HasIndex(static r => new { r.TenantId, r.Name }).IsUnique();
            rate.HasIndex(static r => new { r.TenantId, r.LegacyId }).IsUnique();
            rate.ToTable(static t => t.HasCheckConstraint("ck_invoicing_tax_rate_range", "\"RatePercent\" >= 0 AND \"RatePercent\" <= 100"));
        });

        modelBuilder.Entity<Unit>(unit =>
        {
            unit.ToTable("invoicing_unit");
            unit.HasKey(static u => u.Id);
            unit.Property(static u => u.Id).ValueGeneratedNever();
            unit.Property(static u => u.Name).HasMaxLength(100).IsRequired();
            unit.Property(static u => u.Status).HasMaxLength(20).IsRequired();
            unit.Property(static u => u.LegacyId).HasMaxLength(100);
            unit.Ignore(static u => u.IsActive);
            unit.HasAlternateKey(static u => new { u.TenantId, u.Id });
            unit.HasIndex(static u => new { u.TenantId, u.Name }).IsUnique();
            unit.HasIndex(static u => new { u.TenantId, u.LegacyId }).IsUnique();
        });

        modelBuilder.Entity<Product>(product =>
        {
            product.ToTable("invoicing_product");
            product.HasKey(static p => p.Id);
            product.Property(static p => p.Id).ValueGeneratedNever();
            product.Property(static p => p.Name).HasMaxLength(255).IsRequired();
            product.Property(static p => p.Sku).HasMaxLength(100);
            product.Property(static p => p.Status).HasMaxLength(20).IsRequired();
            product.Property(static p => p.LegacyId).HasMaxLength(100);
            product.Ignore(static p => p.IsActive);
            product.HasAlternateKey(static p => new { p.TenantId, p.Id });
            product.HasOne<Unit>().WithMany().HasForeignKey(static p => new { p.TenantId, p.UnitId }).HasPrincipalKey(static u => new { u.TenantId, u.Id }).OnDelete(DeleteBehavior.NoAction);
            product.HasIndex(static p => new { p.TenantId, p.Sku }).IsUnique();
            product.HasIndex(static p => new { p.TenantId, p.Name });
            product.HasIndex(static p => new { p.TenantId, p.LegacyId }).IsUnique();
        });

        modelBuilder.Entity<CustomerGroup>(group =>
        {
            group.ToTable("invoicing_customer_group");
            group.HasKey(static g => g.Id);
            group.Property(static g => g.Id).ValueGeneratedNever();
            group.Property(static g => g.Name).HasMaxLength(255).IsRequired();
            group.Property(static g => g.Status).HasMaxLength(20).IsRequired();
            group.Property(static g => g.LegacyId).HasMaxLength(100);
            group.Ignore(static g => g.IsActive);
            group.HasAlternateKey(static g => new { g.TenantId, g.Id });
            group.HasIndex(static g => new { g.TenantId, g.Name }).IsUnique();
            group.HasIndex(static g => new { g.TenantId, g.LegacyId }).IsUnique();
        });

        modelBuilder.Entity<CustomerSetting>(settings =>
        {
            settings.ToTable("invoicing_customer_settings");
            settings.HasKey(static s => s.Id);
            settings.Property(static s => s.Id).ValueGeneratedNever();
            settings.Property(static s => s.InvoicingEmail).HasMaxLength(320);
            settings.HasOne<CustomerGroup>().WithMany().HasForeignKey(static s => new { s.TenantId, s.CustomerGroupId }).HasPrincipalKey(static g => new { g.TenantId, g.Id }).OnDelete(DeleteBehavior.NoAction);
            settings.HasIndex(static s => new { s.TenantId, s.CustomerCompanyId }).IsUnique();
        });

        modelBuilder.Entity<PriceList>(list =>
        {
            list.ToTable("invoicing_price_list");
            list.HasKey(static l => l.Id);
            list.Property(static l => l.Id).ValueGeneratedNever();
            list.Property(static l => l.Name).HasMaxLength(255).IsRequired();
            list.Property(static l => l.Status).HasMaxLength(20).IsRequired();
            list.Property(static l => l.LegacyId).HasMaxLength(100);
            list.Ignore(static l => l.IsActive);
            list.HasAlternateKey(static l => new { l.TenantId, l.Id });
            list.HasOne<CustomerGroup>().WithMany().HasForeignKey(static l => new { l.TenantId, l.CustomerGroupId }).HasPrincipalKey(static g => new { g.TenantId, g.Id }).OnDelete(DeleteBehavior.NoAction);
            list.HasIndex(static l => new { l.TenantId, l.CustomerGroupId });
            list.HasIndex(static l => new { l.TenantId, l.LegacyId }).IsUnique();
            list.ToTable(static t => t.HasCheckConstraint("ck_invoicing_price_list_period", "\"ValidTo\" IS NULL OR \"ValidFrom\" IS NULL OR \"ValidTo\" >= \"ValidFrom\""));
        });

        modelBuilder.Entity<ProductPrice>(price =>
        {
            price.ToTable("invoicing_product_price");
            price.HasKey(static p => p.Id);
            price.Property(static p => p.Id).ValueGeneratedNever();
            price.Property(static p => p.Currency).HasMaxLength(3);
            price.Property(static p => p.CurrencyKey).HasMaxLength(3).IsRequired();
            price.Property(static p => p.UnitPrice).HasPrecision(14, 2);
            price.Property(static p => p.LegacyId).HasMaxLength(100);
            price.HasOne<PriceList>().WithMany().HasForeignKey(static p => new { p.TenantId, p.PriceListId }).HasPrincipalKey(static l => new { l.TenantId, l.Id }).OnDelete(DeleteBehavior.NoAction);
            price.HasOne<Product>().WithMany().HasForeignKey(static p => new { p.TenantId, p.ProductId }).HasPrincipalKey(static p => new { p.TenantId, p.Id }).OnDelete(DeleteBehavior.NoAction);
            price.HasIndex(static p => new { p.TenantId, p.PriceListId, p.ProductId, p.CurrencyKey }).IsUnique();
            price.HasIndex(static p => new { p.TenantId, p.ProductId });
            price.HasIndex(static p => new { p.TenantId, p.LegacyId }).IsUnique();
            price.ToTable(static t => t.HasCheckConstraint("ck_invoicing_product_price_not_negative", "\"UnitPrice\" >= 0"));
        });

        modelBuilder.Entity<Invoice>(invoice =>
        {
            invoice.ToTable("invoicing_invoice");
            invoice.HasKey(static i => i.Id);
            invoice.Property(static i => i.Id).ValueGeneratedNever();
            invoice.Property(static i => i.DocumentType).HasMaxLength(20).IsRequired();
            invoice.Property(static i => i.Currency).HasMaxLength(3).IsRequired();
            invoice.Property(static i => i.PrintLanguage).HasMaxLength(10);
            invoice.Property(static i => i.Note).HasMaxLength(2000);
            invoice.Property(static i => i.ConversionRate).HasPrecision(18, 6);
            invoice.Property(static i => i.Status).HasMaxLength(20).IsRequired();
            invoice.Property(static i => i.DocumentNumber).HasMaxLength(255);
            invoice.Property(static i => i.TotalLines).HasPrecision(14, 2);
            invoice.Property(static i => i.GrandTotal).HasPrecision(14, 2);
            invoice.Property(static i => i.TotalLinesAccounting).HasPrecision(14, 2);
            invoice.Property(static i => i.GrandTotalAccounting).HasPrecision(14, 2);
            invoice.Property(static i => i.SnapshotSource).HasMaxLength(20);
            invoice.Property(static i => i.LegacyId).HasMaxLength(100);
            invoice.Ignore(static i => i.IsDraft);
            invoice.Ignore(static i => i.NumberSequenceKey);
            invoice.HasAlternateKey(static i => new { i.TenantId, i.Id });
            invoice.HasOne<Seller>().WithMany().HasForeignKey(static i => new { i.TenantId, i.SellerId }).HasPrincipalKey(static s => new { s.TenantId, s.Id }).OnDelete(DeleteBehavior.NoAction);

            // The bank account must belong to the seller of the invoice: the key of the account includes the seller. A null account skips the check.
            invoice.HasOne<SellerBankAccount>().WithMany().HasForeignKey(static i => new { i.TenantId, i.SellerId, i.BankAccountId }).HasPrincipalKey(static a => new { a.TenantId, a.SellerId, a.Id }).OnDelete(DeleteBehavior.NoAction);
            invoice.HasMany(static i => i.Lines).WithOne().HasForeignKey(static l => new { l.TenantId, l.InvoiceId }).HasPrincipalKey(static i => new { i.TenantId, i.Id }).OnDelete(DeleteBehavior.Cascade);
            invoice.HasMany(static i => i.VatRows).WithOne().HasForeignKey(static r => new { r.TenantId, r.InvoiceId }).HasPrincipalKey(static i => new { i.TenantId, i.Id }).OnDelete(DeleteBehavior.Cascade);
            invoice.HasIndex(static i => new { i.TenantId, i.SellerId, i.DocumentNumber }).IsUnique();
            invoice.HasIndex(static i => new { i.TenantId, i.SellerId, i.IssueDate });
            invoice.HasIndex(static i => new { i.TenantId, i.CustomerCompanyId });
            invoice.HasIndex(static i => new { i.TenantId, i.TaxPointDate });
            invoice.HasIndex(static i => new { i.TenantId, i.CreatedAt });
            invoice.HasIndex(static i => new { i.TenantId, i.LegacyId }).IsUnique();
            invoice.ToTable(static t =>
            {
                t.HasCheckConstraint("ck_invoicing_invoice_rate", "\"ConversionRate\" > 0");
                t.HasCheckConstraint(
                    "ck_invoicing_invoice_status",
                    "(\"Status\" = 'draft' AND \"DocumentNumber\" IS NULL AND \"ConfirmedAt\" IS NULL AND \"GrandTotal\" IS NULL AND \"Snapshot\" IS NULL) OR "
                    + "(\"Status\" = 'confirmed' AND \"DocumentNumber\" IS NOT NULL AND \"ConfirmedAt\" IS NOT NULL AND \"TotalLines\" IS NOT NULL AND \"GrandTotal\" IS NOT NULL AND \"TotalLinesAccounting\" IS NOT NULL AND \"GrandTotalAccounting\" IS NOT NULL AND \"Snapshot\" IS NOT NULL)");
            });
        });

        modelBuilder.Entity<InvoiceLine>(line =>
        {
            line.ToTable("invoicing_invoice_line");
            line.HasKey(static l => l.Id);
            line.Property(static l => l.Id).ValueGeneratedNever();
            line.Property(static l => l.Narration).HasMaxLength(1000).IsRequired();
            line.Property(static l => l.Quantity).HasPrecision(14, 4);
            line.Property(static l => l.UnitPrice).HasPrecision(14, 2);
            line.Property(static l => l.TaxRatePercent).HasPrecision(5, 2);
            line.Property(static l => l.LineTotal).HasPrecision(14, 2);
            line.HasOne<Product>().WithMany().HasForeignKey(static l => new { l.TenantId, l.ProductId }).HasPrincipalKey(static p => new { p.TenantId, p.Id }).OnDelete(DeleteBehavior.NoAction);
            line.HasOne<TaxRate>().WithMany().HasForeignKey(static l => new { l.TenantId, l.TaxRateId }).HasPrincipalKey(static r => new { r.TenantId, r.Id }).OnDelete(DeleteBehavior.NoAction);
            line.HasIndex(static l => new { l.TenantId, l.InvoiceId, l.Position }).IsUnique();
        });

        modelBuilder.Entity<InvoiceVatRow>(row =>
        {
            row.ToTable("invoicing_invoice_vat_row");
            row.HasKey(static r => r.Id);
            row.Property(static r => r.Id).ValueGeneratedNever();
            row.Property(static r => r.RatePercent).HasPrecision(5, 2);
            row.Property(static r => r.Base).HasPrecision(14, 2);
            row.Property(static r => r.Vat).HasPrecision(14, 2);
            row.Property(static r => r.Total).HasPrecision(14, 2);
            row.Property(static r => r.BaseAccounting).HasPrecision(14, 2);
            row.Property(static r => r.VatAccounting).HasPrecision(14, 2);
            row.Property(static r => r.TotalAccounting).HasPrecision(14, 2);
            row.HasIndex(static r => new { r.TenantId, r.InvoiceId, r.RatePercent }).IsUnique();
        });
    }
}

/// <summary>Reads and adds invoices through the application's context: the tenant filter of the data layer decides what exists.</summary>
public sealed class EfInvoiceStore : IInvoiceStore
{
    private readonly EolentDbContext _context;

    /// <summary>Creates the store; it lives as long as the request.</summary>
    public EfInvoiceStore(EolentDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    private IQueryable<Invoice> Full => _context.Set<Invoice>().Include(static i => i.Lines).Include(static i => i.VatRows);

    /// <inheritdoc />
    public Task<Invoice?> GetAsync(Guid id, CancellationToken cancellationToken) => Full.SingleOrDefaultAsync(i => i.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Invoice>> GetConfirmedAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var wanted = ids.ToList();
        return await _context.Set<Invoice>().Include(static i => i.VatRows).AsNoTracking().Where(i => i.Status == InvoiceStatuses.Confirmed && wanted.Contains(i.Id)).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Invoice>> SearchConfirmedAsync(string documentNumber, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(documentNumber);
        return await _context.Set<Invoice>().Include(static i => i.VatRows).AsNoTracking()
            .Where(i => i.Status == InvoiceStatuses.Confirmed && i.DocumentNumber!.Contains(documentNumber))
            .OrderBy(static i => i.DocumentNumber).ThenBy(static i => i.Id).Take(limit).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Invoice>> ListConfirmedByTaxPointAsync(DateOnly firstDay, DateOnly lastDay, int limit, Guid? after, CancellationToken cancellationToken)
    {
        var query = _context.Set<Invoice>().Include(static i => i.VatRows).AsNoTracking().Where(i => i.Status == InvoiceStatuses.Confirmed && i.TaxPointDate >= firstDay && i.TaxPointDate <= lastDay);
        if (after is { } last)
        {
            var anchor = await _context.Set<Invoice>().AsNoTracking().Where(i => i.Id == last).Select(static i => new { i.TaxPointDate, i.Id }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (anchor is not null)
            {
                var (day, id) = (anchor.TaxPointDate, anchor.Id);
                query = query.Where(i => i.TaxPointDate > day || (i.TaxPointDate == day && i.Id.CompareTo(id) > 0));
            }
        }

        return await query.OrderBy(static i => i.TaxPointDate).ThenBy(static i => i.Id).Take(limit).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    private IQueryable<Invoice> Filtered(InvoiceFilter filter)
    {
        var query = _context.Set<Invoice>().AsNoTracking();
        if (filter.SellerId is { } seller)
        {
            query = query.Where(i => i.SellerId == seller);
        }

        if (filter.CustomerCompanyId is { } customer)
        {
            query = query.Where(i => i.CustomerCompanyId == customer);
        }

        if (filter.Status is { } status)
        {
            query = query.Where(i => i.Status == status);
        }

        if (filter.IssuedFrom is { } from)
        {
            query = query.Where(i => i.IssueDate >= from);
        }

        if (filter.IssuedTo is { } to)
        {
            query = query.Where(i => i.IssueDate <= to);
        }

        if (filter.DocumentNumber is { } number)
        {
            query = query.Where(i => i.DocumentNumber != null && i.DocumentNumber.Contains(number));
        }

        return query;
    }

    /// <inheritdoc />
    public async Task<InvoicePage> ListAsync(int limit, InvoicePosition? after, InvoiceFilter filter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var items = Filtered(filter);
        if (after is not null)
        {
            var (at, id) = (after.CreatedAt, after.Id);
            items = items.Where(i => i.CreatedAt < at || (i.CreatedAt == at && i.Id.CompareTo(id) < 0));
        }

        var rows = await items.OrderByDescending(static i => i.CreatedAt).ThenByDescending(static i => i.Id).Take(limit + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new InvoicePage(rows.Take(limit).ToList(), rows.Count > limit);
    }

    /// <inheritdoc />
    public Task<int> CountAsync(InvoiceFilter filter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return Filtered(filter).CountAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Guid?> FindByLegacyIdAsync(string legacyId, CancellationToken cancellationToken)
        => await _context.Set<Invoice>().AsNoTracking().Where(i => i.LegacyId == legacyId).Select(static i => (Guid?)i.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public Task<bool> DocumentNumberExistsAsync(Guid sellerId, string documentNumber, CancellationToken cancellationToken)
        => _context.Set<Invoice>().AnyAsync(i => i.SellerId == sellerId && i.DocumentNumber == documentNumber, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Invoice>> ListLegacyAsync(int limit, Guid? after, CancellationToken cancellationToken)
    {
        var query = Full.AsNoTracking().Where(i => i.LegacyNumber);
        if (after is { } last)
        {
            query = query.Where(i => i.Id.CompareTo(last) > 0);
        }

        return await query.OrderBy(static i => i.Id).Take(limit).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Add(Invoice invoice)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        _context.Set<Invoice>().Add(invoice);
    }

    /// <inheritdoc />
    public void Discard(Invoice invoice)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        foreach (var entry in _context.ChangeTracker.Entries().Where(e => e.State == EntityState.Added && (e.Entity == invoice || e.Entity is InvoiceLine { } l && l.InvoiceId == invoice.Id || e.Entity is InvoiceVatRow { } r && r.InvoiceId == invoice.Id)).ToList())
        {
            entry.State = EntityState.Detached;
        }
    }

    /// <inheritdoc />
    public void AddLine(InvoiceLine line)
    {
        ArgumentNullException.ThrowIfNull(line);
        _context.Set<InvoiceLine>().Add(line);
    }

    /// <inheritdoc />
    public void RemoveLine(InvoiceLine line)
    {
        ArgumentNullException.ThrowIfNull(line);
        _context.Set<InvoiceLine>().Remove(line);
    }

    /// <inheritdoc />
    public void AddVatRow(InvoiceVatRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        _context.Set<InvoiceVatRow>().Add(row);
    }

    /// <inheritdoc />
    public void RemoveVatRow(InvoiceVatRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        _context.Set<InvoiceVatRow>().Remove(row);
    }

    /// <inheritdoc />
    public void Remove(Invoice invoice)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        _context.Set<Invoice>().Remove(invoice);
    }
}

/// <summary>Reads and adds sellers through the application's context.</summary>
public sealed class EfSellerStore : ISellerStore
{
    private readonly EolentDbContext _context;

    /// <summary>Creates the store; it lives as long as the request.</summary>
    public EfSellerStore(EolentDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    private IQueryable<Seller> Full => _context.Set<Seller>().Include(static s => s.BankAccounts).Include(static s => s.Series);

    /// <inheritdoc />
    public Task<Seller?> GetAsync(Guid id, CancellationToken cancellationToken) => Full.SingleOrDefaultAsync(s => s.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<Guid?> FindByCompanyAsync(Guid companyId, CancellationToken cancellationToken)
        => await _context.Set<Seller>().AsNoTracking().Where(s => s.CompanyId == companyId).Select(static s => (Guid?)s.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Seller>> ListAsync(bool includeDeactivated, CancellationToken cancellationToken)
        => await Full.AsNoTracking().Where(s => includeDeactivated || s.Status == MasterStatuses.Active).OrderBy(static s => s.CreatedAt).ThenBy(static s => s.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public void Add(Seller seller)
    {
        ArgumentNullException.ThrowIfNull(seller);
        _context.Set<Seller>().Add(seller);
    }

    /// <inheritdoc />
    public void AddBankAccount(SellerBankAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);
        _context.Set<SellerBankAccount>().Add(account);
    }

    /// <inheritdoc />
    public void RemoveBankAccount(SellerBankAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);
        _context.Set<SellerBankAccount>().Remove(account);
    }

    /// <inheritdoc />
    public void AddSeries(NumberSeries series)
    {
        ArgumentNullException.ThrowIfNull(series);
        _context.Set<NumberSeries>().Add(series);
    }
}

/// <summary>Reads and adds tax rates through the application's context.</summary>
public sealed class EfTaxRateStore : ITaxRateStore
{
    private readonly EolentDbContext _context;

    /// <summary>Creates the store; it lives as long as the request.</summary>
    public EfTaxRateStore(EolentDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    /// <inheritdoc />
    public Task<TaxRate?> GetAsync(Guid id, CancellationToken cancellationToken) => _context.Set<TaxRate>().SingleOrDefaultAsync(r => r.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<TaxRate>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var wanted = ids.ToList();
        return await _context.Set<TaxRate>().AsNoTracking().Where(r => wanted.Contains(r.Id)).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<Guid?> FindByNameAsync(string name, CancellationToken cancellationToken)
        => await _context.Set<TaxRate>().AsNoTracking().Where(r => r.Name == name).Select(static r => (Guid?)r.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<TaxRate>> ListAsync(bool includeDeactivated, CancellationToken cancellationToken)
        => await _context.Set<TaxRate>().AsNoTracking().Where(r => includeDeactivated || r.Status == MasterStatuses.Active).OrderBy(static r => r.RatePercent).ThenBy(static r => r.Name).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public void Add(TaxRate taxRate)
    {
        ArgumentNullException.ThrowIfNull(taxRate);
        _context.Set<TaxRate>().Add(taxRate);
    }
}

/// <summary>Reads and adds the catalog through the application's context.</summary>
public sealed class EfCatalogStore : ICatalogStore
{
    private readonly EolentDbContext _context;

    /// <summary>Creates the store; it lives as long as the request.</summary>
    public EfCatalogStore(EolentDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    /// <inheritdoc />
    public Task<Unit?> GetUnitAsync(Guid id, CancellationToken cancellationToken) => _context.Set<Unit>().SingleOrDefaultAsync(u => u.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Unit>> ListUnitsAsync(bool includeDeactivated, CancellationToken cancellationToken)
        => await _context.Set<Unit>().AsNoTracking().Where(u => includeDeactivated || u.Status == MasterStatuses.Active).OrderBy(static u => u.Name).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<Guid?> FindUnitByNameAsync(string name, CancellationToken cancellationToken)
        => await _context.Set<Unit>().AsNoTracking().Where(u => u.Name == name).Select(static u => (Guid?)u.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public Task<int> CountActiveProductsOfUnitAsync(Guid unitId, CancellationToken cancellationToken)
        => _context.Set<Product>().CountAsync(p => p.UnitId == unitId && p.Status == MasterStatuses.Active, cancellationToken);

    /// <inheritdoc />
    public Task<Product?> GetProductAsync(Guid id, CancellationToken cancellationToken) => _context.Set<Product>().SingleOrDefaultAsync(p => p.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Product>> ListProductsAsync(bool includeDeactivated, string? text, int limit, CancellationToken cancellationToken)
    {
        var query = _context.Set<Product>().AsNoTracking().Where(p => includeDeactivated || p.Status == MasterStatuses.Active);
        if (!string.IsNullOrWhiteSpace(text))
        {
            var needle = text.Trim().ToLowerInvariant();
#pragma warning disable CA1304, CA1311, CA1862 // ToLower() is what EF translates to the database's lower(); the comparison overloads do not translate.
            query = query.Where(p => p.Name.ToLower().Contains(needle) || (p.Sku != null && p.Sku.ToLower().Contains(needle)));
#pragma warning restore CA1304, CA1311, CA1862
        }

        return await query.OrderBy(static p => p.Name).ThenBy(static p => p.Id).Take(limit).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<Guid?> FindProductBySkuAsync(string sku, CancellationToken cancellationToken)
        => await _context.Set<Product>().AsNoTracking().Where(p => p.Sku == sku).Select(static p => (Guid?)p.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public Task<CustomerGroup?> GetGroupAsync(Guid id, CancellationToken cancellationToken) => _context.Set<CustomerGroup>().SingleOrDefaultAsync(g => g.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<CustomerGroup>> ListGroupsAsync(bool includeDeactivated, CancellationToken cancellationToken)
        => await _context.Set<CustomerGroup>().AsNoTracking().Where(g => includeDeactivated || g.Status == MasterStatuses.Active).OrderBy(static g => g.Name).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<Guid?> FindGroupByNameAsync(string name, CancellationToken cancellationToken)
        => await _context.Set<CustomerGroup>().AsNoTracking().Where(g => g.Name == name).Select(static g => (Guid?)g.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<bool> GroupIsUsedAsync(Guid groupId, CancellationToken cancellationToken)
        => await _context.Set<CustomerSetting>().AnyAsync(s => s.CustomerGroupId == groupId, cancellationToken).ConfigureAwait(false)
            || await _context.Set<PriceList>().AnyAsync(l => l.CustomerGroupId == groupId, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public Task<CustomerSetting?> GetSettingsAsync(Guid customerCompanyId, CancellationToken cancellationToken)
        => _context.Set<CustomerSetting>().SingleOrDefaultAsync(s => s.CustomerCompanyId == customerCompanyId, cancellationToken);

    /// <inheritdoc />
    public Task<PriceList?> GetPriceListAsync(Guid id, CancellationToken cancellationToken) => _context.Set<PriceList>().SingleOrDefaultAsync(l => l.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<PriceList>> ListPriceListsAsync(bool includeDeactivated, CancellationToken cancellationToken)
        => await _context.Set<PriceList>().AsNoTracking().Where(l => includeDeactivated || l.Status == MasterStatuses.Active).OrderBy(static l => l.Name).ThenBy(static l => l.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public Task<bool> PriceListHasPricesAsync(Guid priceListId, CancellationToken cancellationToken) => _context.Set<ProductPrice>().AnyAsync(p => p.PriceListId == priceListId, cancellationToken);

    /// <inheritdoc />
    public Task<ProductPrice?> GetPriceAsync(Guid id, CancellationToken cancellationToken) => _context.Set<ProductPrice>().SingleOrDefaultAsync(p => p.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<ProductPrice>> ListPricesAsync(Guid priceListId, CancellationToken cancellationToken)
        => await _context.Set<ProductPrice>().AsNoTracking().Where(p => p.PriceListId == priceListId).OrderBy(static p => p.ProductId).ThenBy(static p => p.CurrencyKey).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<Guid?> FindPriceAsync(Guid priceListId, Guid productId, string currencyKey, CancellationToken cancellationToken)
        => await _context.Set<ProductPrice>().AsNoTracking().Where(p => p.PriceListId == priceListId && p.ProductId == productId && p.CurrencyKey == currencyKey).Select(static p => (Guid?)p.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<(ProductPrice Price, PriceList List)>> ListPricesOfProductAsync(Guid productId, CancellationToken cancellationToken)
    {
        var rows = await (from price in _context.Set<ProductPrice>().AsNoTracking()
                          join list in _context.Set<PriceList>().AsNoTracking() on price.PriceListId equals list.Id
                          where price.ProductId == productId
                          select new { price, list }).ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. rows.Select(static r => (r.price, r.list))];
    }

    /// <inheritdoc />
    public void Add(Unit unit) => _context.Set<Unit>().Add(unit);

    /// <inheritdoc />
    public void Add(Product product) => _context.Set<Product>().Add(product);

    /// <inheritdoc />
    public void Add(CustomerGroup group) => _context.Set<CustomerGroup>().Add(group);

    /// <inheritdoc />
    public void Add(CustomerSetting settings) => _context.Set<CustomerSetting>().Add(settings);

    /// <inheritdoc />
    public void Add(PriceList list) => _context.Set<PriceList>().Add(list);

    /// <inheritdoc />
    public void Add(ProductPrice price) => _context.Set<ProductPrice>().Add(price);

    /// <inheritdoc />
    public void Remove(PriceList list) => _context.Set<PriceList>().Remove(list);

    /// <inheritdoc />
    public void Remove(ProductPrice price) => _context.Set<ProductPrice>().Remove(price);
}

/// <summary>Reads and writes the print links: a link is found by the hash of its secret without a tenant, and consumed by one conditional statement.</summary>
public sealed class EfPrintLinkStore : IPrintLinkStore
{
    private static readonly object InMemoryLock = new();
    private readonly EolentDbContext _context;

    /// <summary>Creates the store; it lives as long as the request.</summary>
    public EfPrintLinkStore(EolentDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    private bool InMemory => _context.Database.ProviderName?.Contains("InMemory", StringComparison.Ordinal) == true;

    /// <inheritdoc />
    public void Add(PrintLink link)
    {
        ArgumentNullException.ThrowIfNull(link);
        _context.Set<PrintLink>().Add(link);
    }

    /// <inheritdoc />
    public async Task<PrintLink?> FindByHashAsync(byte[] tokenHash, CancellationToken cancellationToken)
        => await _context.Set<PrintLink>().AsNoTracking().FirstOrDefaultAsync(l => l.TokenHash == tokenHash, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<bool> TryConsumeAsync(Guid id, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (InMemory)
        {
            // The in-memory provider (tests) has no conditional update: the check and the set are one step under a lock.
            lock (InMemoryLock)
            {
                var link = _context.Set<PrintLink>().FirstOrDefault(l => l.Id == id);
                if (link is null || link.UsedAt is not null || link.ExpiresAt <= now)
                {
                    return false;
                }

                link.UsedAt = now;
                _context.SaveChanges();
                return true;
            }
        }

        // One statement: it sets UsedAt only where the link is unused and valid, and says how many rows it changed, so of two requests at once exactly one gets 1.
        var changed = await _context.Set<PrintLink>().Where(l => l.Id == id && l.UsedAt == null && l.ExpiresAt > now)
            .ExecuteUpdateAsync(set => set.SetProperty(static l => l.UsedAt, now), cancellationToken).ConfigureAwait(false);
        return changed == 1;
    }

    /// <inheritdoc />
    public async Task PurgeAsync(DateTimeOffset before, CancellationToken cancellationToken)
    {
        if (!InMemory)
        {
            await _context.Set<PrintLink>().Where(l => l.ExpiresAt < before).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
