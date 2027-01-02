using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Jobs.Infrastructure;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Load;
using Eolent.Kernel.Mail;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Numbering;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.RecordAccess;
using Eolent.Kernel.Tenants;
using Eolent.Mail.Infrastructure;
using Eolent.Sales.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Eolent.Kernel.Data.LoadContract;

// A small application of invented shops: customers and their invoices, with creates that publish, send and queue, as a real module does.
public sealed record InvoiceAdded(Guid CustomerId, decimal Total) : IDomainEvent;

// Parts of a record inside one another: a number in the inner one is checked like any other.
public sealed class Terms
{
    public Discount Discount { get; set; } = new();
}

public sealed class Discount
{
    public decimal Rate { get; set; }
}

public sealed class Invoice : AggregateRoot, ITenantScoped
{
    public Guid TenantId { get; set; }

    public Guid CustomerId { get; set; }

    public string Number { get; set; } = string.Empty;

    public decimal Total { get; set; }

    public Terms Terms { get; set; } = new();

    public DateOnly IssuedOn { get; set; }

    public DateTimeOffset? PaidAt { get; set; }

    public Guid? SellerId { get; set; }

    public static Invoice Add(Guid id, CreateInvoice request)
    {
        var invoice = new Invoice { Id = id, CustomerId = request.CustomerId, Number = request.Number, Total = request.Total, IssuedOn = request.IssuedOn, PaidAt = request.PaidAt?.ToUniversalTime(), SellerId = request.SellerId };
        invoice.Terms.Discount.Rate = request.DiscountRate ?? 0;
        invoice.Raise(new InvoiceAdded(request.CustomerId, request.Total));
        return invoice;
    }
}

// Owned by a person: a load has no caller, so a loaded one has no owner.
public sealed class Deal : ITenantScoped, IOwnedByPerson
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid? OwnerUserId { get; set; }

    public string Title { get; set; } = string.Empty;
}

// Versioned, owned by a person, removed for good, and something else points to it.
public sealed class Project : ITenantScoped, IVersioned, IOwnedByPerson
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid? OwnerUserId { get; set; }

    public string Title { get; set; } = string.Empty;

    public string Version { get; set; } = string.Empty;
}

// Typed into the application: what keeps a project from being deleted.
public sealed class ProjectNote : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid ProjectId { get; set; }
}

public sealed record CreateProject(string Title);

public sealed class LineNumber : ITenantScoped, IRequiresNumber
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public string? Number { get; set; }

    public string? NumberSequenceKey { get; private set; }

    public void Request() => NumberSequenceKey = "sales.line";

    public void AssignNumber(long counter)
    {
        Number = counter.ToString(System.Globalization.CultureInfo.InvariantCulture);
        NumberSequenceKey = null;
    }
}

public sealed record CreateCustomer(string Code, string Name, string? Note = null, Guid? ReferredById = null, Guid? SellerId = null, JsonField? Profile = null);

public sealed record CreateInvoice(Guid CustomerId, string Number, decimal Total, DateOnly IssuedOn, DateTimeOffset? PaidAt = null, Guid? SellerId = null, decimal? DiscountRate = null);

public sealed record CreateDeal(string Title);

// Keeps data of the database right in the same unit of work: it runs during a load too.
public sealed class AddToCustomer(LoadContext db) : IHandleDomainEvent<InvoiceAdded>
{
    public async Task HandleAsync(InvoiceAdded domainEvent, CancellationToken cancellationToken)
    {
        var customer = await db.Customers.SingleAsync(c => c.Id == domainEvent.CustomerId, cancellationToken);
        customer.InvoiceTotal += domainEvent.Total;
    }
}

