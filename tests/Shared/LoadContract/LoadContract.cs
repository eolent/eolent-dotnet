using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Audit.Api;
using Eolent.Audit.Infrastructure;
using Eolent.Files.Api;
using Eolent.Files.Application;
using Eolent.Jobs.Infrastructure;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Load;
using Eolent.Kernel.Loading;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Eolent.Mail.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Eolent.Kernel.Data.LoadContract;

/// <summary>The load of old data (spec/load.md) on a real database: what is written, what is refused, going on after a stop, and the silence.</summary>
public abstract partial class LoadContract : IDisposable
{
    protected static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");

    private const string KeyText = "ZW9sZW50LWNvbmZvcm1hbmNlLWxvYWQta2V5LTAwMDE=";

    protected static readonly LoadKey Key = LoadKey.FromBase64(KeyText);

    protected const string Mapping = """
        // Invoices come first here and are loaded second: the references give the order.
        { "mappingVersion": "1", "source": "oldshop", "timeZone": "America/Sao_Paulo",
          "entities": [
            { "target": "Sales.Invoice", "from": "bills", "key": ["id"],
              "fields": {
                "customerId": { "ref": "Sales.Customer", "column": "client_id" },
                "number": { "column": "no" },
                "total": { "sum": ["net", "tax"] },
                "issuedOn": { "column": "issued" },
                "paidAt": { "column": "paid" } } },
            { "target": "Sales.Customer", "from": "clients", "key": ["id"],
              "fields": {
                "code": { "column": "code" },
                "name": { "join": ["first", "last"] },
                "note": { "column": "note" } } }
          ] }
        """;

    private const int Customers = 25;
    private const int Invoices = 30;

    private readonly string _folder = Directory.CreateTempSubdirectory("eolent-load-").FullName;

    /// <summary>The connection string of a new, empty database.</summary>
    protected abstract string NewDatabase();

    protected abstract void UseProvider(DbContextOptionsBuilder builder, string connectionString);

    public void Dispose()
    {
        Directory.Delete(_folder, recursive: true);
        GC.SuppressFinalize(this);
    }

