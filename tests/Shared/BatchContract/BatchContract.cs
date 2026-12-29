using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Audit.Api;
using Eolent.Billing.Domain;
using Eolent.Identity.Infrastructure;
using Eolent.Jobs.Infrastructure;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Events;
using Eolent.Kernel.Idempotency;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Mail;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Numbering;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.RecordAccess;
using Eolent.Kernel.Tenants;
using Eolent.Mail.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Data.Contract;

/// <summary>
/// Many ordinary units of work of one use case in one outer unit of work (spec/import.md): each item commits as it would alone, and the batch keeps all of it or none. A batch that is not
/// kept leaves no record, no outbox message, no audit entry, no queued message or job and uses up no number.
/// </summary>
public abstract partial class BatchContract
{
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid Jana = Guid.Parse("cccccccc-0000-4000-8000-0000000000c1");

    private const string Manifest = """
        { "manifestVersion": "0.2", "name": "billing", "version": "0.1.0",
          "entities": [{ "name": "Invoice" }, { "name": "Account" }, { "name": "Ticket" }, { "name": "Memo", "softDelete": true }, { "name": "Currency", "tenancy": "none" }],
          "events": [{ "name": "billing.invoice.created", "direction": "publishes", "entity": "Invoice" }] }
        """;

    /// <summary>Configures the provider for the database called <paramref name="database"/>, creating the database and its schema when needed.</summary>
    protected abstract void UseProvider(DbContextOptionsBuilder builder, string database);

    private sealed class Module : IEolentModule
    {
        public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(Manifest, "billing", options);

        public void ConfigureServices(IServiceCollection services)
        {
        }
    }

    protected ServiceProvider Host(string database, Action<DbContextOptionsBuilder>? also = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ICallerAccessor, AmbientCaller>();
        services.AddEolent(b =>
        {
            b.AddModule(new AuditModule());
            b.AddModule(new Module());
        });
        services.AddSingleton<IModuleModel, JobsModel>();
        services.AddSingleton<IModuleModel, MailModel>();
        services.AddSingleton<IModuleModel, IdentityModel>();
        services.AddScoped<IDepartmentNames, EfDepartmentStore>();
        services.AddEolentTenancy();
        services.AddEolentData<BillingContext>((_, options) =>
        {
            UseProvider(options, database);
            also?.Invoke(options);
        });
        services.AddEolentAudit();
        services.AddEolentOutbox();
        return services.BuildServiceProvider(validateScopes: true);
    }

    private sealed class Ambient : IDisposable
    {
        private readonly IDisposable _tenant = AmbientTenantContext.Use(TenantA);
        private readonly IDisposable _caller;
        private readonly IDisposable _actor;

        public Ambient()
        {
            var caller = new Caller(PrincipalKind.User, Jana, TenantA);
            _caller = AmbientCaller.Use(caller);
            _actor = AmbientEventContext.Use(CallerEvents.ContextOf(caller, TenantA));
        }

        public void Dispose()
        {
            _actor.Dispose();
            _caller.Dispose();
            _tenant.Dispose();
        }
    }

    // What an ordinary create does: it writes a record that takes a number, publishes an event, queues a message and a job run, and commits through the unit of work.
    private static async Task CreateAsync(IServiceProvider services, string code, string series, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<BillingContext>();
        var unit = services.GetRequiredService<IUnitOfWork>();
        db.Accounts.Add(new Account { Code = code });
        var ticket = new Ticket { Series = code };
        ticket.Request(series);
        db.Tickets.Add(ticket);
        services.GetRequiredService<IOutbox>().Publish("billing.invoice.created", new { code });
        var mail = new EfMailSender(db, services.GetRequiredService<ITenantContext>(), services.GetRequiredService<IIdGenerator>(), TimeProvider.System);
        await mail.QueueAsync(new MailMessage("mail-" + code, ["jana@example.com"], "s", "t"), cancellationToken);
        new EfJobRunWriter(db).AddRun(
            new JobRun { Id = Guid.CreateVersion7(), Job = "billing.jobs." + code, TenantKey = TenantA, ScheduledAt = DateTimeOffset.UtcNow, Trigger = JobTrigger.Code, Status = JobRunStatus.Queued, MaxAttempts = 1, NextAttemptAt = DateTimeOffset.UtcNow },
            idempotencyKey: null);
        await unit.CommitAsync(cancellationToken);
    }

    private static async Task EnsureSeriesAsync(ServiceProvider host, string key)
    {
        await using var scope = host.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ISequenceAdmin>().EnsureAsync(key, 1, CancellationToken.None);
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
    }

