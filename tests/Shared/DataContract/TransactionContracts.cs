using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Billing.Domain;
using Eolent.Kernel.Events;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Eolent.Kernel.Data.Contract;

/// <summary>The host the three transaction contracts share: the unit of work and the outbox of the application over a real database.</summary>
public abstract class TransactionContractBase
{
    /// <summary>The first tenant.</summary>
    protected static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");

    private const string Manifest = """
        { "manifestVersion": "0.2", "name": "billing", "version": "0.1.0",
          "entities": [{ "name": "Invoice" }, { "name": "Currency", "tenancy": "none" }],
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

    /// <summary>Builds the services of an application over the database.</summary>
    protected ServiceProvider Host(string database, CapturedLog? log = null)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging =>
        {
            if (log is not null)
            {
                logging.AddProvider(log);
            }
        });
        services.AddEolent(b => b.AddModule(new Module()));
        services.AddEolentTenancy();
        services.AddEolentData<BillingContext>((_, options) => UseProvider(options, database));
        return services.BuildServiceProvider(validateScopes: true);
    }

    /// <summary>Every entry that is logged, as a console logger writes it: the message and the text of the exception.</summary>
    protected sealed class CapturedLog : ILoggerProvider, ILogger
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);
            if (IsEnabled(logLevel))
            {
                Entries.Enqueue($"{formatter(state, exception)} {exception}");
            }
        }

        public void Dispose()
        {
        }
    }

    /// <summary>The rows of the outbox table.</summary>
    protected static async Task<System.Collections.Generic.List<OutboxRow>> OutboxAsync(ServiceProvider host)
    {
        await using var scope = host.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<BillingContext>().Outbox.AsNoTracking().ToListAsync();
    }
}

/// <summary>A use case that must hold a rule over rows runs in a serialisable transaction and is repeated when it loses a conflict (platform plan: kernel-isolation-unique-events).</summary>
public abstract class SerializableContract : TransactionContractBase
{
    [Fact]
    public async Task A_lost_serialisation_conflict_repeats_the_work_once_more()
    {
        using var host = Host(Guid.NewGuid().ToString());
        var attempts = 0;
        var read = 0;
        var both = new TaskCompletionSource();

        // The rule "at most one currency" spans rows: two requests that both read zero rows would both insert one (write skew). Both wait, on their first attempt, until the other has read.
        async Task<bool> RunAsync(string code)
        {
            await using var scope = host.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<BillingContext>();
            var unit = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            var first = true;
            return await unit.ExecuteSerializableAsync(async token =>
            {
                Interlocked.Increment(ref attempts);
                var count = await db.Currencies.CountAsync(token);
                if (first)
                {
                    first = false;
                    if (Interlocked.Increment(ref read) == 2)
                    {
                        both.SetResult();
                    }

                    await both.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
                }

                if (count > 0)
                {
                    return false;
                }

                db.Currencies.Add(new Currency { Code = code });
                await unit.CommitAsync(token);
                return true;
            }, CancellationToken.None);
        }

        var results = await Task.WhenAll(RunAsync("AAA"), RunAsync("BBB"));

        await using var check = host.CreateAsyncScope();
        Assert.Single(await check.ServiceProvider.GetRequiredService<BillingContext>().Currencies.AsNoTracking().ToListAsync());
        Assert.Single(results, static r => r);
        Assert.True(attempts >= 3, $"the loser's work must have run again; attempts: {attempts}");
    }
}

/// <summary>A unique index that a request races past raises the typed error, with the name of the index (platform plan: kernel-isolation-unique-events).</summary>
public abstract class UniqueViolationContract : TransactionContractBase
{
    [Fact]
    public async Task A_second_row_with_the_same_unique_value_raises_the_typed_error_with_the_index_name()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        await using (var scope = host.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<BillingContext>().Accounts.Add(new Account { Code = "A-1" });
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        }

        await using var second = host.CreateAsyncScope();
        second.ServiceProvider.GetRequiredService<BillingContext>().Accounts.Add(new Account { Code = "A-1" });
        var error = await Assert.ThrowsAsync<UniqueViolationException>(() => second.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None));
        Assert.Contains("Code", error.ConstraintName, StringComparison.Ordinal);
        Assert.Equal(["Code"], error.Properties);
        Assert.False(error.AcrossTenants);
        Assert.IsAssignableFrom<DbUpdateException>(error.InnerException);
    }

    // SQL Server's message holds the value that is taken: neither a log entry of EF Core nor the text of the typed error has it (PostgreSQL leaves it out unless the connection asks for error detail).
    [Fact]
    public async Task No_log_entry_at_the_default_level_and_no_text_of_the_error_holds_the_value()
    {
        const string value = "kept-to-itself";
        var log = new CapturedLog();
        using var host = Host(Guid.NewGuid().ToString(), log);
        using var tenant = AmbientTenantContext.Use(TenantA);
        await using (var scope = host.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<BillingContext>().Accounts.Add(new Account { Code = value });
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        }

        await using var second = host.CreateAsyncScope();
        second.ServiceProvider.GetRequiredService<BillingContext>().Accounts.Add(new Account { Code = value });
        var error = await Assert.ThrowsAsync<UniqueViolationException>(() => second.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None));

        Assert.DoesNotContain(value, error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(log.Entries, entry => entry.Contains(value, StringComparison.Ordinal));
        Assert.NotEmpty(log.Entries);
    }
}

/// <summary>A unique rule of tenant data without the tenant: another tenant's value is taken, and the error says that the rule reaches across tenants.</summary>
public abstract class AcrossTenantsViolationContract : TransactionContractBase
{
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");

    [Fact]
    public async Task A_value_of_another_tenant_raises_the_typed_error_that_says_so()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using (AmbientTenantContext.Use(TenantA))
        {
            await using var first = host.CreateAsyncScope();
            first.ServiceProvider.GetRequiredService<BillingContext>().Set<Badge>().Add(new Badge { Code = "B-1" });
            await first.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        }

        using var tenant = AmbientTenantContext.Use(TenantB);
        await using var second = host.CreateAsyncScope();
        second.ServiceProvider.GetRequiredService<BillingContext>().Set<Badge>().Add(new Badge { Code = "B-1" });
        var error = await Assert.ThrowsAsync<UniqueViolationException>(() => second.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None));
        Assert.Equal(["Code"], error.Properties);
        Assert.True(error.AcrossTenants);
    }

    [Fact]
    public async Task A_rule_the_model_does_not_know_is_not_known_to_leave_the_tenant_out()
    {
        using var host = Host(Guid.NewGuid().ToString());
        await AddIndexByHandAsync(host);
        using (AmbientTenantContext.Use(TenantA))
        {
            await using var first = host.CreateAsyncScope();
            first.ServiceProvider.GetRequiredService<BillingContext>().Accounts.Add(new Account { Code = "A-1" });
            await first.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        }

        using var tenant = AmbientTenantContext.Use(TenantB);
        await using var second = host.CreateAsyncScope();
        second.ServiceProvider.GetRequiredService<BillingContext>().Accounts.Add(new Account { Code = "A-1" });
        var error = await Assert.ThrowsAsync<UniqueViolationException>(() => second.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None));
        Assert.Equal("UX_ByHand", error.ConstraintName);
        Assert.Empty(error.Properties);
        Assert.False(error.AcrossTenants);
    }

    // What a developer adds in a migration without telling the model.
    private static async Task AddIndexByHandAsync(ServiceProvider host)
    {
        await using var scope = host.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BillingContext>();
        var table = db.Model.FindEntityType(typeof(Account))!.GetTableName();
#pragma warning disable EF1002 // The names are the model's.
        await db.Database.ExecuteSqlRawAsync($"CREATE UNIQUE INDEX \"UX_ByHand\" ON \"{table}\" (\"Code\")");
#pragma warning restore EF1002
    }
}

/// <summary>A table an entity owns beside its own is judged as its own table: without the tenant and without the key of the owning row, its rule reaches across tenants.</summary>
public abstract class OwnedTableViolationContract : TransactionContractBase
{
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");

    [Fact]
    public async Task A_value_of_another_tenant_in_an_owned_table_raises_the_typed_error_that_says_so()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using (AmbientTenantContext.Use(TenantA))
        {
            await using var first = host.CreateAsyncScope();
            var card = new Card();
            card.Labels.Add(new CardLabel { Text = "red", Color = "a" });
            first.ServiceProvider.GetRequiredService<BillingContext>().Add(card);
            await first.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        }

        using var tenant = AmbientTenantContext.Use(TenantB);
        await using var second = host.CreateAsyncScope();
        var other = new Card();
        other.Labels.Add(new CardLabel { Text = "red", Color = "a" });
        second.ServiceProvider.GetRequiredService<BillingContext>().Add(other);
        var error = await Assert.ThrowsAsync<UniqueViolationException>(() => second.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None));
        Assert.Equal(["Text"], error.Properties);
        Assert.True(error.AcrossTenants);
    }

    [Fact]
    public async Task A_rule_that_holds_the_key_of_the_owning_row_does_not_reach_across_tenants()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        await using var scope = host.CreateAsyncScope();
        var card = new Card();
        card.Labels.Add(new CardLabel { Text = "one", Color = "a" });
        card.Labels.Add(new CardLabel { Text = "two", Color = "a" });
        scope.ServiceProvider.GetRequiredService<BillingContext>().Add(card);
        var error = await Assert.ThrowsAsync<UniqueViolationException>(() => scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None));
        Assert.Equal(["Color"], error.Properties);
        Assert.False(error.AcrossTenants);
    }

    [Fact]
    public async Task A_link_table_without_the_tenant_is_judged_the_same_way()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        await using var scope = host.CreateAsyncScope();
        var topic = new Topic();
        var one = new Card();
        var two = new Card();
        one.Topics.Add(topic);
        two.Topics.Add(topic);
        var db = scope.ServiceProvider.GetRequiredService<BillingContext>();
        db.AddRange(one, two);
        var error = await Assert.ThrowsAsync<UniqueViolationException>(() => scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None));
        // The topic is a key of the link table too: a rule that holds the key of one of the linked rows is a rule of that row.
        Assert.False(error.AcrossTenants);
    }
}

/// <summary>An event whose data needs the number of the save is built after the number is taken and is saved in the same transaction (platform plan: kernel-isolation-unique-events).</summary>
public abstract class AfterNumberingContract : TransactionContractBase
{
    private static async Task EnsureSeriesAsync(ServiceProvider host, string key, long first)
    {
        await using var scope = host.CreateAsyncScope();
        await new EfSequenceAdmin<BillingContext>(scope.ServiceProvider.GetRequiredService<BillingContext>()).EnsureAsync(key, first, CancellationToken.None);
        await scope.ServiceProvider.GetRequiredService<BillingContext>().SaveChangesAsync();
    }

    private static async Task<Ticket> ConfirmAsync(ServiceProvider host, string key, string invoiceNumber, bool breakTheSave = false)
    {
        await using var scope = host.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BillingContext>();
        var ticket = new Ticket();
        ticket.Request(key);
        db.Tickets.Add(ticket);
        scope.ServiceProvider.GetRequiredService<IOutbox>().PublishAfterNumbering("billing.invoice.created", () => new { Number = $"T-{ticket.Counter}" }, ticket.Id.ToString());
        if (breakTheSave)
        {
            db.Accounts.Add(new Account { Code = invoiceNumber });
            db.Accounts.Add(new Account { Code = invoiceNumber });
        }

        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        return ticket;
    }

    [Fact]
    public async Task The_event_carries_the_number_and_is_saved_in_the_same_transaction_with_the_tenant_of_the_recording()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        await EnsureSeriesAsync(host, "tickets:2026", 7);

        var ticket = await ConfirmAsync(host, "tickets:2026", "X");

        var row = Assert.Single(await OutboxAsync(host));
        var envelope = EventEnvelope.FromJson(row.Json);
        Assert.Equal(7, ticket.Counter);
        Assert.Equal("T-7", envelope.Data.GetProperty("number").GetString());
        Assert.Equal((TenantA, "billing.invoice.created", row.Id), (row.TenantId, row.Type, envelope.Id));
        Assert.Equal(TenantA, envelope.TenantId);
    }

    [Fact]
    public async Task A_failed_save_leaves_neither_the_number_nor_the_event()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        await EnsureSeriesAsync(host, "tickets:2026", 7);

        await Assert.ThrowsAsync<UniqueViolationException>(() => ConfirmAsync(host, "tickets:2026", "A-1", breakTheSave: true));

        Assert.Empty(await OutboxAsync(host));
        Assert.Equal(7, (await ConfirmAsync(host, "tickets:2026", "ok")).Counter);
        Assert.Equal("T-7", EventEnvelope.FromJson(Assert.Single(await OutboxAsync(host)).Json).Data.GetProperty("number").GetString());
    }
}
