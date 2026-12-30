using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Audit.Domain;
using Eolent.Kernel.Events;
using Eolent.Kernel.Load;
using Eolent.Kernel.Loading;
using Eolent.Kernel.Outbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Data.LoadContract;

/// <summary>The old change history (spec/load.md section 7.2).</summary>
public abstract partial class LoadContract
{
    private static readonly string HistoryMapping = Mapping.TrimEnd()[..^1] + """
        , "history": [
            { "entity": "Sales.Invoice", "table": "bills", "from": "bill_log", "key": ["id"], "record": ["bill"], "at": "at", "user": "who",
              "kind": { "column": "action", "map": { "I": "create", "U": "update", "D": "delete" } },
              "changes": [
                { "field": "number", "old": "was", "new": "is", "confirmed": true, "when": [{ "column": "field", "equals": "number" }] },
                { "field": "total", "old": "was", "new": "is", "when": [{ "column": "field", "equals": "total" }] },
                { "field": "paidAt", "new": "is", "when": [{ "column": "field", "equals": "paid" }] },
                { "field": "customerId", "old": "was", "new": "is", "when": [{ "column": "field", "equals": "client" }] } ] },
            { "entity": "Sales.Customer", "table": "clients", "from": "client_log", "key": ["id"], "record": ["client"], "at": "at", "user": "who",
              "kind": { "column": "action", "map": { "U": "update" } },
              "changes": [
                { "field": "name", "old": "was_name", "new": "is_name" },
                { "field": "note", "old": "was_note", "new": "is_note", "confirmed": true },
                { "field": "code", "old": "was_code", "new": "is_code", "confirmed": true } ] } ] }
        """;

    private static Dictionary<string, object?> BillChange(int id, int bill, string at, string action, string field, object? was, object? now, string who = "17") => new()
    {
        ["id"] = id,
        ["bill"] = bill,
        ["at"] = at,
        ["who"] = who,
        ["action"] = action,
        ["field"] = field,
        ["was"] = was,
        ["is"] = now,
    };

    private static Dictionary<string, object?> ClientChange(int id, int client, string at) => new()
    {
        ["id"] = id,
        ["client"] = client,
        ["at"] = at,
        ["who"] = "petr.svoboda@old.invalid",
        ["action"] = "U",
        ["was_name"] = "Petr Old",
        ["is_name"] = "Petr New",
        ["was_note"] = "private words",
        ["is_note"] = "other private words",
        ["was_code"] = "A1",
        ["is_code"] = "A2",
    };

    private void WriteHistory()
    {
        WriteSample();
        Write("bill_log",
        [
            BillChange(1, 1, "2019-05-01T10:00:00", "I", "number", null, "INV-0"),
            BillChange(2, 1, "2019-05-02T10:00:00", "U", "total", "99.00", "101.75"),
            BillChange(3, 1, "2019-05-03T10:00:00", "U", "paid", null, "2019-05-03T08:00:00"),
            BillChange(4, 1, "2019-05-04T10:00:00", "U", "client", 1, 2),
            BillChange(5, 1, "2019-05-05T10:00:00", "U", "total", "paid in cash by Jana", 5),
            BillChange(6, 999, "2019-05-06T10:00:00", "U", "total", 1, 2),
            BillChange(7, 2, "2019-05-07T10:00:00", "X", "total", 1, 2),
            BillChange(8, 2, "some time", "U", "total", 1, 2),
        ]);
        Write("client_log", [ClientChange(1, 3, "2019-06-01T12:00:00"), ClientChange(2, 4, "2024-06-01T12:00:00")]);
    }

