using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Eolent.Kernel.Load;
using Eolent.Kernel.Loading;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Data.LoadContract;

// Duplicates and merges (spec/load.md section 10).
public abstract partial class LoadContract
{
    private const string Merging = """
        { "mappingVersion": "1", "source": "oldshop", "timeZone": "UTC",
          "entities": [
            { "target": "Sales.Customer", "from": "clients", "key": ["id"], "fields": { "code": { "column": "code" }, "name": { "column": "first" } } },
            { "target": "Sales.Invoice", "from": "bills", "key": ["id"],
              "fields": { "customerId": { "ref": "Sales.Customer", "column": "client_id" }, "number": { "column": "no" }, "total": { "column": "net" }, "issuedOn": { "value": "2024-01-01" } } }
          ],
          "series": [{ "shape": "INV-{n}", "fields": [{ "entity": "Sales.Invoice", "field": "number" }] }],
          "merge": [{ "entity": "Sales.Customer", "by": [{ "field": "name", "compare": "lettersAndDigits" }] }],
          "checks": [{ "id": "Customers", "kind": "count", "table": "clients", "target": { "entity": "Sales.Customer" } }] }
        """;

    private const string First = "oldshop:clients:1";
    private const string Second = "oldshop:clients:2";

    private string MergeFile => Path.Combine(_folder, "merge.csv");

    // Two entries of one company and another one; each of the two has a bill.
    private static Dictionary<string, object?> Company(int id, string name) => new() { ["id"] = id, ["code"] = $"C{id}", ["first"] = name };

    private void WriteCompanies()
    {
        Write("clients", [Company(1, "Acme s.r.o."), Company(2, "ACME, sro"), Company(3, "Beta")]);
        var bills = new[] { Bill(1, 10, "INV-1"), Bill(2, 20, "INV-2") };
        bills[1]["client_id"] = 2;
        Write("bills", bills);
    }

    private Task<LoadDuplicatesResult> DuplicatesAsync(Host host)
        => LoadRunner.DuplicatesAsync(host.Services, new LoadDuplicatesRequest { Mapping = LoadMapping.Parse(Merging), Source = new FolderLoadSource(_folder), TenantId = TenantA, MergeFile = MergeFile });

    private Task<LoadResult> MergingRunAsync(Host host, string mapping = Merging, bool deleteGone = false, int batchSize = 10)
        => LoadRunner.RunAsync(host.Services, new LoadRequest { Mapping = LoadMapping.Parse(mapping), Source = new FolderLoadSource(_folder), TenantId = TenantA, Key = Key, MergeFile = MergeFile, BatchSize = batchSize, DeleteGone = deleteGone, Confirm = static (_, _) => Task.FromResult(true) });

    private async Task ConfirmAllAsync()
    {
        var lines = await File.ReadAllLinesAsync(MergeFile);
        await File.WriteAllLinesAsync(MergeFile, lines.Select((l, i) => i == 0 ? l : l.Replace(",yes,,", ",yes,yes,", StringComparison.Ordinal).Replace(",no,,", ",no,yes,", StringComparison.Ordinal)));
    }

    // Each customer with the numbers of the bills that point to it.
    private static Task<List<string>> CompaniesAsync(Host host) => ReadAsync(host, TenantA, static async db =>
    {
        var bills = await db.Invoices.AsNoTracking().ToListAsync();
        return (await db.Customers.AsNoTracking().ToListAsync())
            .Select(c => $"{c.Code} {string.Join('+', bills.Where(i => i.CustomerId == c.Id).Select(static i => i.Number).Order(StringComparer.Ordinal))}".TrimEnd())
            .Order(StringComparer.Ordinal).ToList();
    });

