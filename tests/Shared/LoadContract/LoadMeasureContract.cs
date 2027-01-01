using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Load;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Data.LoadContract;

// Time and memory of the commands over a large old database, each run for real (build/measure-load.sh). A tenth as many customers as invoices, fifty users, a series for the invoice numbers, four invoices in five paid.
public abstract partial class LoadContract
{
    private const string Measured = """
        { "mappingVersion": "1", "source": "oldshop", "timeZone": "America/Sao_Paulo",
          "users": { "from": "staff", "key": "id", "email": "email" },
          "series": [{ "shape": "INV-{n}", "fields": [{ "entity": "Sales.Invoice", "field": "number" }] }],
          "merge": [{ "entity": "Sales.Customer", "by": [{ "field": "name", "compare": "lettersAndDigits" }] }],
          "entities": [
            { "target": "Sales.Customer", "from": "clients", "key": ["id"], "fields": { "code": { "column": "code" }, "name": { "join": ["first", "last"] }, "sellerId": { "user": "seller" } } },
            { "target": "Sales.Invoice", "from": "bills", "key": ["id"],
              "fields": { "customerId": { "ref": "Sales.Customer", "column": "client_id" }, "number": { "column": "no" }, "total": { "column": "total" }, "issuedOn": { "column": "issued" }, "paidAt": { "column": "paid" }, "sellerId": { "user": "seller" } } }
          ],
          "checks": [
            { "id": "Customers", "kind": "count", "table": "clients", "target": { "entity": "Sales.Customer" } },
            { "id": "Invoices", "kind": "count", "table": "bills", "target": { "entity": "Sales.Invoice" } },
            { "id": "Billed per month", "kind": "sum", "table": "bills", "columns": ["total"], "by": "month(issued)", "target": { "entity": "Sales.Invoice", "field": "total", "by": "issuedOn" } }
          ] }
        """;

    protected const int MeasuredUsers = 50;

    // The tables clients, bills and staff are in the source: customers rows of clients, ten times as many of bills.
    protected async Task MeasureAsync(ILoadSource source, Action<string> say)
    {
        await using var host = await HostAsync();
        var users = host.Services.GetRequiredService<Users>();
        for (var i = 1; i <= MeasuredUsers; i++)
        {
            users.All.Add((TenantA, Guid.CreateVersion7(), FormattableString.Invariant($"user{i}@example.com")));
        }

        var mapping = LoadMapping.Parse(Measured);
        var usersFile = Path.Combine(_folder, "users.csv");
        var mergeFile = Path.Combine(_folder, "merge.csv");
        LoadRequest Request(string[]? overwrite = null) => new() { Mapping = mapping, Source = source, TenantId = TenantA, Key = Key, UsersFile = usersFile, MergeFile = mergeFile, Overwrite = overwrite ?? [], Confirm = static (_, _) => Task.FromResult(false) };

        async Task<string> Run(string[]? overwrite = null)
        {
            var result = await LoadRunner.RunAsync(host.Services, Request(overwrite));
            return string.Join(", ", result.Entries.Select(static e => FormattableString.Invariant($"{e.Entity} {e.Read} read {e.Created} created {e.Unchanged} unchanged {e.Rejected} rejected")));
        }

        await MeasuredAsync(say, "plan", async () =>
        {
            var plan = await LoadRunner.PlanAsync(host.Services, new LoadPlanRequest { Mapping = mapping, Source = source, TenantId = TenantA, UsersFile = usersFile, MergeFile = mergeFile });
            return FormattableString.Invariant($"{plan.Entries.Sum(static e => e.Read)} read, {plan.Rejected.Count} rejected, {plan.Problems.Count} problems");
        });
        await MeasuredAsync(say, "first run", () => Run());
        await MeasuredAsync(say, "second run", () => Run());
        await MeasuredAsync(say, "check", async () =>
        {
            var report = await LoadRunner.CheckAsync(host.Services, new LoadCheckRequest { Mapping = mapping, Source = source, TenantId = TenantA, ReportFolder = Path.Combine(_folder, "report") });
            return report.Verdict;
        });
        await MeasuredAsync(say, "duplicates", async () =>
        {
            var found = await LoadRunner.DuplicatesAsync(host.Services, new LoadDuplicatesRequest { Mapping = mapping, Source = source, TenantId = TenantA, MergeFile = mergeFile });
            return FormattableString.Invariant($"{found.Groups} groups");
        });

        // A person changes one customer in a hundred; the run counts them, asks, and here is told no.
        await ReadAsync(host, TenantA, static db => db.Database.ExecuteSqlRawAsync("""UPDATE "Customers" SET "Version" = 'by-a-person' WHERE right("Code", 2) = '00'"""));
        await MeasuredAsync(say, "counting pass of a run with overwrite", async () =>
        {
            try
            {
                await Run(["Sales.Customer"]);
                return "nothing to confirm";
            }
            catch (LoadRefusedException refused)
            {
                return refused.Message;
            }
        });
    }

    // Peaks are of the whole process, the runtime and the test host with it; the heap is what .NET holds, garbage not yet collected with it.
    private static async Task MeasuredAsync(Action<string> say, string what, Func<Task<string>> work)
    {
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        using var process = Process.GetCurrentProcess();
        var before = process.WorkingSet64;
        var (peak, heap) = (before, GC.GetTotalMemory(false));
        using var stop = new CancellationTokenSource();
        var watch = new Thread(() =>
        {
            using var own = Process.GetCurrentProcess();
            while (!stop.IsCancellationRequested)
            {
                own.Refresh();
                peak = Math.Max(peak, own.WorkingSet64);
                heap = Math.Max(heap, GC.GetTotalMemory(false));
                Thread.Sleep(100);
            }
        });
        watch.Start();
        var cpu = process.TotalProcessorTime;
        var clock = Stopwatch.StartNew();
        var outcome = await work();
        clock.Stop();
        await stop.CancelAsync();
        watch.Join();
        process.Refresh();
        var spent = (process.TotalProcessorTime - cpu).TotalSeconds;
        say(string.Create(CultureInfo.InvariantCulture, $"{what}: {clock.Elapsed.TotalSeconds:0.0} s ({spent:0.0} s of processor), process {before >> 20} MB before, {peak >> 20} MB at its peak, heap {heap >> 20} MB at its peak ({outcome})"));
    }
}
