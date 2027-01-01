using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Data;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Lines;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Numbering;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.RecordAccess;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Validation;
using Eolent.Sales.Domain;
using Eolent.Widgets.Domain;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

// The entities of the conformance category "lines" (hub spec/lines.md): an order with soft delete and a number without gaps, a quote that is deleted for good and a visit that belongs to the person who made it,
// each with lines. A record and its lines are saved in one request and one unit of work. The server computes the amounts, the same function for the preview as for the save. The kernel does the rest: it moves
// the record's version when a line changes, hides the lines of a record that the caller does not see, removes them with a record that goes for good and writes their audit entries with their parent.
namespace Eolent.Sales.Domain
{
    /// <summary>A record with lines.</summary>
    internal abstract class SalesDocument : ITenantScoped, IVersioned
    {
        public Guid Id { get; set; }

        public Guid TenantId { get; set; }

        public string Title { get; set; } = string.Empty;

        public string? Note { get; set; }

        /// <summary>Sensitive in the manifest: the audit log and a history record it as redacted.</summary>
        public string? AccountNumber { get; set; }

        /// <summary>A linked record, so that a history can give its name.</summary>
        public Guid? WidgetId { get; set; }

        public decimal Total { get; set; }

        public DateTimeOffset CreatedAt { get; set; }

        [AuditIgnore]
        public string Version { get; set; } = string.Empty;

        [AuditIgnore]
        public DateTimeOffset UpdatedAt { get; set; }
    }

    internal sealed class Order : SalesDocument, ISoftDeletable, IRequiresNumber
    {
        public const string Series = "sales.orders";

        public long? Number { get; set; }

        public bool IsDeleted { get; set; }

        public DateTimeOffset? DeletedAt { get; set; }

        public Guid? DeletedBy { get; set; }

        public string? NumberSequenceKey => Number is null ? Series : null;

        public void AssignNumber(long counter) => Number = counter;
    }

    internal sealed class Quote : SalesDocument;

    internal sealed class Visit : SalesDocument, IOwnedByPerson
    {
        public Guid? OwnerUserId { get; set; }
    }

    /// <summary>A line of a record. Its amount is computed by the server only.</summary>
    internal abstract class SalesLine : ITenantScoped, IRecordLine
    {
        public Guid Id { get; set; }

        public Guid TenantId { get; set; }

        public int Position { get; set; }

        public string Description { get; set; } = string.Empty;

        public string? Code { get; set; }

        public decimal Quantity { get; set; }

        public decimal UnitPrice { get; set; }

        public decimal Amount { get; set; }

        /// <summary>The id of the record the line belongs to; the column is named after the parent entity.</summary>
        public abstract Guid RecordId { get; }

        public abstract void BelongTo(Guid recordId);
    }

    internal sealed class OrderLine : SalesLine
    {
        public Guid OrderId { get; set; }

        public override Guid RecordId => OrderId;

        public override void BelongTo(Guid recordId) => OrderId = recordId;
    }

    internal sealed class QuoteLine : SalesLine
    {
        public Guid QuoteId { get; set; }

        public override Guid RecordId => QuoteId;

        public override void BelongTo(Guid recordId) => QuoteId = recordId;
    }

    internal sealed class VisitLine : SalesLine
    {
        public Guid VisitId { get; set; }

        public override Guid RecordId => VisitId;

        public override void BelongTo(Guid recordId) => VisitId = recordId;
    }

    /// <summary>The computing of amounts and totals, for the save and the preview alike.</summary>
    internal static class SalesAmounts
    {
        public const decimal Most = 1_000_000m;

        /// <summary>The amount of a line, or null while it cannot be computed.</summary>
        public static decimal? Amount(decimal? quantity, decimal? unitPrice)
            => quantity is >= 0 and <= Most && unitPrice is >= 0 and <= Most ? Math.Round(quantity.Value * unitPrice.Value, 2, MidpointRounding.AwayFromZero) : null;

        public static decimal Total(IEnumerable<decimal?> amounts) => amounts.Sum(static a => a ?? 0m);
    }
}

namespace Eolent.Samples.Minimal
{
    internal sealed class SalesModule : EolentModule
    {
        public override ModuleManifest LoadManifest(ManifestOptions options) => SampleManifests.Load("modules/sales.module.json", options);

        public override void ConfigureServices(IServiceCollection services)
        {
        }
    }

