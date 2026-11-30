using System;
using System.Linq;
using System.Threading.Tasks;
using Eolent.Billing.Domain;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Kernel.Data.Contract;

/// <summary>
/// The search of a generated store (<c>eolent entity add</c>): the text is lowered on both sides and compared with <c>Contains</c>, run on a real database. The predicate must translate to SQL, and
/// "tick" must find "Ticket 1" whatever the case of the database (PostgreSQL compares case-sensitively, SQL Server by its collation); another tenant's rows stay out.
/// </summary>
public abstract class TextSearchContract
{
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid OtherTenant = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");

    /// <summary>Configures the provider for the database called <paramref name="database"/>.</summary>
    protected abstract void UseProvider(DbContextOptionsBuilder builder, string database);

    private BillingContext Context(string database)
    {
        var builder = new DbContextOptionsBuilder<BillingContext>();
        UseProvider(builder, database);
        return new BillingContext(builder.Options, new AmbientTenantContext());
    }

    [Fact]
    public async Task A_search_ignores_the_case_runs_in_the_database_and_stays_in_the_tenant()
    {
        var database = Guid.NewGuid().ToString();
        foreach (var (tenant, number) in new[] { (Tenant, "ticket 2"), (Tenant, "Ticket 1"), (Tenant, "Other"), (OtherTenant, "Ticket 3") })
        {
            using var scope = AmbientTenantContext.Use(tenant);
            await using var db = Context(database);
            db.Invoices.Add(new Invoice { Id = Guid.NewGuid(), Number = number });
            await db.SaveChangesAsync();
        }

        using var _ = AmbientTenantContext.Use(Tenant);
        await using var read = Context(database);
        foreach (var text in new[] { "TICK", "tick", "Tick" })
        {
            var needle = text.ToLowerInvariant();

            // The expression the generated store uses. The analyzers ask for a culture and a StringComparison overload; EF Core translates neither, and ToLowerInvariant fails on PostgreSQL.
#pragma warning disable CA1304, CA1311, CA1862
            var found = await read.Invoices.AsNoTracking().Where(i => i.Number.ToLower().Contains(needle)).OrderBy(static i => i.Number).Select(static i => i.Number).ToListAsync();
#pragma warning restore CA1304, CA1311, CA1862
            // "Ticket 1" comes before "ticket 2" whatever the collation (ordinal, or case-insensitive), so the order of the database is compared as it is.
            Assert.Equal(["Ticket 1", "ticket 2"], found);
        }
    }
}
