using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Kernel.Load;
using Eolent.Kernel.Loading;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Data.LoadContract;

// The checks, the report and the close (spec/load.md sections 9.5 and 12).
public abstract partial class LoadContract
{
    private const string Checked = """
        { "mappingVersion": "1", "source": "oldshop", "timeZone": "America/Sao_Paulo",
          "entities": [
            { "target": "Sales.Customer", "from": "clients", "key": ["id"], "fields": { "code": { "column": "code" }, "name": { "join": ["first", "last"] } } },
            { "target": "Sales.Invoice", "from": "bills", "key": ["id"],
              "fields": { "customerId": { "ref": "Sales.Customer", "column": "client_id" }, "number": { "column": "no" }, "total": { "sum": ["net", "tax"] }, "issuedOn": { "column": "issued" } } }
          ],
          "checks": [
            { "id": "Customers", "kind": "count", "table": "clients", "target": { "entity": "Sales.Customer" } },
            { "id": "Amounts billed", "kind": "sum", "table": "bills", "columns": ["net", "tax"], "target": { "entity": "Sales.Invoice", "field": "total" } },
            { "id": "Billed per month", "kind": "sum", "table": "bills", "columns": ["bills.net", "tax"], "by": "month(issued)", "target": { "entity": "Sales.Invoice", "field": "total", "by": "issuedOn" }, "expected": "3480.00" }
          ] }
        """;

    // The mapping a hurried person writes: the tax is forgotten.
    private static readonly string Wrong = Checked.Replace("""{ "sum": ["net", "tax"] }""", """{ "column": "net" }""", StringComparison.Ordinal);

    // A bill of the first client, which is the only one there is.
    private static Dictionary<string, object?> OneBill()
    {
        var bill = Bills(1)[0];
        bill["client_id"] = 1;
        return bill;
    }

    private Task<LoadReport> CheckAsync(Host host, string mapping = Checked, string? accepted = null, string? folder = null)
        => LoadRunner.CheckAsync(host.Services, new LoadCheckRequest { Mapping = LoadMapping.Parse(mapping), Source = new FolderLoadSource(_folder), TenantId = TenantA, Accepted = accepted, ReportFolder = folder ?? Path.Combine(_folder, "checked"), ApplicationVersion = "1.2.3" });

    private static Task CloseAsync(Host host, string mapping = Checked, bool confirm = true)
        => LoadRunner.CloseAsync(host.Services, new LoadCloseRequest { Mapping = LoadMapping.Parse(mapping), TenantId = TenantA, Confirm = _ => Task.FromResult(confirm) });

    private static List<string> Differences(LoadReport report) => [.. report.Sums.Where(static s => s.Difference != "0").Select(static s => $"{s.Check} {s.Group} {s.Source} {s.Target} {s.Difference} {s.Accepted}")];

    private static string Acceptance(params object[] lines) => JsonSerializer.Serialize(lines);

    [Fact]
    public async Task A_check_may_name_the_column_of_the_key()
    {
        await using var host = await HostAsync();
        Write("clients", Clients());
        Write("bills", Bills());
        await RunAsync(host, mapping: Checked);

        var mapping = Checked.Replace("""{ "id": "Customers", "kind": "count", "table": "clients",""", """{ "id": "Customers", "kind": "count", "table": "clients", "only": { "column": "id", "in": [1] },""", StringComparison.Ordinal);
        var report = await CheckAsync(host, mapping);

        Assert.Equal(["Customers  1 25 24 False"], Differences(report));
    }

