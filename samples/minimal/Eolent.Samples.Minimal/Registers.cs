using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Files.Api;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.RecordAccess;
using Eolent.Kernel.Tenants;
using Eolent.Registers.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

// The two entities of the conformance category "own records" (hub spec/record-access.md): a register belongs to a department of the tenant, a ticket to the person who made it. The class of each row implements the
// kernel's owner interface and the manifest (modules/registers.module.json) names the rule; the data layer adds the second query filter and stamps and checks the owner, so the operations below never filter by owner.
namespace Eolent.Registers.Domain
{
    /// <summary>What both entities share, so the list and the paging are written once.</summary>
    internal interface IRegisterRecord
    {
        Guid Id { get; }

        string Title { get; }

        DateTimeOffset CreatedAt { get; }
    }

    /// <summary>A register: owned by a department; the number is unique in the tenant, whoever can see the register that has it.</summary>
    internal sealed class Register : ITenantScoped, IVersioned, IOwnedByDepartment, IRegisterRecord
    {
        public Guid Id { get; set; }

        public Guid TenantId { get; set; }

        public string Title { get; set; } = string.Empty;

        public string? Number { get; set; }

        public Guid? DepartmentId { get; set; }

        public DateTimeOffset CreatedAt { get; set; }

        [AuditIgnore]
        public string Version { get; set; } = string.Empty;

        [AuditIgnore]
        public DateTimeOffset UpdatedAt { get; set; }
    }

    /// <summary>A ticket: owned by the person who made it.</summary>
    internal sealed class Ticket : ITenantScoped, IVersioned, IOwnedByPerson, IRegisterRecord
    {
        public Guid Id { get; set; }

        public Guid TenantId { get; set; }

        public string Title { get; set; } = string.Empty;

        public string? Label { get; set; }

        public Guid? OwnerUserId { get; set; }

        public DateTimeOffset CreatedAt { get; set; }

        [AuditIgnore]
        public string Version { get; set; } = string.Empty;

        [AuditIgnore]
        public DateTimeOffset UpdatedAt { get; set; }
    }
}

namespace Eolent.Samples.Minimal
{
    /// <summary>The sample's module of owned entities.</summary>
    internal sealed class RegistersModule : EolentModule
    {
        public override ModuleManifest LoadManifest(ManifestOptions options) => SampleManifests.Load("modules/registers.module.json", options);

        public override void ConfigureServices(IServiceCollection services)
        {
            // The files of a register go with its row.
            services.AddRecordFiles<Register>(RegisterEndpoints.Module, static r => r.Id);
        }
    }

