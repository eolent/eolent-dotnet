using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Load;
using Eolent.Kernel.Numbering;
using Eolent.Kernel.RecordAccess;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Data.LoadContract;

// What can go wrong around a second run, and the lists that the values of section 12.1 give.
public abstract partial class LoadContract
{
    private const string Projects = """
        { "mappingVersion": "1", "source": "oldshop", "timeZone": "UTC",
          "entities": [{ "target": "Sales.Project", "from": "projects", "key": ["id"], "fields": { "title": { "column": "title" } } }] }
        """;

    private static Dictionary<string, object?> Old(int id, string title) => new() { ["id"] = id, ["title"] = title };

    private static Task<List<string>> ProjectsAsync(Host host) => ReadAsync(host, TenantA, static async db =>
    {
        using var records = AmbientRecordScope.UseSystem();
        return (await db.Projects.AsNoTracking().Select(static p => p.Title).ToListAsync()).Order(StringComparer.Ordinal).ToList();
    });

    private static Task<LoadResult> DeleteGoneAsync(LoadContract contract, Host host, string mapping)
        => contract.RunAsync(host, mapping: mapping, deleteGone: true, confirm: static (_, _) => Task.FromResult(true));

    [Fact]
    public async Task A_delete_that_the_module_or_a_foreign_key_refuses_keeps_the_record_and_lists_it()
    {
        await using var host = await HostAsync();
        Write("projects", [Old(1, "locked"), Old(2, "noted"), Old(3, "free")]);
        await RunAsync(host, mapping: Projects);
        using (AmbientRecordScope.UseSystem())
        {
            await ChangeAsync(host, static async (_, db) => db.ProjectNotes.Add(new ProjectNote { Id = Guid.CreateVersion7(), ProjectId = (await db.Projects.SingleAsync(p => p.Title == "noted")).Id }));
        }

        Write("projects", []);
        var result = await DeleteGoneAsync(this, host, Projects);

        Assert.Equal(1, result.DeletedGone);
        Assert.Equal(["projects:1 gone", "projects:2 gone"], Listed(result));
        Assert.Equal(["locked", "noted"], await ProjectsAsync(host));
    }

    [Fact]
    public async Task Delete_gone_counts_an_absent_old_row_and_a_left_out_one_apart()
    {
        await using var host = await HostAsync();
        var open = Projects.Replace("\"key\": [\"id\"],", "\"key\": [\"id\"], \"where\": [{ \"column\": \"state\", \"equals\": \"open\" }],", StringComparison.Ordinal);
        var rows = new[] { Old(1, "one"), Old(2, "two"), Old(3, "three") };
        foreach (var row in rows)
        {
            row["state"] = "open";
        }

        Write("projects", [.. rows]);
        await RunAsync(host, mapping: open);
        rows[1]["state"] = "closed";
        Write("projects", [rows[0], rows[1]]);

        var kept = await RunAsync(host, mapping: open);
        Assert.Equal((1, 1), (kept.Entries[0].GoneAbsent, kept.Entries[0].GoneLeftOut));

        LoadConfirmation? asked = null;
        var deleted = await RunAsync(host, mapping: open, deleteGone: true, confirm: (counts, _) =>
        {
            asked = counts;
            return Task.FromResult(true);
        });

        Assert.Equal(new LoadConfirmation(0, 2) { DeletedLeftOut = 1 }, asked);
        Assert.Equal((2, 1, 1), (deleted.DeletedGone, deleted.Entries[0].GoneAbsent, deleted.Entries[0].GoneLeftOut));
        Assert.Equal(["one"], await ProjectsAsync(host));
    }

    [Fact]
    public async Task A_left_out_row_with_a_key_of_an_unsupported_type_stops_nothing()
    {
        await using var host = await HostAsync();
        var open = Projects.Replace("\"key\": [\"id\"],", "\"key\": [\"id\"], \"where\": [{ \"column\": \"state\", \"equals\": \"open\" }],", StringComparison.Ordinal);
        var rows = new[] { Old(1, "one"), Old(2, "two") };
        rows[0]["state"] = "open";
        rows[1]["state"] = "closed";
        Write("projects", [.. rows]);
        var source = new OddKeys(new FolderLoadSource(_folder));

        var result = await RunAsync(host, mapping: open, source: source);
        var again = await RunAsync(host, mapping: open, source: source, deleteGone: true, confirm: static (_, _) => Task.FromResult(true));

        Assert.Equal((2, 1, 1), (result.Entries[0].Read, result.Entries[0].Created, result.Entries[0].LeftOut));
        Assert.Equal((2, 1, 1), (again.Entries[0].Read, again.Entries[0].Unchanged, again.Entries[0].LeftOut));
        Assert.Equal(["one"], await ProjectsAsync(host));
    }

