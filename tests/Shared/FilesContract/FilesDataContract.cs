using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Audit.Api;
using Eolent.Billing.Domain;
using Eolent.Files.Api;
using Eolent.Files.Application;
using Eolent.Files.Contracts;
using Eolent.Files.Domain;
using Eolent.Files.Infrastructure;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Data;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Events;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Eolent.Shared.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eolent.Files.DataContract;

/// <summary>
/// The files of records on a real database and a real folder (spec/files.md): a file exists only once its unit of work committed, is found only by its record, every opening is in the audit log before the
/// content is released, and content outlives its file by seven days and no longer.
/// </summary>
public abstract class FilesDataContract
{
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-0000000000a1");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-4000-8000-0000000000b1");
    private static readonly Guid Jana = Guid.Parse("cccccccc-0000-4000-8000-0000000000c1");
    private static readonly FileOwner Contract = new("Contracts.Contract", Guid.Parse("dddddddd-0000-4000-8000-0000000000d1"));
    private static readonly FileOwner Other = new("Contracts.Contract", Guid.Parse("dddddddd-0000-4000-8000-0000000000d2"));

    /// <summary>Configures the provider for the database called <paramref name="database"/>, creating the database and its schema when the provider needs it.</summary>
    protected abstract void UseProvider(DbContextOptionsBuilder builder, string database);

    private sealed class HostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";

        public string ApplicationName { get; set; } = "files-contract";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class FilesContractContext(DbContextOptions<FilesContractContext> options, ITenantContext tenant, IEnumerable<IModuleModel> models)
        : EolentDbContext(options, tenant, null, models);

    // The records with files: the table is the one of the fixture's schema.
    private sealed class InvoiceModel : IModuleModel
    {
        public void Configure(ModelBuilder modelBuilder) => modelBuilder.Entity<Invoice>().ToTable("Invoices");
    }

    private sealed class Scanner(Func<string, bool> accepts) : IFileScanner
    {
        public async Task<bool> AcceptsAsync(string name, Stream content, CancellationToken cancellationToken)
        {
            using var reader = new StreamReader(content);
            return accepts(await reader.ReadToEndAsync(cancellationToken));
        }
    }

    private sealed class FailingWriter : IOutboxWriter
    {
        public Task WriteAsync(IReadOnlyList<EventEnvelope> envelopes, CancellationToken cancellationToken) => throw new TimeoutException("The database does not answer.");
    }

    private sealed class App : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        private IServiceProvider? _current;

        public App(FilesDataContract contract, IFileScanner? scanner = null, bool auditFails = false)
        {
            var database = Guid.NewGuid().ToString();
            Folder = Path.Combine(Path.GetTempPath(), "eolent-files-contract-" + database);
            Clock = new ManualClock(DateTimeOffset.UtcNow);
            var services = new ServiceCollection();
            services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
            services.AddSingleton<ILoggerFactory, NullLoggerFactory>();
            services.AddSingleton<TimeProvider>(Clock);
            services.AddSingleton<IHostEnvironment>(new HostEnvironment());
            services.AddSingleton<ICallerAccessor, AmbientCaller>();
            if (scanner is not null)
            {
                services.AddSingleton(scanner);
            }

            services.AddEolent(b =>
            {
                b.AddModule(new AuditModule());
                b.AddModule(new FilesModule(new FilesOptions { Folder = Folder }));
            });
            services.AddSingleton<IModuleModel, InvoiceModel>();
            services.AddRecordFiles<Invoice>("billing", static i => i.Id);
            services.AddEolentTenancy();
            services.AddSingleton<ISettingStore, InMemorySettingStore>();
            services.AddEolentSettings();
            services.AddEolentData<FilesContractContext>((_, o) => contract.UseProvider(o, database));
            services.AddEolentAudit();
            if (auditFails)
            {
                services.AddSingleton<IOutboxWriter, FailingWriter>();
            }

            _services = services.BuildServiceProvider(validateScopes: true);
        }

        public string Folder { get; }

        public ManualClock Clock { get; }

        public async Task<T> RunAsync<T>(Guid tenant, Func<IRecordFiles, Task<T>> work, bool commit = true, Caller? caller = null)
        {
            caller ??= new Caller(PrincipalKind.User, Jana, tenant);
            using var ambient = AmbientTenantContext.Use(tenant);
            using var who = AmbientCaller.Use(caller);
            using var actor = AmbientEventContext.Use(CallerEvents.ContextOf(caller, tenant));
            await using var scope = _services.CreateAsyncScope();
            _current = scope.ServiceProvider;
            var result = await work(scope.ServiceProvider.GetRequiredService<IRecordFiles>());
            if (commit)
            {
                await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
            }

            return result;
        }

        public Task<RecordFile> AddAsync(string name = "contract.pdf", string content = "%PDF-1.7 hello", Guid? tenant = null, FileOwner? owner = null, bool commit = true)
            => RunAsync(tenant ?? TenantA, files => files.AddAsync(owner ?? Contract, new FileUpload(name, new MemoryStream(Encoding.UTF8.GetBytes(content)), "Jana Nová")), commit);

        public Task<string?> ReadAsync(Guid tenant, FileOwner owner, Guid id) => RunAsync(tenant, async files =>
        {
            await using var opened = await files.OpenAsync(owner, id);
            if (opened is null)
            {
                return null;
            }

            using var reader = new StreamReader(opened.Content);
            return await reader.ReadToEndAsync();
        });

        public IUnitOfWork Unit => _current!.GetRequiredService<IUnitOfWork>();

        /// <summary>The service of the unit of work that runs now.</summary>
        public IRecordFiles Files => _current!.GetRequiredService<IRecordFiles>();

        public Task<int> ChangeAsync(Guid tenant, Func<EolentDbContext, Task> change, bool commit = true) => RunAsync(tenant, async _ =>
        {
            await change(_current!.GetRequiredService<EolentDbContext>());
            return 0;
        }, commit);

        public async Task SetAsync(string name, object value)
        {
            await using var scope = _services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ISettings>().SetAsync(name, SettingLevel.Global, value);
        }

        public async Task<List<JsonElement>> EventsAsync(string type)
        {
            await using var scope = _services.CreateAsyncScope();
            var rows = await scope.ServiceProvider.GetRequiredService<EolentDbContext>().Outbox.AsNoTracking().Where(r => r.Type == type).OrderBy(static r => r.CreatedAt).Select(static r => r.Json).ToListAsync();
            return [.. rows.Select(static json => JsonDocument.Parse(json).RootElement.GetProperty("data").Clone())];
        }

        public async Task<List<JsonElement>> AuditAsync(string kind) => [.. (await EventsAsync("audit.entry.recorded")).Where(e => e.GetProperty("kind").GetString() == kind)];

        public async Task ForgetContentsAsync()
        {
            await using var scope = _services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<EolentDbContext>().Set<FileContentRow>().ExecuteDeleteAsync();
        }

        public Task<int> CleanAsync() => _services.GetRequiredService<FileCleanup>().RunAsync(CancellationToken.None);

        public string[] Stored() => Directory.Exists(Folder) ? Directory.GetFiles(Folder, "*", SearchOption.AllDirectories) : [];

        // Content is dated by the disk and not by the clock of the test.
        public void Age(TimeSpan age)
        {
            foreach (var path in Stored())
            {
                File.SetLastWriteTimeUtc(path, (Clock.GetUtcNow() - age).UtcDateTime);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _services.DisposeAsync();
            if (Directory.Exists(Folder))
            {
                Directory.Delete(Folder, recursive: true);
            }
        }
    }

    private static async Task<ValidationItem> RefusedAsync(Func<Task> work) => Assert.Single((await Assert.ThrowsAsync<EolentValidationException>(work)).Items);

    /// <summary>For a database with transactions: a batch that is not kept (the check of an import) leaves no file and no content.</summary>
    protected async Task ABatchThatIsNotKeptLeavesNoFileAndNoContentAsync()
    {
        await using var app = new App(this);
        await app.RunAsync(TenantA, async files =>
        {
            var unit = app.Unit;
            return await unit.ExecuteBatchAsync(
                async (batch, token) =>
                {
                    await batch.RunAsync(
                        async t =>
                        {
                            await app.Files.AddAsync(Contract, new FileUpload("contract.pdf", new MemoryStream("%PDF-1.7 x"u8.ToArray()), "Jana"), t);
                            await unit.CommitAsync(t);
                        },
                        token);
                    Assert.Single(app.Stored());
                    return 0;
                },
                _ => false,
                CancellationToken.None);
        }, commit: false);

        Assert.Empty(app.Stored());
        Assert.Empty(await app.EventsAsync("files.file.added"));
    }

    [Fact]
    public async Task A_file_is_added_with_its_audit_entry_and_event_and_comes_back()
    {
        await using var app = new App(this);
        var added = await app.AddAsync("C:\\docs\\Smlouva č. 1.pdf");

        Assert.Equal(("Smlouva č. 1.pdf", "application/pdf", 14L), (added.Name, added.ContentType, added.Size));
        var file = await app.RunAsync(TenantA, files => files.FindAsync(Contract, added.Id));
        Assert.Equal((Jana, "Jana Nová"), (file!.CreatedBy!.Value, file.CreatedByName));
        Assert.Equal("%PDF-1.7 hello", await app.ReadAsync(TenantA, Contract, added.Id));

        var entry = Assert.Single(await app.AuditAsync("create"));
        Assert.Equal("Files.StoredFile", entry.GetProperty("resource").GetProperty("type").GetString());
        Assert.Equal(["/name", "/contentType", "/size", "/ownerType", "/ownerId"], entry.GetProperty("changes").EnumerateArray().Select(static c => c.GetProperty("path").GetString()!));
        var data = Assert.Single(await app.EventsAsync("files.file.added"));
        Assert.Equal(["fileId", "ownerType", "ownerId", "name", "contentType", "size"], data.EnumerateObject().Select(static p => p.Name));
        Assert.Equal(Contract.Id, data.GetProperty("ownerId").GetString());
        StoredFile? stored = null;
        await app.ChangeAsync(TenantA, async db => stored = await db.Set<StoredFile>().AsNoTracking().SingleAsync(f => f.Id == added.Id), commit: false);
        Assert.DoesNotContain(stored!.StorageKey, data.GetRawText() + entry.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(stored.Checksum, data.GetRawText() + entry.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_file_is_found_only_by_its_own_record_and_tenant()
    {
        await using var app = new App(this);
        var added = await app.AddAsync();

        Assert.Null(await app.ReadAsync(TenantA, Other, added.Id));
        Assert.Null(await app.ReadAsync(TenantA, new FileOwner("Contracts.Invoice", Contract.Id), added.Id));
        Assert.Null(await app.ReadAsync(TenantB, Contract, added.Id));
        Assert.False(await app.RunAsync(TenantB, files => files.RemoveAsync(Contract, added.Id)));
        Assert.False(await app.RunAsync(TenantA, files => files.RemoveAsync(Other, added.Id)));
        Assert.Equal(0, await app.RunAsync(TenantB, files => files.RemoveAllAsync(Contract)));
        Assert.Empty(await app.AuditAsync("read"));
        Assert.NotNull(await app.ReadAsync(TenantA, Contract, added.Id));
    }

    [Fact]
    public async Task Every_opening_is_in_the_audit_log_even_when_the_caller_commits_nothing()
    {
        await using var app = new App(this);
        var added = await app.AddAsync();
        for (var i = 0; i < 2; i++)
        {
            await app.RunAsync(TenantA, async files =>
            {
                await using var opened = await files.OpenAsync(Contract, added.Id);
                return opened is not null;
            }, commit: false);
        }

        var entries = await app.AuditAsync("read");
        Assert.Equal(2, entries.Count);
        Assert.All(entries, entry =>
        {
            Assert.Equal("succeeded", entry.GetProperty("outcome").GetString());
            Assert.Equal(added.Id.ToString(), entry.GetProperty("resource").GetProperty("id").GetString());
            Assert.Equal(Jana.ToString(), entry.GetProperty("actor").GetProperty("id").GetString());
        });
    }

    [Fact]
    public async Task An_opening_that_cannot_be_recorded_opens_nothing()
    {
        await using var app = new App(this, auditFails: true);
        var added = await app.AddAsync();

        Assert.Equal(503, (await Assert.ThrowsAsync<EolentUnavailableException>(() => app.ReadAsync(TenantA, Contract, added.Id))).Status);
    }

    [Fact]
    public async Task Content_that_is_not_in_the_store_is_unavailable_and_not_recorded_as_opened()
    {
        await using var app = new App(this);
        var added = await app.AddAsync();
        File.Delete(Assert.Single(app.Stored()));

        await Assert.ThrowsAsync<EolentUnavailableException>(() => app.ReadAsync(TenantA, Contract, added.Id));
        Assert.Empty(await app.AuditAsync("read"));
    }

    [Fact]
    public async Task What_is_refused_leaves_neither_a_file_nor_content()
    {
        await using var app = new App(this);
        await app.SetAsync(FileSettings.MaxBytes, 20L);

        Assert.Equal("Eolent.Validation.Required", (await RefusedAsync(() => app.AddAsync("folder/"))).Code);
        Assert.Equal("Eolent.Validation.TooLong", (await RefusedAsync(() => app.AddAsync(new string('a', 252) + ".pdf"))).Code);
        Assert.Equal("Files.Upload.Empty", (await RefusedAsync(() => app.AddAsync(content: string.Empty))).Code);
        Assert.Equal("Files.Upload.ContentMismatch", (await RefusedAsync(() => app.AddAsync(content: "<html></html>"))).Code);
        var type = await RefusedAsync(() => app.AddAsync("page.html"));
        Assert.Equal(("Files.Upload.TypeNotAllowed", "/file"), (type.Code, type.BodyPath));
        Assert.Contains("pdf, png", (string)type.Arguments!["types"]!, StringComparison.Ordinal);
        Assert.Equal(413, (await Assert.ThrowsAsync<EolentException>(() => app.AddAsync(content: "%PDF-1.7 twenty-one ch"))).Status);

        Assert.Empty(app.Stored());
        Assert.Empty(await app.EventsAsync("files.file.added"));
    }

    [Fact]
    public async Task The_allowed_types_are_the_operators()
    {
        await using var app = new App(this);
        await app.SetAsync(FileSettings.AllowedTypes, "DWG");

        Assert.Equal("application/octet-stream", (await app.AddAsync("plan.dwg", "x")).ContentType);
        await RefusedAsync(() => app.AddAsync());
    }

    [Fact]
    public async Task A_scanner_sees_the_content_first_and_one_that_fails_refuses_for_now()
    {
        await using var app = new App(this, new Scanner(static text => text.Contains("broken", StringComparison.Ordinal) ? throw new IOException("no answer") : !text.Contains("virus", StringComparison.Ordinal)));

        Assert.NotNull(await app.AddAsync());
        var rejected = await Assert.ThrowsAsync<EolentException>(() => app.AddAsync(content: "%PDF-1.7 virus"));
        Assert.Equal(("Files.Upload.Rejected", 422), (rejected.Code, rejected.Status));
        Assert.Equal(503, (await Assert.ThrowsAsync<EolentUnavailableException>(() => app.AddAsync(content: "%PDF-1.7 broken"))).Status);
        Assert.Single(app.Stored());
    }

    [Fact]
    public async Task An_agent_adds_a_file_without_naming_a_person()
    {
        await using var app = new App(this);
        var agent = new Caller(PrincipalKind.Agent, Guid.NewGuid(), TenantA, Jana);
        var added = await app.RunAsync(TenantA, files => files.AddAsync(Contract, new FileUpload("a.txt", new MemoryStream([65]), "Jana Nová")), caller: agent);

        Assert.Null(added.CreatedBy);
        Assert.Null(added.CreatedByName);
    }

    [Fact]
    public async Task Removed_content_stays_seven_days_counted_from_its_removal()
    {
        await using var app = new App(this);
        var old = await app.AddAsync();
        await app.AddAsync(owner: Other);
        app.Age(TimeSpan.FromDays(400));
        Assert.True(await app.RunAsync(TenantA, files => files.RemoveAsync(Contract, old.Id)));

        Assert.Null(await app.ReadAsync(TenantA, Contract, old.Id));
        Assert.False(await app.RunAsync(TenantA, files => files.RemoveAsync(Contract, old.Id)));
        Assert.Single(await app.EventsAsync("files.file.removed"));
        var entry = Assert.Single(await app.AuditAsync("delete"));
        Assert.Equal("contract.pdf", entry.GetProperty("changes").EnumerateArray().Single(static c => c.GetProperty("path").GetString() == "/name").GetProperty("old").GetString());

        app.Clock.Advance(TimeSpan.FromDays(7) - TimeSpan.FromMinutes(1));
        Assert.Equal(0, await app.CleanAsync());
        Assert.Equal(2, app.Stored().Length);

        app.Clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(1, await app.CleanAsync());
        Assert.Single(app.Stored());
        Assert.Equal(0, await app.CleanAsync());
    }

    [Fact]
    public async Task A_removal_that_does_not_commit_removes_nothing()
    {
        await using var app = new App(this);
        var added = await app.AddAsync();
        await app.RunAsync(TenantA, files => files.RemoveAsync(Contract, added.Id), commit: false);

        app.Clock.Advance(TimeSpan.FromDays(30));
        Assert.Equal(0, await app.CleanAsync());
        Assert.NotNull(await app.ReadAsync(TenantA, Contract, added.Id));
    }

    [Fact]
    public async Task The_files_of_a_deleted_record_go_with_it()
    {
        await using var app = new App(this);
        await app.AddAsync("one.pdf");
        await app.AddAsync("two.pdf");
        var kept = await app.AddAsync(owner: Other);

        Assert.Equal(2, await app.RunAsync(TenantA, files => files.RemoveAllAsync(Contract)));

        Assert.Equal(2, (await app.EventsAsync("files.file.removed")).Count);
        Assert.Equal(2, (await app.AuditAsync("delete")).Count);
        Assert.NotNull(await app.ReadAsync(TenantA, Other, kept.Id));
    }

    [Fact]
    public async Task Deleting_the_row_of_a_record_removes_its_files_in_the_same_unit_of_work()
    {
        await using var app = new App(this);
        var invoice = new Invoice { Number = "1" };
        var neighbour = new Invoice { Number = "2" };
        await app.ChangeAsync(TenantA, db =>
        {
            db.AddRange(invoice, neighbour);
            return Task.CompletedTask;
        });
        var owner = new FileOwner("Billing.Invoice", invoice.Id);
        var other = new FileOwner("Billing.Invoice", neighbour.Id);
        var one = await app.AddAsync("one.pdf", owner: owner);
        await app.AddAsync("two.pdf", owner: owner);
        var kept = await app.AddAsync(owner: other);

        async Task DeleteAsync(EolentDbContext db) => db.Remove(await db.Set<Invoice>().SingleAsync(i => i.Id == invoice.Id));

        // Nothing commits: nothing is gone.
        await app.ChangeAsync(TenantA, DeleteAsync, commit: false);
        Assert.NotNull(await app.ReadAsync(TenantA, owner, one.Id));

        await app.ChangeAsync(TenantA, DeleteAsync);

        Assert.Equal(0, await app.RunAsync(TenantA, files => files.CountAsync(owner)));
        Assert.NotNull(await app.ReadAsync(TenantA, other, kept.Id));
        Assert.Equal(2, (await app.EventsAsync("files.file.removed")).Count);
        Assert.Equal(2, (await app.AuditAsync("delete")).Count);

        // The content waits its days like that of any removed file.
        Assert.Equal(3, app.Stored().Length);
        app.Clock.Advance(TimeSpan.FromDays(7) + TimeSpan.FromMinutes(1));
        Assert.Equal(2, await app.CleanAsync());
    }

    [Fact]
    public async Task Files_that_the_module_already_removed_are_recorded_once_when_the_record_goes()
    {
        await using var app = new App(this);
        var invoice = new Invoice { Number = "1" };
        await app.ChangeAsync(TenantA, db =>
        {
            db.Add(invoice);
            return Task.CompletedTask;
        });
        var owner = new FileOwner("Billing.Invoice", invoice.Id);
        await app.AddAsync(owner: owner);

        await app.ChangeAsync(TenantA, async db =>
        {
            await app.Files.RemoveAllAsync(owner);
            db.Remove(await db.Set<Invoice>().SingleAsync(i => i.Id == invoice.Id));
        });

        Assert.Single(await app.EventsAsync("files.file.removed"));
        Assert.Single(await app.AuditAsync("delete"));
    }

    [Fact]
    public async Task Content_of_a_failed_upload_is_cleaned_up_seven_days_after_it_was_stored()
    {
        await using var app = new App(this);
        await app.AddAsync();
        var lost = await app.AddAsync("lost.pdf", commit: false);
        Assert.Null(await app.RunAsync(TenantA, files => files.FindAsync(Contract, lost.Id)));

        app.Age(TimeSpan.FromDays(7) - TimeSpan.FromMinutes(1));
        Assert.Equal(0, await app.CleanAsync());
        app.Age(TimeSpan.FromDays(7) + TimeSpan.FromMinutes(1));
        Assert.Equal(1, await app.CleanAsync());
        Assert.Single(app.Stored());
    }

    [Fact]
    public async Task A_store_that_the_database_does_not_know_is_left_alone()
    {
        await using var app = new App(this);
        await app.AddAsync(commit: false);
        app.Age(TimeSpan.FromDays(400));

        Assert.Equal(0, await app.CleanAsync());
        Assert.Single(app.Stored());
    }

    [Fact]
    public async Task A_file_whose_content_row_is_missing_is_still_removed_and_cleaned_up()
    {
        await using var app = new App(this);
        var added = await app.AddAsync();
        await app.ForgetContentsAsync();

        Assert.True(await app.RunAsync(TenantA, files => files.RemoveAsync(Contract, added.Id)));
        app.Clock.Advance(TimeSpan.FromDays(8));
        Assert.Equal(1, await app.CleanAsync());
        Assert.Empty(app.Stored());
    }

    [Theory]
    [InlineData(FileSort.CreatedAt)]
    [InlineData(FileSort.Name)]
    [InlineData(FileSort.Size)]
    public async Task A_list_is_paged_in_every_order_without_a_gap_or_a_repeat(FileSort sort)
    {
        await using var app = new App(this);
        await app.AddAsync(owner: Other);
        foreach (var name in new[] { "b.txt", "B.txt", "č.txt", "a.txt", "a.txt" })
        {
            await app.AddAsync(name, name == "č.txt" ? "longer" : "x");
            app.Clock.Advance(TimeSpan.FromSeconds(name == "a.txt" ? 0 : 1));
        }

        foreach (var descending in new[] { false, true })
        {
            var all = await app.RunAsync(TenantA, files => files.ListAsync(Contract, new FilePage(sort, descending)));
            Assert.Equal(5, all.Count);
            var paged = new List<Guid>();
            FilePosition? after = null;
            while (await app.RunAsync(TenantA, files => files.ListAsync(Contract, new FilePage(sort, descending, 1, after))) is [var next])
            {
                paged.Add(next.Id);
                after = new FilePosition(next.Id, next.CreatedAt, next.Name, next.Size);
            }

            Assert.Equal(all.Select(static f => f.Id), paged);
        }

        Assert.Equal(5, await app.RunAsync(TenantA, files => files.CountAsync(Contract)));
        Assert.Empty(await app.RunAsync(TenantB, files => files.ListAsync(Contract, new FilePage())));
    }
}