public sealed class LoadContext(DbContextOptions<LoadContext> options, ITenantContext tenant, IModuleCatalog? catalog = null, IEnumerable<IModuleModel>? moduleModels = null)
    : EolentDbContext(options, tenant, catalog, moduleModels)
{
    public DbSet<Customer> Customers => Set<Customer>();

    public DbSet<Invoice> Invoices => Set<Invoice>();

    public DbSet<LineNumber> Lines => Set<LineNumber>();

    public DbSet<Deal> Deals => Set<Deal>();

    public DbSet<Project> Projects => Set<Project>();

    public DbSet<ProjectNote> ProjectNotes => Set<ProjectNote>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<Customer>(e =>
        {
            e.Property(c => c.Id).ValueGeneratedNever();
            e.Property(c => c.Code).HasMaxLength(20);
            e.Property(c => c.Name).HasMaxLength(50);
            e.Property(c => c.InvoiceTotal).HasPrecision(19, 2);
            e.HasIndex(c => new { c.TenantId, c.Code }).IsUnique();
        });
        modelBuilder.Entity<Invoice>(e =>
        {
            e.Property(i => i.Id).ValueGeneratedNever();
            e.Property(i => i.Number).HasMaxLength(30);
            e.Property(i => i.Total).HasPrecision(12, 2);
            e.ComplexProperty(i => i.Terms, t => t.ComplexProperty(x => x.Discount, d => d.Property(x => x.Rate).HasPrecision(5, 2)));
        });
        modelBuilder.Entity<LineNumber>().Property(l => l.Id).ValueGeneratedNever();
        modelBuilder.Entity<Deal>().Property(d => d.Id).ValueGeneratedNever();
        modelBuilder.Entity<Project>().Property(p => p.Id).ValueGeneratedNever();
        modelBuilder.Entity<ProjectNote>().HasOne<Project>().WithMany().HasForeignKey(n => n.ProjectId).OnDelete(DeleteBehavior.Restrict);
    }
}

// What a test does to the creates of the application.
public sealed class Switches
{
    // Called before each create with the code or number of the record.
    public Func<string, Task>? Before { get; set; }

    public int Rebuilt { get; set; }

    // Called when the module rebuilds, outside any row.
    public Action? Rebuilding { get; set; }

    public bool AssignNumber { get; set; }

    public bool OwnId { get; set; }

    public bool QueueDirectly { get; set; } = true;

    // The code of a customer whose create makes a save that fails, and goes on.
    public string? FailedSaveFor { get; set; }

    public int Creates { get; set; }

    public Func<IServiceProvider, Guid, Task>? BeforeUpdate { get; set; }

    public Func<IServiceProvider, Guid, Task>? BeforeDelete { get; set; }

    public Func<IServiceProvider, Guid, Task>? AfterDelete { get; set; }
}

// The users of the tenants, as the identity module of an application knows them.
public sealed class Users
{
    public List<(Guid Tenant, Guid Id, string Email)> All { get; } = [];
}

internal sealed class UserDirectory(Users users, ITenantContext tenant) : ILoadUserDirectory
{
    public Task<IReadOnlyList<Guid>> FindByEmailAsync(string email, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<Guid>>([.. users.All.Where(u => u.Tenant == tenant.CurrentTenantId && string.Equals(u.Email, email, StringComparison.OrdinalIgnoreCase)).Select(u => u.Id)]);

    public Task<bool> ExistsAsync(Guid userId, CancellationToken cancellationToken) => Task.FromResult(users.All.Any(u => u.Tenant == tenant.CurrentTenantId && u.Id == userId));
}

public sealed class Logs : ILoggerProvider
{
    public ConcurrentQueue<string> Lines { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Writer(Lines, categoryName);

    public void Dispose()
    {
    }

    private sealed class Writer(ConcurrentQueue<string> lines, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            lines.Enqueue(category + " scope " + state);
            return null;
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => lines.Enqueue(category + " " + formatter(state, exception) + " " + exception);
    }
}

internal sealed class SalesModule : IEolentModule
{
    private const string Manifest = """
        { "manifestVersion": "0.2", "name": "sales", "version": "0.1.0",
          "permissions": [
            { "name": "Sales.Deals.ReadAll", "description": "Read all deals." },
            { "name": "Sales.Deals.WriteAll", "description": "Change all deals." },
            { "name": "Sales.Projects.ReadAll", "description": "Read all projects." },
            { "name": "Sales.Projects.WriteAll", "description": "Change all projects." }
          ],
          "entities": [{ "name": "Customer", "softDelete": true, "sensitiveProperties": ["note"] }, { "name": "Invoice" },
            { "name": "Deal", "recordAccess": { "rule": "person", "readAll": "Sales.Deals.ReadAll", "writeAll": "Sales.Deals.WriteAll" } },
            { "name": "Project", "recordAccess": { "rule": "person", "readAll": "Sales.Projects.ReadAll", "writeAll": "Sales.Projects.WriteAll" } }],
          "events": [{ "name": "sales.customer.created", "direction": "publishes", "entity": "Customer" }] }
        """;