    // The audit events of the outbox, delivered to the log, and the log.
    private static async Task<List<AuditEntry>> LogAsync(Host host)
    {
        var events = await ReadAsync(host, TenantA, static async db => (await db.Outbox.AsNoTracking().ToListAsync()).Select(static r => EventEnvelope.FromJson(r.Json)).ToList());
        using var tenant = Eolent.Kernel.Tenants.AmbientTenantContext.Use(TenantA);
        foreach (var envelope in events)
        {
            await using var scope = host.Services.CreateAsyncScope();
            foreach (var subscriber in scope.ServiceProvider.GetServices<IEventSubscriber>().Where(s => s.EventTypes.Contains(envelope.Type)))
            {
                await subscriber.HandleAsync(envelope, default);
            }
        }

        return await ReadAsync(host, TenantA, static db => db.Set<AuditEntry>().AsNoTracking().OrderBy(static e => e.OccurredAt).ToListAsync());
    }

    private static List<JsonElement> CarriedEntries(IEnumerable<AuditEntry> log) => [.. log.Where(static e => e.Kind != "action").Select(static e => JsonDocument.Parse(e.Json).RootElement.Clone())];

    private static string Changes(JsonElement entry) => entry.TryGetProperty("changes", out var changes) ? changes.GetRawText().Replace(" ", string.Empty, StringComparison.Ordinal) : string.Empty;

    [Fact]
    public async Task A_batch_of_history_whose_commit_arrived_before_the_connection_was_lost_is_not_written_again()
    {
        var lose = new LoseTheAnswerOfACommit { AtSaveOf = "history:" };
        await using var host = await HostAsync(configure: services => services.ConfigureDbContext<LoadContext>(options => options.AddInterceptors(lose)));
        WriteHistory();

        var failure = await Assert.ThrowsAsync<LoadFailedException>(() => RunAsync(host, mapping: HistoryMapping));

        Assert.Equal(1, lose.Lost);
        // The batch was not run again: that would end in a duplicate key of its own rows.
        Assert.StartsWith("The run stopped: CommitUnknownException", failure.Message, StringComparison.Ordinal);
        var again = await RunAsync(host, mapping: HistoryMapping);
        Assert.Equal((0, 5), (again.History[0].Written, again.History[0].Unchanged));
        Assert.Equal((2, 0), (again.History[1].Written, again.History[1].Unchanged));
        Assert.Equal(7, CarriedEntries(await LogAsync(host)).Count);
    }

    [Fact]
    public async Task Old_changes_become_entries_of_the_record_with_the_old_time_and_without_names()
    {
        await using var host = await HostAsync();
        WriteHistory();

        var result = await RunAsync(host, mapping: HistoryMapping);

        var (bills, clients) = (result.History[0], result.History[1]);
        Assert.Equal((8, 5, 1, 2), (bills.Read, bills.Written, bills.NotLoaded, bills.Rejected));
        Assert.Equal((2, 2), (clients.Read, clients.Written));
        Assert.Equal(
            [("oldshop:bill_log:7", "action"), ("oldshop:bill_log:8", "at")],
            result.Rejected.Select(static r => (r.LegacyId!, r.Field!)).Order());

        var log = await LogAsync(host);
        var entries = CarriedEntries(log);
        Assert.Equal(7, entries.Count);
        Assert.All(entries, static e =>
        {
            var actor = e.GetProperty("actor");
            Assert.Equal(("system", "load", "oldshop"), (actor.GetProperty("type").GetString(), actor.GetProperty("x-component").GetString(), actor.GetProperty("x-source").GetString()));
        });
        var first = entries[0];
        Assert.Equal("create", first.GetProperty("kind").GetString());
        Assert.Equal("2019-05-01T13:00:00.000Z", first.GetProperty("occurredAt").GetString());
        Assert.Equal(Key.IdOf(TenantA, "history:Sales.Invoice", "oldshop:bill_log:1").ToString(), first.GetProperty("id").GetString());
        Assert.Equal(Key.IdOf(TenantA, "Sales.Invoice", "oldshop:bills:1").ToString(), first.GetProperty("resource").GetProperty("id").GetString());
        Assert.Equal("17", first.GetProperty("actor").GetProperty("x-sourceUserId").GetString());
        Assert.Equal("""[{"path":"number","new":"INV-0"}]""", Changes(first));
        Assert.Equal("""[{"path":"total","old":99,"new":101.75}]""", Changes(entries[1]));
        Assert.Equal("""[{"path":"paidAt","new":"2019-05-03T11:00:00Z"}]""", Changes(entries[2]));
        Assert.Equal("""[{"path":"customerId","redacted":true}]""", Changes(entries[3]));
        // Free text where a number should be.
        Assert.Equal("""[{"path":"total","redacted":true}]""", Changes(entries[4]));
        Assert.Equal("""[{"path":"name","redacted":true},{"path":"note","redacted":true},{"path":"code","old":"A1","new":"A2"}]""", Changes(entries[5]));
        Assert.False(entries[5].GetProperty("actor").TryGetProperty("x-sourceUserId", out _));
        var all = string.Concat(log.Select(static e => e.Json));
        Assert.All(["petr", "Petr", "private words", "Jana"], word => Assert.DoesNotContain(word, all, StringComparison.Ordinal));

        var again = await RunAsync(host, mapping: HistoryMapping);

        Assert.Equal((0, 5), (again.History[0].Written, again.History[0].Unchanged));
        Assert.Equal((0, 2), (again.History[1].Written, again.History[1].Unchanged));
        Assert.Equal(log.Count, (await LogAsync(host)).Count);
    }

