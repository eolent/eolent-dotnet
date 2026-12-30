using System;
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

/// <content>The import engine on a real database: a ticket is the imported record, its series the key, the code of an account another unique rule and an invoice the linked record.</content>
public abstract partial class BatchContract
{
    private sealed record TicketRow
    {
        public string Code { get; init; } = string.Empty;

        public string? Alias { get; init; }

        public string? Title { get; init; }

        public Guid? PartnerId { get; init; }

        public Guid? ParentId { get; init; }

        public string? ApiKey { get; init; }
    }

#pragma warning disable CA1304, CA1311, CA1862 // The calls are translated to the database.
    private static readonly ImportAction<TicketRow> Tickets = new()
    {
        Module = "billing",
        Entity = "Ticket",
        CollectionPath = "/api/v1/tickets",
        OperationPrefix = "billingTickets",
        ImportPermission = "Billing.Tickets.Import",
        CreatePermission = "Billing.Tickets.Create",
        SecretProperties = ["apiKey"],
        Validate = static r =>
        {
            if (string.IsNullOrEmpty(r.Title))
            {
                throw new EolentValidationException([ValidationItem.Required("/title")]);
            }
        },
        Create = static async (services, row, token) =>
        {
            var db = services.GetRequiredService<BillingContext>();
            var ticket = new Ticket { Series = row.Code };
            ticket.Request("tickets");
            db.Tickets.Add(ticket);
            db.Accounts.Add(new Account { Code = row.Alias ?? "alias-" + row.Code });
            services.GetRequiredService<IOutbox>().Publish("billing.invoice.created", new { row.Code, row.PartnerId, row.ParentId });
            await services.GetRequiredService<IUnitOfWork>().CommitAsync(token);
            return ticket.Id;
        },
        Key = new()
        {
            Property = "code",
            Of = static r => r.Code,
            Find = static async (services, row, token) => await services.GetRequiredService<BillingContext>().Tickets.Where(t => t.Series == row.Code).Select(t => (Guid?)t.Id).FirstOrDefaultAsync(token),
        },
        References =
        [
            new ImportReference
            {
                IdProperty = "partnerId",
                Find = static async (services, names, token) =>
                    [.. (await services.GetRequiredService<BillingContext>().Accounts.Where(a => names.Contains(a.Code.Trim().ToLower())).ToListAsync(token)).Select(a => new ImportMatch(a.Code, a.Id))],
            },
            new ImportReference
            {
                IdProperty = "parentId",
                SelfReference = true,
                Find = static async (services, names, token) =>
                    [.. (await services.GetRequiredService<BillingContext>().Tickets.Where(t => names.Contains(t.Series.Trim().ToLower())).ToListAsync(token)).Select(t => new ImportMatch(t.Series, t.Id))],
            },
        ],
    };

#pragma warning restore CA1304, CA1311, CA1862

    private static async Task<ImportResponse> ImportAsync(ServiceProvider host, bool dryRun, params object[] rows)
    {
        await using var scope = host.CreateAsyncScope();
        var parsed = rows.Select(r => JsonSerializer.SerializeToElement(r)).ToList();
        return await ImportRunner.RunAsync(Tickets, parsed, dryRun, scope.ServiceProvider, JsonSerializerOptions.Web, CancellationToken.None);
    }

    private static object Row(string code, string? partner = null, string? parent = null, string? alias = null, string? title = "t") => new { code, title, partner, parent, alias };

    private static string[] Found(ImportResponse answer) => [.. answer.Errors.Select(e => $"{e.Row} {e.Field ?? "-"} {e.Code}")];

    private static async Task<ServiceProvider> ImportHostAsync(BatchContract contract)
    {
        var host = contract.Host(Guid.NewGuid().ToString());
        await EnsureSeriesAsync(host, "tickets");
        await using var scope = host.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BillingContext>();
        db.Accounts.AddRange(new Account { Code = "Acme" }, new Account { Code = "twin" }, new Account { Code = " Twin" });
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        return host;
    }

    [Fact]
    public async Task A_check_reports_every_wrong_row_and_writes_nothing()
    {
        using var ambient = new Ambient();
        using var host = await ImportHostAsync(this);
        var before = await RowsAsync(host);

        var answer = await ImportAsync(
            host,
            dryRun: true,
            Row("a", partner: "  acme "),
            Row("b", partner: "nobody"),
            Row("c", title: null),
            new { code = "d", title = "t", id = Guid.NewGuid() },
            new { code = "e", title = "t", apiKey = "x" },
            new { code = "f", title = "t", partner = "Acme", partnerId = Guid.NewGuid() },
            Row("g", partner: "twin"),
            new { code = "h", title = "t", partnerId = "not an id" },
            Row("i", parent: "A"));

        Assert.Equal(
            [
                "2 partner Eolent.Validation.UnknownValue",
                "3 title Eolent.Validation.Required",
                "4 id Eolent.Validation.UnknownValue",
                "5 apiKey Eolent.Validation.UnknownValue",
                "6 partner Eolent.Validation.Invalid",
                "7 partner Eolent.Validation.Ambiguous",
                "8 partnerId Eolent.Validation.Invalid",
            ],
            Found(answer));
        Assert.Equal((2, null, 0), (answer.WouldCreate!.Value, answer.Created, answer.Skipped));
        Assert.Equal(before, await RowsAsync(host));
    }