    internal static class SalesModel
    {
        public static void Configure(ModelBuilder modelBuilder)
        {
            Document<Order>(modelBuilder, "orders");
            modelBuilder.Entity<Order>().HasIndex(static o => new { o.TenantId, o.Number }).IsUnique();
            Document<Quote>(modelBuilder, "quotes");
            Document<Visit>(modelBuilder, "visits");
            Line<OrderLine>(modelBuilder, "order_lines");
            Line<QuoteLine>(modelBuilder, "quote_lines");
            Line<VisitLine>(modelBuilder, "visit_lines");
        }

        private static void Document<T>(ModelBuilder modelBuilder, string table)
            where T : SalesDocument
            => modelBuilder.Entity<T>(document =>
            {
                document.ToTable(table);
                document.HasKey(static d => d.Id);
                document.Property(static d => d.Id).ValueGeneratedNever();
                document.Property(static d => d.Title).HasMaxLength(200).IsRequired();
                document.Property(static d => d.Note).HasMaxLength(2000);
                document.Property(static d => d.AccountNumber).HasMaxLength(40);
                document.Property(static d => d.Total).HasPrecision(28, 4);
                document.HasIndex(static d => new { d.TenantId, d.CreatedAt });
            });

        // No unique index on the code: it is unique among the lines of one record, judged on the set that a save leaves, and a database would refuse a swap.
        private static void Line<T>(ModelBuilder modelBuilder, string table)
            where T : SalesLine
            => modelBuilder.Entity<T>(line =>
            {
                line.ToTable(table);
                line.HasKey(static l => l.Id);
                line.Property(static l => l.Id).ValueGeneratedNever();
                line.Property(static l => l.Description).HasMaxLength(200).IsRequired();
                line.Property(static l => l.Code).HasMaxLength(40);
                line.Property(static l => l.Quantity).HasPrecision(19, 4);
                line.Property(static l => l.UnitPrice).HasPrecision(19, 4);
                line.Property(static l => l.Amount).HasPrecision(19, 4);
            });
    }

    internal sealed record DocumentInput(string? Title, string? Note, string? AccountNumber, Guid? WidgetId);

    internal sealed record LineInput(string? Id, string? Description, string? Code, decimal? Quantity, decimal? UnitPrice);

    // What a create and a change send; for the description only, the body is read property by property.
    internal sealed record DocumentBody(string? Title, string? Note, string? AccountNumber, Guid? WidgetId, IReadOnlyList<LineInput>? Lines);

    internal sealed record PreviewBody(string? Id, string? Title, string? Note, string? AccountNumber, Guid? WidgetId, IReadOnlyList<LineInput>? Lines);

    internal sealed record DocumentLine(Guid Id, string Description, string? Code, decimal Quantity, decimal UnitPrice, decimal Amount);

    internal record DocumentItem(Guid Id, string Title, string? Note, string? AccountNumber, Guid? WidgetId, decimal Total, long? Number, Guid? OwnerUserId, string Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? DeletedAt, Guid? DeletedBy);

    internal sealed record DocumentResponse(Guid Id, string Title, string? Note, string? AccountNumber, Guid? WidgetId, decimal Total, long? Number, Guid? OwnerUserId, string Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? DeletedAt, Guid? DeletedBy, IReadOnlyList<DocumentLine> Lines)
        : DocumentItem(Id, Title, Note, AccountNumber, WidgetId, Total, Number, OwnerUserId, Version, CreatedAt, UpdatedAt, DeletedAt, DeletedBy);

    internal sealed record PreviewLine(decimal? Amount);

    internal sealed record PreviewResponse(decimal? Total, IReadOnlyList<PreviewLine> Lines);

    internal sealed record OrderLineItem(Guid Id, Guid OrderId, string Description, string? Code, decimal Quantity, decimal UnitPrice, decimal Amount);

    internal sealed record QuoteLineItem(Guid Id, Guid QuoteId, string Description, string? Code, decimal Quantity, decimal UnitPrice, decimal Amount);

    internal sealed record VisitLineItem(Guid Id, Guid VisitId, string Description, string? Code, decimal Quantity, decimal UnitPrice, decimal Amount);

    internal sealed class DocumentValidator : AbstractValidator<DocumentInput>
    {
        public DocumentValidator()
        {
            RuleFor(static d => d.Title).NotEmpty().MaximumLength(200);
            RuleFor(static d => d.Note).MaximumLength(2000);
            RuleFor(static d => d.AccountNumber).MaximumLength(40);
        }
    }

