using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Eolent.Files.Application;
using Eolent.Files.Contracts;
using Eolent.Files.Domain;
using Eolent.Files.Infrastructure;
using Eolent.Kernel.Load;
using Eolent.Kernel.Loading;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eolent.Kernel.Data.LoadContract;

/// <summary>The old files (spec/load.md section 11.2).</summary>
public abstract partial class LoadContract
{
    private static readonly string FilesMapping = Mapping.TrimEnd()[..^1] + """
        , "files": [ { "entity": "Sales.Invoice", "table": "bills", "from": "scans", "record": ["bill"], "path": "file", "name": "title", "folder": "old-files" } ] }
        """;

    private static Dictionary<string, object?> Scan(int bill, string? file, string? title = null) => new() { ["bill"] = bill, ["file"] = file, ["title"] = title };

    private void Put(string path, string content)
    {
        var full = Path.Combine(_folder, "old-files", path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, Encoding.ASCII);
    }

    private void WriteFiles()
    {
        WriteSample();
        Put("2024/a.pdf", "%PDF-1.4 first");
        Put("b.exe", "MZ");
        Put("c.pdf", "not a pdf");
        File.WriteAllText(Path.Combine(_folder, "outside.pdf"), "%PDF-1.4 secret");
        File.CreateSymbolicLink(Path.Combine(_folder, "old-files", "link.pdf"), Path.Combine(_folder, "outside.pdf"));
        Write("scans",
        [
            Scan(1, "2024/a.pdf", "Contract 1.pdf"),
            Scan(1, "2024\\a.pdf"),
            Scan(2, "gone.pdf"),
            Scan(3, "../outside.pdf"),
            Scan(4, "b.exe"),
            Scan(5, "c.pdf"),
            Scan(6, "link.pdf"),
            Scan(7, null),
            Scan(999, "2024/a.pdf"),
        ]);
    }

    private Task<LoadResult> RunFilesAsync(Host host, bool deleteGone = false, string? mapping = null)
        => LoadRunner.RunAsync(
            host.Services,
            new LoadRequest { Mapping = LoadMapping.Parse(mapping ?? FilesMapping), Source = new FolderLoadSource(_folder), TenantId = TenantA, Key = Key, MappingFolder = _folder, DeleteGone = deleteGone, Confirm = static (_, _) => Task.FromResult(true) },
            default);

    private static Task<List<StoredFile>> StoredAsync(Host host) => ReadAsync(host, TenantA, static db => db.Set<StoredFile>().AsNoTracking().OrderBy(static f => f.Size).ToListAsync());

    [Fact]
    public async Task A_file_whose_commit_arrived_before_the_connection_was_lost_is_not_added_again_or_called_refused()
    {
        var lose = new LoseTheAnswerOfACommit { AtSaveOf = "file:" };
        await using var host = await HostAsync(files: true, configure: services => services.ConfigureDbContext<LoadContext>(options => options.AddInterceptors(lose)));
        WriteFiles();

        var failure = await Assert.ThrowsAsync<LoadFailedException>(() => RunFilesAsync(host));

        Assert.Equal(1, lose.Lost);
        // The batch was not run again: that would end in a duplicate key of its own rows.
        Assert.StartsWith("The run stopped: CommitUnknownException", failure.Message, StringComparison.Ordinal);
        var again = await RunFilesAsync(host);
        Assert.Equal((1, 1, 4), (again.Files[0].Added, again.Files[0].Unchanged, again.Files[0].Refused));
        Assert.Equal(["Contract 1.pdf", "a.pdf"], (await StoredAsync(host)).Select(static f => f.Name).Order(StringComparer.Ordinal));
        Assert.Equal(2, await CountedAsync(host, "Files.StoredFile"));
    }

