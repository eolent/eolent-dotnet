using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Gadgets.Domain;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

// The test bench of the frontend kit (eolent-react, docs/plans/kernel-bench.md): the shapes an application with relationships between records exercises. Generic names, no business meaning, test only.
// The host loads it only with EOLENT_SAMPLE_BENCH=1, so the published description of the sample and the conformance run do not see it.
namespace Eolent.Gadgets.Domain
{
    /// <summary>A record with a parent, so the screens can show a hierarchy.</summary>
    internal sealed class Gadget : ITenantScoped, IVersioned
    {
        public Guid Id { get; set; }

        public Guid TenantId { get; set; }

        public string Name { get; set; } = string.Empty;

        public Guid? ParentId { get; set; }

        public string? CountryCode { get; set; }

        public string? CurrencyCode { get; set; }

        public bool Active { get; set; } = true;

        public DateTimeOffset CreatedAt { get; set; }

        [AuditIgnore]
        public string Version { get; set; } = string.Empty;

        [AuditIgnore]
        public DateTimeOffset UpdatedAt { get; set; }
    }

    /// <summary>A dated relation between a gadget and a widget: it starts on a day and may end on one.</summary>
    internal sealed class GadgetLink : ITenantScoped, IVersioned
    {
        public Guid Id { get; set; }

        public Guid TenantId { get; set; }

        public Guid GadgetId { get; set; }

        public Guid WidgetId { get; set; }

        public DateOnly ValidFrom { get; set; }

        public DateOnly? ValidTo { get; set; }

        public DateTimeOffset CreatedAt { get; set; }

        [AuditIgnore]
        public string Version { get; set; } = string.Empty;

        [AuditIgnore]
        public DateTimeOffset UpdatedAt { get; set; }
    }
}

namespace Eolent.Samples.Minimal
{
    /// <summary>The bench module (see the top of this file).</summary>
    internal sealed class GadgetsModule : EolentModule
    {
        public override ModuleManifest LoadManifest(ManifestOptions options) => SampleManifests.Load("modules/gadgets.module.json", options);

        public override void ConfigureServices(IServiceCollection services)
        {
        }
    }

    internal sealed record CreateGadget(string Name, Guid? ParentId = null, string? CountryCode = null, string? CurrencyCode = null, bool ConfirmDistinct = false);

    /// <summary>The properties of a merge patch; <c>parentId</c>, <c>countryCode</c> and <c>currencyCode</c> are cleared by null.</summary>
    internal sealed record UpdateGadget(string? Name = null, Guid? ParentId = null, string? CountryCode = null, string? CurrencyCode = null, bool? ConfirmDistinct = null);

    internal sealed record CreateGadgetLink(Guid WidgetId, DateOnly ValidFrom, DateOnly? ValidTo = null);

    internal sealed record EndGadgetLink(DateOnly ValidTo);