    internal sealed class LineValidator : AbstractValidator<LineInput>
    {
        public LineValidator()
        {
            RuleFor(static l => l.Description).NotEmpty().MaximumLength(200);
            RuleFor(static l => l.Code).MaximumLength(40);
            RuleFor(static l => l.Quantity).NotNull().InclusiveBetween(0, SalesAmounts.Most).PrecisionScale(19, 4, ignoreTrailingZeros: true);
            RuleFor(static l => l.UnitPrice).NotNull().InclusiveBetween(0, SalesAmounts.Most).PrecisionScale(19, 4, ignoreTrailingZeros: true);
        }
    }

    /// <summary>One kind of record with lines: what differs between orders, quotes and visits.</summary>
    internal sealed class DocumentKind<TRecord, TLine>
        where TRecord : SalesDocument, new()
        where TLine : SalesLine, new()
    {
        public required string Entity { get; init; }

        public required string Plural { get; init; }

        public required string Path { get; init; }

        public required string LinePath { get; init; }

        public string IdParameter => char.ToLowerInvariant(Entity[0]) + Entity[1..] + "Id";

        /// <summary>The property of a line that holds the id of its record (<c>OrderId</c>).</summary>
        public string ParentProperty => Entity + "Id";

        public string Permission(string action) => $"Sales.{Plural}.{action}";

        public required Func<TLine, object> Item { get; init; }
    }

    /// <summary>The operations of the sales module.</summary>
    internal static class SalesEndpoints
    {
        public const string Module = "sales";

        private static readonly ListQuerySpec Records = new() { Sortable = ["createdAt"], DefaultSort = new ListSort("createdAt", Descending: false) };

        private static readonly ListQuerySpec Orders = new() { Sortable = ["createdAt"], DefaultSort = new ListSort("createdAt", Descending: false), Filterable = [SoftDeleteEndpoints.DeletedFilter] };

        private static readonly DocumentKind<Order, OrderLine> OrderKind = new()
        {
            Entity = "Order",
            Plural = "Orders",
            Path = "/api/v1/orders",
            LinePath = "/api/v1/order-lines",
            Item = static l => new OrderLineItem(l.Id, l.OrderId, l.Description, l.Code, l.Quantity, l.UnitPrice, l.Amount),
        };

        private static readonly DocumentKind<Quote, QuoteLine> QuoteKind = new()
        {
            Entity = "Quote",
            Plural = "Quotes",
            Path = "/api/v1/quotes",
            LinePath = "/api/v1/quote-lines",
            Item = static l => new QuoteLineItem(l.Id, l.QuoteId, l.Description, l.Code, l.Quantity, l.UnitPrice, l.Amount),
        };

        private static readonly DocumentKind<Visit, VisitLine> VisitKind = new()
        {
            Entity = "Visit",
            Plural = "Visits",
            Path = "/api/v1/visits",
            LinePath = "/api/v1/visit-lines",
            Item = static l => new VisitLineItem(l.Id, l.VisitId, l.Description, l.Code, l.Quantity, l.UnitPrice, l.Amount),
        };

        public static IEndpointRouteBuilder MapEolentSales(this IEndpointRouteBuilder endpoints)
        {
            ArgumentNullException.ThrowIfNull(endpoints);
            Map<Order, OrderLine, OrderLineItem>(endpoints, OrderKind, Orders);
            Map<Quote, QuoteLine, QuoteLineItem>(endpoints, QuoteKind, Records);
            Map<Visit, VisitLine, VisitLineItem>(endpoints, VisitKind, Records);
            endpoints.MapRecordHistory(History(OrderKind));
            endpoints.MapRecordHistory(History(QuoteKind));
            endpoints.MapRecordHistory(History(VisitKind));
            endpoints.MapSoftDeleteActions(new SoftDeleteActions<DocumentResponse>
            {
                Module = Module,
                Entity = "Order",
                RecordPath = "/api/v1/orders/{orderId}",
                OperationPrefix = "salesOrders",
                RestorePermission = "Sales.Orders.Restore",
                PurgePermission = "Sales.Orders.Purge",
                Restore = static async (context, id) =>
                {
                    var order = await context.RequestServices.GetRequiredService<SoftDeleteOperations<SampleContext>>().RestoreAsync<Order>(Guid.TryParse(id, out var key) ? key : Guid.Empty, context.RequestAborted).ConfigureAwait(false);
                    var db = context.RequestServices.GetRequiredService<SampleContext>();
                    context.Response.SetETag(order);
                    return Show(order, await LinesAsync(db, OrderKind, order.Id, context.RequestAborted).ConfigureAwait(false));
                },
                Purge = static (context, id) => context.RequestServices.GetRequiredService<SoftDeleteOperations<SampleContext>>().PurgeAsync<Order>(Guid.TryParse(id, out var key) ? key : Guid.Empty, context.RequestAborted),
            });
            return endpoints;
        }

