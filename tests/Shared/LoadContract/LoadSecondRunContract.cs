using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Eolent.Kernel.Load;
using Eolent.Kernel.Loading;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.RecordAccess;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Data.LoadContract;

// The second run (spec/load.md section 9) and the fields of "later".
public abstract partial class LoadContract
{
    private const string People = """
        { "mappingVersion": "1", "source": "oldshop", "timeZone": "UTC",
          "entities": [
            { "target": "Sales.Customer", "from": "clients", "key": ["id"], "later": ["referredById"],
              "fields": { "code": { "column": "code" }, "name": { "column": "last" }, "referredById": { "ref": "Sales.Customer", "column": "referrer" } } },
            { "target": "Sales.Deal", "from": "deals", "key": ["id"], "fields": { "title": { "column": "title" } } }
          ] }
        """;

    private static Dictionary<string, object?> Person(int id, string? name = null, int? referrer = null)
        => new() { ["id"] = id, ["code"] = $"P{id}", ["last"] = name ?? $"old-{id}", ["referrer"] = referrer };

    private static async Task ChangeAsync(Host host, Func<IServiceProvider, LoadContext, Task> change)
    {
        using var tenant = AmbientTenantContext.Use(TenantA);
        await using var scope = host.Services.CreateAsyncScope();
        await change(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<LoadContext>());
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(default);
    }

    private static Task RenameAsync(Host host, string code, string name)
        => ChangeAsync(host, async (_, db) => (await db.Customers.SingleAsync(c => c.Code == code)).Name = name);

    private static Task<List<string>> NamesAsync(Host host) => ReadAsync(host, TenantA, static async db =>
    {
        var all = await db.Customers.AsNoTracking().ToListAsync();
        var codes = all.ToDictionary(static c => c.Id, static c => c.Code);
        return all.Select(c => $"{c.Code} {c.Name} {(c.ReferredById is { } by ? codes.GetValueOrDefault(by, "gone") : string.Empty)}".TrimEnd()).Order(StringComparer.Ordinal).ToList();
    });

    // Whether the map holds the version that each of its records has now.
    private static Task<List<string>> BehindAsync(Host host) => ReadAsync(host, TenantA, static async db =>
    {
        var versions = (await db.Customers.AsNoTracking().ToListAsync()).ToDictionary(static c => c.Id, static c => c.Version);
        return (await db.Set<LoadMapRow>().AsNoTracking().ToListAsync()).Where(r => versions.TryGetValue(r.NewId, out var version) && version != r.Version)
            .Select(static r => r.LegacyId).Order(StringComparer.Ordinal).ToList();
    });

    private static string[] Listed(LoadResult result) => [.. result.Listed.Select(static l => $"{l.LegacyId.Replace("oldshop:", string.Empty, StringComparison.Ordinal)} {l.Code}{(l.Conflict ? " conflict" : string.Empty)}").Order(StringComparer.Ordinal)];

    private static (int Read, int Created, int Updated, int Unchanged, int Kept, int Deleted, int Erased) Counts(LoadEntryResult r)
    {
        Assert.Equal(r.Read, r.Created + r.Updated + r.Unchanged + r.Kept + r.Rejected + r.LeftOut + r.Deleted + r.Erased);
        return (r.Read, r.Created, r.Updated, r.Unchanged, r.Kept, r.Deleted, r.Erased);
    }

    private static async Task<int> AuditedAsync(Host host, string action)
        => (await EventsAsync(host)).Select(static e => e.GetProperty("data")).Count(d => d.TryGetProperty("kind", out var kind) && kind.GetString() == action);

