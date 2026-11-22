using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Billing.Domain;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Kernel.Data.Contract;

/// <summary>
/// The sequence service over a real database provider: numbers are taken in the transaction of the save, so concurrent savers get distinct numbers in order, a failed save loses no number, and series are separate per key and per tenant.
/// </summary>
public abstract class SequenceContract
{
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");

    /// <summary>Configures the provider for the database called <paramref name="database"/>.</summary>
    protected abstract void UseProvider(DbContextOptionsBuilder builder, string database);

    private BillingContext Context(string database)
    {
        var builder = new DbContextOptionsBuilder<BillingContext>();
        UseProvider(builder, database);
        return new BillingContext(builder.Options, new AmbientTenantContext());
    }

    private async Task EnsureAsync(string database, Guid tenant, string key, long first)
    {
        using var _ = AmbientTenantContext.Use(tenant);
        await using var db = Context(database);
        await new EfSequenceAdmin<BillingContext>(db).EnsureAsync(key, first, CancellationToken.None);
        await db.SaveChangesAsync();
    }

    private async Task<long> SaveTicketAsync(string database, Guid tenant, string key)
    {
        using var _ = AmbientTenantContext.Use(tenant);
        await using var db = Context(database);
        var ticket = new Ticket();
        ticket.Request(key);
        db.Tickets.Add(ticket);
        await db.SaveChangesAsync();
        Assert.Null(ticket.NumberSequenceKey);
        return ticket.Counter!.Value;
    }

    [Fact]
    public async Task Numbers_come_in_order_from_the_first_counter_and_are_stored_with_the_entity()
    {
        var database = Guid.NewGuid().ToString();
        await EnsureAsync(database, TenantA, "invoices:2026", first: 100);

        Assert.Equal(100, await SaveTicketAsync(database, TenantA, "invoices:2026"));
        Assert.Equal(101, await SaveTicketAsync(database, TenantA, "invoices:2026"));
        Assert.Equal(102, await SaveTicketAsync(database, TenantA, "invoices:2026"));

        using var _ = AmbientTenantContext.Use(TenantA);
        await using var db = Context(database);
        Assert.Equal([100L, 101L, 102L], await db.Tickets.OrderBy(t => t.Counter).Select(t => t.Counter!.Value).ToListAsync());
        Assert.Equal(102, await new EfSequenceAdmin<BillingContext>(db).LastAsync("invoices:2026", CancellationToken.None));
    }

    [Fact]
    public async Task Series_are_separate_per_key_and_per_tenant_and_ensure_does_not_reset_one()
    {
        var database = Guid.NewGuid().ToString();
        await EnsureAsync(database, TenantA, "a", first: 1);
        await EnsureAsync(database, TenantA, "b", first: 1);
        await EnsureAsync(database, TenantB, "a", first: 1);

        Assert.Equal(1, await SaveTicketAsync(database, TenantA, "a"));
        Assert.Equal(2, await SaveTicketAsync(database, TenantA, "a"));
        Assert.Equal(1, await SaveTicketAsync(database, TenantA, "b"));
        Assert.Equal(1, await SaveTicketAsync(database, TenantB, "a"));

        await EnsureAsync(database, TenantA, "a", first: 1);
        Assert.Equal(3, await SaveTicketAsync(database, TenantA, "a"));
    }

    [Fact]
    public async Task A_series_created_in_the_same_save_hands_out_its_first_number_to_the_entity_saved_with_it()
    {
        var database = Guid.NewGuid().ToString();
        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            await new EfSequenceAdmin<BillingContext>(db).EnsureAsync("fresh", 500, CancellationToken.None);
            var first = new Ticket();
            first.Request("fresh");
            var second = new Ticket();
            second.Request("fresh");
            db.Tickets.AddRange(first, second);
            await db.SaveChangesAsync();

            Assert.Equal([500L, 501L], new[] { first.Counter!.Value, second.Counter!.Value }.Order());
        }