        private static void Map<TRecord, TLine, TItem>(IEndpointRouteBuilder endpoints, DocumentKind<TRecord, TLine> kind, ListQuerySpec spec)
            where TRecord : SalesDocument, new()
            where TLine : SalesLine, new()
        {
            var record = $"{kind.Path}/{{{kind.IdParameter}}}";
            var operations = "sales" + kind.Plural;
            var one = kind.Entity.ToLowerInvariant();
            endpoints.MapGet(kind.Path, (Func<HttpContext, SampleContext, ListCursorCodec, Task<IResult>>)((context, db, codec) => ListAsync(kind, spec, context, db, codec)))
                .RequirePermission(kind.Permission("Read"))
                .EolentOperation(Module, operations + "List", Tenancy.TenantScoped, kind.Entity, $"The {one}s of the current tenant, without their lines.")
                .EolentList(spec)
                .Produces<ListResponse<DocumentItem>>(StatusCodes.Status200OK);
            endpoints.MapPost(kind.Path, (Func<HttpContext, SampleContext, IUnitOfWork, IIdGenerator, TimeProvider, LineLimit, Task<IResult>>)((context, db, unit, ids, time, limit) => CreateAsync(kind, context, db, unit, ids, time, limit)))
                .RequirePermission(kind.Permission("Create"))
                .EolentOperation(Module, operations + "Create", Tenancy.TenantScoped, kind.Entity, $"Create a {one} with its lines.")
                .Accepts<DocumentBody>("application/json")
                .EmitsETag()
                .Produces<DocumentResponse>(StatusCodes.Status201Created);
            endpoints.MapPost(kind.Path + "/actions/preview", (Func<HttpContext, SampleContext, LineLimit, Task<IResult>>)((context, db, limit) => PreviewAsync<TRecord, TLine>(context, db, limit)))
                .RequirePermission(kind.Permission("Read"))
                .EolentOperation(Module, operations + "Preview", Tenancy.TenantScoped, kind.Entity, $"The amounts that a save of this {one} would store; nothing is saved.")
                .Accepts<PreviewBody>("application/json")
                .Produces<PreviewResponse>(StatusCodes.Status200OK);
            endpoints.MapGet(record, (Func<HttpContext, SampleContext, Task<IResult>>)((context, db) => GetAsync(kind, context, db)))
                .RequirePermission(kind.Permission("Read"))
                .EolentOperation(Module, operations + "Get", Tenancy.TenantScoped, kind.Entity, $"One {one} with its lines.")
                .EmitsETag()
                .Produces<DocumentResponse>(StatusCodes.Status200OK);
            endpoints.MapPatch(record, (Func<HttpContext, SampleContext, IUnitOfWork, IIdGenerator, TimeProvider, LineLimit, Task<IResult>>)((context, db, unit, ids, time, limit) => UpdateAsync(kind, context, db, unit, ids, time, limit)))
                .RequirePermission(kind.Permission("Update"))
                .EolentOperation(Module, operations + "Update", Tenancy.TenantScoped, kind.Entity, $"Change a {one}; lines, when sent, are the whole set.")
                .Accepts<DocumentBody>("application/merge-patch+json")
                .RequiresIfMatch()
                .EmitsETag()
                .Produces<DocumentResponse>(StatusCodes.Status200OK);
            endpoints.MapDelete(record, (Func<HttpContext, SampleContext, IUnitOfWork, Task<IResult>>)((context, db, unit) => DeleteAsync(kind, context, db, unit)))
                .RequirePermission(kind.Permission("Delete"))
                .EolentOperation(Module, operations + "Delete", Tenancy.TenantScoped, kind.Entity, $"Delete a {one} with its lines.")
                .RequiresIfMatch()
                .Produces(StatusCodes.Status204NoContent);
            var lines = new ListQuerySpec
            {
                Filterable = [new ListFilterSpec(kind.IdParameter, ListFilterType.Uuid)],
                Sortable = [kind.IdParameter],
                DefaultSort = new ListSort(kind.IdParameter, Descending: false),
            };
            endpoints.MapGet(kind.LinePath, (Func<HttpContext, SampleContext, ListCursorCodec, Task<IResult>>)((context, db, codec) => ListLinesAsync(kind, lines, context, db, codec)))
                .RequirePermission(kind.Permission("Read"))
                .EolentOperation(Module, $"sales{kind.Entity}LinesList", Tenancy.TenantScoped, kind.Entity + "Line", $"The lines of the {one}s that the caller may read.")
                .EolentList(lines)
                .Produces<ListResponse<TItem>>(StatusCodes.Status200OK);
        }

