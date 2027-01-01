using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Eolent.Kernel.Load;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Data.LoadContract;

public abstract partial class LoadContract
{
    [Fact]
    public async Task An_error_that_stops_a_command_says_what_to_do_and_where_only_when_asked()
    {
        await using var host = await HostAsync();
        WriteSample();
        await File.WriteAllTextAsync(Path.Combine(_folder, "mapping.json"), Mapping);
        await ReadAsync(host, TenantA, static db => db.Database.ExecuteSqlRawAsync("DROP TABLE eolent_load_map"));

        var plain = await CommandAsync(host, args: ["run"]);
        var verbose = await CommandAsync(host, args: ["run", "--verbose"]);

        Assert.Equal((1, 1), (plain.Exit, verbose.Exit));
        Assert.StartsWith("Error: The run stopped: ", plain.Output, StringComparison.Ordinal);
        Assert.Contains("apply the application's migrations", plain.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("   at ", plain.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("Novakova", verbose.Output, StringComparison.Ordinal);
        Assert.Contains("   at ", verbose.Output, StringComparison.Ordinal);
    }

    private Task<LoadPlanReport> PlanUniqueAsync(Host host)
        => LoadRunner.PlanAsync(host.Services, new LoadPlanRequest { Mapping = LoadMapping.Parse(Mapping), Source = new FolderLoadSource(_folder), TenantId = TenantA });

    private static string Told(LoadPlanRepeat r) => $"{r.Entity} {string.Join('+', r.Fields)} {r.Code} {string.Join(' ', r.LegacyIds)} {(r.AlreadyThere ? "there" : "new")}";

    [Fact]
    public async Task A_plan_names_the_rows_that_a_unique_index_will_refuse_and_the_rows_that_refer_to_them()
    {
        await using var host = await HostAsync();
        var clients = Clients(5);
        clients[1]["code"] = " C001 ";
        Write("clients", clients);
        var bills = Bills(6);
        // This one refers to a refused row and lacks a number too: it is not rejected only because of that row.
        bills[5]["no"] = null;
        Write("bills", bills);

        var plan = await PlanUniqueAsync(host);

        Assert.Equal(["Sales.Customer code Eolent.Validation.Duplicate oldshop:clients:1 oldshop:clients:2 new"], plan.Repeated.Select(Told));
        Assert.Equal(
            ["oldshop:bills:1 customerId Eolent.Validation.UnknownValue", "oldshop:bills:6 customerId Eolent.Validation.UnknownValue", "oldshop:clients:2 code Eolent.Validation.Duplicate"],
            plan.Rejected.Select(static r => $"{r.LegacyId} {r.Field} {r.Code}").Order(StringComparer.Ordinal));
        Assert.Equal([(1, 0), (2, 1)], plan.Entries.Select(static e => (e.Rejected, e.ForReferred)));
        Assert.DoesNotContain("C001", string.Join(';', plan.Repeated.Select(Told)) + string.Join(';', plan.Rejected), StringComparison.Ordinal);

        // What the plan said is what the run does.
        var result = await RunAsync(host);
        Assert.Equal(plan.Rejected.Select(static r => r.LegacyId).Order(StringComparer.Ordinal), result.Rejected.Select(static r => r.LegacyId).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_plan_finds_a_value_that_is_there_already_and_not_the_one_a_row_loaded_itself()
    {
        await using var host = await HostAsync();
        var clients = Clients(2);
        Write("clients", clients);
        Write("bills", []);
        await RunAsync(host);

        var again = await PlanUniqueAsync(host);
        Assert.Empty(again.Rejected);
        Assert.Empty(again.Repeated);

        var more = Clients(3);
        more[2]["code"] = "C001";
        Write("clients", more);
        var plan = await PlanUniqueAsync(host);
        Assert.Equal(["Sales.Customer code Eolent.Validation.Duplicate oldshop:clients:1 oldshop:clients:3 new"], plan.Repeated.Select(Told));
        Assert.Equal("oldshop:clients:3", Assert.Single(plan.Rejected).LegacyId);

        // Another tenant holds its own values; a record that the old data no longer has holds its value still.
        Write("clients", more.Skip(2).ToList());
        var gone = await PlanUniqueAsync(host);
        Assert.Equal(["Sales.Customer code Eolent.Validation.Duplicate oldshop:clients:3 there"], gone.Repeated.Select(Told));
    }

    [Theory]
    [InlineData(" C001")]
    [InlineData("C001 ")]
    public async Task A_plan_counts_the_spaces_of_a_value_as_the_index_does(string held)
    {
        await using var host = await HostAsync();
        Write("clients", Clients(1));
        Write("bills", []);
        await RunAsync(host);
        await ReadAsync(host, TenantA, db => db.Customers.ExecuteUpdateAsync(s => s.SetProperty(c => c.Code, held)));

        var clients = Clients(2);
        clients[1]["code"] = "C001";
        Write("clients", clients.Skip(1).ToList());
        var plan = await PlanUniqueAsync(host);
        var result = await RunAsync(host);

        // Which of the two the database counts as C001 differs; what the plan said is what the run does.
        Assert.Equal(result.Rejected.Select(static r => r.LegacyId), plan.Rejected.Select(static r => r.LegacyId));
        Assert.Equal(plan.Rejected.Count, plan.Repeated.Count);
        if (held.StartsWith(' '))
        {
            Assert.Empty(plan.Repeated);
        }
    }

    [Fact]
    public async Task A_plan_says_which_old_rows_a_run_refuses()
    {
        const string First = "A run loads only the first of the old rows that share a value.";
        const string Every = "Where the application holds a value already, a run refuses every old row with it.";
        await using var host = await HostAsync();
        await File.WriteAllTextAsync(Path.Combine(_folder, "mapping.json"), Mapping);
        var clients = Clients(2);
        Write("clients", clients);
        Write("bills", []);
        await RunAsync(host);

        var more = Clients(3);
        more[2]["code"] = "C001";
        Write("clients", more);
        var (_, shared) = await CommandAsync(host, args: "plan");
        Assert.Contains(First, shared, StringComparison.Ordinal);
        Assert.DoesNotContain(Every, shared, StringComparison.Ordinal);

        Write("clients", more.Skip(2).ToList());
        var (_, held) = await CommandAsync(host, args: "plan");
        Assert.Contains(Every, held, StringComparison.Ordinal);
        Assert.DoesNotContain(First, held, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_plan_reads_the_unique_values_that_a_writer_declares_as_the_module_compares_them()
    {
        await using var host = await HostAsync(configure: static services =>
        {
            var registered = services.Single(static d => d.ImplementationInstance is LoadWriter<CreateCustomer>);
            var writer = (LoadWriter<CreateCustomer>)registered.ImplementationInstance!;
            services.Remove(registered);
            services.AddEolentLoadWriter(new LoadWriter<CreateCustomer>
            {
                Module = writer.Module,
                Entity = writer.Entity,
                RecordType = writer.RecordType,
                Create = writer.Create,
                Unique = [new LoadUniqueRule(["name"], "Sales.Customers.NameTaken") { Compare = static name => name.ToUpperInvariant() }],
            });
        });
        var clients = Clients(3);
        clients[1]["last"] = "NOVAKOVA-1";
        Write("clients", clients);
        Write("bills", []);

        var plan = await PlanUniqueAsync(host);

        Assert.Equal(["Sales.Customer name Sales.Customers.NameTaken oldshop:clients:1 oldshop:clients:2 new"], plan.Repeated.Select(Told));
    }
}