    [Fact]
    public async Task Old_changes_of_erased_and_deleted_records_and_those_past_retention_are_not_carried()
    {
        await using var host = await HostAsync();
        WriteHistory();
        await RunAsync(host);
        var erased = Key.IdOf(TenantA, "Sales.Customer", "oldshop:clients:3");
        using (Eolent.Kernel.Tenants.AmbientTenantContext.Use(TenantA))
        {
            await using var scope = host.Services.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var db = services.GetRequiredService<LoadContext>();
            await services.GetRequiredService<ILoadErasure>().ForgetAsync("Sales.Customer", erased, default);
            db.Invoices.Remove(await db.Invoices.SingleAsync(i => i.Number == "INV-1"));
            await db.SaveChangesAsync();
        }

        var result = await LoadRunner.RunAsync(
            host.Services,
            new LoadRequest { Mapping = LoadMapping.Parse(HistoryMapping), Source = new FolderLoadSource(_folder), TenantId = TenantA, Key = Key, HistoryRetention = TimeSpan.FromDays(3650) },
            default);

        Assert.Equal((5, 0), (result.History[0].Deleted, result.History[0].Written));
        Assert.Equal((1, 1, 0), (result.History[1].Erased, result.History[1].Written, result.History[1].Expired));

        await using var other = await HostAsync();
        var recent = await LoadRunner.RunAsync(
            other.Services, new LoadRequest { Mapping = LoadMapping.Parse(HistoryMapping), Source = new FolderLoadSource(_folder), TenantId = TenantA, Key = Key, HistoryRetention = TimeSpan.FromDays(1) }, default);

        Assert.Equal((5, 0), (recent.History[0].Expired, recent.History[0].Written));
        Assert.Equal(7, recent.Listed.Count(static l => l.Code == "expired-history"));
    }

    [Fact]
    public async Task A_plan_says_which_fields_of_the_history_would_be_in_the_log()
    {
        await using var host = await HostAsync();
        WriteHistory();

        var plan = await LoadRunner.PlanAsync(host.Services, new LoadPlanRequest { Mapping = LoadMapping.Parse(HistoryMapping), Source = new FolderLoadSource(_folder), TenantId = TenantA }, default);

        Assert.Equal(["number", "total", "paidAt"], plan.History[0].Values);
        Assert.Equal(["customerId"], plan.History[0].Redacted);
        Assert.Equal(["code"], plan.History[1].Values);
        Assert.Equal(["name", "note"], plan.History[1].Redacted);
        Assert.Empty(await ReadAsync(host, TenantA, static db => db.Outbox.ToListAsync()));
    }
}
