using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Billing.Domain;
using Eolent.Kernel.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Data.Contract;

/// <content>The audit entry of a record that takes a number (hub ADR 0056) holds the number it was given, whatever asked for the record.</content>
public abstract partial class BatchContract
{
    // The data of the audit entries of the tickets. The databases order identifiers differently, so the assertions order by what the entries say.
    private static async Task<List<JsonElement>> TicketEntriesAsync(ServiceProvider host)
    {
        await using var scope = host.CreateAsyncScope();
        var rows = await scope.ServiceProvider.GetRequiredService<BillingContext>().Set<OutboxRow>().Where(static o => o.Json.Contains("Billing.Ticket")).ToListAsync();
        return [.. rows.Select(static o =>
        {
            var envelope = JsonDocument.Parse(o.Json).RootElement;
            var data = envelope.GetProperty("data").Clone();
            Assert.Equal(envelope.GetProperty("id").GetString(), data.GetProperty("id").GetString());
            Assert.Equal(envelope.GetProperty("id").GetGuid(), o.Id);
            return data;
        })];
    }

    private static JsonElement? NewValue(JsonElement entry, string path)
        => entry.TryGetProperty("changes", out var changes) && changes.EnumerateArray().Where(c => c.GetProperty("path").GetString() == path).ToList() is [var change] ? change.GetProperty("new") : null;

    private static (string? Kind, long? Counter)[] Numbers(IEnumerable<JsonElement> entries)
        => [.. entries.Select(static e => (Kind: e.GetProperty("kind").GetString(), Counter: NewValue(e, "/counter")?.GetInt64())).Order()];

    [Fact]
    public async Task The_entry_of_a_create_holds_the_number_and_a_refused_create_leaves_none()
    {
        using var ambient = new Ambient();
        using var host = Host(Guid.NewGuid().ToString());
        await EnsureSeriesAsync(host, "tickets");
        async Task CreateInScopeAsync(string code)
        {
            await using var scope = host.CreateAsyncScope();
            await CreateAsync(scope.ServiceProvider, code, "tickets", CancellationToken.None);
        }

        await CreateInScopeAsync("a");
        // The code of the account is taken, so the database refuses the save, after the number was taken in its transaction.
        await Assert.ThrowsAsync<UniqueViolationException>(() => CreateInScopeAsync("a"));
        await CreateInScopeAsync("b");

        var entries = await TicketEntriesAsync(host);
        Assert.Equal([("create", 1L), ("create", 2L)], Numbers(entries));
        var second = Assert.Single(entries, static e => NewValue(e, "/counter")?.GetInt64() == 2);
        Assert.Equal("b", NewValue(second, "/series")?.GetString());
        Assert.Equal(TenantA, second.GetProperty("tenantId").GetGuid());
    }

    [Fact]
    public async Task The_entry_of_an_update_that_numbers_a_record_holds_the_number()
    {
        using var ambient = new Ambient();
        using var host = Host(Guid.NewGuid().ToString());
        await EnsureSeriesAsync(host, "tickets");
        var ticket = new Ticket { Series = "draft" };
        await using (var scope = host.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<BillingContext>().Tickets.Add(ticket);
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        }

        await using (var scope = host.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BillingContext>();
            var issued = await db.Tickets.SingleAsync(t => t.Id == ticket.Id);
            issued.Request("tickets");
            // Something must mark the row as changed for the save to see the request, as the change that issues a document does.
            issued.Series = "issued";
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        }

        var entries = await TicketEntriesAsync(host);
        Assert.Equal([("create", (long?)null), ("update", 1L)], Numbers(entries));
        Assert.Equal("issued", NewValue(Assert.Single(entries, static e => e.GetProperty("kind").GetString() == "update"), "/series")?.GetString());
    }

    [Fact]
    public async Task The_entries_of_imported_records_hold_their_numbers()
    {
        using var ambient = new Ambient();
        using var host = await ImportHostAsync(this);

        var check = await ImportAsync(host, dryRun: true, Row("a"), Row("b"));
        Assert.Equal(2, check.WouldCreate);
        Assert.Empty(await TicketEntriesAsync(host));
        var answer = await ImportAsync(host, dryRun: false, Row("a"), Row("b"));

        Assert.Equal(2, answer.Created);
        // And the one entry of the import itself, which names no record.
        Assert.Equal([("action", (long?)null), ("create", 1L), ("create", 2L)], Numbers(await TicketEntriesAsync(host)));
    }
}