    internal sealed record RegisterResponse(Guid Id, string Title, string? Number, Guid? DepartmentId, string Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

    internal sealed record TicketResponse(Guid Id, string Title, string? Label, Guid? OwnerUserId, string Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

    /// <summary>The operations of the registers module, declared once with <c>EolentOperation</c> like the widgets'.</summary>
    internal static class RegisterEndpoints
    {
        public const string Module = "registers";

        private const string CursorPurpose = "registers";
        private const int MaxTitle = 200;
        private const int MaxNumber = 60;

        /// <summary>The key of the entity in the scope's ReadAll and WriteAll sets: <c>module.Entity</c>.</summary>
        private const string RegisterKey = "registers.Register";

        // The owner of the rows is a filter of the list (any of the ids given, comma separated), so that a screen's Mine choice is asked of the server: the departments of a register, the owner of a ticket.
        private static readonly ListQuerySpec RegisterSpec = new()
        {
            Filterable = [new ListFilterSpec("departmentId", ListFilterType.Uuid)],
            Sortable = ["createdAt"],
            DefaultSort = new ListSort("createdAt", Descending: true),
        };

        private static readonly ListQuerySpec TicketSpec = new()
        {
            Filterable = [new ListFilterSpec("ownerUserId", ListFilterType.Uuid)],
            Sortable = ["createdAt"],
            DefaultSort = new ListSort("createdAt", Descending: true),
        };

        public static IEndpointRouteBuilder MapEolentRegisters(this IEndpointRouteBuilder endpoints)
        {
            ArgumentNullException.ThrowIfNull(endpoints);
            endpoints.MapGet("/api/v1/registers", (Func<HttpContext, SampleContext, ListCursorCodec, Task<IResult>>)ListRegistersAsync)
                .RequirePermission("Registers.Registers.Read")
                .EolentOperation(Module, "registersRegistersList", Tenancy.TenantScoped, "Register", "The registers of the caller's departments (all of them with ReadAll).")
                .EolentList(RegisterSpec)
                .Produces<ListResponse<RegisterResponse>>(StatusCodes.Status200OK);
            endpoints.MapPost("/api/v1/registers", (Func<HttpContext, SampleContext, IUnitOfWork, IIdGenerator, TimeProvider, IDepartmentMembership, Task<IResult>>)CreateRegisterAsync)
                .RequirePermission("Registers.Registers.Create")
                .EolentOperation(Module, "registersRegistersCreate", Tenancy.TenantScoped, "Register", "Create a register in a department.")
                .Accepts<RegisterBody>("application/json")
                .EmitsETag()
                .Produces<RegisterResponse>(StatusCodes.Status201Created);
            endpoints.MapGet("/api/v1/registers/{registerId}", (Func<string, HttpContext, SampleContext, Task<IResult>>)GetRegisterAsync)
                .RequirePermission("Registers.Registers.Read")
                .EolentOperation(Module, "registersRegistersGet", Tenancy.TenantScoped, "Register", "One register the caller can see.")
                .EmitsETag()
                .Produces<RegisterResponse>(StatusCodes.Status200OK);
            endpoints.MapPatch("/api/v1/registers/{registerId}", (Func<string, HttpContext, SampleContext, IUnitOfWork, TimeProvider, IDepartmentMembership, Task<IResult>>)UpdateRegisterAsync)
                .RequirePermission("Registers.Registers.Update")
                .EolentOperation(Module, "registersRegistersUpdate", Tenancy.TenantScoped, "Register", "Change a register (JSON Merge Patch); giving it to another department needs WriteAll.")
                .Accepts<RegisterBody>("application/merge-patch+json", "application/json")
                .RequiresIfMatch()
                .EmitsETag()
                .Produces<RegisterResponse>(StatusCodes.Status200OK);
            endpoints.MapDelete("/api/v1/registers/{registerId}", (Func<string, HttpContext, SampleContext, IUnitOfWork, Task<IResult>>)DeleteRegisterAsync)
                .RequirePermission("Registers.Registers.Update")
                .EolentOperation(Module, "registersRegistersDelete", Tenancy.TenantScoped, "Register", "Delete a register.")
                .RequiresIfMatch()
                .Produces(StatusCodes.Status204NoContent);

            // The files of a register: a register the caller cannot see is not found, so it has no files for them either (the lookup runs under the record filter).
            endpoints.MapRecordFiles(new RecordFilesOperations
            {
                Module = Module,
                Entity = "Register",
                RecordPath = "/api/v1/registers/{registerId}",
                OperationPrefix = "registersRegisterFiles",
                ReadPermission = "Registers.Registers.Read",
                UpdatePermission = "Registers.Registers.Update",
                FindRecord = static async (context, registerId) =>
                {
                    var db = context.RequestServices.GetRequiredService<SampleContext>();
                    return Guid.TryParse(registerId, out var id) && await db.Registers.AsNoTracking().AnyAsync(r => r.Id == id, context.RequestAborted).ConfigureAwait(false) ? id.ToString("D") : null;
                },
            });

            endpoints.MapGet("/api/v1/tickets", (Func<HttpContext, SampleContext, ListCursorCodec, Task<IResult>>)ListTicketsAsync)
                .RequirePermission("Registers.Tickets.Read")
                .EolentOperation(Module, "registersTicketsList", Tenancy.TenantScoped, "Ticket", "The tickets of the caller (all of them with ReadAll).")
                .EolentList(TicketSpec)
                .Produces<ListResponse<TicketResponse>>(StatusCodes.Status200OK);
            endpoints.MapDelete("/api/v1/tickets/{ticketId}", (Func<string, HttpContext, SampleContext, IUnitOfWork, Task<IResult>>)DeleteTicketAsync)
                .RequirePermission("Registers.Tickets.Delete")
                .EolentOperation(Module, "registersTicketsDelete", Tenancy.TenantScoped, "Ticket", "Delete a ticket for good.")
                .RequiresIfMatch()
                .Produces(StatusCodes.Status204NoContent);
            endpoints.MapBulk(new BulkActions
            {
                Module = Module,
                Entity = "Ticket",
                CollectionPath = "/api/v1/tickets",
                OperationPrefix = "registersTickets",
                Delete = new BulkDelete
                {
                    Permission = "Registers.Tickets.Delete",
                    ManyPermission = "Registers.Tickets.DeleteMany",
                    Run = static async (services, id, version, cancellation) =>
                    {
                        var db = services.GetRequiredService<SampleContext>();
                        var ticket = await LoadTicketAsync(db, id, cancellation).ConfigureAwait(false);
                        EolentPreconditions.CheckVersion(ticket, version);
                        db.Tickets.Remove(ticket);
                        await services.GetRequiredService<IUnitOfWork>().CommitAsync(cancellation).ConfigureAwait(false);
                        return null;
                    },
                },
                Change = new BulkChange
                {
                    Permission = "Registers.Tickets.Update",
                    ManyPermission = "Registers.Tickets.ChangeMany",
                    Request = typeof(TicketBody),
                    Run = static async (services, id, version, set, cancellation) =>
                    {
                        var ticket = await LoadTicketAsync(services.GetRequiredService<SampleContext>(), id, cancellation).ConfigureAwait(false);
                        EolentPreconditions.CheckVersion(ticket, version);
                        await ChangeTicketAsync(services.GetRequiredService<IUnitOfWork>(), services.GetRequiredService<TimeProvider>(), ticket, set, cancellation).ConfigureAwait(false);
                        return ticket.Version;
                    },
                },
            });
            endpoints.MapPost("/api/v1/tickets", (Func<HttpContext, SampleContext, IUnitOfWork, IIdGenerator, TimeProvider, Task<IResult>>)CreateTicketAsync)
                .RequirePermission("Registers.Tickets.Create")
                .EolentOperation(Module, "registersTicketsCreate", Tenancy.TenantScoped, "Ticket", "Create a ticket; its owner is the caller.")
                .Accepts<TicketBody>("application/json")
                .EmitsETag()
                .Produces<TicketResponse>(StatusCodes.Status201Created);
            endpoints.MapGet("/api/v1/tickets/{ticketId}", (Func<string, HttpContext, SampleContext, Task<IResult>>)GetTicketAsync)
                .RequirePermission("Registers.Tickets.Read")
                .EolentOperation(Module, "registersTicketsGet", Tenancy.TenantScoped, "Ticket", "One ticket the caller can see.")
                .EmitsETag()
                .Produces<TicketResponse>(StatusCodes.Status200OK);
            endpoints.MapPatch("/api/v1/tickets/{ticketId}", (Func<string, HttpContext, SampleContext, IUnitOfWork, TimeProvider, Task<IResult>>)UpdateTicketAsync)
                .RequirePermission("Registers.Tickets.Update")
                .EolentOperation(Module, "registersTicketsUpdate", Tenancy.TenantScoped, "Ticket", "Change a ticket (JSON Merge Patch).")
                .Accepts<TicketBody>("application/merge-patch+json", "application/json")
                .RequiresIfMatch()
                .EmitsETag()
                .Produces<TicketResponse>(StatusCodes.Status200OK);
            return endpoints;
        }

        private static RegisterResponse Show(Register r) => new(r.Id, r.Title, r.Number, r.DepartmentId, r.Version, r.CreatedAt, r.UpdatedAt);

        private static TicketResponse Show(Ticket t) => new(t.Id, t.Title, t.Label, t.OwnerUserId, t.Version, t.CreatedAt, t.UpdatedAt);

        // An empty body is a JsonException the problem-details middleware does not map, and a literal null is no body either: both are malformed.
        private static async Task<JsonElement> ReadObjectAsync(HttpContext context)
        {
            JsonElement body;
            try
            {
                body = await context.Request.ReadFromJsonAsync<JsonElement>(context.RequestAborted).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
            }

            return body.ValueKind == JsonValueKind.Object ? body : throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        }

        // A text property: absent is Required when asked, a non-string is Invalid, an empty one Required, a long one too long.
        private static string? Text(JsonElement body, string name, bool required, int max)
        {
            if (!body.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
            {
                return required ? throw new EolentValidationException([ValidationItem.Required("/" + name)]) : null;
            }

            if (value.ValueKind != JsonValueKind.String)
            {
                throw new EolentValidationException([ValidationItem.Invalid("/" + name)]);
            }

            var text = value.GetString()!;
            if (string.IsNullOrWhiteSpace(text))
            {
                throw new EolentValidationException([ValidationItem.Required("/" + name)]);
            }

            return text.Length > max
                ? throw new EolentValidationException([new ValidationItem("Eolent.Validation.MaxLength", "/" + name, null, new Dictionary<string, object?> { ["maxLength"] = max })])
                : text;
        }

        private static Guid? DepartmentOf(JsonElement body)
        {
            if (!body.TryGetProperty("departmentId", out var value) || value.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            return value.ValueKind == JsonValueKind.String && Guid.TryParse(value.GetString(), out var id)
                ? id
                : throw new EolentValidationException([ValidationItem.Invalid("/departmentId")]);
        }

        // An id that is not a UUID names nothing, like an id of another tenant or of a record the caller cannot see: the same 404.
        private static bool TryId(string raw, out Guid id) => Guid.TryParse(raw, out id);

        private static async Task<IResult> ListAsync<T, TResponse>(HttpContext context, IQueryable<T> source, ListCursorCodec codec, Func<T, TResponse> show, ListQuerySpec spec, string ownerFilter, Func<IQueryable<T>, List<Guid>, IQueryable<T>> byOwner)
            where T : class, IRegisterRecord
        {
            var request = ListQueryParser.Parse(context.Request, spec);
            if (request.Equal.TryGetValue(ownerFilter, out var owners))
            {
                source = byOwner(source, [.. owners.Cast<Guid>()]);
            }

            var descending = request.Sort[0].Descending;
            var cancellation = context.RequestAborted;
            int? total = request.IncludeTotal ? await source.CountAsync(cancellation).ConfigureAwait(false) : null;

            // Keyset paging on the creation time and the id, as the widgets do; the record filter has already left out what the caller cannot see.
            var position = request.Cursor is null ? null : codec.Decode(CursorPurpose, request, request.Cursor);
            if (position is not null)
            {
                if (position.Count != 2 || !Guid.TryParse(position[1], out var after)
                    || !DateTimeOffset.TryParse(position[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var created))
                {
                    throw new EolentValidationException([ValidationItem.InvalidParameter("cursor")]);
                }

                source = descending
                    ? source.Where(r => r.CreatedAt < created || (r.CreatedAt == created && r.Id.CompareTo(after) < 0))
                    : source.Where(r => r.CreatedAt > created || (r.CreatedAt == created && r.Id.CompareTo(after) > 0));
            }

            var ordered = descending ? source.OrderByDescending(static r => r.CreatedAt).ThenByDescending(static r => r.Id) : source.OrderBy(static r => r.CreatedAt).ThenBy(static r => r.Id);
            var rows = await ordered.Take(request.Limit + 1).ToListAsync(cancellation).ConfigureAwait(false);
            var page = rows.Take(request.Limit).ToList();
            string? next = null;
            if (rows.Count > request.Limit)
            {
                var last = page[^1];
                next = codec.Encode(CursorPurpose, request, [last.CreatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture), last.Id.ToString()]);
            }

            return Results.Json(new ListResponse<TResponse>([.. page.Select(show)], next, total));
        }

        private static Task<IResult> ListRegistersAsync(HttpContext context, SampleContext db, ListCursorCodec codec) => ListAsync(context, db.Registers.AsNoTracking(), codec, Show, RegisterSpec, "departmentId", static (q, ids) => q.Where(r => r.DepartmentId != null && ids.Contains(r.DepartmentId.Value)));

        private static Task<IResult> ListTicketsAsync(HttpContext context, SampleContext db, ListCursorCodec codec) => ListAsync(context, db.Tickets.AsNoTracking(), codec, Show, TicketSpec, "ownerUserId", static (q, ids) => q.Where(t => t.OwnerUserId != null && ids.Contains(t.OwnerUserId.Value)));

        private static async Task<IResult> CreateRegisterAsync(HttpContext context, SampleContext db, IUnitOfWork unit, IIdGenerator ids, TimeProvider time, IDepartmentMembership departments)
        {
            var body = await ReadObjectAsync(context).ConfigureAwait(false);
            var title = Text(body, "title", required: true, MaxTitle)!;
            var number = Text(body, "number", required: false, MaxNumber);

            // The department: the one named when the caller may name it, the only one they belong to when none is named (the rules and refusals are the contract's, section 4).
            var department = await RecordOwnership.ChooseDepartmentAsync(departments, RegisterKey, DepartmentOf(body), context.RequestAborted).ConfigureAwait(false);
            var now = time.GetUtcNow();
            var register = new Register { Id = ids.NewId(), Title = title, Number = number, DepartmentId = department, CreatedAt = now, UpdatedAt = now };
            db.Registers.Add(register);
            await CommitAsync(unit, number, context).ConfigureAwait(false);
            context.Response.SetETag(register);
            return Results.Created($"/api/v1/registers/{register.Id}", Show(register));
        }

        private static async Task<IResult> GetRegisterAsync(string registerId, HttpContext context, SampleContext db)
        {
            var register = TryId(registerId, out var id) ? await db.Registers.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id, context.RequestAborted).ConfigureAwait(false) : null;
            if (register is null)
            {
                throw EolentException.NotFound();
            }

            context.Response.SetETag(register);
            return Results.Ok(Show(register));
        }

        private static async Task<IResult> UpdateRegisterAsync(string registerId, HttpContext context, SampleContext db, IUnitOfWork unit, TimeProvider time, IDepartmentMembership departments)
        {
            // A register the caller cannot see is not found, whatever they ask to change.
            var register = TryId(registerId, out var id) ? await db.Registers.SingleOrDefaultAsync(r => r.Id == id, context.RequestAborted).ConfigureAwait(false) : null;
            if (register is null)
            {
                throw EolentException.NotFound();
            }

            context.Request.CheckIfMatch(register);
            var patch = await ReadObjectAsync(context).ConfigureAwait(false);
            if (patch.TryGetProperty("title", out _))
            {
                register.Title = Text(patch, "title", required: true, MaxTitle)!;
            }

            if (patch.TryGetProperty("number", out _))
            {
                register.Number = Text(patch, "number", required: false, MaxNumber);
            }

            // Giving the register to another department needs WriteAll, and the department must be an active one.
            if (patch.TryGetProperty("departmentId", out _) && DepartmentOf(patch) != register.DepartmentId)
            {
                await RecordOwnership.CheckGiveAwayAsync(departments, RegisterKey, DepartmentOf(patch), context.RequestAborted).ConfigureAwait(false);
                register.DepartmentId = DepartmentOf(patch);
            }

            register.UpdatedAt = time.GetUtcNow();
            await CommitAsync(unit, register.Number, context).ConfigureAwait(false);
            context.Response.SetETag(register);
            return Results.Ok(Show(register));
        }

        private static async Task<IResult> DeleteRegisterAsync(string registerId, HttpContext context, SampleContext db, IUnitOfWork unit)
        {
            var register = TryId(registerId, out var id) ? await db.Registers.SingleOrDefaultAsync(r => r.Id == id, context.RequestAborted).ConfigureAwait(false) : null;
            if (register is null)
            {
                throw EolentException.NotFound();
            }

            context.Request.CheckIfMatch(register);
            db.Registers.Remove(register);
            await unit.CommitAsync(context.RequestAborted).ConfigureAwait(false);
            return Results.NoContent();
        }

        // The unique number is decided by the tenant-wide index, whether or not the caller can see the register that has it, and the answer is the same 409 naming nothing of that register. The caller learns that the
        // number is taken, and nothing else: the one exception the specification allows (spec/record-access.md section 4, rule R4).
        private static async Task CommitAsync(IUnitOfWork unit, string? number, HttpContext context)
        {
            try
            {
                await unit.CommitAsync(context.RequestAborted).ConfigureAwait(false);
            }
            catch (UniqueViolationException) when (number is not null)
            {
                throw EolentException.Of("Registers.Registers.NumberTaken", 409, ("number", number));
            }
        }

        private static async Task<IResult> CreateTicketAsync(HttpContext context, SampleContext db, IUnitOfWork unit, IIdGenerator ids, TimeProvider time)
        {
            // The owner is the caller, whatever the body says: the data layer stamps it.
            var body = await ReadObjectAsync(context).ConfigureAwait(false);
            var now = time.GetUtcNow();
            var ticket = new Ticket { Id = ids.NewId(), Title = Text(body, "title", required: true, MaxTitle)!, Label = Text(body, "label", required: false, MaxNumber), CreatedAt = now, UpdatedAt = now };
            db.Tickets.Add(ticket);
            await unit.CommitAsync(context.RequestAborted).ConfigureAwait(false);
            context.Response.SetETag(ticket);
            return Results.Created($"/api/v1/tickets/{ticket.Id}", Show(ticket));
        }

        private static async Task<IResult> GetTicketAsync(string ticketId, HttpContext context, SampleContext db)
        {
            var ticket = TryId(ticketId, out var id) ? await db.Tickets.AsNoTracking().SingleOrDefaultAsync(t => t.Id == id, context.RequestAborted).ConfigureAwait(false) : null;
            if (ticket is null)
            {
                throw EolentException.NotFound();
            }

            context.Response.SetETag(ticket);
            return Results.Ok(Show(ticket));
        }

        private static async Task<IResult> UpdateTicketAsync(string ticketId, HttpContext context, SampleContext db, IUnitOfWork unit, TimeProvider time)
        {
            var ticket = await LoadTicketAsync(db, ticketId, context.RequestAborted).ConfigureAwait(false);
            context.Request.CheckIfMatch(ticket);
            var patch = await ReadObjectAsync(context).ConfigureAwait(false);
            await ChangeTicketAsync(unit, time, ticket, patch, context.RequestAborted).ConfigureAwait(false);
            context.Response.SetETag(ticket);
            return Results.Ok(Show(ticket));
        }

        private static async Task<IResult> DeleteTicketAsync(string ticketId, HttpContext context, SampleContext db, IUnitOfWork unit)
        {
            var ticket = await LoadTicketAsync(db, ticketId, context.RequestAborted).ConfigureAwait(false);
            context.Request.CheckIfMatch(ticket);
            db.Tickets.Remove(ticket);
            await unit.CommitAsync(context.RequestAborted).ConfigureAwait(false);
            return Results.NoContent();
        }

        // A ticket the caller does not see is not found by the data layer; one they see and may not write is refused by it when saved.
        private static async Task<Ticket> LoadTicketAsync(SampleContext db, string ticketId, CancellationToken cancellation)
            => (TryId(ticketId, out var id) ? await db.Tickets.SingleOrDefaultAsync(t => t.Id == id, cancellation).ConfigureAwait(false) : null) ?? throw EolentException.NotFound();

        private static async Task ChangeTicketAsync(IUnitOfWork unit, TimeProvider time, Ticket ticket, JsonElement patch, CancellationToken cancellation)
        {
            if (patch.TryGetProperty("title", out _))
            {
                ticket.Title = Text(patch, "title", required: true, MaxTitle)!;
            }

            if (patch.TryGetProperty("label", out _))
            {
                ticket.Label = Text(patch, "label", required: false, MaxNumber);
            }

            ticket.UpdatedAt = time.GetUtcNow();
            await unit.CommitAsync(cancellation).ConfigureAwait(false);
        }
    }

    /// <summary>What a client sends for a register (description only; the body is read as JSON).</summary>
    internal sealed class RegisterBody
    {
        public string Title { get; init; } = string.Empty;

        public string? Number { get; init; }

        public Guid? DepartmentId { get; init; }
    }

    /// <summary>What a client sends for a ticket (description only).</summary>
    internal sealed class TicketBody
    {
        public string Title { get; init; } = string.Empty;

        public string? Label { get; init; }
    }
}