    private static async Task<Dictionary<string, int>> RowsAsync(ServiceProvider host)
    {
        await using var scope = host.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BillingContext>();
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var type in db.Model.GetEntityTypes().Where(static t => t.GetTableName() is not null && !t.IsOwned()).DistinctBy(static t => t.GetTableName()))
        {
            var table = db.GetService<ISqlGenerationHelper>().DelimitIdentifier(type.GetTableName()!);
#pragma warning disable EF1002 // The names are the model's, delimited by the provider.
            var counted = await db.Database.SqlQueryRaw<int>($"SELECT COUNT(*) AS {db.GetService<ISqlGenerationHelper>().DelimitIdentifier("Value")} FROM {table}").ToListAsync();
#pragma warning restore EF1002
            result[type.GetTableName()!] = counted[0];
        }

        return result;
    }

    private static async Task<long> NextTicketAsync(ServiceProvider host, string code, string series)
    {
        await using var scope = host.CreateAsyncScope();
        await CreateAsync(scope.ServiceProvider, code, series, CancellationToken.None);
        return await scope.ServiceProvider.GetRequiredService<BillingContext>().Tickets.Where(t => t.Series == code).Select(t => t.Counter!.Value).SingleAsync();
    }

    private static Task<int> BatchAsync(IServiceProvider services, int items, bool keep, Func<int, CancellationToken, Task> item)
        => services.GetRequiredService<IUnitOfWork>().ExecuteBatchAsync(
            async (batch, token) =>
            {
                for (var i = 0; i < items; i++)
                {
                    var n = i;
                    await batch.RunAsync(t => item(n, t), token);
                }

                if (keep)
                {
                    await services.GetRequiredService<IUnitOfWork>().CommitAsync(token);
                }

                return items;
            },
            _ => keep,
            CancellationToken.None);

    [Fact]
    public async Task A_batch_that_is_not_kept_leaves_nothing_and_uses_up_no_number()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var ambient = new Ambient();
        await EnsureSeriesAsync(host, "tickets");
        Assert.Equal(1, await NextTicketAsync(host, "before", "tickets"));
        var before = await RowsAsync(host);

        await using (var scope = host.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;
            await BatchAsync(services, 5, keep: false, async (i, token) =>
            {
                // A series that the batch itself creates, next to one that exists.
                await services.GetRequiredService<ISequenceAdmin>().EnsureAsync("fresh", 100, token);
                await CreateAsync(services, "c" + i, i % 2 == 0 ? "tickets" : "fresh", token);
            });
            Assert.Empty(services.GetRequiredService<BillingContext>().ChangeTracker.Entries());
            Assert.Empty(services.GetRequiredService<IOutbox>().Pending);
        }

        Assert.Equal(before, await RowsAsync(host));
        Assert.Equal(2, await NextTicketAsync(host, "after", "tickets"));
        await EnsureSeriesAsync(host, "fresh");
        Assert.Equal(1, await NextTicketAsync(host, "after-fresh", "fresh"));
    }

    [Fact]
    public async Task A_kept_batch_commits_every_item_and_one_that_fails_at_the_end_commits_none()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var ambient = new Ambient();
        await EnsureSeriesAsync(host, "tickets");
        var before = await RowsAsync(host);

        await using (var scope = host.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;
            await Assert.ThrowsAsync<InvalidOperationException>(() => services.GetRequiredService<IUnitOfWork>().ExecuteBatchAsync<int>(
                async (batch, token) =>
                {
                    await batch.RunAsync(t => CreateAsync(services, "a", "tickets", t), token);
                    throw new InvalidOperationException("the end fails");
                },
                _ => true,
                CancellationToken.None));
        }

        Assert.Equal(before, await RowsAsync(host));

        await using (var scope = host.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;
            await BatchAsync(services, 3, keep: true, (i, token) => CreateAsync(services, "k" + i, "tickets", token));
        }

        var after = await RowsAsync(host);
        Assert.Equal(3, after["Accounts"] - before["Accounts"]);
        Assert.Equal(3, after["eolent_mail_messages"] - before["eolent_mail_messages"]);
        Assert.Equal(3, after["eolent_job_runs"] - before["eolent_job_runs"]);

        // Per item: the event, and the create entries of the account and the ticket.
        Assert.True(after["eolent_outbox"] - before["eolent_outbox"] >= 9);
        Assert.Equal(4, await NextTicketAsync(host, "after", "tickets"));
    }

    [Fact]
    public async Task A_unique_index_of_the_database_fails_its_item_alone_and_takes_no_number()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var ambient = new Ambient();
        await EnsureSeriesAsync(host, "tickets");
        Assert.Equal(1, await NextTicketAsync(host, "taken", "tickets"));
        var before = await RowsAsync(host);

        await using (var scope = host.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;
            var failed = new List<int>();
            string[] codes = ["new", "taken", "twice", "twice", "last"];
            await services.GetRequiredService<IUnitOfWork>().ExecuteBatchAsync(
                async (batch, token) =>
                {
                    for (var i = 0; i < codes.Length; i++)
                    {
                        try
                        {
                            var n = i;
                            await batch.RunAsync(
                                async t =>
                                {
                                    // Without the job and the mail of CreateAsync, so only the unique index of the account refuses.
                                    var db = services.GetRequiredService<BillingContext>();
                                    Assert.Empty(db.ChangeTracker.Entries());
                                    Assert.Empty(services.GetRequiredService<IOutbox>().Pending);
                                    db.Accounts.Add(new Account { Code = codes[n] });
                                    var ticket = new Ticket { Series = "x" + n };
                                    ticket.Request("tickets");
                                    db.Tickets.Add(ticket);
                                    services.GetRequiredService<IOutbox>().Publish("billing.invoice.created", new { n });
                                    await services.GetRequiredService<IUnitOfWork>().CommitAsync(t);
                                },
                                token);
                        }
                        catch (UniqueViolationException)
                        {
                            failed.Add(i);
                        }
                    }

                    await services.GetRequiredService<IUnitOfWork>().CommitAsync(token);
                    return 0;
                },
                _ => true,
                CancellationToken.None);
            Assert.Equal([1, 3], failed);
        }

        var after = await RowsAsync(host);
        Assert.Equal(3, after["Accounts"] - before["Accounts"]);
        Assert.Equal(3, after["Tickets"] - before["Tickets"]);
        await using var check = host.CreateAsyncScope();
        Assert.Equal([1L, 2L, 3L, 4L], await check.ServiceProvider.GetRequiredService<BillingContext>().Tickets.OrderBy(t => t.Counter).Select(t => t.Counter!.Value).ToListAsync());
    }

    [Fact]
    public async Task The_claim_of_an_idempotency_key_is_saved_only_with_what_the_batch_keeps()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var ambient = new Ambient();
        await EnsureSeriesAsync(host, "tickets");

        await using var scope = host.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var store = services.GetRequiredService<IIdempotencyStore>();
        store.Claim("jana", "key-1", "hash");
        await BatchAsync(services, 2, keep: false, (i, token) => CreateAsync(services, "n" + i, "tickets", token));

        Assert.Null(await store.FindAsync("jana", "key-1", CancellationToken.None));

        // The claim is still there for the commit after the batch, so the answer of a request that kept nothing can be stored.
        await services.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        Assert.NotNull(await store.FindAsync("jana", "key-1", CancellationToken.None));
    }

    [Fact]
    public async Task The_dispatcher_is_woken_once_and_only_after_a_kept_batch()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var ambient = new Ambient();
        await EnsureSeriesAsync(host, "tickets");
        var signal = host.GetRequiredService<OutboxSignal>();
        await IsSignalledAsync(signal);

        await using var scope = host.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await BatchAsync(services, 2, keep: false, (i, token) => CreateAsync(services, "n" + i, "tickets", token));
        Assert.False(await IsSignalledAsync(signal));

        await services.GetRequiredService<IUnitOfWork>().ExecuteBatchAsync(
            async (batch, token) =>
            {
                await batch.RunAsync(t => CreateAsync(services, "kept", "tickets", t), token);
                Assert.False(await IsSignalledAsync(signal));
                return 0;
            },
            _ => true,
            CancellationToken.None);
        Assert.True(await IsSignalledAsync(signal));
    }

    [Fact]
    public async Task An_item_that_returns_with_changes_it_did_not_commit_is_refused()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var ambient = new Ambient();
        await using var scope = host.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await Assert.ThrowsAsync<InvalidOperationException>(() => BatchAsync(services, 1, keep: true, (_, _) =>
        {
            services.GetRequiredService<BillingContext>().Accounts.Add(new Account { Code = "forgotten" });
            return Task.CompletedTask;
        }));
    }

    [Fact]
    public async Task A_use_case_that_asks_for_a_serializable_transaction_gets_one_for_the_whole_batch()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var ambient = new Ambient();
        await using var scope = host.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<BillingContext>();
        var unit = services.GetRequiredService<IUnitOfWork>();
        var levels = new List<System.Data.IsolationLevel>();

        await BatchAsync(services, 2, keep: true, (i, token) => unit.ExecuteSerializableAsync(
            async t =>
            {
                levels.Add(db.Database.CurrentTransaction!.GetDbTransaction().IsolationLevel);
                db.Accounts.Add(new Account { Code = "s" + i });
                await unit.CommitAsync(t);
                return true;
            },
            token));

        Assert.Equal([System.Data.IsolationLevel.Serializable, System.Data.IsolationLevel.Serializable], levels);
        Assert.Equal(2, (await RowsAsync(host))["Accounts"]);
    }

    [Fact]
    public async Task What_commits_in_a_scope_of_its_own_is_refused_inside_a_batch()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var ambient = new Ambient();
        await using var scope = host.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await Assert.ThrowsAsync<InvalidOperationException>(() => BatchAsync(services, 1, keep: false, (_, token) =>
            services.GetRequiredService<IConflictRetry>().RunAsync((_, _) => Task.FromResult(1), token)));
    }

    [Fact]
    public async Task A_commit_that_fails_once_repeats_the_whole_batch_and_keeps_one_of_each()
    {
        var database = Guid.NewGuid().ToString();
        var fail = new FailFirstCommit();
        using var seed = Host(database);
        using var ambient = new Ambient();
        await EnsureSeriesAsync(seed, "tickets");

        using var host = Host(database, options => options.AddInterceptors(fail));
        await using (var scope = host.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;
            fail.Armed = true;
            await BatchAsync(services, 2, keep: true, (i, token) => CreateAsync(services, "r" + i, "tickets", token));
        }

        Assert.Equal(1, fail.Failures);
        Assert.Equal(2, (await RowsAsync(seed))["Accounts"]);
        Assert.Equal(3, await NextTicketAsync(seed, "after", "tickets"));
    }

    [Fact]
    public async Task An_attempt_that_fails_after_a_repeated_commit_undoes_what_it_did_outside_the_database()
    {
        var database = Guid.NewGuid().ToString();
        var fail = new FailFirstCommit();
        using var seed = Host(database);
        using var ambient = new Ambient();
        await EnsureSeriesAsync(seed, "tickets");

        using var host = Host(database, options => options.AddInterceptors(fail));
        await using var scope = host.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<BillingContext>();
        fail.Armed = true;
        var (attempts, undone) = (0, new List<int>());
        await Assert.ThrowsAsync<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<IUnitOfWork>().ExecuteBatchAsync(
            (_, _) =>
            {
                var attempt = ++attempts;
                context.OnBatchRollback(() =>
                {
                    undone.Add(attempt);
                    return Task.CompletedTask;
                });
                return attempt == 1 ? Task.FromResult(true) : throw new InvalidOperationException("the second attempt fails");
            },
            static keep => keep,
            CancellationToken.None));

        // The first attempt may have been committed, so what it saved stays; the second was not.
        Assert.Equal((2, 1), (attempts, fail.Failures));
        Assert.Equal([2], undone);
    }

    [Fact]
    public async Task A_batch_that_is_cancelled_undoes_what_it_did_outside_the_database()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var ambient = new Ambient();
        await using var scope = host.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<BillingContext>();
        using var cancel = new CancellationTokenSource();
        var undone = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scope.ServiceProvider.GetRequiredService<IUnitOfWork>().ExecuteBatchAsync(
            async (_, token) =>
            {
                context.OnBatchRollback(() =>
                {
                    undone++;
                    return Task.CompletedTask;
                });
                await cancel.CancelAsync();
                token.ThrowIfCancellationRequested();
                return true;
            },
            static keep => keep,
            cancel.Token));

        Assert.Equal(1, undone);
    }

    private sealed class FailFirstCommit : Microsoft.EntityFrameworkCore.Diagnostics.DbTransactionInterceptor
    {
        public bool Armed { get; set; }

        public int Failures { get; private set; }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult> TransactionCommittingAsync(System.Data.Common.DbTransaction transaction, Microsoft.EntityFrameworkCore.Diagnostics.TransactionEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (Armed && Failures == 0)
            {
                Failures++;
                throw new TimeoutException("the connection dropped during the commit");
            }

            return base.TransactionCommittingAsync(transaction, eventData, result, cancellationToken);
        }
    }

    // Takes the signal when there is one: the waiting side of it is the dispatcher's alone, so the test reaches it by reflection.
    private static Task<bool> IsSignalledAsync(OutboxSignal signal)
        => (Task<bool>)typeof(OutboxSignal).GetMethod("WaitAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(signal, [TimeSpan.Zero, CancellationToken.None])!;
}