    [Fact]
    public async Task A_file_whose_commit_did_not_arrive_is_added_by_the_next_run_and_the_cleanup_removes_the_content_left_over()
    {
        var lose = new LoseTheAnswerOfACommit { AtSaveOf = "file:", BeforeItArrives = true };
        await using var host = await HostAsync(files: true, configure: services => services.ConfigureDbContext<LoadContext>(options => options.AddInterceptors(lose)));
        WriteFiles();

        var failure = await Assert.ThrowsAsync<LoadFailedException>(() => RunFilesAsync(host));

        Assert.Equal(1, lose.Lost);
        Assert.StartsWith("The run stopped: CommitUnknownException", failure.Message, StringComparison.Ordinal);
        Assert.Empty(await StoredAsync(host));
        var again = await RunFilesAsync(host);
        Assert.Equal((2, 0, 4), (again.Files[0].Added, again.Files[0].Unchanged, again.Files[0].Refused));
        Assert.Equal(["Contract 1.pdf", "a.pdf"], (await StoredAsync(host)).Select(static f => f.Name).Order(StringComparer.Ordinal));

        // The content of the lost commit is in the store without a row, until the cleanup of the files takes it.
        var store = host.Services.GetRequiredService<IFileStore>();
        Assert.Equal(3, await store.ListAsync(default).CountAsync());
        var cleanup = new FileCleanup(
            host.Services.GetRequiredService<IServiceScopeFactory>(),
            store,
            host.Services.GetRequiredService<FilesOptions>(),
            new DaysLater(8),
            NullLogger<FileCleanup>.Instance);
        Assert.Equal(1, await cleanup.RunAsync(default));
        var kept = (await StoredAsync(host)).Select(static f => f.StorageKey).Order(StringComparer.Ordinal);
        Assert.Equal(kept, (await store.ListAsync(default).Select(static c => c.Key).ToListAsync()).Order(StringComparer.Ordinal));
    }