        private static DocumentResponse Show<TLine>(SalesDocument d, IEnumerable<TLine> lines)
            where TLine : SalesLine
            => new(d.Id, d.Title, d.Note, d.AccountNumber, d.WidgetId, d.Total, (d as Order)?.Number, (d as Visit)?.OwnerUserId, d.Version, d.CreatedAt, d.UpdatedAt, (d as Order)?.DeletedAt, (d as Order)?.DeletedBy,
                [.. lines.OrderBy(static l => l.Position).Select(static l => new DocumentLine(l.Id, l.Description, l.Code, l.Quantity, l.UnitPrice, l.Amount))]);

        private static DocumentItem Item(SalesDocument d)
            => new(d.Id, d.Title, d.Note, d.AccountNumber, d.WidgetId, d.Total, (d as Order)?.Number, (d as Visit)?.OwnerUserId, d.Version, d.CreatedAt, d.UpdatedAt, (d as Order)?.DeletedAt, (d as Order)?.DeletedBy);

        private static Task<List<TLine>> LinesAsync<TRecord, TLine>(SampleContext db, DocumentKind<TRecord, TLine> kind, Guid recordId, CancellationToken cancellationToken)
            where TRecord : SalesDocument, new()
            where TLine : SalesLine, new()
        {
            var property = kind.ParentProperty;
            return db.Set<TLine>().Where(l => EF.Property<Guid>(l, property) == recordId).OrderBy(static l => l.Position).ToListAsync(cancellationToken);
        }

        // The record of the path as the caller sees it: the filters of tenant, soft delete and record access make another a 404.
        private static async Task<TRecord> FindAsync<TRecord, TLine>(DocumentKind<TRecord, TLine> kind, HttpContext context, IQueryable<TRecord> records)
            where TRecord : SalesDocument, new()
            where TLine : SalesLine, new()
        {
            var found = Guid.TryParse(context.GetRouteValue(kind.IdParameter) as string, out var id)
                ? await records.SingleOrDefaultAsync(r => r.Id == id, context.RequestAborted).ConfigureAwait(false)
                : null;
            return found ?? throw EolentException.NotFound();
        }

        private static async Task<IResult> ListAsync<TRecord, TLine>(DocumentKind<TRecord, TLine> kind, ListQuerySpec spec, HttpContext context, SampleContext db, ListCursorCodec codec)
            where TRecord : SalesDocument, new()
            where TLine : SalesLine, new()
        {
            var request = ListQueryParser.Parse(context.Request, spec);
            var records = db.Set<TRecord>().AsNoTracking();
            if (typeof(TRecord) == typeof(Order) && await SoftDeleteEndpoints.RequestsDeletedAsync(context, request, "Sales.Orders.Restore", "Sales.Orders.Purge").ConfigureAwait(false))
            {
                records = (IQueryable<TRecord>)db.Deleted<Order>().AsNoTracking();
            }

            var descending = request.Sort[0].Descending;
            var cancellation = context.RequestAborted;
            int? total = request.IncludeTotal ? await records.CountAsync(cancellation).ConfigureAwait(false) : null;
            var purpose = "sales." + kind.Plural;
            if (request.Cursor is not null)
            {
                var position = codec.Decode(purpose, request, request.Cursor);
                if (position.Count != 2 || !Guid.TryParse(position[1], out var after)
                    || !DateTimeOffset.TryParse(position[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var created))
                {
                    throw new EolentValidationException([ValidationItem.InvalidParameter("cursor")]);
                }

                records = descending
                    ? records.Where(r => r.CreatedAt < created || (r.CreatedAt == created && r.Id.CompareTo(after) < 0))
                    : records.Where(r => r.CreatedAt > created || (r.CreatedAt == created && r.Id.CompareTo(after) > 0));
            }

            var ordered = descending ? records.OrderByDescending(static r => r.CreatedAt).ThenByDescending(static r => r.Id) : records.OrderBy(static r => r.CreatedAt).ThenBy(static r => r.Id);
            var rows = await ordered.Take(request.Limit + 1).ToListAsync(cancellation).ConfigureAwait(false);
            var page = rows.Take(request.Limit).ToList();
            var next = rows.Count > request.Limit ? codec.Encode(purpose, request, [page[^1].CreatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture), page[^1].Id.ToString()]) : null;
            return Results.Json(new ListResponse<DocumentItem>([.. page.Select(Item)], next, total));
        }

