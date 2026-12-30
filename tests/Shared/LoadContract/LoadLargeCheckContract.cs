using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Load;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Kernel.Data.LoadContract;

// check asks the database about many ids at once: more than a page of records, and more marked and merged ones than SQL Server takes parameters (2,100).
public abstract partial class LoadContract
{
    private const int ManyRecords = 12_000;
    private const int ManyMarks = 11_000;
    private const int ManyMerged = 2_500;

    [Fact]
    public async Task A_check_of_more_records_than_a_statement_takes_parameters_and_than_a_page_holds()
    {
        await using var host = await HostAsync();
        Write("clients", Clients(5));
        Write("bills", [OneBill()]);
        await RunAsync(host, mapping: Checked);

        // Bills 2 to 12,000 as the run would have made them, written past it; the last 2,500 old clients are merged into as many records.
        await ReadAsync(host, TenantA, async db =>
        {
            var invoice = await db.Invoices.AsNoTracking().SingleAsync();
            var row = await db.Set<LoadMapRow>().AsNoTracking().SingleAsync(static r => r.Entity == "Sales.Invoice");
            var customer = await db.Set<LoadMapRow>().AsNoTracking().FirstAsync(static r => r.Entity == "Sales.Customer");
            db.ChangeTracker.AutoDetectChangesEnabled = false;
            for (var i = 2; i <= ManyRecords; i++)
            {
                var id = Guid.CreateVersion7();
                var copy = (Invoice)db.Entry(invoice).CurrentValues.ToObject();
                db.Entry(copy).Property("Id").CurrentValue = id;
                copy.Number = "INV-" + i.ToString(CultureInfo.InvariantCulture);
                db.Entry(copy).ComplexProperty(static x => x.Terms).CurrentValue = invoice.Terms;
                db.Add(copy);
                db.Add(MapRow(row, "oldshop:bills:" + i.ToString(CultureInfo.InvariantCulture), id, row.State));
                if (i <= ManyMarks)
                {
                    db.Add(new LoadMarkRow { TenantId = TenantA, Entity = "Sales.Invoice", RecordId = id, Code = "defaulted", Field = "number" });
                }

                if (i <= ManyMerged)
                {
                    var survivor = Guid.CreateVersion7();
                    var key = i.ToString(CultureInfo.InvariantCulture);
                    db.Add(MapRow(customer, "oldshop:clients:s" + key, survivor, customer.State));
                    db.Add(MapRow(customer, "oldshop:clients:m" + key, survivor, "merged"));
                }
            }

            db.ChangeTracker.DetectChanges();
            return await db.SaveChangesAsync();
        });

        var report = await LoadRunner.CheckAsync(host.Services, new LoadCheckRequest { Mapping = LoadMapping.Parse(Checked), Source = new Repeated(ManyRecords), TenantId = TenantA });

        Assert.Equal(["0", "0"], report.Sums.Where(static s => s.Check is "Amounts billed" or "Billed per month").Select(static s => s.Difference));
        Assert.Equal(ManyMarks - 1, report.Marked.Count);
        Assert.All(report.Marked, static m => Assert.StartsWith("oldshop:bills:", m.LegacyId, StringComparison.Ordinal));
        Assert.Equal(ManyMerged - 1, report.Merged.Count);
        Assert.All(report.Merged, static m => Assert.Equal(m.LegacyId.Replace(":m", ":s", StringComparison.Ordinal), m.Into));
        Assert.Equal(20, report.Samples.Count(static s => s.Entity == "Sales.Invoice"));
    }

    [Fact]
    public async Task A_report_says_that_it_holds_only_if_nobody_wrote_during_the_check()
    {
        await using var host = await HostAsync();
        Write("clients", Clients(2));
        Write("bills", [OneBill()]);
        await RunAsync(host, mapping: Checked);
        var folder = Path.Combine(_folder, "report");

        var report = await CheckAsync(host, folder: folder);

        Assert.Contains("nobody wrote", report.HoldsIf, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(folder, "report.json")));
        Assert.Equal(report.HoldsIf, json.RootElement.GetProperty("holdsIf").GetString());
        Assert.Contains(report.HoldsIf, await File.ReadAllTextAsync(Path.Combine(folder, "report.html")), StringComparison.Ordinal);
    }

    private static LoadMapRow MapRow(LoadMapRow like, string legacyId, Guid record, string state) => new()
    {
        TenantId = like.TenantId,
        Entity = like.Entity,
        LegacyKey = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(legacyId))),
        LegacyId = legacyId,
        NewId = record,
        Hash = like.Hash,
        Version = like.Version,
        State = state,
        Counted = like.Counted,
    };

    // Five clients, and as many copies of the one bill as asked for.
    private sealed class Repeated(int bills) : ILoadSource, ILoadSnapshot
    {
        public DateTimeOffset ReadAt { get; } = DateTimeOffset.UtcNow;

        public Task<ILoadSnapshot> OpenAsync(CancellationToken cancellationToken) => Task.FromResult<ILoadSnapshot>(this);

        public Task<bool> CanWriteAsync(IReadOnlyList<string> tables, CancellationToken cancellationToken) => Task.FromResult(false);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public async IAsyncEnumerable<object?[]> ReadAsync(LoadRead read, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            var bill = OneBill();
            for (var i = 1; i <= (read.From == "bills" ? bills : 5); i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return
                [
                    .. read.Columns.Select(c => (object?)(c.Name switch
                    {
                        "id" => i,
                        "no" => "INV-" + i.ToString(CultureInfo.InvariantCulture),
                        "issued" => new DateOnly(2024, 3, 5),
                        "net" => 101.50m,
                        "tax" => 0.25m,
                        "client_id" => 1,
                        _ => bill.GetValueOrDefault(c.Name),
                    })),
                ];
            }
        }
    }
}