    // Gives the rows whose state is "closed" a key of a type that cannot be one.
    private sealed class OddKeys(ILoadSource inner) : ILoadSource
    {
        public async Task<ILoadSnapshot> OpenAsync(CancellationToken cancellationToken) => new Snapshot(await inner.OpenAsync(cancellationToken));

        private sealed class Snapshot(ILoadSnapshot inner) : ILoadSnapshot
        {
            public DateTimeOffset ReadAt => inner.ReadAt;

            public Task<bool> CanWriteAsync(IReadOnlyList<string> tables, CancellationToken cancellationToken) => inner.CanWriteAsync(tables, cancellationToken);

            public ValueTask DisposeAsync() => inner.DisposeAsync();

            public async IAsyncEnumerable<object?[]> ReadAsync(LoadRead read, [EnumeratorCancellation] CancellationToken cancellationToken)
            {
                await foreach (var row in inner.ReadAsync(read, cancellationToken))
                {
                    if (row.Contains("closed"))
                    {
                        row[0] = TimeSpan.FromDays(1);
                    }

                    yield return row;
                }
            }
        }
    }

    [Fact]
    public async Task A_change_made_while_a_record_is_being_deleted_keeps_the_record()
    {
        await using var host = await HostAsync();
        Write("projects", [Old(1, "one"), Old(2, "two")]);
        await RunAsync(host, mapping: Projects);
        Write("projects", []);
        // A person's save that lands between the look of the run and the delete of the module.
        host.Switches.BeforeDelete = async (_, id) =>
        {
            await using var other = host.Services.CreateAsyncScope();
            using var records = AmbientRecordScope.UseSystem();
            await other.ServiceProvider.GetRequiredService<LoadContext>().Projects.Where(p => p.Id == id && p.Title == "two")
                .ExecuteUpdateAsync(set => set.SetProperty(p => p.Title, "person").SetProperty(p => p.Version, "theirs"));
        };

        // The delete of the module itself succeeds: inside its transaction the row is gone. The version is compared after it, and the row is taken back.
        var deleted = new List<bool>();
        host.Switches.AfterDelete = async (services, id) =>
        {
            using var records = AmbientRecordScope.UseSystem();
            deleted.Add(!await services.GetRequiredService<LoadContext>().Projects.AsNoTracking().AnyAsync(p => p.Id == id));
        };

        var result = await DeleteGoneAsync(this, host, Projects);

        Assert.Equal([true, true], deleted);
        Assert.Equal(1, result.DeletedGone);
        Assert.Equal(["projects:2 gone"], Listed(result));
        Assert.Equal(["person"], await ProjectsAsync(host));
    }

    [Fact]
    public async Task A_change_made_while_the_second_pass_is_at_work_is_not_overwritten()
    {
        await using var host = await HostAsync();
        Write("clients", [Person(1, referrer: 2), Person(2, referrer: 1)]);
        Write("deals", []);
        host.Switches.BeforeUpdate = async (_, id) =>
        {
            await using var other = host.Services.CreateAsyncScope();
            await other.ServiceProvider.GetRequiredService<LoadContext>().Customers.Where(c => c.Id == id && c.Code == "P2")
                .ExecuteUpdateAsync(set => set.SetProperty(c => c.Name, "person").SetProperty(c => c.Version, "theirs"));
        };

        await RunAsync(host, mapping: People);

        Assert.Equal(["P1 old-1 P2", "P2 person"], await NamesAsync(host));
        host.Switches.BeforeUpdate = null;
        var again = await RunAsync(host, mapping: People);
        Assert.Equal(["clients:2 kept"], Listed(again));
        Assert.Equal(["P1 old-1 P2", "P2 person"], await NamesAsync(host));
    }

    [Fact]
    public async Task A_loaded_record_without_an_owner_keeps_that_mark_after_an_update()
    {
        await using var host = await HostAsync();
        Write("projects", [Old(1, "one")]);
        await RunAsync(host, mapping: Projects);
        Write("projects", [Old(1, "renamed")]);

        var result = await RunAsync(host, mapping: Projects);

        Assert.Equal(1, result.Entries[0].Updated);
        Assert.Equal(["no-owner"], result.Marked.Select(static m => m.Code));
        Assert.Equal(["no-owner"], await ReadAsync(host, TenantA, static db => db.Set<LoadMarkRow>().Select(static m => m.Code).ToListAsync()));
    }