        private static async Task<IResult> ListLinesAsync<TRecord, TLine>(DocumentKind<TRecord, TLine> kind, ListQuerySpec spec, HttpContext context, SampleContext db, ListCursorCodec codec)
            where TRecord : SalesDocument, new()
            where TLine : SalesLine, new()
        {
            var request = ListQueryParser.Parse(context.Request, spec);
            var property = kind.ParentProperty;
            // The kernel's filter of lines shows only those whose record the caller may read.
            var lines = db.Set<TLine>().AsNoTracking();
            if (request.Equal.TryGetValue(kind.IdParameter, out var values))
            {
                var ids = values.Cast<Guid>().ToList();
                lines = lines.Where(l => ids.Contains(EF.Property<Guid>(l, property)));
            }

            var descending = request.Sort[0].Descending;
            var cancellation = context.RequestAborted;
            int? total = request.IncludeTotal ? await lines.CountAsync(cancellation).ConfigureAwait(false) : null;
            var purpose = "sales." + kind.Entity + "Lines";
            if (request.Cursor is not null)
            {
                var position = codec.Decode(purpose, request, request.Cursor);
                if (position.Count != 3 || !Guid.TryParse(position[0], out var record) || !int.TryParse(position[1], CultureInfo.InvariantCulture, out var place) || !Guid.TryParse(position[2], out var after))
                {
                    throw new EolentValidationException([ValidationItem.InvalidParameter("cursor")]);
                }

                // The lines of one record stay in their order in both directions of the records.
                lines = descending
                    ? lines.Where(l => EF.Property<Guid>(l, property).CompareTo(record) < 0 || (EF.Property<Guid>(l, property) == record && (l.Position > place || (l.Position == place && l.Id.CompareTo(after) > 0))))
                    : lines.Where(l => EF.Property<Guid>(l, property).CompareTo(record) > 0 || (EF.Property<Guid>(l, property) == record && (l.Position > place || (l.Position == place && l.Id.CompareTo(after) > 0))));
            }

            var byRecord = descending ? lines.OrderByDescending(l => EF.Property<Guid>(l, property)) : lines.OrderBy(l => EF.Property<Guid>(l, property));
            var rows = await byRecord.ThenBy(static l => l.Position).ThenBy(static l => l.Id).Take(request.Limit + 1).ToListAsync(cancellation).ConfigureAwait(false);
            var page = rows.Take(request.Limit).ToList();
            var next = rows.Count > request.Limit
                ? codec.Encode(purpose, request, [page[^1].RecordId.ToString(), page[^1].Position.ToString(CultureInfo.InvariantCulture), page[^1].Id.ToString()])
                : null;
            return Results.Json(new ListResponse<object>([.. page.Select(kind.Item)], next, total));
        }

        private static async Task<IResult> GetAsync<TRecord, TLine>(DocumentKind<TRecord, TLine> kind, HttpContext context, SampleContext db)
            where TRecord : SalesDocument, new()
            where TLine : SalesLine, new()
        {
            var record = await FindAsync(kind, context, db.Set<TRecord>().AsNoTracking()).ConfigureAwait(false);
            context.Response.SetETag(record);
            return Results.Ok(Show(record, await LinesAsync(db, kind, record.Id, context.RequestAborted).ConfigureAwait(false)));
        }

        private static async Task<IResult> CreateAsync<TRecord, TLine>(DocumentKind<TRecord, TLine> kind, HttpContext context, SampleContext db, IUnitOfWork unit, IIdGenerator ids, TimeProvider time, LineLimit limit)
            where TRecord : SalesDocument, new()
            where TLine : SalesLine, new()
        {
            var body = await context.Request.ReadJsonBodyAsync<JsonElement>(context.RequestAborted).ConfigureAwait(false);
            var errors = new List<ValidationItem>();
            var input = context.Request.ReadRecord<DocumentInput>(body, errors);
            var sent = context.Request.ReadLines<LineInput>(body, limit, nullIsNone: true, errors) ?? [];
            await CheckWidgetAsync(db, input.WidgetId, errors, context.RequestAborted).ConfigureAwait(false);
            var set = Check(input, sent, Array.Empty<TLine>(), errors);

            var now = time.GetUtcNow();
            var record = new TRecord { Id = ids.NewId(), Title = input.Title!, Note = input.Note, AccountNumber = input.AccountNumber, WidgetId = input.WidgetId, CreatedAt = now, UpdatedAt = now };
            if (record is Order)
            {
                await context.RequestServices.GetRequiredService<ISequenceAdmin>().EnsureAsync(Order.Series, 1, context.RequestAborted).ConfigureAwait(false);
            }

            db.Add(record);
            var lines = Apply(db, record, set, ids);
            await unit.CommitAsync(context.RequestAborted).ConfigureAwait(false);
            context.Response.SetETag(record);
            return Results.Created($"{kind.Path}/{record.Id}", Show(record, lines));
        }

