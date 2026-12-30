using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Jobs.Infrastructure;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Load;
using Eolent.Kernel.Mail;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Numbering;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Eolent.Mail.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Eolent.Kernel.Data.LoadContract;

// A small application of invented shops: customers and their invoices, with creates that publish, send and queue, as a real module does.
public sealed class Customer : ITenantScoped, IVersioned
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public string Code { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string? Note { get; set; }

    public decimal InvoiceTotal { get; set; }

    public string Version { get; set; } = string.Empty;
}

public sealed record InvoiceAdded(Guid CustomerId, decimal Total) : IDomainEvent;

public sealed class Invoice : AggregateRoot, ITenantScoped
{
    public Guid TenantId { get; set; }

    public Guid CustomerId { get; set; }

    public string Number { get; set; } = string.Empty;

    public decimal Total { get; set; }

    public DateOnly IssuedOn { get; set; }

    public DateTimeOffset? PaidAt { get; set; }

    public static Invoice Add(Guid id, CreateInvoice request)
    {
        var invoice = new Invoice { Id = id, CustomerId = request.CustomerId, Number = request.Number, Total = request.Total, IssuedOn = request.IssuedOn, PaidAt = request.PaidAt?.ToUniversalTime() };
        invoice.Raise(new InvoiceAdded(request.CustomerId, request.Total));
        return invoice;
    }
}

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

public sealed record CreateCustomer(string Code, string Name, string? Note = null);

public sealed record CreateInvoice(Guid CustomerId, string Number, decimal Total, DateOnly IssuedOn, DateTimeOffset? PaidAt = null);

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
        });
        modelBuilder.Entity<LineNumber>().Property(l => l.Id).ValueGeneratedNever();
    }
}

// What a test does to the creates of the application.
public sealed class Switches
{
    // Called before each create with the code or number of the record.
    public Func<string, Task>? Before { get; set; }

    public int Rebuilt { get; set; }

    public bool AssignNumber { get; set; }

    public bool OwnId { get; set; }

    public bool QueueDirectly { get; set; } = true;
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
          "entities": [{ "name": "Customer" }, { "name": "Invoice" }],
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
    public static void AddSalesWriters(this IServiceCollection services)
    {
        services.AddEolentLoadWriter(new LoadWriter<CreateCustomer>
        {
            Module = "sales",
            Entity = "Customer",
            Create = CreateCustomerAsync,
            Rebuild = (provider, _) =>
            {
                provider.GetRequiredService<Switches>().Rebuilt++;
                return Task.CompletedTask;
            },
        });
        services.AddEolentLoadWriter(new LoadWriter<CreateInvoice> { Module = "sales", Entity = "Invoice", Create = CreateInvoiceAsync });
    }

    // What an ordinary create does: a record, an event, an e-mail, a job run, an event written on its own and a log line.
    public static async Task<Guid> CreateCustomerAsync(IServiceProvider services, CreateCustomer request, LoadRecord record, CancellationToken cancellationToken)
    {
        var switches = services.GetRequiredService<Switches>();
        if (switches.Before is { } before)
        {
            await before(request.Code);
        }

        var db = services.GetRequiredService<LoadContext>();
        var ids = services.GetRequiredService<IIdGenerator>();
        var customer = new Customer { Id = switches.OwnId ? Guid.CreateVersion7() : ids.NewId(), Code = request.Code, Name = request.Name, Note = request.Note };
        db.Customers.Add(customer);
        if (switches.AssignNumber)
        {
            var line = new LineNumber { Id = ids.NewId() };
            line.Request();
            db.Lines.Add(line);
        }

        var outbox = services.GetRequiredService<IOutbox>();
        var envelope = outbox.Publish("sales.customer.created", new { code = request.Code });
        var mail = new EfMailSender(db, services.GetRequiredService<ITenantContext>(), ids, TimeProvider.System);
        await mail.QueueAsync(new MailMessage("welcome-" + request.Code, ["jana@example.com"], "s", "t"), cancellationToken);
        new EfJobRunWriter(db).AddRun(
            new JobRun { Id = Guid.CreateVersion7(), Job = "sales.jobs." + request.Code, TenantKey = services.GetRequiredService<ITenantContext>().RequireTenantId(), ScheduledAt = DateTimeOffset.UtcNow, Trigger = JobTrigger.Code, Status = JobRunStatus.Queued, MaxAttempts = 1, NextAttemptAt = DateTimeOffset.UtcNow },
            idempotencyKey: null);
        if (switches.QueueDirectly)
        {
            db.Outbox.Add(new OutboxRow { Id = Guid.CreateVersion7(), Type = "sales.customer.created", Json = "{}", CreatedAt = DateTimeOffset.UtcNow, DueAt = DateTimeOffset.UtcNow });
        }

        services.GetRequiredService<ILoggerFactory>().CreateLogger("Sales").Log(LogLevel.Error, default, request.Name, null, static (s, _) => "created " + s);
        await services.GetRequiredService<IUnitOfWork>().CommitAsync(cancellationToken);
        return customer.Id;
    }

    public static async Task<Guid> CreateInvoiceAsync(IServiceProvider services, CreateInvoice request, LoadRecord record, CancellationToken cancellationToken)
    {
        var switches = services.GetRequiredService<Switches>();
        if (switches.Before is { } before)
        {
            await before(request.Number);
        }

        var db = services.GetRequiredService<LoadContext>();
        var invoice = Invoice.Add(record.Id, request);
        db.Invoices.Add(invoice);
        await services.GetRequiredService<IUnitOfWork>().CommitAsync(cancellationToken);
        return invoice.Id;
    }
}