    [Theory]
    [InlineData(2)]
    [InlineData(500)]
    public async Task A_second_run_does_what_each_row_of_the_table_says(int batchSize)
    {
        await using var host = await HostAsync();
        // 1 changed old; 2 changed here; 3 both; 4 deleted here; 5 erased here; 6 gone; 7 gone and changed here; 8 nothing.
        Write("clients", [.. Enumerable.Range(1, 8).Select(static i => Person(i))]);
        Write("deals", [new() { ["id"] = 1, ["title"] = "one" }, new() { ["id"] = 2, ["title"] = "two" }]);
        await RunAsync(host, mapping: People, batchSize: batchSize);
        await RenameAsync(host, "P2", "person-2");
        await RenameAsync(host, "P3", "person-3");
        await RenameAsync(host, "P7", "person-7");
        await ChangeAsync(host, async (_, db) => db.Customers.Remove(await db.Customers.SingleAsync(c => c.Code == "P4")));
        await ChangeAsync(host, async (services, db) =>
        {
            var erased = await db.Customers.SingleAsync(c => c.Code == "P5");
            await services.GetRequiredService<ILoadErasure>().ForgetAsync("Sales.Customer", erased.Id, default);
            db.Customers.Remove(erased);
        });
        Write("clients", [Person(1, "new-1"), Person(2), Person(3, "new-3"), Person(4, "new-4"), Person(5, "new-5"), Person(8)]);
        Write("deals", [new() { ["id"] = 1, ["title"] = "one, changed" }]);

        var result = await RunAsync(host, mapping: People, batchSize: batchSize);

        Assert.Equal((6, 0, 1, 1, 2, 1, 1), Counts(result.Entries[0]));
        Assert.Equal(
            ["clients:2 kept", "clients:3 kept conflict", "clients:4 deleted", "clients:5 erased", "clients:6 gone", "clients:7 gone", "deals:1 not-updatable", "deals:2 gone"],
            Listed(result));
        Assert.Equal(["P1 new-1", "P2 person-2", "P3 person-3", "P6 old-6", "P7 person-7", "P8 old-8"], await NamesAsync(host));
        Assert.Equal(["oldshop:clients:2", "oldshop:clients:3", "oldshop:clients:7"], await BehindAsync(host));

        // Nothing is overwritten or deleted without a confirmation that names the numbers.
        var before = await StateAsync(host);
        await Assert.ThrowsAsync<LoadRefusedException>(() => RunAsync(host, mapping: People, overwrite: ["Sales.Customer"], deleteGone: true));
        await Assert.ThrowsAsync<LoadRefusedException>(() => RunAsync(host, mapping: People, overwrite: ["Sales.Customer"], deleteGone: true, confirm: static (_, _) => Task.FromResult(false)));
        await Assert.ThrowsAsync<LoadRefusedException>(() => RunAsync(host, mapping: People, overwrite: ["Sales.Nothing"]));
        Assert.Equal(before, await StateAsync(host));
        var updates = await AuditedAsync(host, "update");
        var deletes = await AuditedAsync(host, "delete");

        LoadConfirmation? asked = null;
        var forced = await RunAsync(host, mapping: People, batchSize: batchSize, overwrite: ["Sales.Customer"], deleteGone: true, confirm: (counts, _) =>
        {
            asked = counts;
            return Task.FromResult(true);
        });

        // P6 is deleted; P7 was changed here and the deal has no version, so both are kept.
        Assert.Equal(new LoadConfirmation(2, 1), asked);
        Assert.Equal(1, forced.DeletedGone);
        Assert.Equal(["P1 new-1", "P2 old-2", "P3 new-3", "P7 person-7", "P8 old-8"], await NamesAsync(host));
        Assert.Equal(["clients:4 deleted", "clients:5 erased", "clients:7 gone", "deals:1 not-updatable", "deals:2 gone"], Listed(forced));
        Assert.Equal((updates + 2, deletes + 1), (await AuditedAsync(host, "update"), await AuditedAsync(host, "delete")));
        Assert.Equal(["oldshop:clients:7"], await BehindAsync(host));

        var last = await RunAsync(host, mapping: People);
        Assert.Equal((6, 0, 0, 4, 0, 1, 1), Counts(last.Entries[0]));
    }

