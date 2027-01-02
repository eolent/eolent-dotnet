using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Eolent.Billing.Domain;
using Eolent.Kernel.Persistence;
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

    [Theory]
    [InlineData("title", false)]
    [InlineData("title", true)]
    [InlineData("amount", false)]
    [InlineData("amount", true)]
    [InlineData("day", false)]
    [InlineData("day", true)]
    [InlineData("at", false)]
    [InlineData("at", true)]
    [InlineData("rank", false)]
    [InlineData("rank", true)]
    [InlineData("note", false)]
    [InlineData("note", true)]
    public async Task The_list_order_of_the_kernel_pages_in_any_of_its_properties(string property, bool ascending)
    {
        var database = Guid.NewGuid().ToString();
        using var _ = AmbientTenantContext.Use(Tenant);
        await Seed(database);

        var order = new ListOrder<Listed>(static x => x.Id)
            .By("title", static x => x.Title)
            .By("amount", static x => x.Amount)
            .By("day", static x => x.Day)
            .By("at", static x => x.At)
            .ByOptional("rank", static x => x.Rank)
            .ByOptional("note", static x => x.Note);
        await using var read = Context(database);
        var expected = await order.Apply(read.Listed.AsNoTracking(), property, ascending).Select(static x => x.Id).ToListAsync();

        var seen = new List<Guid>();
        (string Key, Guid Id)? position = null;
        while (seen.Count <= expected.Count)
        {
            var page = await order.Apply(read.Listed.AsNoTracking(), property, ascending, position?.Key, position?.Id ?? default).Take(4).ToListAsync();
            if (page.Count == 0)
            {
                break;
            }

            seen.AddRange(page.Select(static x => x.Id));
            position = (order.KeyOf(page[^1], property), order.IdOf(page[^1]));
        }

        Assert.Equal(9, expected.Distinct().Count());
        Assert.Equal(expected, seen);

        // The rows without a value come last, whichever the direction.
        if (property is "rank" or "note")
        {
            var rows = await read.Listed.AsNoTracking().ToDictionaryAsync(static x => x.Id);
            var empty = seen.Select(id => property == "rank" ? rows[id].Rank is null : rows[id].Note is null).ToList();
            Assert.Equal(empty.Order(), empty);
        }
    }

    [Fact]
    public async Task A_value_filter_of_the_kernel_is_run_by_the_database()
    {
        var database = Guid.NewGuid().ToString();
        using var _ = AmbientTenantContext.Use(Tenant);
        await Seed(database);
        await using var read = Context(database);
        var rows = read.Listed.AsNoTracking();

        Assert.Equal(9, await rows.WhereValue(static x => x.Amount, (ValueFilter<decimal>?)null).CountAsync());
        Assert.Equal(5, await rows.WhereValue(static x => x.Amount, new ValueFilter<decimal>([1.5m, 2.5m])).CountAsync());
        Assert.Equal(7, await rows.WhereValue(static x => x.Amount, new ValueFilter<decimal>(Gt: 1.5m)).CountAsync());
        Assert.Equal(3, await rows.WhereValue(static x => x.Day, new ValueFilter<DateOnly>(Gte: new DateOnly(2026, 1, 2), Lt: new DateOnly(2026, 1, 3))).CountAsync());
        Assert.Equal(6, await rows.WhereValue(static x => x.At, new ValueFilter<DateTimeOffset>(Lte: Start.AddMinutes(5))).CountAsync());

        // A row without a value passes no filter.
        Assert.Equal(1, await rows.WhereValue(static x => x.Rank, new ValueFilter<int>([1])).CountAsync());
        Assert.Equal(1, await rows.WhereValue(static x => x.Rank, new ValueFilter<int>(Lt: 2)).CountAsync());
    }

    private static readonly DateTimeOffset Start = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    // Nine rows with values that repeat, so the id has to break ties; texts that differ in case and hold a space.
    private async Task Seed(string database)
    {
        await using var db = Context(database);
        var titles = new[] { "alpha", "Alpha 2", "beta", "beta", "gamma ray", "delta", "delta", "epsilon", "zeta" };
        for (var i = 0; i < titles.Length; i++)
        {
            db.Listed.Add(new Listed
            {
                Title = titles[i],
                Amount = i < 2 ? 1.5m : i < 5 ? 2.5m : 10.25m,
                Day = new DateOnly(2026, 1, 1 + (i / 3)),
                At = Start.AddMinutes(i < 6 ? i : 30),
                Rank = i == 0 ? 1 : i == 1 ? 2 : null,
                // An empty text is a value; a page boundary falls among equal texts and between the values and the rows without one.
                Note = i < 2 ? string.Empty : i < 5 ? "same" : null,
            });
        }

        await db.SaveChangesAsync();
    }
}