    internal sealed record GadgetResponse(Guid Id, string Name, Guid? ParentId, string? CountryCode, string? CurrencyCode, bool Active, string Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

    internal sealed record GadgetLinkResponse(Guid Id, Guid GadgetId, Guid WidgetId, string WidgetName, DateOnly ValidFrom, DateOnly? ValidTo, string Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

    /// <summary>The operations of the bench module.</summary>
    internal static class GadgetEndpoints
    {
        public const string Module = "gadgets";

        private const string CursorPurpose = "gadgets";
        private const int MaxDepth = 100;

        private static readonly ListQuerySpec Spec = new()
        {
            Filterable = [new("name"), new("parentId", ListFilterType.Uuid), new("active")],
            Sortable = ["name"],
            DefaultSort = new ListSort("name", Descending: false),
        };

        private static readonly ListQuerySpec LinkSpec = new()
        {
            Filterable = [new("open")],
            Sortable = ["validFrom"],
            DefaultSort = new ListSort("validFrom", Descending: false),
        };

        public static IEndpointRouteBuilder MapEolentGadgets(this IEndpointRouteBuilder endpoints)
        {
            ArgumentNullException.ThrowIfNull(endpoints);
            endpoints.MapGet("/api/v1/gadgets", (Func<HttpContext, SampleContext, ListCursorCodec, Task<IResult>>)ListAsync)
                .RequirePermission("Gadgets.Gadgets.Read")
                .EolentOperation(Module, "gadgetsGadgetsList", Tenancy.TenantScoped, "Gadget", "The gadgets of the current tenant.")
                .EolentList(Spec)
                .Produces<ListResponse<GadgetResponse>>(StatusCodes.Status200OK);
            endpoints.MapPost("/api/v1/gadgets", (Func<HttpContext, SampleContext, IUnitOfWork, IIdGenerator, TimeProvider, Task<IResult>>)CreateAsync)
                .RequirePermission("Gadgets.Gadgets.Create")
                .EolentOperation(Module, "gadgetsGadgetsCreate", Tenancy.TenantScoped, "Gadget", "Create a gadget. A second gadget with the same name is refused unless confirmDistinct is true.")
                .Idempotent()
                .Accepts<CreateGadget>("application/json")
                .EmitsETag()
                .Produces<GadgetResponse>(StatusCodes.Status201Created);
            endpoints.MapGet("/api/v1/gadgets/{gadgetId}", (Func<string, HttpContext, SampleContext, Task<IResult>>)GetAsync)
                .RequirePermission("Gadgets.Gadgets.Read")
                .EolentOperation(Module, "gadgetsGadgetsGet", Tenancy.TenantScoped, "Gadget", "One gadget of the current tenant.")
                .EmitsETag()
                .Produces<GadgetResponse>(StatusCodes.Status200OK);
            endpoints.MapPatch("/api/v1/gadgets/{gadgetId}", (Func<string, HttpContext, SampleContext, IUnitOfWork, TimeProvider, Task<IResult>>)UpdateAsync)
                .RequirePermission("Gadgets.Gadgets.Update")
                .EolentOperation(Module, "gadgetsGadgetsUpdate", Tenancy.TenantScoped, "Gadget", "Change a gadget (JSON Merge Patch); a cycle of parents is refused.")
                .Accepts<UpdateGadget>("application/merge-patch+json", "application/json")
                .RequiresIfMatch()
                .EmitsETag()
                .Produces<GadgetResponse>(StatusCodes.Status200OK);
            MapActive(endpoints, "deactivate", "gadgetsGadgetsDeactivate", "Deactivate a gadget.", false);
            MapActive(endpoints, "reactivate", "gadgetsGadgetsReactivate", "Reactivate a gadget.", true);
            endpoints.MapGet("/api/v1/gadgets/{gadgetId}/links", (Func<string, HttpContext, SampleContext, ListCursorCodec, Task<IResult>>)ListLinksAsync)
                .RequirePermission("Gadgets.Links.Read")
                .EolentOperation(Module, "gadgetsLinksList", Tenancy.TenantScoped, "GadgetLink", "The links of a gadget to widgets; filter[open]=true leaves out the ended ones.")
                .EolentList(LinkSpec)
                .Produces<ListResponse<GadgetLinkResponse>>(StatusCodes.Status200OK);
            endpoints.MapPost("/api/v1/gadgets/{gadgetId}/links", (Func<string, HttpContext, SampleContext, IUnitOfWork, IIdGenerator, TimeProvider, Task<IResult>>)CreateLinkAsync)
                .RequirePermission("Gadgets.Links.Create")
                .EolentOperation(Module, "gadgetsLinksCreate", Tenancy.TenantScoped, "GadgetLink", "Link a gadget to a widget from a day.")
                .Idempotent()
                .Accepts<CreateGadgetLink>("application/json")
                .EmitsETag()
                .Produces<GadgetLinkResponse>(StatusCodes.Status201Created);
            endpoints.MapPost("/api/v1/gadget-links/{linkId}/actions/end", (Func<string, HttpContext, SampleContext, IUnitOfWork, TimeProvider, Task<IResult>>)EndLinkAsync)
                .RequirePermission("Gadgets.Links.End")
                .EolentOperation(Module, "gadgetsLinksEnd", Tenancy.TenantScoped, "GadgetLink", "End a link on a day.")
                .Accepts<EndGadgetLink>("application/json")
                .RequiresIfMatch()
                .EmitsETag()
                .Produces<GadgetLinkResponse>(StatusCodes.Status200OK);
            return endpoints;
        }

        private static void MapActive(IEndpointRouteBuilder endpoints, string action, string operationId, string description, bool active)
            => endpoints.MapPost("/api/v1/gadgets/{gadgetId}/actions/" + action, (Func<string, HttpContext, SampleContext, IUnitOfWork, TimeProvider, Task<IResult>>)(async (gadgetId, context, db, unit, time) =>
                {
                    var gadget = await FindAsync(db, gadgetId, context).ConfigureAwait(false);
                    context.Request.CheckIfMatch(gadget);
                    if (gadget.Active != active)
                    {
                        gadget.Active = active;
                        gadget.UpdatedAt = time.GetUtcNow();
                    }

                    await unit.CommitAsync(context.RequestAborted).ConfigureAwait(false);
                    context.Response.SetETag(gadget);
                    return Results.Ok(Show(gadget));
                }))
                .RequirePermission("Gadgets.Gadgets.Deactivate")
                .EolentOperation(Module, operationId, Tenancy.TenantScoped, "Gadget", description)
                .RequiresIfMatch()
                .EmitsETag()
                .Produces<GadgetResponse>(StatusCodes.Status200OK);

        private static GadgetResponse Show(Gadget g) => new(g.Id, g.Name, g.ParentId, g.CountryCode, g.CurrencyCode, g.Active, g.Version, g.CreatedAt, g.UpdatedAt);

        private static GadgetLinkResponse Show(GadgetLink l, string widgetName) => new(l.Id, l.GadgetId, l.WidgetId, widgetName, l.ValidFrom, l.ValidTo, l.Version, l.CreatedAt, l.UpdatedAt);

        // An id that is not a UUID names nothing, like an id of another tenant: the same 404.
        private static async Task<Gadget> FindAsync(SampleContext db, string gadgetId, HttpContext context)
        {
            var gadget = Guid.TryParse(gadgetId, out var id) ? await db.Set<Gadget>().SingleOrDefaultAsync(g => g.Id == id, context.RequestAborted).ConfigureAwait(false) : null;
            return gadget ?? throw EolentException.NotFound();
        }

        // An empty body is a JsonException the problem-details middleware does not map, and a literal null is no body either: both are malformed.
        private static async Task<T> ReadAsync<T>(HttpContext context)
        {
            T? body;
            try
            {
                body = await context.Request.ReadFromJsonAsync<T>(context.RequestAborted).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
            }

            return body ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        }

        private static async Task<IResult> CreateAsync(HttpContext context, SampleContext db, IUnitOfWork unit, IIdGenerator ids, TimeProvider time)
        {
            var request = await ReadAsync<CreateGadget>(context).ConfigureAwait(false);
            var now = time.GetUtcNow();
            var gadget = new Gadget
            {
                Id = ids.NewId(),
                Name = request.Name ?? string.Empty,
                ParentId = request.ParentId,
                CountryCode = request.CountryCode,
                CurrencyCode = request.CurrencyCode,
                CreatedAt = now,
                UpdatedAt = now,
            };
            await CheckAsync(db, gadget, request.ConfirmDistinct, checkName: true, context).ConfigureAwait(false);
            db.Set<Gadget>().Add(gadget);
            await unit.CommitAsync(context.RequestAborted).ConfigureAwait(false);
            context.Response.SetETag(gadget);
            return Results.Created($"/api/v1/gadgets/{gadget.Id}", Show(gadget));
        }

        private static async Task CheckAsync(SampleContext db, Gadget gadget, bool confirmDistinct, bool checkName, HttpContext context)
        {
            var problems = new List<ValidationItem>();
            if (gadget.Name.Length is 0 or > 100)
            {
                problems.Add(new ValidationItem(gadget.Name.Length == 0 ? "Eolent.Validation.Required" : "Eolent.Validation.MaxLength", "/name", null, new Dictionary<string, object?> { ["maxLength"] = 100 }));
            }

            if (gadget.CountryCode is { } country && !(country.Length == 2 && country.All(char.IsAsciiLetterUpper)))
            {
                problems.Add(new ValidationItem("Gadgets.Gadget.CountryCode", "/countryCode"));
            }

            if (gadget.CurrencyCode is { } currency && !(currency.Length == 3 && currency.All(char.IsAsciiLetterUpper)))
            {
                problems.Add(new ValidationItem("Gadgets.Gadget.CurrencyCode", "/currencyCode"));
            }

            // The parent must exist and following the parents must not come back to the gadget.
            var parent = gadget.ParentId;
            for (var depth = 0; parent is { } id; depth++)
            {
                if (id == gadget.Id || depth > MaxDepth)
                {
                    problems.Add(new ValidationItem("Gadgets.Gadget.Cycle", "/parentId"));
                    break;
                }

                var found = await db.Set<Gadget>().AsNoTracking().Where(g => g.Id == id).Select(g => new { g.ParentId }).SingleOrDefaultAsync(context.RequestAborted).ConfigureAwait(false);
                if (found is null)
                {
                    problems.Add(new ValidationItem("Gadgets.Gadget.ParentNotFound", "/parentId"));
                    break;
                }

                parent = found.ParentId;
            }

            // The violation that asks a follow-up question: the screen asks the person and repeats the request with confirmDistinct.
            if (checkName && !confirmDistinct)
            {
                var name = gadget.Name;
                var id = gadget.Id;
                var existing = await db.Set<Gadget>().AsNoTracking().Where(g => g.Name == name && g.Id != id).Select(g => (Guid?)g.Id).FirstOrDefaultAsync(context.RequestAborted).ConfigureAwait(false);
                if (existing is { } other)
                {
                    problems.Add(new ValidationItem("Gadgets.Gadget.NameTaken", "/name", null, new Dictionary<string, object?> { ["existingId"] = other }));
                }
            }

            if (problems.Count > 0)
            {
                throw new EolentValidationException(problems);
            }
        }

        private static async Task<IResult> GetAsync(string gadgetId, HttpContext context, SampleContext db)
        {
            var gadget = await FindAsync(db, gadgetId, context).ConfigureAwait(false);
            context.Response.SetETag(gadget);
            return Results.Ok(Show(gadget));
        }

        private static async Task<IResult> UpdateAsync(string gadgetId, HttpContext context, SampleContext db, IUnitOfWork unit, TimeProvider time)
        {
            var gadget = await FindAsync(db, gadgetId, context).ConfigureAwait(false);
            context.Request.CheckIfMatch(gadget);

            // An empty body is a JsonException that the problem-details middleware does not map (it has no body to blame): answer it as a malformed one.
            JsonElement patch;
            try
            {
                patch = await JsonSerializer.DeserializeAsync<JsonElement>(context.Request.Body, cancellationToken: context.RequestAborted).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
            }

            if (patch.ValueKind != JsonValueKind.Object)
            {
                throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
            }

            var renamed = false;
            if (patch.TryGetProperty("name", out var name))
            {
                // A null name cannot clear it (it is Required, checked below); anything that is not a string is malformed.
                var text = name.ValueKind == JsonValueKind.String ? name.GetString()!
                    : name.ValueKind == JsonValueKind.Null ? string.Empty
                    : throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed", "/name")]);
                renamed = text != gadget.Name;
                gadget.Name = text;
            }

            if (patch.TryGetProperty("parentId", out var parent))
            {
                gadget.ParentId = parent.ValueKind == JsonValueKind.Null ? null
                    : parent.ValueKind == JsonValueKind.String && Guid.TryParse(parent.GetString(), out var id) ? id
                    : throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed", "/parentId")]);
            }

            gadget.CountryCode = Text(patch, "countryCode", gadget.CountryCode);
            gadget.CurrencyCode = Text(patch, "currencyCode", gadget.CurrencyCode);

            var confirmed = patch.TryGetProperty("confirmDistinct", out var confirm) && confirm.ValueKind == JsonValueKind.True;
            await CheckAsync(db, gadget, confirmed, renamed, context).ConfigureAwait(false);
            if (db.Entry(gadget).State == EntityState.Modified || db.ChangeTracker.HasChanges())
            {
                gadget.UpdatedAt = time.GetUtcNow();
            }

            await unit.CommitAsync(context.RequestAborted).ConfigureAwait(false);
            context.Response.SetETag(gadget);
            return Results.Ok(Show(gadget));
        }

        private static string? Text(JsonElement patch, string property, string? current)
            => !patch.TryGetProperty(property, out var value) ? current
                : value.ValueKind == JsonValueKind.Null ? null
                : value.ValueKind == JsonValueKind.String ? value.GetString()
                : throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed", "/" + property)]);

        private static async Task<IResult> ListAsync(HttpContext context, SampleContext db, ListCursorCodec codec)
        {
            var request = ListQueryParser.Parse(context.Request, Spec);
            var sort = request.Sort[0];
            var cancellation = context.RequestAborted;
            IQueryable<Gadget> gadgets = db.Set<Gadget>().AsNoTracking();
            if (request.Equal.TryGetValue("name", out var names))
            {
                var wanted = names.Cast<string>().ToList();
                gadgets = gadgets.Where(g => wanted.Contains(g.Name));
            }

            if (request.Equal.TryGetValue("parentId", out var parents))
            {
                var wanted = parents.Cast<Guid>().Select(static p => (Guid?)p).ToList();
                gadgets = gadgets.Where(g => wanted.Contains(g.ParentId));
            }

            if (request.Equal.TryGetValue("active", out var actives))
            {
                var wanted = actives.Cast<string>().Select(static a => a == "true").ToList();
                gadgets = gadgets.Where(g => wanted.Contains(g.Active));
            }

            int? total = request.IncludeTotal ? await gadgets.CountAsync(cancellation).ConfigureAwait(false) : null;
            var position = request.Cursor is null ? null : codec.Decode(CursorPurpose, request, request.Cursor);
            if (position is not null)
            {
                if (position.Count != 2 || !Guid.TryParse(position[1], out var after))
                {
                    throw new EolentValidationException([ValidationItem.InvalidParameter("cursor")]);
                }

                var name = position[0];
                gadgets = sort.Descending
                    ? gadgets.Where(g => g.Name.CompareTo(name) < 0 || (g.Name == name && g.Id.CompareTo(after) < 0))
                    : gadgets.Where(g => g.Name.CompareTo(name) > 0 || (g.Name == name && g.Id.CompareTo(after) > 0));
            }

            var ordered = sort.Descending ? gadgets.OrderByDescending(static g => g.Name).ThenByDescending(static g => g.Id) : gadgets.OrderBy(static g => g.Name).ThenBy(static g => g.Id);
            var rows = await ordered.Take(request.Limit + 1).ToListAsync(cancellation).ConfigureAwait(false);
            var page = rows.Take(request.Limit).ToList();
            var next = rows.Count > request.Limit ? codec.Encode(CursorPurpose, request, [page[^1].Name, page[^1].Id.ToString()]) : null;
            return Results.Json(new ListResponse<GadgetResponse>([.. page.Select(Show)], next, total));
        }

        // A gadget has a handful of links: the list is one page.
        private static async Task<IResult> ListLinksAsync(string gadgetId, HttpContext context, SampleContext db, ListCursorCodec codec)
        {
            var request = ListQueryParser.Parse(context.Request, LinkSpec);
            var gadget = await FindAsync(db, gadgetId, context).ConfigureAwait(false);
            var id = gadget.Id;
            var links = db.Set<GadgetLink>().AsNoTracking().Where(l => l.GadgetId == id);
            if (request.Equal.TryGetValue("open", out var open) && open.Cast<string>().SequenceEqual(["true"]))
            {
                links = links.Where(static l => l.ValidTo == null);
            }

            var ordered = request.Sort[0].Descending ? links.OrderByDescending(static l => l.ValidFrom).ThenByDescending(static l => l.Id) : links.OrderBy(static l => l.ValidFrom).ThenBy(static l => l.Id);
            var rows = await (from link in ordered
                              join widget in db.Widgets.AsNoTracking() on link.WidgetId equals widget.Id
                              select new { link, widget.Name }).ToListAsync(context.RequestAborted).ConfigureAwait(false);
            return Results.Json(new ListResponse<GadgetLinkResponse>([.. rows.Select(r => Show(r.link, r.Name))], null, request.IncludeTotal ? rows.Count : null));
        }

        private static async Task<IResult> CreateLinkAsync(string gadgetId, HttpContext context, SampleContext db, IUnitOfWork unit, IIdGenerator ids, TimeProvider time)
        {
            var gadget = await FindAsync(db, gadgetId, context).ConfigureAwait(false);
            var request = await ReadAsync<CreateGadgetLink>(context).ConfigureAwait(false);
            // A field left out is the default of its type: say it is missing rather than judge a value nobody sent.
            Require((request.WidgetId == Guid.Empty, "/widgetId"), (request.ValidFrom == default, "/validFrom"));
            var widget = await db.Widgets.AsNoTracking().SingleOrDefaultAsync(w => w.Id == request.WidgetId, context.RequestAborted).ConfigureAwait(false)
                ?? throw new EolentValidationException([new ValidationItem("Gadgets.Link.WidgetNotFound", "/widgetId")]);
            CheckPeriod(request.ValidFrom, request.ValidTo);

            var gadgetKey = gadget.Id;
            var widgetKey = widget.Id;
            var others = await db.Set<GadgetLink>().AsNoTracking().Where(l => l.GadgetId == gadgetKey && l.WidgetId == widgetKey).ToListAsync(context.RequestAborted).ConfigureAwait(false);
            if (others.Any(l => (request.ValidTo is null || l.ValidFrom <= request.ValidTo) && (l.ValidTo is null || request.ValidFrom <= l.ValidTo)))
            {
                throw new EolentValidationException([new ValidationItem("Gadgets.Link.Overlap", "/validFrom")]);
            }

            var now = time.GetUtcNow();
            var link = new GadgetLink { Id = ids.NewId(), GadgetId = gadget.Id, WidgetId = widget.Id, ValidFrom = request.ValidFrom, ValidTo = request.ValidTo, CreatedAt = now, UpdatedAt = now };
            db.Set<GadgetLink>().Add(link);
            await unit.CommitAsync(context.RequestAborted).ConfigureAwait(false);
            context.Response.SetETag(link);
            return Results.Created($"/api/v1/gadget-links/{link.Id}", Show(link, widget.Name));
        }

        private static void Require(params (bool Missing, string Pointer)[] fields)
        {
            var problems = fields.Where(static f => f.Missing).Select(static f => new ValidationItem("Eolent.Validation.Required", f.Pointer)).ToList();
            if (problems.Count > 0)
            {
                throw new EolentValidationException(problems);
            }
        }

        private static void CheckPeriod(DateOnly from, DateOnly? to)
        {
            if (to is { } last && last < from)
            {
                throw new EolentValidationException([new ValidationItem("Gadgets.Link.EndsBeforeStart", "/validTo")]);
            }
        }

        private static async Task<IResult> EndLinkAsync(string linkId, HttpContext context, SampleContext db, IUnitOfWork unit, TimeProvider time)
        {
            var link = (Guid.TryParse(linkId, out var id) ? await db.Set<GadgetLink>().SingleOrDefaultAsync(l => l.Id == id, context.RequestAborted).ConfigureAwait(false) : null)
                ?? throw EolentException.NotFound();
            context.Request.CheckIfMatch(link);
            var request = await ReadAsync<EndGadgetLink>(context).ConfigureAwait(false);
            Require((request.ValidTo == default, "/validTo"));
            CheckPeriod(link.ValidFrom, request.ValidTo);
            link.ValidTo = request.ValidTo;
            link.UpdatedAt = time.GetUtcNow();
            await unit.CommitAsync(context.RequestAborted).ConfigureAwait(false);
            var widgetKey = link.WidgetId;
            var name = await db.Widgets.AsNoTracking().Where(w => w.Id == widgetKey).Select(static w => w.Name).SingleAsync(context.RequestAborted).ConfigureAwait(false);
            context.Response.SetETag(link);
            return Results.Ok(Show(link, name));
        }
    }
}
