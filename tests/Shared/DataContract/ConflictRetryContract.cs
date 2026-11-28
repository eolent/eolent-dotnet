using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Billing.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Data.Contract;

/// <summary>
/// An update without a precondition over a versioned row: a lost race is the typed <see cref="ConcurrencyConflictException"/>, and <see cref="ConflictRetry"/> repeats the use case in a new scope until it commits
/// (platform plan: kernel-unconditional-update). The races are made on purpose: every writer reads before any of them commits, so the first round has exactly one winner on every provider.
/// </summary>
public abstract class ConflictRetryContract : TransactionContractBase
{
    private const int Writers = 8;

    /// <summary>Whether a failed save is rolled back as a whole. The in-memory provider has no transactions: the outbox rows of a lost attempt stay there, so it does not check what a failed attempt leaves.</summary>
    protected virtual bool RollsBackFailedAttempts => true;

    private static readonly ConflictRetryOptions Quick = new() { MaxAttempts = Writers, InitialDelay = TimeSpan.FromMilliseconds(1), MaxDelay = TimeSpan.FromMilliseconds(5) };

    private static async Task<Guid> CreateInvoiceAsync(ServiceProvider host, string number)
    {
        await using var scope = host.CreateAsyncScope();
        var invoice = new Invoice { Number = number };
        scope.ServiceProvider.GetRequiredService<BillingContext>().Invoices.Add(invoice);
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        return invoice.Id;
    }

    private static async Task<Invoice> ReadAsync(ServiceProvider host, Guid id)
    {
        await using var scope = host.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<BillingContext>().Invoices.AsNoTracking().SingleAsync(i => i.Id == id);
    }

    private static async Task<List<OutboxRow>> RowsAsync(ServiceProvider host)
    {
        await using var scope = host.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<BillingContext>().Outbox.AsNoTracking().ToListAsync();
    }

    // The use case of an operation without a precondition: load, change, publish, commit. It counts its attempts, and on its first attempt waits until all writers have loaded the row.
    private sealed class Race(int count)
    {
        private int _loaded;
        private readonly TaskCompletionSource _all = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Attempts;

        public async Task<string> UpdateAsync(ServiceProvider host, Guid id, string number, ConflictRetryOptions options)
        {
            var first = true;
            return await ConflictRetry.RunAsync(host.GetRequiredService<IServiceScopeFactory>(), async (services, token) =>
            {
                Interlocked.Increment(ref Attempts);
                var db = services.GetRequiredService<BillingContext>();
                var invoice = await db.Invoices.SingleOrDefaultAsync(i => i.Id == id, token) ?? throw EolentException.NotFound();
                if (first)
                {
                    first = false;
                    if (Interlocked.Increment(ref _loaded) == count)
                    {
                        _all.SetResult();
                    }

                    await _all.Task.WaitAsync(TimeSpan.FromSeconds(60), token);
                }

                invoice.Number = number;
                services.GetRequiredService<IOutbox>().Publish("billing.invoice.created", new { Number = number }, id.ToString());
                await services.GetRequiredService<IUnitOfWork>().CommitAsync(token);
                return number;
            }, options, CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_lost_race_is_the_typed_412_with_the_cause_and_a_plain_precondition_failure_is_not_the_type()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var id = await CreateInvoiceAsync(host, "start");

        await using var one = host.CreateAsyncScope();
        await using var two = host.CreateAsyncScope();
        var copyOne = await one.ServiceProvider.GetRequiredService<BillingContext>().Invoices.SingleAsync(i => i.Id == id);
        var copyTwo = await two.ServiceProvider.GetRequiredService<BillingContext>().Invoices.SingleAsync(i => i.Id == id);
        copyOne.Number = "first";
        await one.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        copyTwo.Number = "second, from a stale copy";

        var lost = await Assert.ThrowsAsync<ConcurrencyConflictException>(() => two.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None));

        Assert.Equal((412, "Eolent.PreconditionFailed"), (lost.Status, lost.Code));
        Assert.IsAssignableFrom<DbUpdateConcurrencyException>(lost.InnerException);
        var plain = EolentException.PreconditionFailed();
        Assert.Equal((plain.Status, plain.Code), (lost.Status, lost.Code));
        Assert.IsNotType<ConcurrencyConflictException>(plain);
        Assert.Equal("first", (await ReadAsync(host, id)).Number);
    }

    [Fact]
    public async Task Concurrent_updates_through_the_helper_all_succeed_when_the_attempts_cover_the_writers()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var id = await CreateInvoiceAsync(host, "start");
        var writers = new Race(Writers);
        var numbers = Enumerable.Range(1, Writers).Select(static n => $"writer-{n}").ToList();

        var results = await Task.WhenAll(numbers.Select(number => writers.UpdateAsync(host, id, number, Quick)));

        Assert.Equal(numbers, results);
        Assert.Contains((await ReadAsync(host, id)).Number, numbers);
        // The first round has one winner; every other writer lost at least once, and every loss means another writer committed.
        Assert.True(writers.Attempts >= (2 * Writers) - 1, $"the losers must have run again; attempts: {writers.Attempts}");
        // A failed attempt saved no outbox row: one row for each writer, not one for each attempt.
        var rows = await RowsAsync(host);
        Assert.All(rows, row => Assert.Equal((TenantA, "billing.invoice.created"), (row.TenantId, row.Type)));
        if (RollsBackFailedAttempts)
        {
            Assert.Equal(Writers, rows.Count);
        }
    }

