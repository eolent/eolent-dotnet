using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Eolent.Files.Api;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Data;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Validation;
using Eolent.Widgets.Domain;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Widgets.Domain
{
    /// <summary>The sample entity. It implements <see cref="ITenantScoped"/> because the manifest says tenantScoped: the data layer then isolates its rows by tenant.</summary>
    internal sealed class Widget : ITenantScoped, IVersioned
    {
        public Guid Id { get; set; }

        public Guid TenantId { get; set; }

        public string Name { get; set; } = string.Empty;

        /// <summary>A JSON field (spec/api-conventions.md section 4): an object of any shape.</summary>
        public JsonField? Attributes { get; set; }

        public DateTimeOffset CreatedAt { get; set; }

        /// <summary>The concurrency token and the version the API shows; the data layer sets it on every change. Not audited: it changes with every change.</summary>
        [AuditIgnore]
        public string Version { get; set; } = string.Empty;

        /// <summary>Bookkeeping that changes with every change: kept out of the change sets of the audit entries.</summary>
        [AuditIgnore]
        public DateTimeOffset UpdatedAt { get; set; }
    }
}

namespace Eolent.Samples.Minimal
{
    /// <summary>The application's context: the sample entity and, through the modules' models, the audit tables and the outbox.</summary>
    internal sealed class SampleContext(DbContextOptions<SampleContext> options, ITenantContext tenant, IModuleCatalog catalog, IEnumerable<IModuleModel> models)
        : EolentDbContext(options, tenant, catalog, models)
    {
        private readonly bool _bench = catalog.Find(GadgetEndpoints.Module) is not null;

        public DbSet<Widget> Widgets => Set<Widget>();

        public DbSet<Eolent.Registers.Domain.Register> Registers => Set<Eolent.Registers.Domain.Register>();

        public DbSet<Eolent.Registers.Domain.Ticket> Tickets => Set<Eolent.Registers.Domain.Ticket>();

        public DbSet<Eolent.Notes.Domain.Note> Notes => Set<Eolent.Notes.Domain.Note>();

        public DbSet<Eolent.Notes.Domain.Stamp> Stamps => Set<Eolent.Notes.Domain.Stamp>();

        public DbSet<Eolent.Contracts.Domain.Contract> Contracts => Set<Eolent.Contracts.Domain.Contract>();

        public DbSet<Eolent.Contracts.Domain.Partner> Partners => Set<Eolent.Contracts.Domain.Partner>();

        public DbSet<Eolent.Deals.Domain.Deal> Deals => Set<Eolent.Deals.Domain.Deal>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            SalesModel.Configure(modelBuilder);
            modelBuilder.Entity<Widget>(widget =>
            {
                widget.ToTable("widgets");
                widget.HasKey(static w => w.Id);
                widget.Property(static w => w.Id).ValueGeneratedNever();
                widget.Property(static w => w.Name).HasMaxLength(100).IsRequired();
                widget.HasIndex(static w => new { w.TenantId, w.Name });
                widget.HasIndex(static w => new { w.TenantId, w.CreatedAt });
            });
            modelBuilder.Entity<Eolent.Registers.Domain.Register>(register =>
            {
                register.ToTable("registers");
                register.HasKey(static r => r.Id);
                register.Property(static r => r.Id).ValueGeneratedNever();
                register.Property(static r => r.Title).HasMaxLength(200).IsRequired();
                register.Property(static r => r.Number).HasMaxLength(60);
                // The number is unique in the tenant, not within what a caller sees (spec/record-access.md R4): a plain index, so the database decides.
                register.HasIndex(static r => new { r.TenantId, r.Number }).IsUnique();
                register.HasIndex(static r => new { r.TenantId, r.CreatedAt });
            });
            modelBuilder.Entity<Eolent.Registers.Domain.Ticket>(ticket =>
            {
                ticket.ToTable("tickets");
                ticket.HasKey(static t => t.Id);
                ticket.Property(static t => t.Id).ValueGeneratedNever();
                ticket.Property(static t => t.Title).HasMaxLength(200).IsRequired();
                ticket.HasIndex(static t => new { t.TenantId, t.CreatedAt });
            });
            modelBuilder.Entity<Eolent.Notes.Domain.Note>(note =>
            {
                note.ToTable("notes");
                note.HasKey(static n => n.Id);
                note.Property(static n => n.Id).ValueGeneratedNever();
                note.Property(static n => n.Title).HasMaxLength(200).IsRequired();
                note.Property(static n => n.Code).HasMaxLength(60);
                // The code is unique in the tenant whether or not the note is deleted (spec/soft-delete.md section 3): a plain index, no filter, so a deleted note keeps its code.
                // The sample runs on PostgreSQL, where NULLs are distinct, so notes without a code do not clash; on SQL Server a unique index treats NULLs as equal, and a module there adds a filter on Code IS NOT NULL.
                note.HasIndex(static n => new { n.TenantId, n.Code }).IsUnique();
                note.HasIndex(static n => new { n.TenantId, n.CreatedAt });
                note.HasIndex(static n => new { n.TenantId, n.IsDeleted, n.DeletedAt });
            });
            modelBuilder.Entity<Eolent.Notes.Domain.Stamp>(stamp =>
            {
                stamp.ToTable("stamps");
                stamp.HasKey(static s => s.Id);
                stamp.Property(static s => s.Id).ValueGeneratedNever();
                stamp.Property(static s => s.Title).HasMaxLength(200).IsRequired();
                stamp.HasIndex(static s => new { s.TenantId, s.CreatedAt });
            });
            modelBuilder.Entity<Eolent.Contracts.Domain.Contract>(contract =>
            {
                contract.ToTable("contracts");
                contract.HasKey(static c => c.Id);
                contract.Property(static c => c.Id).ValueGeneratedNever();
                contract.Property(static c => c.Number).HasMaxLength(60).IsRequired();
                contract.Property(static c => c.Title).HasMaxLength(200).IsRequired();
                contract.Property(static c => c.Code).HasMaxLength(60);
                contract.HasIndex(static c => new { c.TenantId, c.Number }).IsUnique();
                // A second unique rule that only the database enforces; NULLs are distinct on PostgreSQL, where the sample runs.
                contract.HasIndex(static c => new { c.TenantId, c.Code }).IsUnique();
                contract.HasIndex(static c => new { c.TenantId, c.Serial });
            });
            modelBuilder.Entity<Eolent.Contracts.Domain.Partner>(partner =>
            {
                partner.ToTable("partners");
                partner.HasKey(static p => p.Id);
                partner.Property(static p => p.Id).ValueGeneratedNever();
                partner.Property(static p => p.Name).HasMaxLength(200).IsRequired();
                partner.HasIndex(static p => new { p.TenantId, p.Name });
            });
            modelBuilder.Entity<Eolent.Deals.Domain.Deal>(deal =>
            {
                deal.ToTable("deals");
                deal.HasKey(static d => d.Id);
                deal.Property(static d => d.Id).ValueGeneratedNever();
                deal.Property(static d => d.Name).HasMaxLength(200).IsRequired();
                deal.Property(static d => d.Amount).HasPrecision(18, 2);
                deal.Property(static d => d.Discount).HasPrecision(5, 2);
                deal.Property(static d => d.State).HasMaxLength(10).IsRequired();
                deal.HasIndex(static d => new { d.TenantId, d.Name });
            });
            if (!_bench)
            {
                return;
            }

            // The tables of the bench module, only when the host loads it (EOLENT_SAMPLE_BENCH). The model is built once per process, and the switch does not change within one.
            modelBuilder.Entity<Gadgets.Domain.Gadget>(gadget =>
            {
                gadget.ToTable("gadgets");
                gadget.HasKey(static g => g.Id);
                gadget.Property(static g => g.Id).ValueGeneratedNever();
                gadget.Property(static g => g.Name).HasMaxLength(100).IsRequired();
                gadget.Property(static g => g.CountryCode).HasMaxLength(2);
                gadget.Property(static g => g.CurrencyCode).HasMaxLength(3);
                gadget.HasIndex(static g => new { g.TenantId, g.Name });
                gadget.HasIndex(static g => new { g.TenantId, g.ParentId });
            });
            modelBuilder.Entity<Gadgets.Domain.GadgetLink>(link =>
            {
                link.ToTable("gadget_links");
                link.HasKey(static l => l.Id);
                link.Property(static l => l.Id).ValueGeneratedNever();
                link.HasIndex(static l => new { l.TenantId, l.GadgetId });
            });
        }
    }

    /// <summary>What a client sends to create a widget.</summary>
    internal sealed record CreateWidget(string Name, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? Translations = null)
    {
        // A property, so the description lists it as optional.
        public JsonField? Attributes { get; init; }
    }

    /// <summary>What a client sends to change a widget: a JSON Merge Patch, so every property is optional and an absent one is left alone. The name is not nullable: a null name is rejected, so the description does not offer one.</summary>
    internal sealed class UpdateWidget
    {
        // A property, not a constructor parameter with a default: the description then lists the property as optional (absent means no change) without publishing a default value for it.
        public string Name { get; init; } = string.Empty;

        public JsonField? Attributes { get; init; }

        /// <summary>Texts in other languages (spec/content-languages.md section 4).</summary>
        public JsonElement? Translations { get; init; }
    }

    /// <summary>A widget as the API shows it: <c>id</c>, <c>createdAt</c> and <c>updatedAt</c> are on every persisted resource (spec/api-conventions.md section 4); <c>version</c> is the concurrency token (section 7), also sent as the <c>ETag</c>.</summary>
    internal sealed record WidgetResponse(Guid Id, string Name, JsonField? Attributes, string Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
    {
        /// <summary>On one record: the texts of the offered languages. A list leaves it out.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? Translations { get; init; }

        /// <summary>With <c>?language=</c>: the texts in that language.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyDictionary<string, string>? Localized { get; init; }
    }

    /// <summary>A widget in a list: without the JSON field, which only the read of one widget returns (spec/api-conventions.md section 4).</summary>
    internal sealed record WidgetListItem(Guid Id, string Name, string Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
    {
        /// <summary>With <c>?language=</c>: the texts in that language.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyDictionary<string, string>? Localized { get; init; }
    }

    /// <summary>The envelope of a list (spec/api-conventions.md section 5).</summary>
    internal sealed record ListResponse<T>(IReadOnlyList<T> Items, string? NextCursor, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TotalCount = null);

    /// <summary>The rules of a widget, in a FluentValidation validator; the bridge turns a failure into the validation error of the error format.</summary>
    internal sealed class CreateWidgetValidator : AbstractValidator<CreateWidget>
    {
        public CreateWidgetValidator()
        {
            // The type says the name is required; a client that leaves it out still gets the validation error (the deserializer does not enforce it).
            RuleFor(static w => w.Name).NotEmpty().MaximumLength(100);
            RuleFor(static w => w.Attributes).Must(static v => v is null || v.IsAcceptable).WithErrorCode("Eolent.Validation.Invalid");
            RuleFor(static w => w.Attributes).Must(static v => v is null || !v.IsAcceptable || v.Text.Length <= AttributesLength).WithErrorCode("Eolent.Validation.TooLong");
        }

        /// <summary>The longest attributes, written without white space.</summary>
        public const int AttributesLength = 5000;
    }

    /// <summary>The same rules for a change sent in a merge patch.</summary>
    internal sealed class UpdateWidgetValidator : AbstractValidator<UpdateWidget>
    {
        public UpdateWidgetValidator()
        {
            RuleFor(static w => w.Name).NotEmpty().MaximumLength(100);
            RuleFor(static w => w.Attributes).Must(static v => v is null || v.IsAcceptable).WithErrorCode("Eolent.Validation.Invalid");
            RuleFor(static w => w.Attributes).Must(static v => v is null || !v.IsAcceptable || v.Text.Length <= CreateWidgetValidator.AttributesLength).WithErrorCode("Eolent.Validation.TooLong");
        }
    }

    /// <summary>The operations of the widgets module. Each is declared once, with <c>EolentOperation</c>: the OpenAPI description and the manifest operations are generated from these declarations.</summary>
    internal static class WidgetEndpoints
    {
        public const string Module = "widgets";

        private const string CursorPurpose = "widgets";

        private static readonly ListQuerySpec Spec = new()
        {
            Filterable = [new("name")],
            Sortable = ["name", "createdAt"],
            DefaultSort = new ListSort("createdAt", Descending: true),
            Searchable = true,
        };

        public static IEndpointRouteBuilder MapEolentWidgets(this IEndpointRouteBuilder endpoints)
        {
            ArgumentNullException.ThrowIfNull(endpoints);
            endpoints.MapGet("/api/v1/widgets", (Func<HttpContext, SampleContext, ListCursorCodec, Task<IResult>>)ListAsync)
                .RequirePermission("Widgets.Widgets.Read")
                .EolentOperation(Module, "widgetsWidgetsList", Tenancy.TenantScoped, "Widget", "The widgets of the current tenant.")
                .EolentList(Spec)
                .AcceptsContentLanguage()
                .Produces<ListResponse<WidgetListItem>>(StatusCodes.Status200OK);
            endpoints.MapPost("/api/v1/widgets", (Func<HttpContext, SampleContext, IUnitOfWork, IIdGenerator, TimeProvider, Eolent.Kernel.Outbox.IOutbox, Task<IResult>>)CreateAsync)
                .RequirePermission("Widgets.Widgets.Create")
                .EolentOperation(Module, "widgetsWidgetsCreate", Tenancy.TenantScoped, "Widget", "Create a widget.")
                .Idempotent()
                .Accepts<CreateWidget>("application/json")
                .EmitsETag()
                .Produces<WidgetResponse>(StatusCodes.Status201Created);
            endpoints.MapGet("/api/v1/widgets/{widgetId}", (Func<string, HttpContext, SampleContext, Task<IResult>>)GetAsync)
                .RequirePermission("Widgets.Widgets.Read")
                .EolentOperation(Module, "widgetsWidgetsGet", Tenancy.TenantScoped, "Widget", "One widget of the current tenant.")
                .AcceptsContentLanguage()
                .EmitsETag()
                .Produces<WidgetResponse>(StatusCodes.Status200OK);
            endpoints.MapPatch("/api/v1/widgets/{widgetId}", (Func<string, HttpContext, SampleContext, IUnitOfWork, TimeProvider, Task<IResult>>)UpdateAsync)
                .RequirePermission("Widgets.Widgets.Update")
                .EolentOperation(Module, "widgetsWidgetsUpdate", Tenancy.TenantScoped, "Widget", "Change a widget (JSON Merge Patch).")
                .Accepts<UpdateWidget>("application/merge-patch+json", "application/json")
                .RequiresIfMatch()
                .EmitsETag()
                .Produces<WidgetResponse>(StatusCodes.Status200OK);

            // The files of a widget: the files module does the work, and this module says which record they belong to and who may.
            endpoints.MapRecordFiles(new RecordFilesOperations
            {
                Module = Module,
                Entity = "Widget",
                RecordPath = "/api/v1/widgets/{widgetId}",
                OperationPrefix = "widgetsWidgetFiles",
                ReadPermission = "Widgets.Widgets.Read",
                UpdatePermission = "Widgets.Widgets.Update",
                FindRecord = static async (context, widgetId) =>
                {
                    var db = context.RequestServices.GetRequiredService<SampleContext>();
                    return Guid.TryParse(widgetId, out var id) && await db.Widgets.AsNoTracking().AnyAsync(w => w.Id == id, context.RequestAborted).ConfigureAwait(false) ? id.ToString("D") : null;
                },
            });
            return endpoints;
        }

        private static WidgetResponse Show(Widget widget) => new(widget.Id, widget.Name, widget.Attributes, widget.Version, widget.CreatedAt, widget.UpdatedAt);

        private static WidgetListItem Item(Widget widget) => new(widget.Id, widget.Name, widget.Version, widget.CreatedAt, widget.UpdatedAt);

        private static async Task<IResult> CreateAsync(HttpContext context, SampleContext db, IUnitOfWork unit, IIdGenerator ids, TimeProvider time, Eolent.Kernel.Outbox.IOutbox outbox)
        {
            // A body that is not JSON is a Malformed validation error (the problem-details middleware); a body that is JSON but not valid is the validator's.
            var request = await context.Request.ReadFromJsonAsync<CreateWidget>(context.RequestAborted).ConfigureAwait(false)
                ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
            new CreateWidgetValidator().Validate(request).ThrowIfInvalid();

            var now = time.GetUtcNow();
            var widget = new Widget { Id = ids.NewId(), Name = request.Name, Attributes = request.Attributes, CreatedAt = now, UpdatedAt = now };
            db.Widgets.Add(widget);
            var translations = context.RequestServices.GetRequiredService<ContentTranslations>();
            if (request.Translations is { } texts)
            {
                await translations.ApplyAsync(widget, JsonSerializer.SerializeToElement(new { translations = texts }), TranslationWrite.Merge, context.RequestAborted).ConfigureAwait(false);
            }

            // The event the conformance suite's webhooks category subscribes to; its subject is the widget's id.
            outbox.Publish("widgets.widget.created", new { id = widget.Id, name = widget.Name }, widget.Id.ToString());
            await unit.CommitAsync(context.RequestAborted).ConfigureAwait(false);
            context.Response.SetETag(widget);
            return Results.Created($"/api/v1/widgets/{widget.Id}", await ShowOneAsync(context, widget).ConfigureAwait(false));
        }

        private static async Task<IResult> GetAsync(string widgetId, HttpContext context, SampleContext db)
        {
            // An id that is not a UUID names nothing, like an id of another tenant: the same 404.
            var widget = Guid.TryParse(widgetId, out var id) ? await db.Widgets.AsNoTracking().SingleOrDefaultAsync(w => w.Id == id).ConfigureAwait(false) : null;
            if (widget is null)
            {
                throw EolentException.NotFound();
            }

            context.Response.SetETag(widget);
            return Results.Ok(await ShowOneAsync(context, widget, ContentLanguageQuery.Read(context.Request)).ConfigureAwait(false));
        }

        // One record has every text; with a language, the texts in it as well.
        private static async Task<WidgetResponse> ShowOneAsync(HttpContext context, Widget widget, string? language = null)
        {
            var translations = context.RequestServices.GetRequiredService<ContentTranslations>();
            var shown = Show(widget) with { Translations = await translations.ReadAsync(widget, context.RequestAborted).ConfigureAwait(false) };
            return language is null
                ? shown
                : shown with { Localized = (await translations.LocalizeAsync([widget], language, null, context.RequestAborted).ConfigureAwait(false))[0] };
        }

        private static async Task<IResult> UpdateAsync(string widgetId, HttpContext context, SampleContext db, IUnitOfWork unit, TimeProvider time)
        {
            var widget = Guid.TryParse(widgetId, out var id) ? await db.Widgets.SingleOrDefaultAsync(w => w.Id == id, context.RequestAborted).ConfigureAwait(false) : null;
            if (widget is null)
            {
                throw EolentException.NotFound();
            }

            // The precondition comes before the body is looked at: a stale or missing If-Match is 412 or 428 whatever the body says.
            context.Request.CheckIfMatch(widget);

            var patch = await JsonSerializer.DeserializeAsync<JsonElement>(context.Request.Body, cancellationToken: context.RequestAborted).ConfigureAwait(false);
            if (patch.ValueKind != JsonValueKind.Object)
            {
                throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
            }

            // JSON Merge Patch: a property that is absent is left alone; the name cannot be cleared, and null clears the attributes. A JSON value is replaced as a whole.
            if (patch.TryGetProperty("name", out var name))
            {
                var text = name.ValueKind == JsonValueKind.String ? name.GetString() : null;
                new UpdateWidgetValidator().Validate(new UpdateWidget { Name = text ?? string.Empty }).ThrowIfInvalid();
                if (text is not null)
                {
                    widget.Name = text;
                    widget.UpdatedAt = time.GetUtcNow();
                }
            }

            if (await context.RequestServices.GetRequiredService<ContentTranslations>().ApplyAsync(widget, patch, TranslationWrite.Merge, context.RequestAborted).ConfigureAwait(false))
            {
                widget.UpdatedAt = time.GetUtcNow();
            }

            if (patch.TryGetProperty("attributes", out var sent))
            {
                var attributes = sent.ValueKind == JsonValueKind.Null ? null : JsonField.From(sent);
                new UpdateWidgetValidator().Validate(new UpdateWidget { Name = widget.Name, Attributes = attributes }).ThrowIfInvalid();
                widget.Attributes = attributes;
                widget.UpdatedAt = time.GetUtcNow();
            }

            await unit.CommitAsync(context.RequestAborted).ConfigureAwait(false);
            context.Response.SetETag(widget);
            return Results.Ok(await ShowOneAsync(context, widget).ConfigureAwait(false));
        }

        private static async Task<IResult> ListAsync(HttpContext context, SampleContext db, ListCursorCodec codec)
        {
            var request = ListQueryParser.Parse(context.Request, Spec);
            if (request.Sort.Count > 1)
            {
                throw new EolentValidationException([ValidationItem.InvalidParameter("sort")]);
            }

            var sort = request.Sort[0];
            var cancellation = context.RequestAborted;
            IQueryable<Widget> widgets = db.Widgets.AsNoTracking();
            if (request.Equal.TryGetValue("name", out var names))
            {
                var wanted = names.Cast<string>().ToList();
                widgets = widgets.Where(w => wanted.Contains(w.Name));
            }

            var language = ContentLanguageQuery.Read(context.Request);
            var translations = context.RequestServices.GetRequiredService<ContentTranslations>();
            if (request.Search is { } search)
            {
                widgets = await translations.SearchAsync(widgets, w => w.Name.Contains(search), search, ["name"], cancellation).ConfigureAwait(false);
            }

            int? total = request.IncludeTotal ? await widgets.CountAsync(cancellation).ConfigureAwait(false) : null;

            // Keyset paging on the sorted property and the id: stable while widgets are added, and the cursor holds the position of the last item.
            var position = request.Cursor is null ? null : codec.Decode(CursorPurpose, request, request.Cursor);
            if (position is not null && (position.Count != 2 || !Guid.TryParse(position[1], out _)))
            {
                throw new EolentValidationException([ValidationItem.InvalidParameter("cursor")]);
            }

            var after = position is null ? Guid.Empty : Guid.Parse(position[1]);
            IOrderedQueryable<Widget> ordered;
            if (sort.Property == "name")
            {
                if (position is not null)
                {
                    var name = position[0];
                    widgets = sort.Descending
                        ? widgets.Where(w => w.Name.CompareTo(name) < 0 || (w.Name == name && w.Id.CompareTo(after) < 0))
                        : widgets.Where(w => w.Name.CompareTo(name) > 0 || (w.Name == name && w.Id.CompareTo(after) > 0));
                }

                ordered = sort.Descending ? widgets.OrderByDescending(static w => w.Name).ThenByDescending(static w => w.Id) : widgets.OrderBy(static w => w.Name).ThenBy(static w => w.Id);
            }
            else
            {
                if (position is not null)
                {
                    if (!DateTimeOffset.TryParse(position[0], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var created))
                    {
                        throw new EolentValidationException([ValidationItem.InvalidParameter("cursor")]);
                    }

                    widgets = sort.Descending
                        ? widgets.Where(w => w.CreatedAt < created || (w.CreatedAt == created && w.Id.CompareTo(after) < 0))
                        : widgets.Where(w => w.CreatedAt > created || (w.CreatedAt == created && w.Id.CompareTo(after) > 0));
                }

                ordered = sort.Descending ? widgets.OrderByDescending(static w => w.CreatedAt).ThenByDescending(static w => w.Id) : widgets.OrderBy(static w => w.CreatedAt).ThenBy(static w => w.Id);
            }

            var rows = await ordered.Take(request.Limit + 1).ToListAsync(cancellation).ConfigureAwait(false);
            var page = rows.Take(request.Limit).ToList();
            string? next = null;
            if (rows.Count > request.Limit)
            {
                var last = page[^1];
                next = codec.Encode(CursorPurpose, request, [sort.Property == "name" ? last.Name : last.CreatedAt.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture), last.Id.ToString()]);
            }

            var items = page.Select(Item).ToList();
            if (language is not null)
            {
                var localized = await translations.LocalizeAsync(page, language, null, cancellation).ConfigureAwait(false);
                items = [.. items.Select((item, index) => item with { Localized = localized[index] })];
            }

            return Results.Json(new ListResponse<WidgetListItem>(items, next, total));
        }
    }
}