    [Fact]
    public async Task A_row_that_refers_to_an_erased_record_says_so()
    {
        await using var host = await HostAsync();
        Write("clients", Clients(3));
        Write("bills", []);
        await RunAsync(host);
        await ChangeAsync(host, static (services, _) =>
            services.GetRequiredService<ILoadErasure>().ForgetAsync("Sales.Customer", Key.IdOf(TenantA, "Sales.Customer", "oldshop:clients:2"), default));
        var bills = Bills(3);
        (bills[0]["client_id"], bills[1]["client_id"], bills[2]["client_id"]) = (2, 99, 1);
        Write("bills", bills);

        var result = await RunAsync(host);

        Assert.Equal(
            ["oldshop:bills:1 customerId Eolent.Load.ReferenceErased", "oldshop:bills:2 customerId Eolent.Validation.UnknownValue"],
            result.Rejected.Select(static r => $"{r.LegacyId} {r.Field} {r.Code}").Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task An_issued_document_of_an_erased_record_is_loaded_and_names_what_is_left()
    {
        await using var host = await HostAsync(resolvesErased: true);
        Write("clients", Clients(3));
        Write("bills", []);
        await RunAsync(host);
        var left = Key.IdOf(TenantA, "Sales.Customer", "oldshop:clients:2");
        await ChangeAsync(host, (services, _) => services.GetRequiredService<ILoadErasure>().ForgetAsync("Sales.Customer", left, default));
        var bills = Bills(2);
        (bills[0]["client_id"], bills[1]["client_id"]) = (2, 99);
        Write("bills", bills);

        var result = await RunAsync(host);

        Assert.Equal(["oldshop:bills:2 customerId Eolent.Validation.UnknownValue"], result.Rejected.Select(static r => $"{r.LegacyId} {r.Field} {r.Code}"));
        using var tenant = AmbientTenantContext.Use(TenantA);
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LoadContext>();
        Assert.Equal(left, (await db.Invoices.SingleAsync()).CustomerId);
        Assert.Equal("Sales.Invoices.CustomerErased", (await db.Set<LoadMarkRow>().SingleAsync(m => m.Entity == "Sales.Invoice")).Code);
    }

    [Fact]
    public async Task A_change_made_while_the_run_is_at_work_is_not_overwritten()
    {
        await using var host = await HostAsync();
        Write("clients", [Person(1), Person(2)]);
        Write("deals", []);
        await RunAsync(host, mapping: People);
        Write("clients", [Person(1, "new-1"), Person(2, "new-2")]);
        host.Switches.BeforeUpdate = async (_, id) =>
        {
            await using var other = host.Services.CreateAsyncScope();
            await other.ServiceProvider.GetRequiredService<LoadContext>().Customers.Where(c => c.Id == id && c.Code == "P2")
                .ExecuteUpdateAsync(set => set.SetProperty(c => c.Name, "person").SetProperty(c => c.Version, "theirs"));
        };

        var result = await RunAsync(host, mapping: People);

        Assert.Equal(["P1 new-1", "P2 person"], await NamesAsync(host));
        Assert.Equal(["clients:2 kept conflict"], Listed(result));
        Assert.Equal((2, 0, 1, 0, 1, 0, 0), Counts(result.Entries[0]));
    }

    [Fact]
    public async Task A_record_that_a_handler_of_the_load_changed_still_follows_its_old_row()
    {
        await using var host = await HostAsync();
        WriteSample();
        await RunAsync(host);
        var clients = Clients();
        clients[0]["last"] = "Changed";
        Write("clients", clients);

        var result = await RunAsync(host);

        Assert.Equal((Customers, 0, 1, Customers - 1, 0, 0, 0), Counts(result.Entries[0]));
        Assert.Empty(result.Listed);
        Assert.Empty(await BehindAsync(host));
    }

    [Fact]
    public async Task Fields_of_later_are_filled_in_a_second_pass_also_in_a_circle()
    {
        await using var host = await HostAsync();
        Write("clients", [Person(1, referrer: 2), Person(2, referrer: 1), Person(3, referrer: 99)]);
        Write("deals", []);

        var result = await RunAsync(host, mapping: People, batchSize: 1);

        Assert.Equal(["P1 old-1 P2", "P2 old-2 P1", "P3 old-3"], await NamesAsync(host));
        Assert.Equal("oldshop:clients:3 referredById unresolved", Assert.Single(result.Marked.Select(static m => $"{m.LegacyId} {m.Field} {m.Code}")));
        Assert.Single(await ReadAsync(host, TenantA, static db => db.Set<LoadMarkRow>().ToListAsync()));
        Assert.Empty(await BehindAsync(host));
        // The load entry of the entity, and no change entry or event of the second pass.
        Assert.Single(await EventsAsync(host));
        var again = await RunAsync(host, mapping: People);
        Assert.Equal((3, 0, 0, 3, 0, 0, 0), Counts(again.Entries[0]));

        Write("clients", [Person(1, referrer: 3), Person(2, referrer: 1), Person(3, referrer: 4), Person(4)]);
        await RunAsync(host, mapping: People, batchSize: 1);

        Assert.Equal(["P1 old-1 P3", "P2 old-2 P1", "P3 old-3 P4", "P4 old-4"], await NamesAsync(host));
        Assert.Empty(await ReadAsync(host, TenantA, static db => db.Set<LoadMarkRow>().ToListAsync()));
        Assert.Empty(await BehindAsync(host));
    }

    [Fact]
    public async Task A_later_reference_is_filled_in_by_the_run_that_brings_its_target()
    {
        await using var host = await HostAsync();
        Write("clients", [Person(1), Person(3, referrer: 99)]);
        Write("deals", []);
        await RunAsync(host, mapping: People);
        Task<List<string>> VersionsAsync() => ReadAsync(host, TenantA, static db => db.Customers.AsNoTracking().OrderBy(static c => c.Code).Select(static c => c.Version).ToListAsync());
        var versions = await VersionsAsync();

        await RunAsync(host, mapping: People);

        // Still without a target: nothing is written again, and the mark stays.
        Assert.Equal(versions, await VersionsAsync());
        Assert.Equal("unresolved", Assert.Single(await ReadAsync(host, TenantA, static db => db.Set<LoadMarkRow>().ToListAsync())).Code);

        Write("clients", [Person(1), Person(3, referrer: 99), Person(99)]);
        await RunAsync(host, mapping: People);

        Assert.Equal(["P1 old-1", "P3 old-3 P99", "P99 old-99"], await NamesAsync(host));
        Assert.Empty(await ReadAsync(host, TenantA, static db => db.Set<LoadMarkRow>().ToListAsync()));
        Assert.Empty(await BehindAsync(host));
    }

    [Fact]
    public async Task A_record_that_a_person_changes_during_the_second_pass_is_kept_and_listed()
    {
        await using var host = await HostAsync();
        Write("clients", [Person(1), Person(2, referrer: 1)]);
        Write("deals", []);
        var renamed = false;
        host.Switches.BeforeUpdate = async (_, _) =>
        {
            if (!renamed)
            {
                renamed = true;
                // As another process does it, outside the scope of the load.
                Task person;
                using (System.Threading.ExecutionContext.SuppressFlow())
                {
                    person = Task.Run(() => RenameAsync(host, "P2", "typed"));
                }

                await person;
            }
        };

        var result = await RunAsync(host, mapping: People, batchSize: 1);

        Assert.True(renamed);
        Assert.Contains("clients:2 kept conflict", Listed(result));
        Assert.Contains("P2 typed", await NamesAsync(host));
    }

    [Theory]
    // In the first pass, in the second pass, and in the updates of a second run.
    [InlineData("create")]
    [InlineData("later")]
    [InlineData("update")]
    public async Task A_run_that_stops_and_goes_on_ends_like_one_that_did_not(string where)
    {
        await using var whole = await HostAsync();
        await using var stopped = await HostAsync();
        var first = Enumerable.Range(1, 6).Select(static i => Person(i, referrer: (i % 6) + 1)).ToList();
        var second = Enumerable.Range(1, 6).Select(static i => Person(i, $"new-{i}", ((i + 1) % 6) + 1)).ToList();
        Write("deals", []);
        Write("clients", first);
        var updates = 0;
        Task Stop() => throw new InvalidOperationException("the process stops");
        if (where == "create")
        {
            stopped.Switches.Before = code => code == "P5" ? Stop() : Task.CompletedTask;
        }
        else if (where == "later")
        {
            stopped.Switches.BeforeUpdate = (_, _) => ++updates >= 4 ? Stop() : Task.CompletedTask;
        }

        await RunAsync(whole, mapping: People, batchSize: 2);
        if (where != "update")
        {
            await Assert.ThrowsAsync<LoadFailedException>(() => RunAsync(stopped, mapping: People, batchSize: 2));
            stopped.Switches.Before = null;
            stopped.Switches.BeforeUpdate = null;
        }

        await RunAsync(stopped, mapping: People, batchSize: 2);
        Write("clients", second);
        await RunAsync(whole, mapping: People, batchSize: 2);
        if (where == "update")
        {
            stopped.Switches.BeforeUpdate = (_, _) => ++updates >= 4 ? Stop() : Task.CompletedTask;
            await Assert.ThrowsAsync<LoadFailedException>(() => RunAsync(stopped, mapping: People, batchSize: 2));
            stopped.Switches.BeforeUpdate = null;
        }

        var resumed = await RunAsync(stopped, mapping: People, batchSize: 2);

        Assert.Empty(resumed.Listed);
        Assert.Equal(await NamesAsync(whole), await NamesAsync(stopped));
        Assert.Equal(await StateAsync(whole), await StateAsync(stopped));
        Assert.Empty(await BehindAsync(stopped));
        Assert.Equal("P1 new-1 P3", (await NamesAsync(stopped))[0]);
    }

    [Fact]
    public async Task Marks_are_written_anew_by_an_update_and_go_with_a_purge()
    {
        await using var host = await HostAsync();
        Write("clients", [Person(1)]);
        Write("deals", [new() { ["id"] = 1, ["title"] = "one" }]);
        await RunAsync(host, mapping: People);
        Task<int> MarksOfDealsAsync() => ReadAsync(host, TenantA, static db => db.Set<LoadMarkRow>().CountAsync(m => m.Entity == "Sales.Deal"));
        Assert.Equal(1, await MarksOfDealsAsync());

        using (AmbientRecordScope.UseSystem())
        {
            await ChangeAsync(host, static async (_, db) => db.Deals.Remove(await db.Deals.SingleAsync()));
        }

        Assert.Equal(0, await MarksOfDealsAsync());
        var result = await RunAsync(host, mapping: People);
        Assert.Equal("oldshop:deals:1 deleted", Assert.Single(result.Listed.Select(static l => $"{l.LegacyId} {l.Code}")));
    }
}
