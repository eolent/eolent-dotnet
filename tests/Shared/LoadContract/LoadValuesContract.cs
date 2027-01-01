using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Load;
using Eolent.Kernel.Numbering;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Data.LoadContract;

// Marks, the values that the mapping changes, users and number series.
public abstract partial class LoadContract
{
    private const string Marking = """
        { "mappingVersion": "1", "source": "oldshop", "timeZone": "America/Sao_Paulo",
          "entities": [
            { "target": "Sales.Customer", "from": "clients", "key": ["id"],
              "fields": { "code": { "column": "code" }, "name": { "join": ["first", "last"], "default": "unknown" }, "note": { "column": "note" } } },
            { "target": "Sales.Invoice", "from": "bills", "key": ["id"],
              "fields": { "customerId": { "ref": "Sales.Customer", "column": "client_id" }, "number": { "column": "no" }, "total": { "column": "net", "round": true },
                          "issuedOn": { "column": "issued", "default": "2000-01-01" }, "paidAt": { "column": "paid" } } },
            { "target": "Sales.Deal", "from": "deals", "key": ["id"], "fields": { "title": { "column": "title" } } }
          ] }
        """;

    private static Dictionary<string, object?> Bill(int id, object? net, string number = "", object? issued = null, string? paid = null)
        => new() { ["id"] = id, ["client_id"] = 1, ["no"] = number.Length == 0 ? $"X-{id}" : number, ["net"] = net, ["issued"] = issued, ["paid"] = paid };

    private static Task<List<string>> MarksAsync(Host host) => ReadAsync(host, TenantA, async db =>
    {
        var names = await db.Set<LoadMapRow>().AsNoTracking().ToDictionaryAsync(static r => r.NewId, static r => r.LegacyId);
        return (await db.Set<LoadMarkRow>().AsNoTracking().ToListAsync()).Select(m => $"{names[m.RecordId]} {m.Code} {m.Field}".TrimEnd()).Order(StringComparer.Ordinal).ToList();
    });

