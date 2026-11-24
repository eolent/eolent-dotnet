using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Eolent.Billing.Domain;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Kernel.Data.Contract;

/// <summary>
/// Keyset paging as the module template writes it (a sort column, then the id compared with <c>Guid.CompareTo</c>), run on a real database: the predicate must translate, and it must agree with the
/// <c>ORDER BY</c> of the same database, which orders uuids by its own rules (SQL Server does not order them like PostgreSQL does). Pages that follow each other must give every row exactly once, in the order of the database.
/// </summary>
public abstract class KeysetPagingContract
{
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");

    /// <summary>Configures the provider for the database called <paramref name="database"/>.</summary>
    protected abstract void UseProvider(DbContextOptionsBuilder builder, string database);

    private BillingContext Context(string database)
    {
        var builder = new DbContextOptionsBuilder<BillingContext>();
        UseProvider(builder, database);
        return new BillingContext(builder.Options, new AmbientTenantContext());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pages_follow_each_other_without_a_gap_or_a_repeat_in_the_order_of_the_database(bool descending)
    {
        var database = Guid.NewGuid().ToString();
        using var _ = AmbientTenantContext.Use(Tenant);
        await using (var db = Context(database))
        {
            // Several rows share a sort value, so the id has to break the ties; ids are random enough to differ in byte order from their creation order.
            foreach (var number in new[] { "A", "A", "A", "B", "B", "C", "C", "C", "C" })
            {
                db.Invoices.Add(new Invoice { Id = Guid.NewGuid(), Number = number });
            }

            await db.SaveChangesAsync();
        }

        await using var read = Context(database);
        var expected = descending
            ? await read.Invoices.AsNoTracking().OrderByDescending(static i => i.Number).ThenByDescending(static i => i.Id).Select(static i => i.Id).ToListAsync()
            : await read.Invoices.AsNoTracking().OrderBy(static i => i.Number).ThenBy(static i => i.Id).Select(static i => i.Id).ToListAsync();

        var seen = new List<Guid>();
        (string Number, Guid Id)? position = null;
        while (true)
        {
            IQueryable<Invoice> invoices = read.Invoices.AsNoTracking();
            if (position is { } after)
            {
                var (number, id) = after;
                invoices = descending
                    ? invoices.Where(i => i.Number.CompareTo(number) < 0 || (i.Number == number && i.Id.CompareTo(id) < 0))
                    : invoices.Where(i => i.Number.CompareTo(number) > 0 || (i.Number == number && i.Id.CompareTo(id) > 0));
            }

            var page = await (descending
                ? invoices.OrderByDescending(static i => i.Number).ThenByDescending(static i => i.Id)
                : invoices.OrderBy(static i => i.Number).ThenBy(static i => i.Id)).Take(4).ToListAsync();
            if (page.Count == 0)
            {
                break;
            }

            seen.AddRange(page.Select(static i => i.Id));
            position = (page[^1].Number, page[^1].Id);
        }

        Assert.Equal(9, seen.Distinct().Count());
        Assert.Equal(expected, seen);
    }
}