    private sealed class WithFilesModelKey : IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) => (context.GetType(), "files", designTime);
    }

    private sealed class LoadHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";

        public string ApplicationName { get; set; } = "load-contract";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    protected sealed class Host(ServiceProvider services, string connectionString) : IAsyncDisposable
    {
        public ServiceProvider Services { get; } = services;

        public string ConnectionString { get; } = connectionString;

        public Switches Switches => Services.GetRequiredService<Switches>();

        public ValueTask DisposeAsync() => Services.DisposeAsync();
    }

    protected async Task<Host> HostAsync(string? connectionString = null, Logs? logs = null, bool updates = true, Action<IServiceCollection>? configure = null, bool files = false, bool resolvesErased = false, IReadOnlyList<LoadValueRead>? invoiceReads = null)
    {
        var connection = connectionString ?? NewDatabase();
        var services = new ServiceCollection();
        services.AddLogging(b =>
        {
            b.SetMinimumLevel(LogLevel.Trace);
            if (logs is not null)
            {
                b.AddProvider(logs);
            }
        });
        services.AddSingleton<ICallerAccessor, AmbientCaller>();
        services.AddEolent(b =>
        {
            b.AddModule(new AuditModule());
            b.AddModule(new SalesModule());
            if (files)
            {
                b.AddModule(new FilesModule(new FilesOptions { Folder = Path.Combine(_folder, "store") }));
            }
        });
        if (files)
        {
            services.AddRecordFiles<Invoice>("sales", static i => i.Id);
            services.AddRecordFiles<Project>("sales", static p => p.Id);
            services.AddSingleton<IHostEnvironment>(new LoadHostEnvironment());
            services.AddSingleton<ISettingStore, InMemorySettingStore>();
            services.AddEolentSettings();
        }

        services.AddSingleton<IModuleModel, AuditModel>();
        services.AddSingleton<IModuleModel, JobsModel>();
        services.AddSingleton<IModuleModel, MailModel>();
        services.AddEolentTenancy();
        services.AddEolentData<LoadContext>((_, options) =>
        {
            UseProvider(options, connection);
            if (files)
            {
                // EF keeps one model for a context type: the one with the files tables is another.
                options.ReplaceService<IModelCacheKeyFactory, WithFilesModelKey>();
            }
        });
        services.AddEolentAudit();
        services.AddEolentOutbox();
        services.AddEolentLoad();
        services.AddSalesWriters(updates, deletesInvoices: files, resolvesErased: resolvesErased, invoiceReads: invoiceReads);
        services.AddSingleton<Switches>();
        configure?.Invoke(services);
        var host = new Host(services.BuildServiceProvider(validateScopes: true), connection);
        if (connectionString is null)
        {
            using var tenant = AmbientTenantContext.Use(TenantA);
            await using var scope = host.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<LoadContext>().Database.EnsureCreatedAsync();
        }

        return host;
    }

    protected static List<Dictionary<string, object?>> Clients(int count = Customers) => [.. Enumerable.Range(1, count).Select(static i => new Dictionary<string, object?>
    {
        ["id"] = i,
        ["code"] = $"C{i:000}",
        ["first"] = "Jana",
        ["last"] = $"Novakova-{i}",
        ["note"] = i % 2 == 0 ? "  " : $"note-{i}",
    })];

    private static List<Dictionary<string, object?>> Bills(int count = Invoices) => [.. Enumerable.Range(1, count).Select(static i => new Dictionary<string, object?>
    {
        ["id"] = i,
        ["client_id"] = (i % 5) + 1,
        ["no"] = $"INV-{i}",
        ["net"] = 100.50m + i,
        ["tax"] = "0.25",
        ["issued"] = "2024-03-05",
        ["paid"] = "2024-03-06T10:00:00",
    })];

    protected void Write(string table, IReadOnlyList<Dictionary<string, object?>> rows) => File.WriteAllText(Path.Combine(_folder, table + ".json"), JsonSerializer.Serialize(rows));

    protected void WriteSample()
    {
        Write("clients", Clients());
        Write("bills", Bills());
    }

    protected Task<LoadResult> RunAsync(Host host, Guid? tenant = null, LoadKey? key = null, string mapping = Mapping, int batchSize = 10, ILoadSource? source = null, string? usersFile = null,
        string[]? overwrite = null, bool deleteGone = false, Func<LoadConfirmation, CancellationToken, Task<bool>>? confirm = null, CancellationToken cancellationToken = default)
        => LoadRunner.RunAsync(host.Services, new LoadRequest { Mapping = LoadMapping.Parse(mapping), Source = source ?? new FolderLoadSource(_folder), TenantId = tenant ?? TenantA, Key = key ?? Key, BatchSize = batchSize, UsersFile = usersFile, Overwrite = overwrite ?? [], DeleteGone = deleteGone, Confirm = confirm }, cancellationToken);

    protected static async Task<T> ReadAsync<T>(Host host, Guid tenantId, Func<LoadContext, Task<T>> read)
    {
        using var tenant = AmbientTenantContext.Use(tenantId);
        await using var scope = host.Services.CreateAsyncScope();
        return await read(scope.ServiceProvider.GetRequiredService<LoadContext>());
    }

    // Everything a run writes that must be the same whenever the same data is loaded with the same key.
    protected static Task<List<string>> StateAsync(Host host, Guid? tenantId = null) => ReadAsync(host, tenantId ?? TenantA, async db =>
    {
        var lines = (await db.Customers.AsNoTracking().ToListAsync()).Select(static c => FormattableString.Invariant($"customer {c.Id} {c.Code} {c.Name} {c.Note} {c.InvoiceTotal:0.00}"))
            .Concat((await db.Invoices.AsNoTracking().ToListAsync()).Select(static i => FormattableString.Invariant($"invoice {i.Id} {i.CustomerId} {i.Number} {i.Total:0.00} {i.IssuedOn:O} {i.PaidAt:O}")))
            .Concat((await db.Set<LoadMapRow>().AsNoTracking().ToListAsync()).Select(static r => $"map {r.Entity} {r.LegacyId} {r.NewId} {r.Hash} {r.State}"));
        return lines.Order(StringComparer.Ordinal).ToList();
    });

    private static Task<List<JsonElement>> EventsAsync(Host host) => ReadAsync(host, TenantA, async db =>
        (await db.Outbox.AsNoTracking().ToListAsync()).Select(static r => JsonDocument.Parse(r.Json).RootElement.Clone()).ToList());

    protected static async Task<Dictionary<string, int>> RowsAsync(Host host)
    {
        using var tenant = AmbientTenantContext.Use(TenantA);
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LoadContext>();
        var helper = db.GetService<ISqlGenerationHelper>();
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var table in db.Model.GetEntityTypes().Select(static t => t.GetTableName()).Where(static t => t is not null).Distinct())
        {
#pragma warning disable EF1002 // The names are the model's, delimited by the provider.
            result[table!] = (await db.Database.SqlQueryRaw<int>($"SELECT COUNT(*) AS {helper.DelimitIdentifier("Value")} FROM {helper.DelimitIdentifier(table!)}").ToListAsync()).Single();
#pragma warning restore EF1002
        }

        return result;
    }

    // The number of records that the load entries of an entity counted.
    private static async Task<int> CountedAsync(Host host, string entity)
        => (await EventsAsync(host)).Select(static e => e.GetProperty("data")).Where(d => d.TryGetProperty("action", out var action) && action.GetString() == "load" && d.GetProperty("resource").GetProperty("type").GetString() == entity)
            .Sum(static d => d.GetProperty("count").GetInt32());

    [Fact]
    public async Task A_run_writes_the_records_with_derived_ids_and_values_as_the_mapping_says()
    {
        await using var host = await HostAsync();
        WriteSample();

        var result = await RunAsync(host);

        Assert.Empty(result.Rejected);
        Assert.Equal(["Sales.Customer", "Sales.Invoice"], result.Entries.Select(static e => e.Entity));
        Assert.Equal((Customers, Invoices), (result.Entries[0].Created, result.Entries[1].Created));
        var (customer, invoice, map) = await ReadAsync(host, TenantA, async db => (
            await db.Customers.AsNoTracking().SingleAsync(c => c.Code == "C002"),
            await db.Invoices.AsNoTracking().SingleAsync(i => i.Number == "INV-1"),
            await db.Set<LoadMapRow>().AsNoTracking().SingleAsync(r => r.LegacyId == "oldshop:clients:2")));
        Assert.Equal(Key.IdOf(TenantA, "Sales.Customer", "oldshop:clients:2"), customer.Id);
        Assert.Equal(customer.Id, invoice.CustomerId);
        Assert.Equal(customer.Id, map.NewId);
        // The invoices' handler changed the customer after it was loaded, and the map follows that write.
        Assert.Equal(customer.Version, map.Version);
        Assert.Equal("Jana Novakova-2", customer.Name);
        Assert.Null(customer.Note);
        Assert.Equal(101.75m, invoice.Total);
        // Read in the zone of the mapping.
        Assert.Equal(new DateTimeOffset(2024, 3, 6, 13, 0, 0, TimeSpan.Zero), invoice.PaidAt);
    }

    [Fact]
    public async Task Nothing_leaves_the_process_and_the_audit_log_gets_one_entry_per_entity()
    {
        await using var host = await HostAsync();
        WriteSample();

        await RunAsync(host);

        var rows = await RowsAsync(host);
        Assert.Equal(0, rows["eolent_mail_messages"]);
        Assert.Equal(0, rows["eolent_job_runs"]);
        Assert.Equal(0, rows["eolent_job_active"]);
        var events = await EventsAsync(host);
        Assert.All(events, static e => Assert.Equal("audit.entry.recorded", e.GetProperty("type").GetString()));
        Assert.Equal(2, events.Count);
        Assert.All(events, static e =>
        {
            var entry = e.GetProperty("data");
            Assert.Equal("action", entry.GetProperty("kind").GetString());
            Assert.Equal("load", entry.GetProperty("actor").GetProperty("x-component").GetString());
            Assert.Equal("system", entry.GetProperty("actor").GetProperty("type").GetString());
            Assert.False(entry.GetProperty("resource").TryGetProperty("id", out _));
        });
        Assert.Equal(Customers, await CountedAsync(host, "Sales.Customer"));
        Assert.Equal(Invoices, await CountedAsync(host, "Sales.Invoice"));
        // A handler that keeps data right has run, and so has the rebuild step, once.
        Assert.True(await ReadAsync(host, TenantA, static db => db.Customers.SumAsync(static c => c.InvoiceTotal)) > 0);
        Assert.Equal(1, host.Switches.Rebuilt);

        // The scope is closed: the same create sends again.
        host.Switches.QueueDirectly = false;
        Assert.False(LoadScope.IsActive);
        using var tenant = AmbientTenantContext.Use(TenantA);
        await using var scope = host.Services.CreateAsyncScope();
        await SalesWriters.CreateCustomerAsync(scope.ServiceProvider, new CreateCustomer("NEW", "Typed by hand"), new LoadRecord(Guid.Empty, string.Empty), CancellationToken.None);
        var after = await RowsAsync(host);
        // A run and an entry of a queued job are both rows of eolent_job_runs: a load added neither.
        Assert.Equal((1, 2), (after["eolent_mail_messages"], after["eolent_job_runs"]));
        Assert.Contains(await EventsAsync(host), static e => e.GetProperty("type").GetString() == "sales.customer.created");
    }

    // The database took the commit and only its answer was lost: a batch that is written again would be refused for keys that are its own.
    private sealed class LoseTheAnswerOfACommit : DbTransactionInterceptor, ISaveChangesInterceptor
    {
        public bool Armed { get; set; }

        // When set, the loss is armed by the save of a map row of this kind: "history:" or "file:".
        public string? AtSaveOf { get; init; }

        public ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (AtSaveOf is { } kind && Lost == 0 && eventData.Context!.ChangeTracker.Entries<LoadMapRow>().Any(e => e.State == EntityState.Added && e.Entity.Entity.StartsWith(kind, StringComparison.Ordinal)))
            {
                Armed = true;
            }

            return ValueTask.FromResult(result);
        }

        public int Lost { get; private set; }

        // The connection is lost before the database got the commit, so nothing of the transaction stays.
        public bool BeforeItArrives { get; init; }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(System.Data.Common.DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (Armed && BeforeItArrives)
            {
                Armed = false;
                Lost++;
                throw new TimeoutException("the connection was lost before the commit");
            }

            return ValueTask.FromResult(result);
        }

        public override Task TransactionCommittedAsync(System.Data.Common.DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (!Armed)
            {
                return Task.CompletedTask;
            }

            Armed = false;
            Lost++;
            // Transient for every provider: the execution strategy would repeat it.
            throw new TimeoutException("the connection was lost after the commit");
        }
    }

    [Fact]
    public async Task A_batch_whose_commit_arrived_before_the_connection_was_lost_is_not_written_again()
    {
        WriteSample();
        await using var whole = await HostAsync();
        await RunAsync(whole);
        var lose = new LoseTheAnswerOfACommit();
        await using var cut = await HostAsync(configure: services => services.ConfigureDbContext<LoadContext>(options => options.AddInterceptors(lose)));
        var creates = 0;
        cut.Switches.Before = _ =>
        {
            // The commit of the second batch.
            lose.Armed |= ++creates == 11;
            return Task.CompletedTask;
        };

        var failure = await Assert.ThrowsAsync<LoadFailedException>(() => RunAsync(cut));

        Assert.Equal(1, lose.Lost);
        Assert.StartsWith("The run stopped: ", failure.Message, StringComparison.Ordinal);
        cut.Switches.Before = null;
        var result = await RunAsync(cut);
        Assert.Empty(result.Rejected);
        Assert.Equal(Customers - 20, result.Entries[0].Created);
        Assert.Equal(await StateAsync(whole), await StateAsync(cut));
        Assert.Equal(Customers, await CountedAsync(cut, "Sales.Customer"));
        Assert.Equal(Invoices, await CountedAsync(cut, "Sales.Invoice"));
    }

    [Theory]
    [InlineData("C013")]
    [InlineData("INV-7")]
    public async Task A_run_that_is_stopped_inside_a_batch_and_run_again_ends_as_one_that_was_not(string stopAt)
    {
        await using var whole = await HostAsync();
        await using var stopped = await HostAsync();
        WriteSample();
        await RunAsync(whole);
        stopped.Switches.Before = code => code == stopAt ? throw new InvalidOperationException("the process stops with Jana in its message") : Task.CompletedTask;

        var failure = await Assert.ThrowsAsync<LoadFailedException>(() => RunAsync(stopped));
        Assert.DoesNotContain("Jana", failure.ToString(), StringComparison.Ordinal);
        Assert.Null(failure.InnerException);
        Assert.False(LoadScope.IsActive);
        Assert.NotEqual(await StateAsync(whole), await StateAsync(stopped));

        stopped.Switches.Before = null;
        var result = await RunAsync(stopped);

        Assert.Empty(result.Rejected);
        Assert.Contains(result.Entries, static e => e.Unchanged > 0);
        Assert.Equal(await StateAsync(whole), await StateAsync(stopped));
        Assert.Equal(Customers, await CountedAsync(stopped, "Sales.Customer"));
        Assert.Equal(Invoices, await CountedAsync(stopped, "Sales.Invoice"));
    }

    [Fact]
    public async Task A_cancelled_run_goes_on_and_an_emptied_database_gets_the_same_ids()
    {
        await using var host = await HostAsync();
        await using var empty = await HostAsync();
        WriteSample();
        using var cancel = new CancellationTokenSource();
        host.Switches.Before = async code =>
        {
            if (code == "C015")
            {
                await cancel.CancelAsync();
                cancel.Token.ThrowIfCancellationRequested();
            }
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync(host, cancellationToken: cancel.Token));
        host.Switches.Before = null;

        await RunAsync(host);
        await RunAsync(empty);

        Assert.Equal(await StateAsync(empty), await StateAsync(host));
    }

    [Fact]
    public async Task A_second_run_writes_nothing_and_lists_a_changed_row()
    {
        await using var host = await HostAsync(updates: false);
        WriteSample();
        await RunAsync(host);
        var first = await StateAsync(host);
        var events = (await EventsAsync(host)).Count;

        var again = await RunAsync(host);
        Assert.Equal((0, Customers), (again.Entries[0].Created, again.Entries[0].Unchanged));
        Assert.DoesNotContain(again.Listed, static l => l.Code == "not-updatable");

        var clients = Clients();
        clients[3]["last"] = "Changed";
        clients.Add(new(clients[0]) { ["id"] = 900, ["code"] = "C900" });
        Write("clients", clients);
        var changed = await RunAsync(host);

        Assert.Equal("oldshop:clients:4", Assert.Single(changed.Listed, static l => l.Code == "not-updatable").LegacyId);
        Assert.Equal((1, 1, Customers - 1), (changed.Entries[0].Created, changed.Entries[0].Kept, changed.Entries[0].Unchanged));
        Assert.Equal(first.Count + 2, (await StateAsync(host)).Count);
        Assert.DoesNotContain(await StateAsync(host), static l => l.Contains("Changed", StringComparison.Ordinal));
        Assert.Equal(events + 1, (await EventsAsync(host)).Count);
        Assert.Equal(Customers + 1, await CountedAsync(host, "Sales.Customer"));
    }

    [Fact]
    public async Task A_bad_row_is_rejected_alone_with_its_reason_and_no_value_reaches_a_log()
    {
        using var logs = new Logs();
        await using var host = await HostAsync(logs: logs);
        var clients = Clients(8);
        clients[1]["code"] = "C001";                        // a unique rule, inside the batch
        clients[2]["first"] = null;
        clients[2]["last"] = null;                          // a required value
        clients[3]["code"] = "SECRET-CODE-TOO-LONG-FOR-THE-COLUMN"; // the database refuses
        clients[5]["id"] = 5;                               // two rows with one key
        Write("clients", clients);
        var bills = Bills(6);
        bills[0]["client_id"] = 4;                          // the reference was rejected
        bills[1]["client_id"] = 1;
        bills[1]["net"] = 0.005;                            // more places than the column keeps
        bills[2]["issued"] = "no date SECRET-DATE";         // a wrong type
        bills[3]["client_id"] = null;                       // a required reference
        bills[4]["client_id"] = 1;
        bills[5]["client_id"] = 1;
        Write("bills", bills);

        var result = await RunAsync(host);

        Assert.Equal(
            [
                "Sales.Customer oldshop:clients:2 - Eolent.Validation.Duplicate",
                "Sales.Customer oldshop:clients:3 name Eolent.Validation.Required",
                "Sales.Customer oldshop:clients:4 - Eolent.Validation.Invalid",
                "Sales.Customer oldshop:clients:5 - Eolent.Validation.Duplicate",
                "Sales.Invoice oldshop:bills:1 customerId Eolent.Validation.UnknownValue",
                "Sales.Invoice oldshop:bills:2 total Eolent.Validation.Invalid",
                "Sales.Invoice oldshop:bills:3 issuedOn Eolent.Validation.Invalid",
                "Sales.Invoice oldshop:bills:4 customerId Eolent.Validation.Required",
            ],
            result.Rejected.Select(static r => $"{r.Entity} {r.LegacyId} {r.Field ?? "-"} {r.Code}").Order(StringComparer.Ordinal));
        // Customers 1, 7 and 8; the two rows with the key 5 count as two.
        Assert.Equal((8, 3, 5), (result.Entries[0].Read, result.Entries[0].Created, result.Entries[0].Rejected));
        Assert.Equal((6, 2, 4), (result.Entries[1].Read, result.Entries[1].Created, result.Entries[1].Rejected));
        var rows = await RowsAsync(host);
        Assert.Equal((3, 2, 5, 0), (rows["Customers"], rows["Invoices"], rows["eolent_load_map"], rows["eolent_mail_messages"]));
        Assert.Equal(3, await CountedAsync(host, "Sales.Customer"));

        var written = string.Join('\n', logs.Lines);
        Assert.Contains("Eolent.Kernel.Load", written, StringComparison.Ordinal);
        foreach (var secret in new[] { "Jana", "Novakova", "SECRET", "C001", "oldshop:", KeyText, "Password=", host.ConnectionString })
        {
            Assert.DoesNotContain(secret, written, StringComparison.OrdinalIgnoreCase);
        }

        Assert.DoesNotContain("oldshop", string.Join(';', result.Rejected), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_row_that_the_writer_leaves_out_is_listed_writes_nothing_and_is_asked_again()
    {
        await using var host = await HostAsync();
        Write("clients", Clients());
        var bills = Bills(4);
        foreach (var bill in bills.Take(2))
        {
            bill["net"] = 0;
            bill["tax"] = "0";
        }

        Write("bills", bills);

        var first = await RunAsync(host);
        var second = await RunAsync(host);

        foreach (var result in new[] { first, second })
        {
            Assert.Equal("oldshop:bills:1 Sales.Invoices.NothingToBill", Assert.Single(result.Listed.Select(static l => $"{l.LegacyId} {l.Code}")));
            Assert.Equal("Sales.Invoices.Empty", Assert.Single(result.Rejected).Code);
            Assert.Equal(1, result.Entries[1].LeftOut);
        }

        Assert.Equal((2, 2), (first.Entries[1].Created, second.Entries[1].Unchanged));
        var rows = await RowsAsync(host);
        Assert.Equal((2, Customers + 2), (rows["Invoices"], rows["eolent_load_map"]));
    }

    [Fact]
    public async Task A_load_writes_into_its_tenant_only_and_refers_to_nothing_of_another()
    {
        await using var host = await HostAsync();
        WriteSample();
        await RunAsync(host, TenantA);
        var a = await StateAsync(host, TenantA);

        // Tenant B has the invoices but not the customers they point to: the map of A is not its map.
        Write("clients", []);
        var without = await RunAsync(host, TenantB);
        Assert.Equal(Invoices, without.Rejected.Count);
        Assert.All(without.Rejected, static r => Assert.Equal("Eolent.Validation.UnknownValue", r.Code));
        Assert.Empty(await StateAsync(host, TenantB));

        WriteSample();
        await RunAsync(host, TenantB);

        Assert.Equal(a, await StateAsync(host, TenantA));
        var b = await StateAsync(host, TenantB);
        Assert.Equal(a.Count, b.Count);
        Assert.Empty(a.Intersect(b));
    }

    [Fact]
    public async Task A_run_with_another_key_into_a_loaded_database_is_refused_and_the_key_is_not_stored()
    {
        await using var host = await HostAsync();
        WriteSample();
        await RunAsync(host);
        var state = await StateAsync(host);

        var other = LoadKey.FromBase64(Convert.ToBase64String(new byte[32]));
        await Assert.ThrowsAsync<LoadRefusedException>(() => RunAsync(host, key: other));
        await Assert.ThrowsAsync<LoadRefusedException>(() => RunAsync(host, TenantB, other));

        Assert.Equal(state, await StateAsync(host));
        Assert.Empty(await StateAsync(host, TenantB));
        var stored = await ReadAsync(host, TenantA, static db => db.Set<LoadKeyRow>().AsNoTracking().SingleAsync());
        Assert.Equal(Key.Fingerprint, stored.Fingerprint);
        Assert.Equal("LoadKey", Key.ToString());
    }

    [Fact]
    public async Task A_second_run_on_the_tenant_is_refused_while_one_works()
    {
        await using var host = await HostAsync();
        await using var second = await HostAsync(host.ConnectionString);
        WriteSample();
        Exception? refused = null;
        var asked = false;
        host.Switches.Before = async _ =>
        {
            if (!asked)
            {
                asked = true;
                // A new flow, as another process would be: it has no load scope and no tenant of this one.
                Task<LoadResult> other;
                using (ExecutionContext.SuppressFlow())
                {
                    other = Task.Run(() => RunAsync(second));
                }

                refused = await Record.ExceptionAsync(() => other);
            }
        };

        await RunAsync(host);

        Assert.IsType<LoadRefusedException>(refused);
        // The lock is given up with the run.
        await RunAsync(second);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_create_that_does_not_take_the_id_or_assigns_a_number_stops_the_run(bool ownId)
    {
        await using var host = await HostAsync();
        WriteSample();
        (host.Switches.OwnId, host.Switches.AssignNumber) = (ownId, !ownId);

        var failure = await Record.ExceptionAsync(() => RunAsync(host));

        Assert.True(failure is LoadRefusedException or LoadFailedException, failure?.ToString());
        Assert.Empty(await StateAsync(host));
    }
}