    public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(Manifest, "sales", options);

    public void ConfigureServices(IServiceCollection services)
    {
        services.AddScoped<IHandleDomainEvent<InvoiceAdded>, AddToCustomer>();
    }
}

internal static class SalesWriters
{
    public static void AddSalesWriters(this IServiceCollection services, bool updates = true, bool deletesInvoices = false, bool resolvesErased = false, IReadOnlyList<LoadValueRead>? invoiceReads = null)
    {
        services.AddEolentLoadWriter(new LoadWriter<CreateCustomer>
        {
            Module = "sales",
            Entity = "Customer",
            RecordType = typeof(Customer),
            Create = CreateCustomerAsync,
            Update = updates ? UpdateCustomerAsync : null,
            Delete = DeleteCustomerAsync,
            Rebuild = (provider, _) =>
            {
                provider.GetRequiredService<Switches>().Rebuilding?.Invoke();
                provider.GetRequiredService<Switches>().Rebuilt++;
                return Task.CompletedTask;
            },
        });
        services.AddEolentLoadWriter(new LoadWriter<CreateInvoice> { Module = "sales", Entity = "Invoice", RecordType = typeof(Invoice), Reads = invoiceReads ?? [], AsStored = new Dictionary<string, Func<string, string>> { ["number"] = static number => number.Replace(".", string.Empty, StringComparison.Ordinal) }, MayMark = ["Sales.Invoices.NegativeTotal", "Sales.Invoices.CustomerErased"], ResolvesErased = resolvesErased ? ["customerId"] : [], MayLeaveOut = ["Sales.Invoices.NothingToBill"], Create = CreateInvoiceAsync, Delete = deletesInvoices ? DeleteInvoiceAsync : null });
        services.AddEolentLoadWriter(new LoadWriter<CreateDeal> { Module = "sales", Entity = "Deal", RecordType = typeof(Deal), Create = CreateDealAsync, Delete = DeleteDealAsync });
        services.AddEolentLoadWriter(new LoadWriter<CreateProject>
        {
            Module = "sales",
            Entity = "Project",
            RecordType = typeof(Project),
            Create = CreateProjectAsync,
            Update = UpdateProjectAsync,
            Delete = DeleteProjectAsync,
        });
        services.AddEolentLoadSeries("Sales.Invoice", "number", static year => year is { } y ? FormattableString.Invariant($"sales.line:{y}") : "sales.line");
        services.AddSingleton<Users>();
        services.AddScoped<ILoadUserDirectory, UserDirectory>();
    }