    [Fact]
    public async Task A_right_load_passes_its_check_and_the_report_says_so_in_a_page_and_in_json()
    {
        var logs = new Logs();
        await using var host = await HostAsync(logs: logs);
        Write("clients", Clients());
        Write("bills", Bills());
        await RunAsync(host, mapping: Checked);
        var folder = Path.Combine(_folder, "report");

        var report = await CheckAsync(host, folder: folder);

        Assert.Equal("passed", report.Verdict);
        Assert.Empty(Differences(report));
        Assert.Equal(["Customers 25 25", "Amounts billed 3487.5 3487.5", "Billed per month 2024-03 3487.5 3487.5"],
            report.Sums.Select(static s => $"{s.Check}{(s.Group is null ? string.Empty : " " + s.Group)} {s.Source} {s.Target}"));
        Assert.All(report.Counts, static c => Assert.Equal(c.Read, c.Created + c.Updated + c.Unchanged + c.Kept + c.Merged + c.Rejected + c.LeftOut + c.Deleted + c.Erased));
        Assert.Equal([25, 30], report.Counts.Select(static c => c.Read));
        // Twenty records of each, those with the smallest ids, with what they were and what they are.
        Assert.Equal(40, report.Samples.Count);
        var smallest = (await ReadAsync(host, TenantA, static db => db.Set<LoadMapRow>().Where(r => r.Entity == "Sales.Invoice").Select(r => r.NewId).ToListAsync()))
            .Select(static i => i.ToString()).Order(StringComparer.Ordinal).Take(20);
        var invoices = report.Samples.Where(static s => s.Entity == "Sales.Invoice").ToList();
        Assert.Equal(smallest, invoices.Select(static s => s.Id.ToString()));
        Assert.All(invoices, static s => Assert.Equal(
            decimal.Parse(s.Old["net"]!, CultureInfo.InvariantCulture) + decimal.Parse(s.Old["tax"]!, CultureInfo.InvariantCulture), decimal.Parse(s.New["total"]!, CultureInfo.InvariantCulture)));

        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(folder, "report.json")));
        foreach (var (name, expected) in new[] { ("reportVersion", "1"), ("verdict", "passed"), ("tenantId", TenantA.ToString()), ("applicationVersion", "1.2.3") })
        {
            Assert.Equal(expected, json.RootElement.GetProperty(name).GetString());
        }

        Assert.Equal(64, json.RootElement.GetProperty("mappingFingerprint").GetString()!.Length);
        Assert.Equal("oldshop", json.RootElement.GetProperty("source").GetProperty("name").GetString());
        var html = await File.ReadAllTextAsync(Path.Combine(folder, "report.html"));
        Assert.True(html.IndexOf("PASSED", StringComparison.Ordinal) < html.IndexOf("<table", StringComparison.Ordinal));
        Assert.Contains("personal data", html, StringComparison.Ordinal);
        Assert.Contains("Date: ____", html, StringComparison.Ordinal);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(folder));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(folder, "report.html")));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(folder, "report.json")));
        }

        Assert.DoesNotContain("Novakova", string.Join('\n', logs.Lines), StringComparison.Ordinal);
        Assert.DoesNotContain("oldshop:", string.Join('\n', logs.Lines), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_check_that_writes_no_report_does_not_count_as_passed()
    {
        await using var host = await HostAsync();
        Write("clients", Clients());
        Write("bills", Bills());
        await RunAsync(host, mapping: Checked);

        var report = await LoadRunner.CheckAsync(host.Services, new LoadCheckRequest { Mapping = LoadMapping.Parse(Checked), Source = new FolderLoadSource(_folder), TenantId = TenantA });

        Assert.Equal("passed", report.Verdict);
        Assert.Contains("no check", (await Assert.ThrowsAsync<LoadRefusedException>(() => CloseAsync(host))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_erasure_takes_a_passed_check_away()
    {
        await using var host = await HostAsync();
        Write("clients", Clients());
        Write("bills", Bills());
        await RunAsync(host, mapping: Checked);
        Assert.Equal("passed", (await CheckAsync(host)).Verdict);

        using (AmbientTenantContext.Use(TenantA))
        {
            await using var scope = host.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ILoadErasure>().ForgetAsync("Sales.Invoice", Key.IdOf(TenantA, "Sales.Invoice", "oldshop:bills:1"), default);
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(default);
        }

        Assert.Contains("did not pass", (await Assert.ThrowsAsync<LoadRefusedException>(() => CloseAsync(host))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_check_that_writes_no_report_leaves_an_earlier_pass_if_it_passes_and_takes_it_away_if_it_fails()
    {
        await using var host = await HostAsync();
        Write("clients", Clients());
        Write("bills", Bills());
        await RunAsync(host, mapping: Checked);
        Task<LoadReport> Unwritten(string mapping) => LoadRunner.CheckAsync(host.Services, new LoadCheckRequest { Mapping = LoadMapping.Parse(mapping), Source = new FolderLoadSource(_folder), TenantId = TenantA });
        Assert.Equal("passed", (await CheckAsync(host)).Verdict);

        // A failed one takes the pass away, although it wrote nothing.
        var bills = Bills();
        bills.RemoveAt(0);
        Write("bills", bills);
        Assert.Equal("failed", (await Unwritten(Checked)).Verdict);
        Assert.Contains("did not pass", (await Assert.ThrowsAsync<LoadRefusedException>(() => CloseAsync(host))).Message, StringComparison.Ordinal);

        Write("bills", Bills());
        Assert.Equal("passed", (await CheckAsync(host)).Verdict);
        // A passed one records nothing: close still goes by the check before, and by its mapping.
        Assert.Equal("passed", (await Unwritten(Checked + " ")).Verdict);
        Assert.Contains("mapping", (await Assert.ThrowsAsync<LoadRefusedException>(() => CloseAsync(host, Checked + " "))).Message, StringComparison.Ordinal);
        await CloseAsync(host);
    }

    [Fact]
    public async Task A_check_whose_report_cannot_be_written_does_not_count_as_passed()
    {
        await using var host = await HostAsync();
        Write("clients", Clients());
        Write("bills", Bills());
        await RunAsync(host, mapping: Checked);
        // A file where the folder of the report would be.
        var taken = Path.Combine(_folder, "taken");
        await File.WriteAllTextAsync(taken, "x");

        await Assert.ThrowsAnyAsync<Exception>(() => CheckAsync(host, folder: taken));
        Assert.Contains("did not pass", (await Assert.ThrowsAsync<LoadRefusedException>(() => CloseAsync(host))).Message, StringComparison.Ordinal);

        Assert.Equal("passed", (await CheckAsync(host, folder: Path.Combine(_folder, "report"))).Verdict);
        await CloseAsync(host);
    }

    [Fact]
    public async Task A_mapping_made_wrong_on_purpose_fails_the_check_with_the_sum_that_shows_it()
    {
        await using var host = await HostAsync();
        Write("clients", Clients());
        Write("bills", Bills());
        await RunAsync(host, mapping: Wrong);
        var folder = Path.Combine(_folder, "report");

        var report = await CheckAsync(host, Wrong, folder: folder);

        Assert.Equal("failed", report.Verdict);
        Assert.Equal(["Amounts billed  3487.5 3480 -7.5 False", "Billed per month 2024-03 3487.5 3480 -7.5 False"], Differences(report));
        var html = await File.ReadAllTextAsync(Path.Combine(folder, "report.html"));
        Assert.Contains("NOT PASSED", html, StringComparison.Ordinal);
        Assert.Contains("<td>-7.5</td><td>0</td><td>DOES NOT AGREE</td>", html, StringComparison.Ordinal);
        await Assert.ThrowsAsync<LoadRefusedException>(() => CloseAsync(host, Wrong));

        // A person accepts it: the exact amount of each group, with a reason. Another amount accepts nothing.
        var other = await CheckAsync(host, Wrong, Acceptance(new { check = "Amounts billed", difference = "-7.50", reason = "tax is no longer kept" },
            new { check = "Billed per month", group = "2024-03", difference = "-7.4", reason = "old" }));
        Assert.Equal("failed", other.Verdict);
        Assert.Equal("Billed per month", Assert.Single(other.Listed, static l => l.Code == "unused-acceptance").Entity);
        var accepted = await CheckAsync(host, Wrong, Acceptance(new { check = "Amounts billed", difference = "-7.5", reason = "tax is no longer kept" },
            new { check = "Billed per month", group = "2024-03", difference = "-7.5", reason = "tax is no longer kept" }));
        Assert.Equal("passed", accepted.Verdict);
        Assert.Empty(accepted.Listed);
        await CloseAsync(host, Wrong);
    }

    [Fact]
    public async Task A_rejected_row_and_a_conflict_fail_the_check_until_each_is_accepted()
    {
        await using var host = await HostAsync();
        Write("clients", Clients(2));
        Write("bills", [Bill(1, 10), Bill(2, 20, issued: "not a date")]);
        const string mapping = """
            { "mappingVersion": "1", "source": "oldshop", "timeZone": "UTC",
              "entities": [
                { "target": "Sales.Customer", "from": "clients", "key": ["id"], "fields": { "code": { "column": "code" }, "name": { "column": "first" } } },
                { "target": "Sales.Invoice", "from": "bills", "key": ["id"],
                  "fields": { "customerId": { "ref": "Sales.Customer", "column": "client_id" }, "number": { "column": "no" }, "total": { "column": "net" }, "issuedOn": { "column": "issued", "default": "2000-01-01" } } } ] }
            """;
        await RunAsync(host, mapping: mapping);
        await ChangeAsync(host, static async (_, db) => (await db.Customers.SingleAsync(c => c.Code == "C001")).Name = "person");
        var clients = Clients(2);
        clients[0]["first"] = "Old";
        Write("clients", clients);
        await RunAsync(host, mapping: mapping);

        var report = await CheckAsync(host, mapping);

        Assert.Equal("failed", report.Verdict);
        Assert.Equal("oldshop:bills:2", Assert.Single(report.Rejected).LegacyId);
        Assert.Equal("oldshop:clients:1", Assert.Single(report.Conflicts).LegacyId);
        var code = report.Rejected[0].Code;
        var conflict = new { entity = "Sales.Customer", legacyId = "oldshop:clients:1", reason = "ours is right" };

        // A rejected row is accepted only by a line with the code of its rejection.
        var without = await CheckAsync(host, mapping, Acceptance(new { entity = "Sales.Invoice", legacyId = "oldshop:bills:2", reason = "typed again by hand" }, conflict));
        var other = await CheckAsync(host, mapping, Acceptance(new { entity = "Sales.Invoice", legacyId = "oldshop:bills:2", code = code + ".Other", reason = "typed again by hand" }, conflict));
        foreach (var refused in new[] { without, other })
        {
            Assert.Equal("failed", refused.Verdict);
            Assert.False(Assert.Single(refused.Rejected).Accepted);
            Assert.Equal("oldshop:bills:2", Assert.Single(refused.Listed, static l => l.Code == "unused-acceptance").LegacyId);
        }

        var accepted = await CheckAsync(host, mapping, Acceptance(new { entity = "Sales.Invoice", legacyId = "oldshop:bills:2", code, reason = "typed again by hand" }, conflict));
        Assert.Equal("passed", accepted.Verdict);
        Assert.True(Assert.Single(accepted.Rejected).Accepted);
    }

    [Fact]
    public async Task A_close_needs_a_passed_check_after_the_last_run_and_a_yes_and_a_closed_load_needs_to_be_reopened()
    {
        await using var host = await HostAsync();
        Write("clients", Clients(1));
        Write("bills", [OneBill()]);
        await Assert.ThrowsAsync<LoadRefusedException>(() => CloseAsync(host));
        await Assert.ThrowsAsync<LoadRefusedException>(() => CheckAsync(host));
        await RunAsync(host, mapping: Checked);
        Assert.Contains("no check", (await Assert.ThrowsAsync<LoadRefusedException>(() => CloseAsync(host))).Message, StringComparison.Ordinal);
        Assert.Equal("passed", (await CheckAsync(host)).Verdict);
        await RunAsync(host, mapping: Checked);
        Assert.Contains("no check", (await Assert.ThrowsAsync<LoadRefusedException>(() => CloseAsync(host))).Message, StringComparison.Ordinal);
        await CheckAsync(host);
        Assert.Contains("mapping", (await Assert.ThrowsAsync<LoadRefusedException>(() => CloseAsync(host, Checked + " "))).Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<LoadRefusedException>(() => CloseAsync(host, confirm: false));

        await CloseAsync(host);

        Assert.Contains("closed", (await Assert.ThrowsAsync<LoadRefusedException>(() => RunAsync(host, mapping: Checked))).Message, StringComparison.Ordinal);
        await LoadRunner.RunAsync(host.Services, new LoadRequest { Mapping = LoadMapping.Parse(Checked), Source = new FolderLoadSource(_folder), TenantId = TenantA, Key = Key, Reopen = true });
        await RunAsync(host, mapping: Checked);
    }

    [Fact]
    public async Task A_close_raises_the_series_above_the_old_numbers_again()
    {
        await using var host = await HostAsync();
        Write("clients", Clients(1));
        Write("bills", [Bill(1, 10, "INV-41")]);
        await RunAsync(host, mapping: WithSeries);
        Assert.Equal("passed", (await CheckAsync(host, WithSeries)).Verdict);
        await ChangeAsync(host, static async (_, db) => await db.Database.ExecuteSqlRawAsync("DELETE FROM eolent_sequences"));

        await CloseAsync(host, WithSeries);

        Assert.Equal("42", await NextNumberAsync(host));
    }

    // Checks of the customers only, as a person leaves an entry of an add-on that they wrote by hand: the invoices are named by none.
    private static readonly string Unnamed = Checked[..Checked.IndexOf("\"checks\"", StringComparison.Ordinal)].Replace("""{ "sum": ["net", "tax"] }""", """{ "column": "net" }""", StringComparison.Ordinal)
        + """ "checks": [ { "id": "Customers", "kind": "count", "table": "clients", "target": { "entity": "Sales.Customer" } } ] }""";

    [Fact]
    public async Task An_entity_that_no_check_names_is_compared_by_its_rows_numbers_and_values_and_the_report_says_so()
    {
        await using var host = await HostAsync();
        Write("clients", Clients());
        Write("bills", Bills());
        await RunAsync(host, mapping: Unnamed);
        var folder = Path.Combine(_folder, "unnamed");

        var report = await CheckAsync(host, Unnamed, folder: folder);

        Assert.Equal("passed", report.Verdict);
        var entity = Assert.Single(report.NotCompared);
        Assert.Equal("Sales.Invoice", entity.Entity);
        Assert.Equal(["total"], entity.Summed);
        Assert.Contains("total", entity.Values);
        var sums = report.Sums.Select(static s => $"{s.Check} {s.Source} {s.Target}").ToList();
        Assert.Equal(["Customers 25 25", "rows:Sales.Invoice 30 30", "sum:Sales.Invoice.total 3480 3480"], sums.Where(static s => !s.StartsWith("values:", StringComparison.Ordinal)));
        Assert.Contains("values:Sales.Invoice.total 30 30", sums);
        Assert.All(report.Sums, static s => Assert.Equal(s.Source, s.Target));
        var html = await File.ReadAllTextAsync(Path.Combine(folder, "report.html"));
        Assert.Contains("PASSED: what was compared agrees", html, StringComparison.Ordinal);
        Assert.Contains("No check compares Sales.Invoice", html, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(folder, "report.json")));
        Assert.Equal("Sales.Invoice", json.RootElement.GetProperty("notCompared")[0].GetProperty("entity").GetString());
    }

    [Fact]
    public async Task A_row_without_a_record_of_an_entity_that_no_check_names_fails_until_it_is_accepted()
    {
        await using var host = await HostAsync();
        Write("clients", Clients());
        Write("bills", Bills());
        await RunAsync(host, mapping: Unnamed);
        // A bill that came after the run.
        Write("bills", Bills(Invoices + 1));

        var report = await CheckAsync(host, Unnamed);

        Assert.Equal("failed", report.Verdict);
        Assert.Equal(["rows:Sales.Invoice  31 30 -1 False", "sum:Sales.Invoice.total  3611.5 3480 -131.5 False"], Differences(report));

        var accepted = Acceptance(
            new { check = "rows:Sales.Invoice", difference = "-1", reason = "entered after the switch" },
            new { check = "sum:Sales.Invoice.total", difference = "-131.5", reason = "entered after the switch" });
        Assert.Equal("passed", (await CheckAsync(host, Unnamed, accepted)).Verdict);
    }

    [Fact]
    public async Task A_value_that_was_changed_in_a_record_of_an_entity_that_no_check_names_fails_the_check()
    {
        await using var host = await HostAsync();
        Write("clients", Clients());
        Write("bills", Bills());
        await RunAsync(host, mapping: Unnamed);
        // The old row says another amount than it did when it was loaded.
        var bills = Bills();
        bills[0]["net"] = 999999;
        Write("bills", bills);

        var report = await CheckAsync(host, Unnamed);

        Assert.Equal("failed", report.Verdict);
        var sum = Assert.Single(report.Sums, static s => s.Check == "values:Sales.Invoice.total");
        Assert.Equal(("30", "29"), (sum.Source, sum.Target));
        var listed = Assert.Single(report.Listed, static l => l.Code == "value-differs");
        Assert.Equal("total", listed.Field);
    }

    [Fact]
    public async Task A_text_that_the_module_stores_in_another_form_is_compared_in_that_form()
    {
        await using var host = await HostAsync();
        Write("clients", Clients());
        Write("bills", Bills());
        await RunAsync(host, mapping: Unnamed);
        // The old row writes the same number with punctuation, which the writer says the module does not keep.
        var bills = Bills();
        bills[0]["no"] = string.Join('.', bills[0]["no"]!.ToString()!.ToCharArray());
        Write("bills", bills);

        var report = await CheckAsync(host, Unnamed);

        Assert.Equal("passed", report.Verdict);
        var sum = Assert.Single(report.Sums, static s => s.Check == "values:Sales.Invoice.number");
        Assert.Equal(("30", "30"), (sum.Source, sum.Target));
    }

    [Fact]
    public async Task A_value_that_the_record_does_not_hold_is_compared_with_what_the_writer_reads_and_a_record_it_cannot_tell_of_is_left_out()
    {
        // The writer reads the number elsewhere: it has nothing to tell of the first invoice, and reads another number for the second.
        var read = new LoadValueRead("number", static async (services, ids, cancellationToken) =>
        {
            var numbers = await services.GetRequiredService<LoadContext>().Invoices.AsNoTracking().Where(i => ids.Contains(i.Id)).ToDictionaryAsync(static i => i.Id, static i => i.Number, cancellationToken);
            return numbers.Where(static n => n.Value != "INV-1").ToDictionary(static n => n.Key, static n => (object?)(n.Value == "INV-2" ? "another" : n.Value));
        });
        await using var host = await HostAsync(invoiceReads: [read]);
        Write("clients", Clients());
        Write("bills", Bills());
        await RunAsync(host, mapping: Unnamed);

        var report = await CheckAsync(host, Unnamed);

        var sum = Assert.Single(report.Sums, static s => s.Check == "values:Sales.Invoice.number");
        Assert.Equal(("29", "28"), (sum.Source, sum.Target));
        var entity = Assert.Single(report.NotCompared);
        Assert.Equal(new LoadReportSkipped("number", 1), Assert.Single(entity.Skipped));
        Assert.Equal("number", Assert.Single(report.Listed, static l => l.Code == "value-differs").Field);
    }

    [Fact]
    public async Task A_field_of_which_the_writer_can_tell_nothing_for_any_record_is_listed_as_not_compared()
    {
        var read = new LoadValueRead("number", static (_, _, _) => Task.FromResult<IReadOnlyDictionary<Guid, object?>>(new Dictionary<Guid, object?>()));
        await using var host = await HostAsync(invoiceReads: [read]);
        Write("clients", Clients());
        Write("bills", Bills());
        await RunAsync(host, mapping: Unnamed);

        var report = await CheckAsync(host, Unnamed);

        var entity = Assert.Single(report.NotCompared);
        Assert.Contains("number", entity.Uncompared);
        Assert.Equal(new LoadReportSkipped("number", Invoices), Assert.Single(entity.Skipped));
        Assert.DoesNotContain(report.Sums, static s => s.Check == "values:Sales.Invoice.number");
    }

    [Fact]
    public async Task An_entity_that_a_check_in_code_says_it_compares_is_not_listed()
    {
        await using var host = await HostAsync(configure: static services => services.AddEolentLoadCheck("Bills", static (_, _, _) => Task.FromResult<IReadOnlyList<LoadCheckSum>>([]), ["Sales.Invoice"]));
        Write("clients", Clients());
        Write("bills", Bills());
        await RunAsync(host, mapping: Unnamed);

        var report = await CheckAsync(host, Unnamed);

        Assert.Empty(report.NotCompared);
        Assert.Equal(["Customers"], report.Sums.Select(static s => s.Check));
    }

    [Fact]
    public async Task A_check_in_code_that_says_it_compares_an_entity_that_no_module_declares_is_refused()
    {
        await using var host = await HostAsync(configure: static services => services.AddEolentLoadCheck("Bills", static (_, _, _) => Task.FromResult<IReadOnlyList<LoadCheckSum>>([]), ["Sales.Invoices"]));
        Write("clients", Clients());
        Write("bills", Bills());
        await RunAsync(host, mapping: Unnamed);

        var refused = await Assert.ThrowsAsync<LoadRefusedException>(() => CheckAsync(host, Unnamed));

        Assert.Contains("Sales.Invoices, which no installed module declares", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_check_in_code_is_judged_like_any_other()
    {
        await using var host = await HostAsync(configure: static services => services.AddEolentLoadCheck("Stored balance", static (_, _, _) => Task.FromResult<IReadOnlyList<LoadCheckSum>>([new("north", 10m, 12.5m)])));
        Write("clients", Clients(1));
        Write("bills", [OneBill()]);
        await RunAsync(host, mapping: Checked);

        var report = await CheckAsync(host);

        Assert.Equal("failed", report.Verdict);
        Assert.Contains("Stored balance north 10 12.5 2.5 False", Differences(report));
        Assert.Equal("passed", (await CheckAsync(host, accepted: Acceptance(new { check = "Stored balance", group = "north", difference = "2.5", reason = "rounding of the old system" },
            new { check = "Billed per month", group = "2024-03", difference = "-3378.75", reason = "unused" }))).Verdict);
    }

    [Fact]
    public async Task A_new_value_of_a_sum_that_is_not_a_number_is_counted_apart_and_not_as_zero_alone()
    {
        await using var host = await HostAsync();
        Write("clients", Clients(1));
        Write("bills", [OneBill()]);
        await RunAsync(host, mapping: Checked);
        var text = Checked.Replace("""
            "columns": ["net", "tax"], "target": { "entity": "Sales.Invoice", "field": "total" }
            """.Trim(), """
            "columns": ["id"], "target": { "entity": "Sales.Invoice", "field": "number" }
            """.Trim(), StringComparison.Ordinal);

        // Without "by" the report names no group, so the second line is the count of the unreadable values.
        Assert.Equal(["Amounts billed  1 0 -1 False", "Amounts billed  0 1 1 False"], Differences(await CheckAsync(host, text)).Where(static line => line.StartsWith("Amounts billed ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_check_that_records_nothing_takes_a_pass_away_when_it_fails()
    {
        await using var host = await HostAsync();
        Write("clients", Clients());
        Write("bills", Bills());
        await RunAsync(host, mapping: Checked);
        Assert.Equal("passed", (await CheckAsync(host)).Verdict);

        Write("bills", Bills()[..^1]);
        var dry = await LoadRunner.CheckAsync(host.Services, new LoadCheckRequest { Mapping = LoadMapping.Parse(Checked), Source = new FolderLoadSource(_folder), TenantId = TenantA, Record = false });
        Assert.Equal("failed", dry.Verdict);

        var refused = await Assert.ThrowsAsync<LoadRefusedException>(() => CloseAsync(host));
        Assert.Contains("did not pass", refused.Message, StringComparison.Ordinal);
        await File.WriteAllTextAsync(Path.Combine(_folder, "mapping.json"), Checked);
        var (_, said) = await CommandAsync(host, args: ["check", "--dry-run"]);
        Assert.Contains("a pass of an earlier check no longer counts", said, StringComparison.Ordinal);

        // A recorded check that passes records a pass again.
        Write("bills", Bills());
        Assert.Equal("passed", (await CheckAsync(host)).Verdict);
        await CloseAsync(host);
    }

    [Fact]
    public async Task A_check_that_names_a_secret_column_is_refused()
    {
        await using var host = await HostAsync();
        Write("clients", Clients(1));
        Write("bills", [OneBill()]);
        await RunAsync(host, mapping: Checked);

        await Assert.ThrowsAsync<LoadRefusedException>(() => CheckAsync(host, Checked.Replace("\"columns\": [\"net\", \"tax\"]", "\"columns\": [\"password\"]", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_reference_without_a_target_is_reported_by_the_check_and_does_not_block_the_close()
    {
        await using var host = await HostAsync();
        Write("clients", [Person(1), Person(3, referrer: 99)]);
        Write("deals", []);
        await RunAsync(host, mapping: People);

        var report = await CheckAsync(host, People);

        Assert.Equal("passed", report.Verdict);
        Assert.Equal("oldshop:clients:3 referredById unresolved", Assert.Single(report.Marked.Select(static m => $"{m.LegacyId} {m.Field} {m.Code}")));
        await CloseAsync(host, People);
        await Assert.ThrowsAsync<LoadRefusedException>(() => RunAsync(host, mapping: People));
    }

    // A batch is written as one; when a row of it fails, it is written again row by row, and what came before the row is there once.
    [Fact]
    public async Task A_row_that_fails_inside_a_batch_leaves_the_rows_before_it_written_exactly_once()
    {
        const string Value = "Novakova-value-of-the-row";
        using var logs = new Logs();
        await using var host = await HostAsync(logs: logs);
        WriteSample();
        var calls = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        host.Switches.Before = code =>
        {
            calls.AddOrUpdate(code, 1, static (_, n) => n + 1);
            return code == "INV-5" ? throw new ArgumentException($"The value '{Value}' is not allowed.", Value) : Task.CompletedTask;
        };

        var result = await RunAsync(host, batchSize: 10);

        Assert.Equal(2, calls["INV-4"]);
        var rejected = Assert.Single(result.Rejected);
        Assert.Equal(("Sales.Invoice", "oldshop:bills:5", "Eolent.Validation.Invalid"), (rejected.Entity, rejected.LegacyId, rejected.Code));
        Assert.DoesNotContain(Value, JsonSerializer.Serialize(result), StringComparison.Ordinal);
        Assert.DoesNotContain(logs.Lines, static line => line.Contains(Value, StringComparison.Ordinal));
        var (customers, invoices, mapped) = await ReadAsync(host, TenantA, async db => (
            await db.Customers.AsNoTracking().ToListAsync(),
            await db.Invoices.AsNoTracking().ToListAsync(),
            await db.Set<LoadMapRow>().AsNoTracking().CountAsync()));
        Assert.Equal((Customers, Invoices - 1, Customers + Invoices - 1), (customers.Count, invoices.Count, mapped));
        // What each invoice adds to its customer is added once.
        Assert.Equal(invoices.Sum(static i => i.Total), customers.Sum(static c => c.InvoiceTotal));
        Assert.Equal((Customers, Invoices - 1), (await CountedAsync(host, "Sales.Customer"), await CountedAsync(host, "Sales.Invoice")));
    }

    // An ArgumentException of a module outside a row stops the run or the check; what it says stays where it was thrown.
    [Fact]
    public async Task No_text_of_an_exception_of_a_module_reaches_the_failure_of_a_run_or_a_check()
    {
        const string Value = "Novakova-value-of-the-row";
        using var logs = new Logs();
        await using var host = await HostAsync(logs: logs, configure: static services => services.AddEolentLoadCheck("Broken", static (_, _, _) => throw new ArgumentException($"The value '{Value}' is not allowed.", Value)));
        WriteSample();
        host.Switches.Rebuilding = static () => throw new ArgumentException($"The value '{Value}' is not allowed.", Value);

        var run = await Assert.ThrowsAsync<LoadFailedException>(() => RunAsync(host));
        host.Switches.Rebuilding = null;
        await RunAsync(host);
        var check = await Assert.ThrowsAsync<LoadFailedException>(() => CheckAsync(host));

        foreach (var failure in new[] { run, check })
        {
            Assert.Contains("ArgumentException", failure.Message, StringComparison.Ordinal);
            Assert.Null(failure.InnerException);
            Assert.DoesNotContain(Value, failure.ToString(), StringComparison.Ordinal);
        }

        Assert.DoesNotContain(logs.Lines, static line => line.Contains(Value, StringComparison.Ordinal));
    }
}