    [Fact]
    public async Task A_folder_may_hold_a_json_field_as_an_object_or_as_its_text()
    {
        await using var host = await HostAsync();
        var clients = Clients(4);
        clients[0]["data"] = new Dictionary<string, object?> { ["colour"] = "red", ["sizes"] = new[] { 1, 2 } };
        clients[1]["data"] = """{ "colour" : "blue" }""";
        clients[2]["data"] = new[] { 1 };
        // An object is for a JSON field only.
        clients[3]["note"] = new Dictionary<string, object?> { ["a"] = 1 };
        Write("clients", clients);
        Write("bills", []);

        var result = await RunAsync(host, mapping: Mapping.Replace("\"note\": { \"column\": \"note\" }", "\"note\": { \"column\": \"note\" }, \"profile\": { \"column\": \"data\" }", StringComparison.Ordinal));

        Assert.Equal(["oldshop:clients:3 profile Eolent.Validation.Invalid", "oldshop:clients:4 note Eolent.Validation.Invalid"], result.Rejected.Select(static r => $"{r.LegacyId} {r.Field} {r.Code}").Order(StringComparer.Ordinal));
        var stored = await ReadAsync(host, TenantA, static db => db.Customers.OrderBy(static c => c.Code).Select(static c => c.Profile).ToListAsync());
        // The order of members is the database's to keep or not.
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"colour":"red","sizes":[1,2]}"""), JsonNode.Parse(stored[0]!.Text)));
        Assert.Equal("""{"colour":"blue"}""", stored[1]!.Text);
    }

    [Fact]
    public async Task A_record_that_breaks_a_rule_the_module_names_is_marked_and_no_other_rule_is_passed()
    {
        await using var host = await HostAsync();
        var clients = Clients(2);
        clients[1]["first"] = null;
        clients[1]["last"] = " ";
        Write("clients", clients);
        Write("bills", [Bill(1, -5, issued: "2024-03-05"), Bill(2, 1.005, paid: "2024-03-31T00:30:00"), Bill(3, 2_000_000, issued: "2024-03-05"), Bill(4, "SECRET", issued: "2024-03-05")]);
        Write("deals", [new() { ["id"] = 1, ["title"] = "  a deal  " }]);

        var result = await RunAsync(host, mapping: Marking);

        Assert.Equal(
            [
                "oldshop:bills:1 Sales.Invoices.NegativeTotal total",
                "oldshop:bills:2 defaulted issuedOn",
                "oldshop:clients:2 defaulted name",
                "oldshop:deals:1 no-owner",
            ],
            await MarksAsync(host));
        Assert.Equal(await MarksAsync(host), result.Marked.Select(static m => $"{m.LegacyId} {m.Code} {m.Field}".TrimEnd()).Order(StringComparer.Ordinal));
        // A rule that the writer does not name, and a value of a wrong type, are not passed.
        Assert.Equal(["oldshop:bills:3 total Sales.Invoices.TooLarge", "oldshop:bills:4 total Eolent.Validation.Invalid"], result.Rejected.Select(static r => $"{r.LegacyId} {r.Field} {r.Code}").Order(StringComparer.Ordinal));
        Assert.Equal(-5m, await ReadAsync(host, TenantA, static db => db.Invoices.Where(i => i.Number == "X-1").Select(i => i.Total).SingleAsync()));
        // Rounded half away from zero, and reported with the difference.
        Assert.Equal(1.01m, await ReadAsync(host, TenantA, static db => db.Invoices.Where(i => i.Number == "X-2").Select(i => i.Total).SingleAsync()));
        Assert.Equal(0.005m, Assert.Single(result.ChangedValues, static c => c.Rule == "rounded").Difference);
        Assert.Contains(result.ChangedValues, static c => (c.Entity, c.Field, c.Rule, c.Count) == ("Sales.Deal", "title", "trimmed", 1));
        // A time that does not exist in the zone of the mapping is listed. (Sao Paulo has no gap in 2024, so none is.)
        Assert.DoesNotContain(result.Listed, static l => l.Code == "inexact-time");
    }

    [Fact]
    public async Task A_reference_to_a_deleted_record_is_rejected()
    {
        await using var host = await HostAsync();
        Write("clients", Clients(1));
        Write("bills", []);
        await RunAsync(host);
        using (AmbientTenantContext.Use(TenantA))
        {
            await using var scope = host.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<LoadContext>();
            db.Customers.Remove(await db.Customers.SingleAsync());
            await db.SaveChangesAsync();
        }

        var bill = Bills(1)[0];
        bill["client_id"] = 1;
        Write("bills", [bill]);
        var result = await RunAsync(host);

        Assert.Equal("Eolent.Validation.UnknownValue", Assert.Single(result.Rejected).Code);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("C005")]
    public async Task A_create_that_goes_on_after_a_failed_save_is_written_again_row_by_row(string? failsFor)
    {
        await using var host = await HostAsync();
        Write("clients", Clients(5));
        Write("bills", []);
        host.Switches.FailedSaveFor = failsFor;

        var result = await RunAsync(host);

        Assert.Equal([], result.Rejected.Select(static r => $"{r.LegacyId} {r.Field} {r.Code}"));
        Assert.Equal(5, (await ReadAsync(host, TenantA, static db => db.Customers.ToListAsync())).Count);
        // The batch without savepoints is given up: every row of it is created a second time. The failure is in the last row, so nothing after it would show it.
        Assert.Equal(failsFor is null ? 5 : 10, host.Switches.Creates);
    }

    private const string WithSeries = """
        { "mappingVersion": "1", "source": "oldshop", "timeZone": "UTC",
          "series": [{ "shape": "INV-{n}", "fields": [{ "entity": "Sales.Invoice", "field": "number" }] }],
          "entities": [
            { "target": "Sales.Customer", "from": "clients", "key": ["id"], "fields": { "code": { "column": "code" }, "name": { "column": "first" } } },
            { "target": "Sales.Invoice", "from": "bills", "key": ["id"],
              "fields": { "customerId": { "ref": "Sales.Customer", "column": "client_id" }, "number": { "column": "no" }, "total": { "column": "net" }, "issuedOn": { "value": "2024-01-01" } } }
          ] }
        """;

    // The number that a record typed into the application gets next.
    private static async Task<string> NextNumberAsync(Host host)
    {
        using var tenant = AmbientTenantContext.Use(TenantA);
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LoadContext>();
        var line = new LineNumber { Id = Guid.CreateVersion7() };
        line.Request();
        db.Lines.Add(line);
        await db.SaveChangesAsync();
        return line.Number!;
    }

    [Fact]
    public async Task A_series_goes_on_after_the_highest_old_number_and_is_never_lowered()
    {
        await using var host = await HostAsync();
        Write("clients", Clients(1));
        Write("bills", [Bill(1, 1, "INV-7"), Bill(2, 1, "INV-0030"), Bill(3, 1, "OLD-99")]);

        var result = await RunAsync(host, mapping: WithSeries);

        Assert.Equal("oldshop:bills:3", Assert.Single(result.Listed, static l => l.Code == "outside-series").LegacyId);
        Assert.Equal("31", await NextNumberAsync(host));
        await RunAsync(host, mapping: WithSeries);
        Assert.Equal("32", await NextNumberAsync(host));
    }

    [Fact]
    public async Task A_run_that_stops_half_way_has_raised_the_series_already()
    {
        await using var host = await HostAsync();
        Write("clients", Clients(1));
        Write("bills", [Bill(1, 1, "INV-7"), Bill(2, 1, "INV-30")]);
        host.Switches.Before = static _ => throw new InvalidOperationException("the process stops");

        await Assert.ThrowsAsync<LoadFailedException>(() => RunAsync(host, mapping: WithSeries));

        host.Switches.Before = null;
        Assert.Equal("31", await NextNumberAsync(host));
    }

    [Fact]
    public async Task A_store_that_cannot_raise_a_series_refuses_the_run_before_it_writes()
    {
        await using var host = await HostAsync(configure: static services => services.AddScoped<ISequenceAdmin, StoreThatCannotRaise>());
        Write("clients", Clients(1));
        Write("bills", [Bill(1, 1, "INV-7")]);

        await Assert.ThrowsAsync<LoadRefusedException>(() => RunAsync(host, mapping: WithSeries));

        Assert.Empty(await ReadAsync(host, TenantA, static db => db.Set<LoadMapRow>().ToListAsync()));
    }

    private sealed class StoreThatCannotRaise : ISequenceAdmin
    {
        public Task EnsureAsync(string key, long first, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<long?> LastAsync(string key, CancellationToken cancellationToken) => Task.FromResult<long?>(null);
    }

    [Theory]
    // Two old rows with one number, also written with zeros in front; and a number that a record typed into the application holds.
    [InlineData("INV-5", "INV-005", null)]
    [InlineData("INV-6", "INV-5", "INV-5")]
    public async Task A_load_that_would_make_a_number_twice_is_refused_before_it_writes(string first, string second, string? typed)
    {
        await using var host = await HostAsync();
        if (typed is not null)
        {
            using var tenant = AmbientTenantContext.Use(TenantA);
            await using var scope = host.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<LoadContext>();
            db.Invoices.Add(Invoice.Add(Guid.CreateVersion7(), new CreateInvoice(Guid.CreateVersion7(), typed, 1, new DateOnly(2024, 1, 1))));
            db.Invoices.Local.Single().ClearDomainEvents();
            await db.SaveChangesAsync();
        }

        Write("clients", Clients(1));
        Write("bills", [Bill(1, 1, first), Bill(2, 1, second)]);

        var refused = await Assert.ThrowsAsync<LoadRefusedException>(() => RunAsync(host, mapping: WithSeries));

        Assert.DoesNotContain("INV-5", refused.Message.Replace("INV-{n}", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.DoesNotContain("oldshop", refused.Message, StringComparison.Ordinal);
        Assert.Empty(await ReadAsync(host, TenantA, static db => db.Set<LoadMapRow>().ToListAsync()));
    }

    [Fact]
    public async Task One_old_row_that_holds_its_number_in_two_fields_is_not_a_duplicate()
    {
        await using var host = await HostAsync(configure: static services =>
        {
            services.AddEolentLoadSeries("Sales.Customer", "code", static _ => "sales.line");
            services.AddEolentLoadSeries("Sales.Customer", "note", static _ => "sales.line");
        });
        const string mapping = """
            { "mappingVersion": "1", "source": "oldshop", "timeZone": "UTC",
              "series": [{ "shape": "INV-{n}", "fields": [{ "entity": "Sales.Customer", "field": "code" }, { "entity": "Sales.Customer", "field": "note" }] }],
              "entities": [
                { "target": "Sales.Customer", "from": "clients", "key": ["id"],
                  "fields": { "code": { "column": "code" }, "name": { "column": "first" }, "note": { "column": "last" } } }
              ] }
            """;
        Dictionary<string, object?> Client(int id, string code, string note) => new() { ["id"] = id, ["code"] = code, ["first"] = "Ann", ["last"] = note };
        Write("clients", [Client(1, "INV-4", "INV-4"), Client(2, "INV-5", "INV-6")]);

        Assert.Equal(2, (await RunAsync(host, mapping: mapping)).Entries[0].Created);

        Write("clients", [Client(3, "INV-7", "INV-7"), Client(4, "INV-8", "INV-7")]);
        await Assert.ThrowsAsync<LoadRefusedException>(() => RunAsync(host, mapping: mapping));
    }

    private const string WithUsers = """
        { "mappingVersion": "1", "source": "oldshop", "timeZone": "UTC",
          "users": { "from": "people", "key": "id", "signInName": "login", "email": "email", "active": "active" },
          "entities": [
            { "target": "Sales.Customer", "from": "clients", "key": ["id"], "fields": { "code": { "column": "code" }, "name": { "column": "first" } } },
            { "target": "Sales.Invoice", "from": "bills", "key": ["id"],
              "fields": { "customerId": { "ref": "Sales.Customer", "column": "client_id" }, "number": { "column": "no" }, "total": { "column": "net" }, "issuedOn": { "value": "2024-01-01" },
                          "sellerId": { "user": "seller" } } }
          ] }
        """;

    [Fact]
    public async Task Every_cell_of_the_users_file_that_a_spreadsheet_would_run_is_held_back_and_read_back_as_it_was()
    {
        await using var host = await HostAsync();
        var file = Path.Combine(_folder, "users.csv");
        var ann = Guid.NewGuid();
        host.Services.GetRequiredService<Users>().All.Add((TenantA, ann, "ann@example.com"));
        Write("people", [new() { ["id"] = -1, ["login"] = "@ann", ["email"] = "+a@old.example.com", ["active"] = "=2+3" }]);
        Write("clients", Clients(1));
        var bill = Bill(1, 1);
        bill["seller"] = -1;
        Write("bills", [bill]);

        var first = await RunAsync(host, mapping: WithUsers, usersFile: file);

        Assert.Contains(first.Listed, static l => l.Code == "unmatched-user");
        var lines = await File.ReadAllLinesAsync(file);
        Assert.Equal("'-1,'@ann,'+a@old.example.com,'=2+3,", lines[1]);
        lines[1] += ann.ToString();
        await File.WriteAllLinesAsync(file, lines);

        var again = await RunAsync(host, mapping: WithUsers, usersFile: file);

        Assert.Equal(lines, await File.ReadAllLinesAsync(file));
        Assert.DoesNotContain(again.Listed, static l => l.Code == "unmatched-user");
    }

    [Fact]
    public async Task Users_come_from_the_users_file_and_a_missing_one_is_listed_and_not_made()
    {
        await using var host = await HostAsync();
        var file = Path.Combine(_folder, "users.csv");
        var users = host.Services.GetRequiredService<Users>();
        var (ann, bob, other) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        users.All.AddRange([(TenantA, ann, "ann@example.com"), (TenantA, bob, "bob@example.com"), (TenantB, other, "cyd@example.com")]);
        Write("people",
        [
            new() { ["id"] = 1, ["login"] = "ann", ["email"] = "Ann@Example.com", ["active"] = true },
            new() { ["id"] = 2, ["login"] = "=1+1", ["email"] = "robert@old.example.com", ["active"] = false },
            new() { ["id"] = 3, ["login"] = "cyd, \"C\"", ["email"] = "cyd@example.com", ["active"] = true },
        ]);
        Write("clients", Clients(1));
        var bills = Enumerable.Range(1, 3).Select(i => Bill(i, 1)).ToList();
        for (var i = 0; i < 3; i++)
        {
            bills[i]["seller"] = i + 1;
        }

        Write("bills", bills);

        await Assert.ThrowsAsync<LoadRefusedException>(() => RunAsync(host, mapping: WithUsers));
        var result = await RunAsync(host, mapping: WithUsers, usersFile: file);

        Assert.Equal([$"X-1 {ann}", "X-2 ", "X-3 "], await SellersAsync(host));
        // The user of another tenant is nobody here.
        Assert.Equal(["oldshop:people:2", "oldshop:people:3"], result.Listed.Where(static l => l.Code == "unmatched-user").Select(static l => l.LegacyId).Order(StringComparer.Ordinal));
        var lines = await File.ReadAllLinesAsync(file);
        Assert.Equal(["oldId,signInName,email,active,userId", $"1,ann,Ann@Example.com,true,{ann}", "2,'=1+1,robert@old.example.com,false,", "3,\"cyd, \"\"C\"\"\",cyd@example.com,true,"], lines);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        }

        // A person completes the file; a user of another tenant is not taken from it.
        lines[2] += bob.ToString();
        lines[3] += other.ToString();
        await File.WriteAllLinesAsync(file, lines);
        var again = await RunAsync(host, mapping: WithUsers, usersFile: file);

        Assert.Equal(lines, await File.ReadAllLinesAsync(file));
        Assert.Equal("oldshop:people:3", Assert.Single(again.Listed, static l => l.Code == "unmatched-user").LegacyId);
    }

    private static Task<List<string>> SellersAsync(Host host) => ReadAsync(host, TenantA, static async db =>
        (await db.Invoices.AsNoTracking().OrderBy(static i => i.Number).ToListAsync()).Select(static i => $"{i.Number} {i.SellerId}").ToList());
}