    private sealed class DaysLater(int days) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow().AddDays(days);
    }

    [Fact]
    public async Task Old_files_are_added_with_the_checks_of_the_files_module_and_a_refused_one_does_not_stop_the_run()
    {
        await using var host = await HostAsync(files: true);
        WriteFiles();

        var result = await RunFilesAsync(host);

        var files = Assert.Single(result.Files);
        Assert.Equal((9, 2, 0, 1, 1), (files.Read, files.Added, files.Unchanged, files.NoFile, files.NotLoaded));
        Assert.Equal((1, 4), (files.Missing, files.Refused));
        Assert.Equal(
            ["missing-file oldshop:bills:2", "refused-file oldshop:bills:3", "refused-file oldshop:bills:4", "refused-file oldshop:bills:5", "refused-file oldshop:bills:6"],
            result.Listed.Select(static l => l.Code + " " + l.LegacyId).Order(StringComparer.Ordinal));
        var stored = await StoredAsync(host);
        // The same file written with the other slash is another path, so a person sees what the old table held.
        Assert.Equal(["Contract 1.pdf", "a.pdf"], stored.Select(static f => f.Name).Order(StringComparer.Ordinal));
        Assert.All(stored, f => Assert.Equal(("Sales.Invoice", Key.IdOf(TenantA, "Sales.Invoice", "oldshop:bills:1").ToString("D")), (f.OwnerType, f.OwnerId)));
        var events = await EventsAsync(host);
        Assert.All(events, static e => Assert.Equal("load", e.GetProperty("data").GetProperty("action").GetString()));
        Assert.Equal(2, await CountedAsync(host, "Files.StoredFile"));

        using (AmbientTenantContext.Use(TenantA))
        {
            await using var scope = host.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IRecordFiles>().RemoveAllAsync(new FileOwner(stored[0].OwnerType, stored[0].OwnerId));
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(default);
        }

        var again = await RunFilesAsync(host);

        // Removed by a person: not added again.
        Assert.Equal((0, 2), (again.Files[0].Added, again.Files[0].Unchanged));
        Assert.Empty(await StoredAsync(host));

        Put("2024/a.pdf", "%PDF-1.4 second version");
        var changed = await RunFilesAsync(host);

        Assert.Equal(2, changed.Files[0].Added);
        Assert.Equal(2, (await StoredAsync(host)).Count);
        Assert.Equal(4, await CountedAsync(host, "Files.StoredFile"));
    }

    [Fact]
    public async Task A_file_that_cannot_be_read_is_refused_and_the_run_goes_on()
    {
        await using var host = await HostAsync(files: true);
        WriteSample();
        Put("held.pdf", "%PDF-1.4 held");
        Put("free.pdf", "%PDF-1.4 free");
        Write("scans", [Scan(1, "held.pdf"), Scan(2, "free.pdf")]);

        LoadResult result;
        // Another program holds the file: opening it fails with an IOException.
        await using (new FileStream(Path.Combine(_folder, "old-files", "held.pdf"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            result = await RunFilesAsync(host);
        }

        Assert.Equal((2, 1, 1), (result.Files[0].Read, result.Files[0].Added, result.Files[0].Refused));
        Assert.Equal(["refused-file oldshop:bills:1"], result.Listed.Select(static l => l.Code + " " + l.LegacyId));

        var again = await RunFilesAsync(host);

        Assert.Equal((1, 1), (again.Files[0].Added, again.Files[0].Unchanged));
    }

    [Fact]
    public async Task A_file_over_the_size_limit_is_refused_and_a_plan_counts_what_is_not_there()
    {
        await using var host = await HostAsync(files: true);
        WriteFiles();

        var plan = await LoadRunner.PlanAsync(host.Services, new LoadPlanRequest { Mapping = LoadMapping.Parse(FilesMapping), Source = new FolderLoadSource(_folder), TenantId = TenantA, MappingFolder = _folder }, default);

        Assert.Equal((8, 1, 2), (plan.Files[0].Read, plan.Files[0].Missing, plan.Files[0].Outside));
        Assert.Empty(plan.Problems);

        Put("2024/a.pdf", "%PDF-1.4 " + new string('x', 30 * 1024 * 1024));
        var result = await RunFilesAsync(host);

        Assert.Equal((0, 6), (result.Files[0].Added, result.Files[0].Refused));
    }

    [Fact]
    public async Task A_load_program_without_the_files_of_the_entity_is_refused_before_anything_is_written()
    {
        await using var host = await HostAsync();
        WriteFiles();

        await Assert.ThrowsAsync<LoadRefusedException>(() => RunFilesAsync(host));

        Assert.Empty(await ReadAsync(host, TenantA, static db => db.Customers.ToListAsync()));
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("erasure")]
    public async Task The_rows_of_the_old_files_go_with_their_record_and_its_files_do_not_come_back(string how)
    {
        await using var host = await HostAsync(files: true);
        WriteSample();
        Put("a.pdf", "%PDF-1.4 first");
        Put("b.pdf", "%PDF-1.4 other");
        Write("scans", [Scan(1, "a.pdf"), Scan(2, "b.pdf")]);
        await RunFilesAsync(host);
        var id = Key.IdOf(TenantA, "Sales.Invoice", "oldshop:bills:1");
        Assert.Equal(2, (await FileRowsAsync(host)).Count);

        using (AmbientTenantContext.Use(TenantA))
        {
            await using var scope = host.Services.CreateAsyncScope();
            if (how == "delete")
            {
                await SalesWriters.DeleteInvoiceAsync(scope.ServiceProvider, id, default);
            }
            else
            {
                // The module forgets the record; here it does so without deleting it, so only the load's rows can go.
                await scope.ServiceProvider.GetRequiredService<ILoadErasure>().ForgetAsync("Sales.Invoice", id, default);
                await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(default);
            }
        }

        Assert.Equal(Key.IdOf(TenantA, "Sales.Invoice", "oldshop:bills:2"), Assert.Single(await FileRowsAsync(host)));
        var stored = (await StoredAsync(host)).Count;

        var again = await RunFilesAsync(host);

        Assert.Equal(0, again.Files[0].Added);
        Assert.Equal(stored, (await StoredAsync(host)).Count);
        Assert.Single(await FileRowsAsync(host));
    }

    // Delete-gone removes only a record with a version, so this is of projects and not of invoices.
    [Fact]
    public async Task The_rows_of_the_old_files_go_with_a_record_that_delete_gone_removes()
    {
        const string mapping = """
            { "mappingVersion": "1", "source": "oldshop", "timeZone": "UTC",
              "entities": [{ "target": "Sales.Project", "from": "projects", "key": ["id"], "fields": { "title": { "column": "title" } } }],
              "files": [ { "entity": "Sales.Project", "table": "projects", "from": "scans", "record": ["project"], "path": "file", "folder": "old-files" } ] }
            """;
        await using var host = await HostAsync(files: true);
        Put("a.pdf", "%PDF-1.4 first");
        Put("b.pdf", "%PDF-1.4 other");
        Write("projects", [Old(1, "one"), Old(2, "two")]);
        Write("scans", [new() { ["project"] = 1, ["file"] = "a.pdf" }, new() { ["project"] = 2, ["file"] = "b.pdf" }]);
        await RunFilesAsync(host, mapping: mapping);
        Assert.Equal(2, (await FileRowsAsync(host, "file:Sales.Project")).Count);

        Write("projects", [Old(2, "two")]);
        var gone = await RunFilesAsync(host, deleteGone: true, mapping: mapping);

        Assert.Equal(1, gone.DeletedGone);
        Assert.Equal(Key.IdOf(TenantA, "Sales.Project", "oldshop:projects:2"), Assert.Single(await FileRowsAsync(host, "file:Sales.Project")));
        Assert.Single(await StoredAsync(host));

        var again = await RunFilesAsync(host, mapping: mapping);

        Assert.Equal(0, again.Files[0].Added);
        Assert.Single(await StoredAsync(host));
    }

    private static Task<List<Guid>> FileRowsAsync(Host host, string carried = "file:Sales.Invoice")
        => ReadAsync(host, TenantA, db => db.Set<LoadMapRow>().Where(r => r.Entity == carried).Select(static r => r.NewId).ToListAsync());
}