    [Fact]
    public async Task A_number_with_too_many_places_in_a_part_of_a_part_rejects_the_row()
    {
        await using var host = await HostAsync();
        Write("clients", Clients(1));
        var bills = Bills(2);
        bills[0]["client_id"] = 1;
        bills[0]["rate"] = 1.25m;
        bills[1]["client_id"] = 1;
        bills[1]["rate"] = 1.255m;
        Write("bills", bills);

        var result = await RunAsync(host, mapping: Mapping.Replace("\"issuedOn\":", "\"discountRate\": { \"column\": \"rate\" }, \"issuedOn\":", StringComparison.Ordinal));

        var rejected = Assert.Single(result.Rejected);
        Assert.Equal(("oldshop:bills:2", "Eolent.Validation.Invalid", "terms/discount/rate"), (rejected.LegacyId, rejected.Code, rejected.Field));
        Assert.Equal([1.25m], await ReadAsync(host, TenantA, static db => db.Invoices.Select(i => i.Terms.Discount.Rate).ToListAsync()));
    }

    [Fact]
    public async Task A_series_with_a_year_is_raised_per_year()
    {
        await using var host = await HostAsync();
        var mapping = WithSeries.Replace("INV-{n}", "INV-{yyyy}-{n}", StringComparison.Ordinal);
        Write("clients", Clients(1));
        Write("bills", [Bill(1, 1, "INV-2023-007"), Bill(2, 1, "INV-2023-12"), Bill(3, 1, "INV-2024-3"), Bill(4, 1, "INV-7")]);

        var result = await RunAsync(host, mapping: mapping);

        Assert.Equal("oldshop:bills:4", Assert.Single(result.Listed, static l => l.Code == "outside-series").LegacyId);
        using var tenant = AmbientTenantContext.Use(TenantA);
        await using var scope = host.Services.CreateAsyncScope();
        var series = scope.ServiceProvider.GetRequiredService<ISequenceAdmin>();
        Assert.Equal((12L, 3L), (await series.LastAsync("sales.line:2023", default), await series.LastAsync("sales.line:2024", default)));
    }

    [Fact]
    public async Task A_time_that_does_not_exist_or_exists_twice_is_listed()
    {
        await using var host = await HostAsync();
        Write("clients", Clients(1));
        Write("bills", [Bill(1, 1, paid: "2024-03-31T02:30:00"), Bill(2, 1, paid: "2024-10-27T02:30:00"), Bill(3, 1, paid: "2024-05-01T02:30:00")]);

        var result = await RunAsync(host, mapping: Marking.Replace("America/Sao_Paulo", "Europe/Prague", StringComparison.Ordinal).Replace(
            """{ "target": "Sales.Deal", "from": "deals", "key": ["id"], "fields": { "title": { "column": "title" } } }""",
            """{ "target": "Sales.Deal", "from": "clients", "alias": "none", "key": ["id"], "where": [{ "column": "id", "equals": 0 }], "fields": { "title": { "column": "code" } } }""",
            StringComparison.Ordinal));

        Assert.Equal(["oldshop:bills:1", "oldshop:bills:2"], result.Listed.Where(static l => l.Code == "inexact-time").Select(static l => l.LegacyId).Order(StringComparer.Ordinal));
        // Forward over the gap; the earlier of the two.
        var paid = await ReadAsync(host, TenantA, static db => db.Invoices.AsNoTracking().OrderBy(i => i.Number).Select(i => i.PaidAt).ToListAsync());
        Assert.Equal([new DateTimeOffset(2024, 3, 31, 1, 30, 0, TimeSpan.Zero), new DateTimeOffset(2024, 10, 27, 0, 30, 0, TimeSpan.Zero)], paid.Take(2).Select(static p => p!.Value));
    }

    [Fact]
    public async Task A_user_who_was_missing_and_is_now_in_the_users_file_is_filled_in_by_the_next_run()
    {
        await using var host = await HostAsync();
        var file = Path.Combine(_folder, "users.csv");
        var ann = Guid.NewGuid();
        host.Services.GetRequiredService<Users>().All.Add((TenantA, ann, "ann@example.com"));
        const string mapping = """
            { "mappingVersion": "1", "source": "oldshop", "timeZone": "UTC",
              "users": { "from": "people", "key": "id", "email": "email" },
              "entities": [{ "target": "Sales.Customer", "from": "clients", "key": ["id"], "fields": { "code": { "column": "code" }, "name": { "column": "first" }, "sellerId": { "user": "seller" } } }] }
            """;
        Write("people", [new() { ["id"] = 1, ["email"] = "old@example.com" }]);
        var clients = Clients(1);
        clients[0]["seller"] = 1;
        Write("clients", clients);
        var first = await RunAsync(host, mapping: mapping, usersFile: file);
        Assert.Single(first.Listed, static l => l.Code == "unmatched-user");

        var lines = await File.ReadAllLinesAsync(file);
        lines[1] += ann.ToString();
        await File.WriteAllLinesAsync(file, lines);
        var second = await RunAsync(host, mapping: mapping, usersFile: file);

        Assert.Equal(1, second.Entries[0].Updated);
        Assert.Empty(second.Listed);
        Assert.Equal(ann, await ReadAsync(host, TenantA, static db => db.Customers.Select(c => c.SellerId).SingleAsync()));
    }
}