    [Fact]
    public async Task Duplicates_are_grouped_into_a_file_and_nothing_is_merged_before_a_person_confirms()
    {
        await using var host = await HostAsync();
        WriteCompanies();

        var found = await DuplicatesAsync(host);

        Assert.Equal(new LoadDuplicatesResult(1, 1), found);
        Assert.Equal(["entity,group,legacyId,survivor,confirmed,name", $"Sales.Customer,g1,{First},yes,,Acme s.r.o.", $"Sales.Customer,g1,{Second},no,,\"ACME, sro\""], await File.ReadAllLinesAsync(MergeFile));
        Assert.Empty(await ReadAsync(host, TenantA, static db => db.Set<LoadMapRow>().ToListAsync()));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(MergeFile));
        }

        // One confirmed line of two is no confirmation.
        await File.WriteAllTextAsync(MergeFile, $"entity,group,legacyId,survivor,confirmed\nSales.Customer,g1,{First},yes,yes\nSales.Customer,g1,{Second},no,\n");
        var run = await MergingRunAsync(host);
        Assert.Equal(0, run.Entries[0].Merged);
        Assert.Equal(new LoadUnconfirmedGroup("Sales.Customer", "g1", 1, 1), Assert.Single(run.UnconfirmedGroups));
        Assert.Equal(["C1 INV-1", "C2 INV-2", "C3"], await CompaniesAsync(host));
    }

    [Fact]
    public async Task A_merged_row_that_cannot_be_loaded_is_rejected_and_listed()
    {
        await using var host = await HostAsync();
        WriteCompanies();
        await DuplicatesAsync(host);
        await ConfirmAllAsync();
        Write("clients", [Company(1, "Acme s.r.o."), new() { ["id"] = 2, ["code"] = "C\u0000", ["first"] = "ACME, sro" }, Company(3, "Beta")]);

        var run = await MergingRunAsync(host);

        Assert.Equal((2, 0, 1), (run.Entries[0].Created, run.Entries[0].Merged, run.Entries[0].Rejected));
        Assert.Equal([$"{Second} code"], run.Rejected.Select(static r => $"{r.LegacyId} {r.Field}"));
        Assert.Equal([Second], (await CheckAsync(host, Merging)).Rejected.Select(static r => r.LegacyId));
    }

    [Fact]
    public async Task A_confirmed_group_becomes_one_record_with_the_children_of_all_and_every_key_in_the_map()
    {
        await using var host = await HostAsync();
        WriteCompanies();
        await DuplicatesAsync(host);
        await ConfirmAllAsync();

        var run = await MergingRunAsync(host);

        Assert.Equal(["C1 INV-1+INV-2", "C3"], await CompaniesAsync(host));
        Assert.Equal((3, 2, 1), (run.Entries[0].Read, run.Entries[0].Created, run.Entries[0].Merged));
        Assert.Equal([$"{Second} merge-difference"], run.Listed.Select(static l => $"{l.LegacyId} {l.Code}"));
        var keys = await ReadAsync(host, TenantA, static db => db.Set<LoadMapRow>().Where(r => r.Entity == "Sales.Customer").ToListAsync());
        Assert.Equal(3, keys.Count);
        var one = keys.Single(r => r.LegacyId == First).NewId;
        Assert.Equal(one, keys.Single(r => r.LegacyId == Second).NewId);
        var report = await CheckAsync(host, Merging);
        Assert.Equal("passed", report.Verdict);
        Assert.Equal((Second, First), Assert.Single(report.Merged.Select(static m => (m.LegacyId, m.Into))));
        Assert.Equal(1, report.Counts[0].Merged);

        // A record that several old rows stand for does not stop a plan of the unique values.
        var plan = await LoadRunner.PlanAsync(host.Services, new LoadPlanRequest { Mapping = LoadMapping.Parse(Merging), Source = new FolderLoadSource(_folder), TenantId = TenantA, MergeFile = MergeFile });
        Assert.Empty(plan.Repeated);

        // Again, and with the file gone: what is merged stays merged and writes nothing.
        File.Delete(MergeFile);
        // One row a page: the merged rows of earlier runs are read page by page.
        var again = await MergingRunAsync(host, batchSize: 1);
        Assert.Equal((2, 0, 1), (again.Entries[0].Unchanged, again.Entries[0].Updated, again.Entries[0].Merged));
        Assert.Equal(["C1 INV-1+INV-2", "C3"], await CompaniesAsync(host));

        // Erasing the record leaves a tombstone for each of its old rows, and neither comes back.
        await ChangeAsync(host, async (services, db) =>
        {
            await services.GetRequiredService<ILoadErasure>().ForgetAsync("Sales.Customer", one, default);
            db.Invoices.RemoveRange(await db.Invoices.Where(i => i.CustomerId == one).ToListAsync());
            db.Customers.Remove(await db.Customers.SingleAsync(c => c.Id == one));
        });
        Assert.Equal(2, await ReadAsync(host, TenantA, static db => db.Set<LoadTombstoneRow>().CountAsync()));
        var after = await MergingRunAsync(host);
        Assert.Equal((2, 0), (after.Entries[0].Erased, after.Entries[0].Created));
        Assert.Equal(["C3"], await CompaniesAsync(host));
    }

    [Fact]
    public async Task A_sum_over_merged_rows_says_how_much_of_the_difference_they_make()
    {
        await using var host = await HostAsync();
        WriteCompanies();
        var mapping = Merging.Replace("\"Sales.Customer\", \"by\": [{ \"field\": \"name\", \"compare\": \"lettersAndDigits\" }]", "\"Sales.Invoice\", \"by\": [{ \"field\": \"number\" }]", StringComparison.Ordinal)
            .Replace("\"checks\": [", "\"checks\": [{ \"id\": \"Billed\", \"kind\": \"sum\", \"table\": \"bills\", \"columns\": [\"net\"], \"target\": { \"entity\": \"Sales.Invoice\", \"field\": \"total\" } }, ", StringComparison.Ordinal);
        var twice = Bill(2, 20, "INV-1");
        Write("bills", [Bill(1, 10, "INV-1"), twice]);
        await File.WriteAllTextAsync(MergeFile, "entity,group,legacyId,survivor,confirmed\nSales.Invoice,g1,oldshop:bills:1,yes,yes\nSales.Invoice,g1,oldshop:bills:2,no,yes\n");
        await MergingRunAsync(host, mapping);

        var report = await CheckAsync(host, mapping);

        var billed = report.Sums.Single(static s => s.Check == "Billed");
        Assert.Equal(("30", "10", "-20", "-20"), (billed.Source, billed.Target, billed.Difference, billed.Merged));
    }

    [Fact]
    public async Task A_reference_to_a_merged_row_whose_survivor_was_erased_says_so()
    {
        await using var host = await HostAsync();
        Write("clients", [Company(1, "Acme s.r.o.")]);
        Write("bills", []);
        await RunAsync(host, mapping: Merging);
        await ChangeAsync(host, static (services, _) =>
            services.GetRequiredService<ILoadErasure>().ForgetAsync("Sales.Customer", Key.IdOf(TenantA, "Sales.Customer", First), default));
        WriteCompanies();
        await DuplicatesAsync(host);
        await ConfirmAllAsync();
        // The merged row is gone from the old data, so it got no tombstone of its own; a bill still names it.
        Write("clients", [Company(1, "Acme s.r.o."), Company(3, "Beta")]);

        var result = await MergingRunAsync(host);

        Assert.Equal(
            ["oldshop:bills:1 customerId Eolent.Load.ReferenceErased", "oldshop:bills:2 customerId Eolent.Load.ReferenceErased"],
            result.Rejected.Select(static r => $"{r.LegacyId} {r.Field} {r.Code}").Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Rows_that_were_loaded_apart_are_not_merged_later_and_that_is_listed()
    {
        await using var host = await HostAsync();
        WriteCompanies();
        await MergingRunAsync(host);
        await DuplicatesAsync(host);
        await ConfirmAllAsync();

        var run = await MergingRunAsync(host);

        Assert.Equal([$"{Second} merge-refused"], run.Listed.Select(static l => $"{l.LegacyId} {l.Code}"));
        Assert.Equal((3, 0), (run.Entries[0].Unchanged, run.Entries[0].Merged));
        Assert.Equal(["C1 INV-1", "C2 INV-2", "C3"], await CompaniesAsync(host));
    }

    [Fact]
    public async Task A_record_that_rows_were_merged_into_is_not_deleted_when_its_own_row_is_gone()
    {
        await using var host = await HostAsync();
        WriteCompanies();
        await DuplicatesAsync(host);
        await ConfirmAllAsync();
        await MergingRunAsync(host);
        Write("clients", [new() { ["id"] = 2, ["code"] = "C2", ["first"] = "ACME, sro" }]);

        var run = await MergingRunAsync(host, deleteGone: true);

        Assert.Contains(run.Listed, static l => l.LegacyId == First && l.Code == "gone");
        Assert.Equal(1, run.DeletedGone);
        Assert.Equal(["C1 INV-1+INV-2"], await CompaniesAsync(host));
    }

    [Fact]
    public async Task What_the_merge_file_says_is_kept_and_read_back_and_a_group_needs_one_survivor()
    {
        await using var host = await HostAsync();
        WriteCompanies();
        // A person renamed the group to something a spreadsheet would run, chose the other row and confirmed; it is kept.
        await File.WriteAllTextAsync(MergeFile, $"\uFEFFentity,group,legacyId,survivor,confirmed\r\nSales.Customer,'=1,{First},no,yes\r\nSales.Customer,'=1,{Second},yes,Yes\r\n");

        Assert.Equal(new LoadDuplicatesResult(1, 0), await DuplicatesAsync(host));

        // The file had no names; it has them now.
        Assert.Equal(["entity,group,legacyId,survivor,confirmed,name", $"Sales.Customer,'=1,{First},no,yes,Acme s.r.o.", $"Sales.Customer,'=1,{Second},yes,Yes,\"ACME, sro\""], await File.ReadAllLinesAsync(MergeFile));
        // A name that a person corrected stays.
        await File.WriteAllTextAsync(MergeFile, (await File.ReadAllTextAsync(MergeFile)).Replace("Acme s.r.o.", "The old Acme", StringComparison.Ordinal));
        var corrected = await File.ReadAllLinesAsync(MergeFile);
        await DuplicatesAsync(host);
        Assert.Equal(corrected, await File.ReadAllLinesAsync(MergeFile));
        await MergingRunAsync(host);
        Assert.Equal(["C2 INV-1+INV-2", "C3"], await CompaniesAsync(host));

        await File.WriteAllTextAsync(MergeFile, $"entity,group,legacyId,survivor,confirmed\nSales.Customer,g1,{First},yes,yes\nSales.Customer,g1,{Second},yes,yes\n");
        Assert.Contains("2 survivors", (await Assert.ThrowsAsync<LoadRefusedException>(() => MergingRunAsync(host))).Message, StringComparison.Ordinal);
    }
}
