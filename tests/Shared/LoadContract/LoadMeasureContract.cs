using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Load;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Kernel.Data.LoadContract;

// Time and memory of check and duplicates over a large load (build/measure-load.sh). The records and the map are written by SQL, not by a run.
public abstract partial class LoadContract
{
    private const string MeasureDuplicates = """
        { "mappingVersion": "1", "source": "oldshop", "timeZone": "America/Sao_Paulo",
          "entities": [ { "target": "Sales.Customer", "from": "clients", "key": ["id"], "fields": { "code": { "column": "code" }, "name": { "join": ["first", "last"] } } } ],
          "merge": [{ "entity": "Sales.Customer", "by": [{ "field": "name", "compare": "lettersAndDigits" }] }] }
        """;

    // PostgreSQL only: the SQL below is its own.
    protected async Task MeasureAsync(int rows, Action<string> say)
    {
        await using var host = await HostAsync();
        Write("clients", Clients(5));
        Write("bills", [OneBill()]);
        await RunAsync(host, mapping: Checked, batchSize: 100);

        var clock = Stopwatch.StartNew();
        await ReadAsync(host, TenantA, async db =>
        {
            var table = db.Model.FindEntityType(typeof(Invoice))!.GetTableName();
            var columns = await db.Database.SqlQuery<string>($"SELECT column_name AS \"Value\" FROM information_schema.columns WHERE table_name = {table} ORDER BY ordinal_position").ToListAsync();
            var records = string.Join(", ", columns.Select(static c => c switch { "Id" => "many.id", "Number" => "'INV-' || many.i", _ => $"one.\"{c}\"" }));
            db.Database.SetCommandTimeout(300);
            // Copies of the one loaded invoice, and their rows of the map.
#pragma warning disable EF1002 // Numbers and the model's own table name.
            await db.Database.ExecuteSqlRawAsync($"""
                CREATE TEMP TABLE one AS SELECT * FROM "{table}" LIMIT 1;
                CREATE TEMP TABLE onemap AS SELECT * FROM eolent_load_map WHERE "Entity" = 'Sales.Invoice' LIMIT 1;
                CREATE TEMP TABLE many AS SELECT i, md5('bill' || i)::uuid AS id FROM generate_series(2, {rows}) i;
                INSERT INTO "{table}" ({string.Join(", ", columns.Select(static c => $"\"{c}\""))}) SELECT {records} FROM one, many;
                INSERT INTO eolent_load_map ("TenantId", "Entity", "LegacyKey", "LegacyId", "FullKey", "NewId", "Hash", "Version", "State", "Counted")
                    SELECT "TenantId", "Entity", md5('oldshop:bills:' || many.i), 'oldshop:bills:' || many.i, "FullKey", many.id, "Hash", "Version", "State", "Counted" FROM onemap, many;
                ANALYZE;
                """);
#pragma warning restore EF1002
            return 0;
        });
        say(string.Create(CultureInfo.InvariantCulture, $"{rows} records and map rows written in {clock.Elapsed.TotalSeconds:0.0} s"));

        await MeasuredAsync(say, "check", async () =>
        {
            var report = await LoadRunner.CheckAsync(host.Services, new LoadCheckRequest { Mapping = LoadMapping.Parse(Checked), Source = new Generated(rows), TenantId = TenantA, ReportFolder = Path.Combine(_folder, "report") });
            return report.Verdict + ", " + string.Join(", ", report.Sums.Select(static s => $"{s.Check} {s.Difference}").Take(4));
        });
        await MeasuredAsync(say, "duplicates", async () =>
        {
            var found = await LoadRunner.DuplicatesAsync(host.Services, new LoadDuplicatesRequest { Mapping = LoadMapping.Parse(MeasureDuplicates), Source = new Generated(rows), TenantId = TenantA, MergeFile = Path.Combine(_folder, "merge.csv") });
            return found.Groups + " groups";
        });
    }

    private static async Task MeasuredAsync(Action<string> say, string what, Func<Task<string>> work)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        using var process = Process.GetCurrentProcess();
        var before = process.WorkingSet64;
        var peak = before;
        using var stop = new CancellationTokenSource();
        var watch = new Thread(() =>
        {
            using var own = Process.GetCurrentProcess();
            while (!stop.IsCancellationRequested)
            {
                own.Refresh();
                peak = Math.Max(peak, own.WorkingSet64);
                Thread.Sleep(50);
            }
        });
        watch.Start();
        var clock = Stopwatch.StartNew();
        var outcome = await work();
        clock.Stop();
        await stop.CancelAsync();
        watch.Join();
        say(string.Create(CultureInfo.InvariantCulture, $"{what}: {clock.Elapsed.TotalSeconds:0.0} s, process memory {before >> 20} MB before, {peak >> 20} MB at its peak ({outcome})"));
    }

    // The old system of the measurement, made row by row, so that it takes no memory of its own. Every thousandth client has the name of the one before.
    private sealed class Generated(int rows) : ILoadSource, ILoadSnapshot
    {
        public DateTimeOffset ReadAt { get; } = DateTimeOffset.UtcNow;

        public Task<ILoadSnapshot> OpenAsync(CancellationToken cancellationToken) => Task.FromResult<ILoadSnapshot>(this);

        public Task<bool> CanWriteAsync(IReadOnlyList<string> tables, CancellationToken cancellationToken) => Task.FromResult(false);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public async IAsyncEnumerable<object?[]> ReadAsync(LoadRead read, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            var count = read.From == "bills" || read.Columns.Any(static c => c.Name == "first") && rows > 5 ? rows : 5;
            var names = read.Columns.Select(static c => c.Name).ToArray();
            for (var i = 1; i <= count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return [.. names.Select(name => (object?)(name switch
                {
                    "id" => i,
                    "client_id" => 1,
                    "no" => "INV-" + i.ToString(CultureInfo.InvariantCulture),
                    "net" => 101.50m,
                    "tax" => 0.25m,
                    "issued" => new DateOnly(2024, 3, 5),
                    "code" => "C" + i.ToString(CultureInfo.InvariantCulture),
                    "first" => "Jana",
                    "last" => "Novakova-" + (i % 1000 == 0 ? i - 1 : i).ToString(CultureInfo.InvariantCulture),
                    _ => null,
                }))];
            }
        }
    }
}