    // What an ordinary create does: a record, an event, an e-mail, a job run, an event written on its own and a log line.
    public static async Task<Guid> CreateCustomerAsync(IServiceProvider services, CreateCustomer request, LoadRecord record, CancellationToken cancellationToken)
    {
        var switches = services.GetRequiredService<Switches>();
        if (switches.Before is { } before)
        {
            await before(request.Code);
        }

        switches.Creates++;
        var db = services.GetRequiredService<LoadContext>();
        var ids = services.GetRequiredService<IIdGenerator>();
        var customer = new Customer { Id = switches.OwnId ? Guid.CreateVersion7() : ids.NewId(), Code = request.Code, Name = request.Name, Note = request.Note, ReferredById = request.ReferredById, SellerId = request.SellerId, Profile = request.Profile };
        db.Customers.Add(customer);
        if (switches.AssignNumber)
        {
            var line = new LineNumber { Id = ids.NewId() };
            line.Request();
            db.Lines.Add(line);
        }

        if (switches.FailedSaveFor == request.Code)
        {
            // A second row of the load key: the save fails, and the create goes on as if nothing had happened.
            db.Set<LoadKeyRow>().Add(new LoadKeyRow { Id = 1, Fingerprint = "again" });
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (Exception failed) when (failed is DbUpdateException or UniqueViolationException)
            {
                foreach (var entry in db.ChangeTracker.Entries<LoadKeyRow>().ToList())
                {
                    entry.State = EntityState.Detached;
                }
            }
        }

        var outbox = services.GetRequiredService<IOutbox>();
        var envelope = outbox.Publish("sales.customer.created", new { code = request.Code });
        var mail = new EfMailSender(db, services.GetRequiredService<ITenantContext>(), ids, TimeProvider.System);
        await mail.QueueAsync(new MailMessage("welcome-" + request.Code, ["jana@example.com"], "s", "t"), cancellationToken);
        new EfJobRunWriter(db).AddRun(
            new JobRun { Id = Guid.CreateVersion7(), Job = "sales.jobs." + request.Code, TenantKey = services.GetRequiredService<ITenantContext>().RequireTenantId(), ScheduledAt = DateTimeOffset.UtcNow, Trigger = JobTrigger.Code, Status = JobRunStatus.Queued, MaxAttempts = 1, NextAttemptAt = DateTimeOffset.UtcNow },
            idempotencyKey: null);
        // An entry of a queued job, as IJobEntries.Add writes it (spec/jobs.md section 9).
        new EfJobRunWriter(db).AddEntry(
            new JobRun { Id = Guid.CreateVersion7(), Job = "sales.jobs.queue", TenantKey = services.GetRequiredService<ITenantContext>().RequireTenantId(), Key = request.Code, ScheduledAt = DateTimeOffset.UtcNow, Trigger = JobTrigger.Queue, Status = JobRunStatus.Queued, MaxAttempts = 1, NextAttemptAt = DateTimeOffset.UtcNow });
        if (switches.QueueDirectly)
        {
            db.Outbox.Add(new OutboxRow { Id = Guid.CreateVersion7(), Type = "sales.customer.created", Json = "{}", CreatedAt = DateTimeOffset.UtcNow, DueAt = DateTimeOffset.UtcNow });
        }

        services.GetRequiredService<ILoggerFactory>().CreateLogger("Sales").Log(LogLevel.Error, default, request.Name, null, static (s, _) => "created " + s);
        await services.GetRequiredService<IUnitOfWork>().CommitAsync(cancellationToken);
        return customer.Id;
    }

    public static async Task UpdateCustomerAsync(IServiceProvider services, CreateCustomer request, LoadRecord record, CancellationToken cancellationToken)
    {
        if (services.GetRequiredService<Switches>().BeforeUpdate is { } before)
        {
            await before(services, record.Id);
        }

        var db = services.GetRequiredService<LoadContext>();
        var customer = await db.Customers.SingleAsync(c => c.Id == record.Id, cancellationToken);
        (customer.Code, customer.Name, customer.Note, customer.ReferredById, customer.SellerId, customer.Profile) = (request.Code, request.Name, request.Note, request.ReferredById, request.SellerId, request.Profile);
        await services.GetRequiredService<IUnitOfWork>().CommitAsync(cancellationToken);
    }