    [Fact]
    public async Task A_property_given_twice_is_one_error_and_a_blank_link_is_left_out()
    {
        using var ambient = new Ambient();
        using var host = await ImportHostAsync(this);
        static JsonElement Raw(string json) => JsonDocument.Parse(json).RootElement;

        var answer = await ImportAsync(
            host,
            dryRun: true,
            Raw("""{ "code": "a", "title": "t", "Title": "u" }"""),
            Raw("""{ "code": "b", "title": "t", "title": "u", "title": "v" }"""),
            Raw("""{ "code": "c", "title": "t", "partner": "Acme", "Partner": "Acme" }"""),
            Raw("""{ "code": "d", "title": "t", "nothing": 1, "Nothing": 2 }"""),
            Raw("""{ "code": "e", "title": "t", "partner": "   " }"""));

        Assert.Equal(["1 Title Eolent.Validation.Invalid", "2 title Eolent.Validation.Invalid", "3 Partner Eolent.Validation.Invalid", "4 Nothing Eolent.Validation.Invalid"], Found(answer));
        Assert.Equal(1, answer.WouldCreate);
    }

    [Fact]
    public async Task Right_rows_are_created_in_order_with_one_import_entry_and_sent_again_are_skipped()
    {
        using var ambient = new Ambient();
        using var host = await ImportHostAsync(this);
        var before = await RowsAsync(host);
        object[] rows = [Row("a", partner: "Acme"), Row("b", parent: " A ")];

        var check = await ImportAsync(host, dryRun: true, rows);
        Assert.Equal((2, 0), (check.WouldCreate!.Value, check.Errors.Count));
        var answer = await ImportAsync(host, dryRun: false, rows);

        Assert.Equal((2, 0, 0), (answer.Created!.Value, answer.Skipped, answer.Errors.Count));
        await using (var scope = host.CreateAsyncScope())
        {
            Assert.Equal(["a", "b"], await scope.ServiceProvider.GetRequiredService<BillingContext>().Tickets.OrderBy(t => t.Counter).Select(t => t.Series).ToListAsync());
        }

        // Two events, two create entries of a ticket and of an account, and the entry of the import.
        Assert.Equal(7, (await RowsAsync(host))["eolent_outbox"] - before["eolent_outbox"]);

        await using (var scope = host.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BillingContext>();
            var entry = Assert.Single(await db.Set<OutboxRow>().Where(o => o.Json.Contains("\"action\":\"import\"")).ToListAsync());
            Assert.Contains("\"count\":2", entry.Json, StringComparison.Ordinal);
            Assert.Contains("\"kind\":\"action\"", entry.Json, StringComparison.Ordinal);
        }

        var again = await ImportAsync(host, dryRun: false, rows);
        Assert.Equal((0, 2, 0), (again.Created!.Value, again.Skipped, again.Errors.Count));
        var checkedAgain = await ImportAsync(host, dryRun: true, rows);
        Assert.Equal((0, 2), (checkedAgain.WouldCreate!.Value, checkedAgain.Skipped));
        var wrong = await ImportAsync(host, dryRun: true, Row("a", partner: "nobody"), Row("b", title: null));
        Assert.Equal(["1 partner Eolent.Validation.UnknownValue", "2 title Eolent.Validation.Required"], Found(wrong));
        Assert.Equal(0, wrong.Skipped);
    }

    [Fact]
    public async Task Keys_that_repeat_and_other_unique_rules_are_errors_of_their_rows_and_nothing_is_created()
    {
        using var ambient = new Ambient();
        using var host = await ImportHostAsync(this);
        var before = await RowsAsync(host);

        var answer = await ImportAsync(host, dryRun: false, Row("a"), Row("b", alias: "Acme"), Row("a"), Row("c", alias: "one"), Row("d", alias: "one"), Row("e", partner: "nobody"));

        Assert.Equal(
            [
                "1 code Eolent.Validation.Duplicate",
                "2 - Eolent.Validation.Duplicate",
                "3 code Eolent.Validation.Duplicate",
                "5 - Eolent.Validation.Duplicate",
                "6 partner Eolent.Validation.UnknownValue",
            ],
            Found(answer));
        Assert.Equal(0, answer.Created);
        Assert.Equal(before, await RowsAsync(host));

        // Two keys are the same exactly when the database says so.
        var cased = await ImportAsync(host, dryRun: true, Row("Key"), Row("key"));
        await using var scope = host.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BillingContext>();
        db.Tickets.Add(new Ticket { Series = "Key" });
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        var same = await db.Tickets.AnyAsync(t => t.Series == "key");
        Assert.Equal(same ? ["1 code Eolent.Validation.Duplicate", "2 code Eolent.Validation.Duplicate"] : [], Found(cased));
    }

    [Fact]
    public async Task The_list_of_errors_is_cut_and_says_so()
    {
        using var ambient = new Ambient();
        using var host = await ImportHostAsync(this);

        var answer = await ImportAsync(host, dryRun: true, [.. Enumerable.Range(0, ImportRunner.MaxErrors + 1).Select(static i => (object)new { nothing = i })]);

        Assert.Equal((ImportRunner.MaxErrors, true, 0), (answer.Errors.Count, answer.ErrorsTruncated, answer.WouldCreate!.Value));
    }
}
