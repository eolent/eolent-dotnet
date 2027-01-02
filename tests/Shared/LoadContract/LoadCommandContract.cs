using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Kernel.Load;
using Eolent.Kernel.Numbering;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Data.LoadContract;

// The commands of a load program.
public abstract partial class LoadContract
{
    private async Task<(int Exit, string Output)> CommandAsync(Host host, Dictionary<string, string>? variables = null, string? typed = null, params string[] args)
    {
        var output = new StringWriter();
        variables ??= [];
        variables.TryAdd("EOLENT_LOAD_KEY", Convert.ToBase64String(new byte[32]));
        var terminal = new LoadTerminal { Output = output, Input = new StringReader(typed ?? string.Empty), Interactive = typed is not null, Variable = variables.GetValueOrDefault };
        string[] all = [.. args, "--mapping", Path.Combine(_folder, "mapping.json"), "--folder", _folder, "--tenant", TenantA.ToString()];
        var exit = await LoadCommandLine.RunAsync(host.Services, all, terminal);
        return (exit, output.ToString());
    }

    [Fact]
    public async Task The_commands_take_a_load_from_a_plan_to_a_close()
    {
        await using var host = await HostAsync();
        await File.WriteAllTextAsync(Path.Combine(_folder, "mapping.json"), Checked);
        Write("clients", Clients(2));
        var bad = Bill(3, 30);
        bad["client_id"] = 9;
        var bill = OneBill();
        Write("bills", [bill, bad]);

        var plan = await CommandAsync(host, args: ["plan"]);

        Assert.Equal(0, plan.Exit);
        Assert.Contains("Sales.Invoice from bills: 2 rows, 1 would be rejected", plan.Output, StringComparison.Ordinal);
        Assert.Contains("Sales.Invoice customerId Eolent.Validation.UnknownValue: 1 (oldshop:bills:3)", plan.Output, StringComparison.Ordinal);
        Assert.Empty(await ReadAsync(host, TenantA, static db => db.Set<LoadMapRow>().ToListAsync()));
        Assert.False(File.Exists(Path.Combine(_folder, "users.csv")));
        var dry = await CommandAsync(host, args: ["run", "--dry-run", "--json"]);
        using (var json = JsonDocument.Parse(dry.Output))
        {
            Assert.True(json.RootElement.GetProperty("dryRun").GetBoolean());
            Assert.Equal(1, json.RootElement.GetProperty("result").GetProperty("rejected").GetArrayLength());
        }

        Assert.Empty(await ReadAsync(host, TenantA, static db => db.Set<LoadMapRow>().ToListAsync()));
        Assert.Equal(0, (await CommandAsync(host, args: ["run"])).Exit);
        var check = await CommandAsync(host, args: ["check"]);
        Assert.Equal(1, check.Exit);
        Assert.Contains("NOT PASSED", check.Output, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(_folder, "report", "report.html")));
        Assert.Contains("did not pass", (await CommandAsync(host, args: ["close", "--confirm"])).Output, StringComparison.Ordinal);

        Write("bills", [bill]);
        await CommandAsync(host, args: ["run"]);
        Assert.Equal(0, (await CommandAsync(host, args: ["check", "--dry-run"])).Exit);
        // A dry check counts for nothing.
        Assert.Contains("no check", (await CommandAsync(host, args: ["close", "--confirm"])).Output, StringComparison.Ordinal);
        Assert.Equal(0, (await CommandAsync(host, args: ["check"])).Exit);
        Assert.Equal(0, (await CommandAsync(host, args: ["close", "--dry-run"])).Exit);
        Assert.Contains("no terminal", (await CommandAsync(host, args: ["close"])).Output, StringComparison.Ordinal);
        // With --json the output is the answer alone; the question goes elsewhere.
        using (var refused = JsonDocument.Parse((await CommandAsync(host, args: ["close", "--json"])).Output))
        {
            Assert.False(refused.RootElement.GetProperty("ok").GetBoolean());
        }

        Assert.Equal(1, (await CommandAsync(host, typed: "no", args: ["close"])).Exit);
        Assert.Equal(0, (await CommandAsync(host, typed: "yes", args: ["close"])).Exit);
        Assert.Equal(1, (await CommandAsync(host, args: ["run"])).Exit);
        Assert.Equal(0, (await CommandAsync(host, args: ["run", "--reopen"])).Exit);
        Assert.Equal(2, (await CommandAsync(host, args: ["check", "--confirm"])).Exit);
    }

    [Fact]
    public async Task A_check_of_a_mapping_without_checks_says_so()
    {
        await using var host = await HostAsync();
        await File.WriteAllTextAsync(Path.Combine(_folder, "mapping.json"), Projects);
        Write("projects", [Old(1, "one")]);
        await CommandAsync(host, args: ["run"]);

        var check = await CommandAsync(host, args: ["check"]);

        Assert.Equal(0, check.Exit);
        Assert.Contains("declares no checks of its own", check.Output, StringComparison.Ordinal);
        Assert.Contains("Not compared by a check:", check.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_plan_says_that_the_store_cannot_raise_a_series_before_a_run_is_refused_for_it()
    {
        await using var host = await HostAsync(configure: static services => services.AddScoped<ISequenceAdmin, StoreThatCannotRaise>());
        await File.WriteAllTextAsync(Path.Combine(_folder, "mapping.json"), WithSeries);
        Write("clients", Clients(1));
        Write("bills", [Bill(1, 1, "INV-7")]);

        var plan = await CommandAsync(host, args: ["plan"]);

        Assert.Contains("cannot raise a series", plan.Output, StringComparison.Ordinal);
        Assert.NotEqual(0, plan.Exit);
    }

    // A field of "later" that names a row further down is filled by the run, so the plan does not count it; only the row without any target stays.
    [Fact]
    public async Task A_plan_counts_only_the_later_references_that_no_row_fills()
    {
        await using var host = await HostAsync();
        Write("clients", [Person(1, referrer: 2), Person(2, referrer: 1), Person(3, referrer: 99)]);
        Write("deals", []);

        var plan = await LoadRunner.PlanAsync(host.Services, new LoadPlanRequest { Mapping = LoadMapping.Parse(People), Source = new FolderLoadSource(_folder), TenantId = TenantA });
        var run = await RunAsync(host, mapping: People);

        Assert.Equal(("referredById", "unresolved", 1), plan.Marked.Where(static m => m.Code == "unresolved").Select(static m => (m.Field, m.Code, m.Count)).Single());
        Assert.Single(run.Marked, static m => m.Code == "unresolved");
    }
}