        // A name is matched as the reader of the body matches it, whatever its letter case: a value that is read is never dropped.
        private static JsonElement? Named(JsonElement body, string name)
        {
            foreach (var property in body.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    return property.Value;
                }
            }

            return null;
        }

        private static async Task<IResult> UpdateAsync<TRecord, TLine>(DocumentKind<TRecord, TLine> kind, HttpContext context, SampleContext db, IUnitOfWork unit, IIdGenerator ids, TimeProvider time, LineLimit limit)
            where TRecord : SalesDocument, new()
            where TLine : SalesLine, new()
        {
            var record = await FindAsync(kind, context, db.Set<TRecord>()).ConfigureAwait(false);
            context.Request.CheckIfMatch(record);
            var body = await context.Request.ReadJsonBodyAsync<JsonElement>(context.RequestAborted).ConfigureAwait(false);
            var errors = new List<ValidationItem>();
            var patch = context.Request.ReadRecord<DocumentInput>(body, errors);
            var input = new DocumentInput(
                Named(body, "title") is null ? record.Title : patch.Title,
                Named(body, "note") is null ? record.Note : patch.Note,
                Named(body, "accountNumber") is null ? record.AccountNumber : patch.AccountNumber,
                Named(body, "widgetId") is null ? record.WidgetId : patch.WidgetId);
            var sent = context.Request.ReadLines<LineInput>(body, limit, nullIsNone: false, errors);
            var existing = await LinesAsync(db, kind, record.Id, context.RequestAborted).ConfigureAwait(false);
            if (input.WidgetId != record.WidgetId)
            {
                await CheckWidgetAsync(db, input.WidgetId, errors, context.RequestAborted).ConfigureAwait(false);
            }

            var set = Check(input, sent, existing, errors);

            record.Title = input.Title!;
            record.Note = input.Note;
            record.AccountNumber = input.AccountNumber;
            record.WidgetId = input.WidgetId;
            record.UpdatedAt = time.GetUtcNow();
            var lines = sent is null ? existing : Apply(db, record, set, ids);
            await unit.CommitAsync(context.RequestAborted).ConfigureAwait(false);
            context.Response.SetETag(record);
            return Results.Ok(Show(record, lines));
        }

        private static async Task CheckWidgetAsync(SampleContext db, Guid? widgetId, List<ValidationItem> errors, CancellationToken cancellationToken)
        {
            if (widgetId is { } id && !await db.HasRecordAsync<Widget>(id, cancellationToken).ConfigureAwait(false))
            {
                errors.Add(ValidationItem.InvalidParameter("widgetId"));
            }
        }

        // The history of each kind (hub spec/history.md): the changes of the record and its lines, with the names of the linked widget and of the owner of a visit.
        private static RecordHistory History<TRecord, TLine>(DocumentKind<TRecord, TLine> kind)
            where TRecord : SalesDocument, new()
            where TLine : SalesLine, new()
            => new()
            {
                Module = Module,
                Entity = kind.Entity,
                RecordPath = $"{kind.Path}/{{{kind.IdParameter}}}",
                OperationPrefix = "sales" + kind.Plural,
                HistoryPermission = kind.Permission("ReadHistory"),
                ReadPermission = kind.Permission("Read"),
                Exists = static (context, id) => context.RequestServices.GetRequiredService<SampleContext>().HasRecordAsync<TRecord>(id, context.RequestAborted),
                References =
                [
                    new HistoryReference
                    {
                        Property = "widgetId",
                        ReadPermission = "Widgets.Widgets.Read",
                        Names = static (context, ids, deleted) => context.RequestServices.GetRequiredService<SampleContext>().RecordNamesAsync<Widget>(ids, static w => w.Name, deleted, context.RequestAborted),
                    },
                ],
                People = typeof(TRecord) == typeof(Visit) ? ["ownerUserId"] : [],
            };

