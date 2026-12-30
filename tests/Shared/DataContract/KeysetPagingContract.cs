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

    private sealed class Row
    {
        public required Invoice Root { get; init; }
    }

    /// <summary>The list of an imported entity: ordered by its own key, a text or an identifier, compared through the class that holds the rows of one record.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_list_ordered_by_a_text_or_an_identifier_alone_is_paged_by_the_database(bool text)
    {
        var database = Guid.NewGuid().ToString();
        using var _ = AmbientTenantContext.Use(Tenant);
        await using (var db = Context(database))
        {
            db.Invoices.AddRange("10,9,a,B,c-1,c 1".Split(',').Select(static n => new Invoice { Id = Guid.NewGuid(), Number = n }));
            await db.SaveChangesAsync();
        }

        await using var read = Context(database);
        var source = read.Invoices.AsNoTracking().Select(static i => new Row { Root = i });
        var ordered = text ? source.OrderBy(static x => x.Root.Number) : source.OrderBy(static x => x.Root.Id);
        var expected = await ordered.Select(static x => x.Root.Id).ToListAsync();

        var seen = new List<Row>();
        while (true)
        {
            var rows = source;
            if (seen is [.., { Root: var last }])
            {
#pragma warning disable CA1309 // The database compares, by the collation that also orders the rows.
                rows = text ? rows.Where(x => string.Compare(x.Root.Number, last.Number) > 0) : rows.Where(x => x.Root.Id.CompareTo(last.Id) > 0);
#pragma warning restore CA1309
            }

            var page = await (text ? rows.OrderBy(static x => x.Root.Number) : rows.OrderBy(static x => x.Root.Id)).Take(4).ToListAsync();
            if (page.Count == 0)
            {
                break;
            }

            seen.AddRange(page);
        }

        Assert.Equal(6, expected.Count);
        Assert.Equal(expected, seen.Select(static x => x.Root.Id));
    }
}