    public static async Task DeleteCustomerAsync(IServiceProvider services, Guid id, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<LoadContext>();
        if (services.GetRequiredService<Switches>().BeforeDelete is { } before)
        {
            await before(services, id);
        }

        db.Customers.Remove(await db.Customers.SingleAsync(c => c.Id == id, cancellationToken));
        await services.GetRequiredService<IUnitOfWork>().CommitAsync(cancellationToken);
    }

    public static async Task DeleteInvoiceAsync(IServiceProvider services, Guid id, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<LoadContext>();
        db.Invoices.Remove(await db.Invoices.SingleAsync(i => i.Id == id, cancellationToken));
        await services.GetRequiredService<IUnitOfWork>().CommitAsync(cancellationToken);
    }

    public static async Task DeleteDealAsync(IServiceProvider services, Guid id, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<LoadContext>();
        db.Deals.Remove(await db.Deals.SingleAsync(d => d.Id == id, cancellationToken));
        await services.GetRequiredService<IUnitOfWork>().CommitAsync(cancellationToken);
    }

    public static async Task<Guid> CreateProjectAsync(IServiceProvider services, CreateProject request, LoadRecord record, CancellationToken cancellationToken)
    {
        services.GetRequiredService<LoadContext>().Projects.Add(new Project { Id = record.Id, Title = request.Title });
        await services.GetRequiredService<IUnitOfWork>().CommitAsync(cancellationToken);
        return record.Id;
    }

    public static async Task UpdateProjectAsync(IServiceProvider services, CreateProject request, LoadRecord record, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<LoadContext>();
        (await db.Projects.SingleAsync(p => p.Id == record.Id, cancellationToken)).Title = request.Title;
        await services.GetRequiredService<IUnitOfWork>().CommitAsync(cancellationToken);
    }

    public static async Task DeleteProjectAsync(IServiceProvider services, Guid id, CancellationToken cancellationToken)
    {
        if (services.GetRequiredService<Switches>().BeforeDelete is { } before)
        {
            await before(services, id);
        }

        var db = services.GetRequiredService<LoadContext>();
        var project = await db.Projects.SingleAsync(p => p.Id == id, cancellationToken);
        if (project.Title == "locked")
        {
            throw EolentException.Of("Sales.Projects.Locked", 409);
        }

        db.Projects.Remove(project);
        await services.GetRequiredService<IUnitOfWork>().CommitAsync(cancellationToken);
        if (services.GetRequiredService<Switches>().AfterDelete is { } after)
        {
            await after(services, id);
        }
    }

    public static async Task<Guid> CreateDealAsync(IServiceProvider services, CreateDeal request, LoadRecord record, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<LoadContext>();
        db.Deals.Add(new Deal { Id = record.Id, Title = request.Title });
        await services.GetRequiredService<IUnitOfWork>().CommitAsync(cancellationToken);
        return record.Id;
    }

    public static async Task<Guid> CreateInvoiceAsync(IServiceProvider services, CreateInvoice request, LoadRecord record, CancellationToken cancellationToken)
    {
        var switches = services.GetRequiredService<Switches>();
        if (switches.Before is { } before)
        {
            await before(request.Number);
        }

        // What an ordinary create refuses and a load may keep; and a rule that no writer names.
        if (request.Total < 0)
        {
            record.Mark("Sales.Invoices.NegativeTotal", "total");
        }

        if (request.Total > 1_000_000)
        {
            record.Mark("Sales.Invoices.TooLarge", "total");
        }

        if (record.RefersToErased("customerId"))
        {
            record.Mark("Sales.Invoices.CustomerErased", "customerId");
        }

        // Nothing to write; and a code that the writer does not name.
        if (request.Total == 0)
        {
            record.LeaveOut(request.Number == "INV-2" ? "Sales.Invoices.Empty" : "Sales.Invoices.NothingToBill");
        }

        var db = services.GetRequiredService<LoadContext>();
        var invoice = Invoice.Add(record.Id, request);
        db.Invoices.Add(invoice);
        await services.GetRequiredService<IUnitOfWork>().CommitAsync(cancellationToken);
        return invoice.Id;
    }
}