    [Fact]
    public async Task With_one_attempt_the_losers_answer_503_with_the_conflict_as_the_cause_and_leave_nothing()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var id = await CreateInvoiceAsync(host, "start");
        var writers = new Race(Writers);
        var numbers = Enumerable.Range(1, Writers).Select(static n => $"writer-{n}").ToList();
        var once = new ConflictRetryOptions { MaxAttempts = 1 };

        var outcomes = await Task.WhenAll(numbers.Select(async number =>
        {
            try
            {
                return (Number: (string?)await writers.UpdateAsync(host, id, number, once), Error: (EolentUnavailableException?)null);
            }
            catch (EolentUnavailableException error)
            {
                return (Number: (string?)null, Error: (EolentUnavailableException?)error);
            }
        }));

        var winner = Assert.Single(outcomes, static o => o.Error is null);
        var losers = outcomes.Where(static o => o.Error is not null).Select(static o => o.Error!).ToList();
        Assert.Equal(Writers - 1, losers.Count);
        Assert.All(losers, error =>
        {
            Assert.Equal((503, "Eolent.Unavailable"), (error.Status, error.Code));
            Assert.IsType<ConcurrencyConflictException>(error.InnerException);
        });
        Assert.Equal(Writers, writers.Attempts);
        Assert.Equal(winner.Number, (await ReadAsync(host, id)).Number);
        if (RollsBackFailedAttempts)
        {
            Assert.Single(await RowsAsync(host));
        }
    }

    [Fact]
    public async Task A_row_deleted_in_between_is_retried_and_the_work_answers_404()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var id = await CreateInvoiceAsync(host, "start");
        var attempts = 0;

        var error = await Assert.ThrowsAsync<EolentException>(() => ConflictRetry.RunAsync(host.GetRequiredService<IServiceScopeFactory>(), async (services, token) =>
        {
            attempts++;
            var db = services.GetRequiredService<BillingContext>();
            var invoice = await db.Invoices.SingleOrDefaultAsync(i => i.Id == id, token) ?? throw EolentException.NotFound();
            if (attempts == 1)
            {
                // Another request deletes the row after this one read it.
                await using var rival = host.CreateAsyncScope();
                var other = await rival.ServiceProvider.GetRequiredService<BillingContext>().Invoices.SingleAsync(i => i.Id == id, token);
                rival.ServiceProvider.GetRequiredService<BillingContext>().Invoices.Remove(other);
                await rival.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(token);
            }

            invoice.Number = "changed";
            await services.GetRequiredService<IUnitOfWork>().CommitAsync(token);
            return invoice.Number;
        }, Quick, CancellationToken.None));

        Assert.IsNotType<EolentUnavailableException>(error);
        Assert.Equal((404, "Eolent.NotFound"), (error.Status, error.Code));
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task A_row_without_a_version_that_a_concurrent_change_deleted_is_a_lost_race_too()
    {
        // The join rows of an application (an article's tags, say) have no version but carry the tenant as a concurrency token: the save of a change to a row that was deleted in between matches no row.
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        Guid id;
        await using (var scope = host.CreateAsyncScope())
        {
            var account = new Account { Code = "A-1" };
            scope.ServiceProvider.GetRequiredService<BillingContext>().Accounts.Add(account);
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
            id = account.Id;
        }

        await using var one = host.CreateAsyncScope();
        await using var two = host.CreateAsyncScope();
        var copyOne = await one.ServiceProvider.GetRequiredService<BillingContext>().Accounts.SingleAsync(a => a.Id == id);
        var copyTwo = await two.ServiceProvider.GetRequiredService<BillingContext>().Accounts.SingleAsync(a => a.Id == id);
        one.ServiceProvider.GetRequiredService<BillingContext>().Accounts.Remove(copyOne);
        await one.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        copyTwo.Code = "A-2";

        var lost = await Assert.ThrowsAsync<ConcurrencyConflictException>(() => two.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None));

        Assert.Equal((412, "Eolent.PreconditionFailed"), (lost.Status, lost.Code));
        Assert.IsAssignableFrom<DbUpdateConcurrencyException>(lost.InnerException);
    }

    [Fact]
    public async Task The_work_sees_the_tenant_of_the_caller_in_every_attempt()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var id = await CreateInvoiceAsync(host, "start");
        var seen = new List<Guid?>();

        await ConflictRetry.RunAsync(host.GetRequiredService<IServiceScopeFactory>(), async (services, token) =>
        {
            seen.Add(services.GetRequiredService<ITenantContext>().CurrentTenantId);
            var invoice = await services.GetRequiredService<BillingContext>().Invoices.SingleAsync(i => i.Id == id, token);
            if (seen.Count == 1)
            {
                await using var rival = host.CreateAsyncScope();
                var other = await rival.ServiceProvider.GetRequiredService<BillingContext>().Invoices.SingleAsync(i => i.Id == id, token);
                other.Number = "rival";
                await rival.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(token);
            }

            invoice.Number = "mine";
            await services.GetRequiredService<IUnitOfWork>().CommitAsync(token);
        }, Quick, CancellationToken.None);

        Assert.Equal([TenantA, TenantA], seen);
        Assert.Equal("mine", (await ReadAsync(host, id)).Number);
    }
}