        // Everything that is wrong with the record and its lines, in one answer. The rules between the lines are judged on the set that the save would leave, which is the set sent.
        private static LineSet<TLine, LineInput> Check<TLine>(DocumentInput input, IReadOnlyList<LineInput?>? sent, IReadOnlyList<TLine> existing, List<ValidationItem> errors)
            where TLine : SalesLine
        {
            new DocumentValidator().Validate(input).AddTo(errors);
            var set = RecordLines.Match(sent is null ? [] : existing, sent ?? [], static l => l.Id, errors);
            if (sent is not null)
            {
                var validator = new LineValidator();
                for (var index = 0; index < sent.Count; index++)
                {
                    if (sent[index] is { } line)
                    {
                        validator.Validate(line).AddTo(errors, RecordLines.PointerOf(index));
                    }
                }

                RecordLines.Unique(sent, static l => string.IsNullOrEmpty(l.Code) ? null : l.Code, "code", errors);
            }

            return errors.Count > 0 ? throw new EolentValidationException(errors) : set;
        }

        // The lines sent become the lines of the record: each one whole, in the order sent; a line that is not sent is removed for good.
        private static List<TLine> Apply<TLine>(SampleContext db, SalesDocument record, LineSet<TLine, LineInput> set, IIdGenerator ids)
            where TLine : SalesLine, new()
        {
            var lines = new List<TLine>(set.Sent.Count);
            foreach (var (index, input, existing) in set.Sent)
            {
                var line = existing ?? new TLine { Id = ids.NewId() };
                line.Position = index;
                line.Description = input.Description!;
                line.Code = string.IsNullOrEmpty(input.Code) ? null : input.Code;
                line.Quantity = input.Quantity!.Value;
                line.UnitPrice = input.UnitPrice!.Value;
                line.Amount = SalesAmounts.Amount(input.Quantity, input.UnitPrice)!.Value;
                if (existing is null)
                {
                    line.BelongTo(record.Id);
                    db.Add(line);
                }

                lines.Add(line);
            }

            db.RemoveRange(set.Removed);
            record.Total = SalesAmounts.Total(lines.Select(static l => (decimal?)l.Amount));
            return lines;
        }

        // The amounts a save would store, from the same function, with nothing read but the record that is named, and nothing written. Unfinished input is not an error.
        private static async Task<IResult> PreviewAsync<TRecord, TLine>(HttpContext context, SampleContext db, LineLimit limit)
            where TRecord : SalesDocument, new()
            where TLine : SalesLine, new()
        {
            var body = await context.Request.ReadJsonBodyAsync<JsonElement>(context.RequestAborted).ConfigureAwait(false);
            var errors = new List<ValidationItem>();
            _ = context.Request.ReadRecord<DocumentInput>(body, errors);
            var sent = context.Request.ReadLines<LineInput>(body, limit, nullIsNone: true, errors) ?? [];
            if (errors.Count > 0)
            {
                throw new EolentValidationException(errors);
            }

            if (Named(body, "id") is { ValueKind: not JsonValueKind.Null } named)
            {
                var id = named.ValueKind == JsonValueKind.String && Guid.TryParse(named.GetString(), out var key) ? key : (Guid?)null;
                if (id is null || !await db.Set<TRecord>().AsNoTracking().AnyAsync(r => r.Id == id, context.RequestAborted).ConfigureAwait(false))
                {
                    throw EolentException.NotFound();
                }
            }

            var amounts = sent.Select(static l => SalesAmounts.Amount(l?.Quantity, l?.UnitPrice)).ToList();
            return Results.Ok(new PreviewResponse(SalesAmounts.Total(amounts), [.. amounts.Select(static a => new PreviewLine(a))]));
        }

        private static async Task<IResult> DeleteAsync<TRecord, TLine>(DocumentKind<TRecord, TLine> kind, HttpContext context, SampleContext db, IUnitOfWork unit)
            where TRecord : SalesDocument, new()
            where TLine : SalesLine, new()
        {
            var record = await FindAsync(kind, context, db.Set<TRecord>()).ConfigureAwait(false);
            context.Request.CheckIfMatch(record);
            // A plain Remove: an order is flagged (hub ADR 0039) and keeps its lines, a quote and a visit go and the data layer removes their lines with them.
            db.Remove(record);
            await unit.CommitAsync(context.RequestAborted).ConfigureAwait(false);
            return Results.NoContent();
        }
    }
}