        // The stored counter is where the save left it, so the next save continues.
        Assert.Equal(502, await SaveTicketAsync(database, TenantA, "fresh"));
    }

    [Fact]
    public async Task A_series_that_does_not_exist_is_a_clear_error_and_nothing_is_saved()
    {
        var database = Guid.NewGuid().ToString();
        using var _ = AmbientTenantContext.Use(TenantA);
        await using var db = Context(database);
        var ticket = new Ticket();
        ticket.Request("nowhere");
        db.Tickets.Add(ticket);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());

        Assert.Contains("nowhere", error.Message, StringComparison.Ordinal);
        await using var check = Context(database);
        Assert.Equal(0, await check.Tickets.CountAsync());
    }

    [Fact]
    public void A_synchronous_save_of_an_entity_that_waits_for_a_number_is_refused()
    {
        var database = Guid.NewGuid().ToString();
        using var _ = AmbientTenantContext.Use(TenantA);
        using var db = Context(database);
        var ticket = new Ticket();
        ticket.Request("any");
        db.Tickets.Add(ticket);

        Assert.Throws<NotSupportedException>(() => db.SaveChanges());
    }

    [Theory]
    [InlineData("Invoices")]
    [InlineData("invoices ")]
    [InlineData("invoices 2026")]
    [InlineData("faktury-č")]
    [InlineData("")]
    public async Task A_key_that_is_not_lower_case_letters_digits_and_the_few_separators_is_refused_the_same_on_every_database(string key)
    {
        var database = Guid.NewGuid().ToString();
        using var _ = AmbientTenantContext.Use(TenantA);
        await using var db = Context(database);

        await Assert.ThrowsAnyAsync<ArgumentException>(() => new EfSequenceAdmin<BillingContext>(db).EnsureAsync(key, 1, CancellationToken.None));
        var ticket = new Ticket();
        ticket.Request(key.Length == 0 ? " " : key);
        db.Tickets.Add(ticket);
        await Assert.ThrowsAnyAsync<ArgumentException>(() => db.SaveChangesAsync());
    }

    /// <summary>Run by the providers that have transactions: a caller that has a transaction of its own (inside the execution strategy) gets the numbers in it, and a rollback of the caller gives them back.</summary>
    protected async Task ASaveInsideTheTransactionOfTheCallerUsesItAsync()
    {
        var database = Guid.NewGuid().ToString();
        await EnsureAsync(database, TenantA, "mine", first: 1);

        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                var transaction = await db.Database.BeginTransactionAsync();
                await using (transaction)
                {
                    var ticket = new Ticket();
                    ticket.Request("mine");
                    db.Tickets.Add(ticket);
                    await db.SaveChangesAsync();
                    Assert.Equal(1, ticket.Counter);
                    await transaction.RollbackAsync();
                }
            });
        }

        // The caller rolled back: the number is free again.
        Assert.Equal(1, await SaveTicketAsync(database, TenantA, "mine"));
    }

    // Fails the first commit the way a dropped connection does (a timeout is transient for both providers).
    private sealed class FailFirstCommit : Microsoft.EntityFrameworkCore.Diagnostics.DbTransactionInterceptor
    {
        public int Failures { get; private set; }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult> TransactionCommittingAsync(System.Data.Common.DbTransaction transaction, Microsoft.EntityFrameworkCore.Diagnostics.TransactionEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (Failures++ == 0)
            {
                throw new TimeoutException("the connection dropped during the commit");
            }

            return base.TransactionCommittingAsync(transaction, eventData, result, cancellationToken);
        }
    }

    /// <summary>
    /// Run by the providers that have transactions: the first commit fails transiently, the strategy repeats the attempt, and the entity is stored with the first number (the failed attempt took no number and left no tracked state behind that hides the entity from the retry).
    /// </summary>
    protected async Task ACommitThatFailsOnceIsRetriedAndTheEntityIsStoredAsync()
    {
        var database = Guid.NewGuid().ToString();
        await EnsureAsync(database, TenantA, "retried", first: 1);
        var failing = new FailFirstCommit();

        using (AmbientTenantContext.Use(TenantA))
        {
            var builder = new DbContextOptionsBuilder<BillingContext>();
            UseProvider(builder, database);
            builder.AddInterceptors(failing);
            await using var db = new BillingContext(builder.Options, new AmbientTenantContext());
            var ticket = new Ticket();
            ticket.Request("retried");
            db.Tickets.Add(ticket);
            Assert.Equal(1, await db.SaveChangesAsync());
            Assert.Equal(1, ticket.Counter);
            Assert.Equal(EntityState.Unchanged, db.Entry(ticket).State);
        }

        Assert.Equal(2, failing.Failures);
        using (AmbientTenantContext.Use(TenantA))
        {
            await using var check = Context(database);
            Assert.Equal([1L], await check.Tickets.Select(t => t.Counter!.Value).ToListAsync());
            Assert.Equal(1, await new EfSequenceAdmin<BillingContext>(check).LastAsync("retried", CancellationToken.None));
        }
    }

    /// <summary>Run by the providers that have transactions (the in-memory provider has none).</summary>
    protected async Task ConcurrentSaversGetDistinctNumbersWithoutGapsAsync()
    {
        var database = Guid.NewGuid().ToString();
        await EnsureAsync(database, TenantA, "busy", first: 1);

        var numbers = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => SaveTicketAsync(database, TenantA, "busy"))));

        Assert.Equal(Enumerable.Range(1, 20).Select(i => (long)i), numbers.Order());
    }

    /// <summary>Run by the providers that have transactions: a save that fails after its counter was taken gives the counter back.</summary>
    protected async Task AFailedSaveLosesNoNumberAsync()
    {
        var database = Guid.NewGuid().ToString();
        await EnsureAsync(database, TenantA, "gapless", first: 1);
        Assert.Equal(1, await SaveTicketAsync(database, TenantA, "gapless"));

        Guid taken;
        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            taken = (await db.Tickets.SingleAsync()).Id;
        }

        // A second ticket with the same primary key: the counter is taken, then the insert is refused by the database.
        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            var duplicate = new Ticket { Id = taken };
            duplicate.Request("gapless");
            db.Tickets.Add(duplicate);
            await Assert.ThrowsAnyAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }

        Assert.Equal(2, await SaveTicketAsync(database, TenantA, "gapless"));
    }
}
