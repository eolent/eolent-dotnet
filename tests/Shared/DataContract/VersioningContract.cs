using System;
using System.Threading.Tasks;
using Eolent.Billing.Domain;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Kernel.Data.Contract;

/// <summary>
/// The optimistic concurrency contract of the data layer (spec/api-conventions.md section 7): an entity that implements <c>IVersioned</c> gets a new version on every change, and a change made against
/// a copy that is no longer current fails instead of overwriting. One derived class per provider runs it.
/// </summary>
public abstract class VersioningContract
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

    [Fact]
    public async Task A_new_row_gets_a_version_and_every_change_gives_it_a_new_one()
    {
        var database = Guid.NewGuid().ToString();
        using var _ = AmbientTenantContext.Use(Tenant);
        await using var db = Context(database);
        var invoice = new Invoice { Number = "A-1" };
        db.Invoices.Add(invoice);
        await db.SaveChangesAsync();
        var first = invoice.Version;
        Assert.False(string.IsNullOrEmpty(first));
        Assert.DoesNotContain('"', first);

        invoice.Number = "A-2";
        await db.SaveChangesAsync();
        var second = invoice.Version;
        Assert.NotEqual(first, second);

        // Saving with nothing changed is not a change: the version stays.
        await db.SaveChangesAsync();
        Assert.Equal(second, invoice.Version);

        await using var fresh = Context(database);
        Assert.Equal(second, (await fresh.Invoices.SingleAsync()).Version);
    }

    [Fact]
    public async Task A_change_against_a_stale_copy_fails_and_the_newer_change_survives()
    {
        var database = Guid.NewGuid().ToString();
        using var _ = AmbientTenantContext.Use(Tenant);
        Guid id;
        await using (var setup = Context(database))
        {
            var invoice = new Invoice { Number = "start" };
            setup.Invoices.Add(invoice);
            await setup.SaveChangesAsync();
            id = invoice.Id;
        }

        await using var one = Context(database);
        await using var two = Context(database);
        var copyOne = await one.Invoices.SingleAsync(i => i.Id == id);
        var copyTwo = await two.Invoices.SingleAsync(i => i.Id == id);

        copyOne.Number = "first writer";
        await one.SaveChangesAsync();

        copyTwo.Number = "second writer, from a stale copy";
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => two.SaveChangesAsync());

        await using var check = Context(database);
        Assert.Equal("first writer", (await check.Invoices.SingleAsync(i => i.Id == id)).Number);
    }
}
