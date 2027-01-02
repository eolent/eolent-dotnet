using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Billing.Domain;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Data.Contract;

/// <content>Many records in one request (spec/many-rows.md) on a real database: a ticket is the record, its series what is changed, and the unique code of an account the rule that two records can break together.</content>
public abstract partial class BatchContract
{
    private static readonly BulkActions ManyTickets = new()
    {
        Module = "billing",
        Entity = "Ticket",
        CollectionPath = "/api/v1/tickets",
        OperationPrefix = "billingTickets",
    };

    // Renames the ticket and adds an account with the same name: the name of the account is unique, so two tickets cannot get one name together. A version is the series the person saw.
    private static async Task<string?> RenameAsync(BulkItem item, IServiceProvider services, string name, CancellationToken token)
    {
        var db = services.GetRequiredService<BillingContext>();
        var id = Guid.Parse(item.Id);
        var ticket = await db.Tickets.FirstOrDefaultAsync(t => t.Id == id, token) ?? throw EolentException.NotFound();
        if (ticket.Series != item.Version)
        {
            throw EolentException.PreconditionFailed();
        }

        if (ticket.Series == "protected")
        {
            throw EolentException.Forbidden();
        }

        if (name.Length == 0)
        {
            throw new EolentValidationException([ValidationItem.Required("/name")]);
        }

        ticket.Series = name == "apart" ? "renamed-" + item.Version : name;
        db.Accounts.Add(new Account { Code = ticket.Series });
        services.GetRequiredService<IOutbox>().Publish("billing.invoice.created", new { ticket.Series });
        await services.GetRequiredService<IUnitOfWork>().CommitAsync(token);
        return ticket.Series;
    }

    private static async Task<IReadOnlyList<BulkItem>> TicketsAsync(ServiceProvider host, params string[] series)
    {
        await using var scope = host.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BillingContext>();
        var made = series.Select(static s => new Ticket { Series = s }).ToList();
        foreach (var ticket in made)
        {
            ticket.Request("tickets");
        }

        db.Tickets.AddRange(made);
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        return [.. made.Select(static t => new BulkItem(t.Id.ToString(), t.Series))];
    }

    private static async Task<BulkResponse> ChangeManyAsync(ServiceProvider host, string name, IReadOnlyList<BulkItem> items)
    {
        await using var scope = host.CreateAsyncScope();
        var set = JsonSerializer.SerializeToElement(new { name });
        return await BulkEndpoints.RunBatchAsync(ManyTickets, "change-many", items, set, (item, services, token) => RenameAsync(item, services, name, token), scope.ServiceProvider, CancellationToken.None);
    }

    private static async Task<List<string>> SeriesAsync(ServiceProvider host)
    {
        await using var scope = host.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<BillingContext>().Tickets.OrderBy(static t => t.Series).Select(static t => t.Series).ToListAsync();
    }

    [Fact]
    public async Task Many_records_are_all_changed_with_one_action_entry()
    {
        using var ambient = new Ambient();
        using var host = await ImportHostAsync(this);
        var items = await TicketsAsync(host, "a", "b");
        var before = await RowsAsync(host);

        var answer = await ChangeManyAsync(host, "apart", items);

        Assert.Equal((2, 0), (answer.Changed, answer.Errors.Count));
        Assert.Equal(["renamed-a", "renamed-b"], answer.Items.Select(static i => i.Version!));
        Assert.Equal(["renamed-a", "renamed-b"], await SeriesAsync(host));
        await using var scope = host.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BillingContext>();
        var entry = Assert.Single(await db.Set<OutboxRow>().Where(o => o.Json.Contains("\"action\":\"change-many\"")).ToListAsync());
        Assert.Contains("\"count\":2", entry.Json, StringComparison.Ordinal);
        Assert.Contains("\"kind\":\"action\"", entry.Json, StringComparison.Ordinal);
        Assert.True((await RowsAsync(host))["eolent_outbox"] > before["eolent_outbox"]);
    }

    [Fact]
    public async Task One_wrong_record_among_many_changes_nothing_and_every_wrong_one_is_named()
    {
        using var ambient = new Ambient();
        using var host = await ImportHostAsync(this);
        var items = await TicketsAsync(host, "a", "b", "protected");
        var before = await RowsAsync(host);

        var answer = await ChangeManyAsync(host, "apart", [items[0], new BulkItem(items[1].Id, "stale"), items[2], new BulkItem(Guid.NewGuid().ToString(), "x")]);

        Assert.Equal((0, 0), (answer.Changed, answer.Items.Count));
        Assert.Equal(
            ["2 - Eolent.PreconditionFailed", "3 - Eolent.NotFound", "4 - Eolent.NotFound"],
            answer.Errors.Select(static e => $"{e.Row} {e.Field ?? "-"} {e.Code}"));
        Assert.Equal(before, await RowsAsync(host));
        Assert.Equal(["a", "b", "protected"], await SeriesAsync(host));
    }

    [Fact]
    public async Task A_rule_that_two_records_break_together_and_a_wrong_value_are_errors_of_their_rows()
    {
        using var ambient = new Ambient();
        using var host = await ImportHostAsync(this);
        var items = await TicketsAsync(host, "a", "b");
        var before = await RowsAsync(host);

        var same = await ChangeManyAsync(host, "one", items);
        Assert.Equal(["2 - Eolent.Duplicate"], same.Errors.Select(static e => $"{e.Row} {e.Field ?? "-"} {e.Code}"));
        var empty = await ChangeManyAsync(host, string.Empty, items);
        Assert.Equal(["1 name Eolent.Validation.Required", "2 name Eolent.Validation.Required"], empty.Errors.Select(static e => $"{e.Row} {e.Field ?? "-"} {e.Code}"));

        Assert.Equal(before, await RowsAsync(host));
        Assert.Equal(["a", "b"], await SeriesAsync(host));
    }
}
