using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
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
using Eolent.Notes.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

// The two entities of the conformance category "soft delete" (hub spec/soft-delete.md): a note is deleted by a flag and can be restored or purged, a stamp is deleted for good as before. The note has a unique code
// and files. The data layer does the work (the query filter, the conversion of the delete, the audit entries); the operations below call the kernel's helpers.
namespace Eolent.Notes.Domain
{
    /// <summary>A note: soft-deletable, tenant-scoped, with a code that is unique in the tenant whether or not the note is deleted.</summary>
    internal sealed class Note : ITenantScoped, IVersioned, ISoftDeletable
    {
        public Guid Id { get; set; }

        public Guid TenantId { get; set; }

        public string Title { get; set; } = string.Empty;

        public string? Code { get; set; }

        public string? Label { get; set; }

        public DateTimeOffset CreatedAt { get; set; }

        public bool IsDeleted { get; set; }

        public DateTimeOffset? DeletedAt { get; set; }

        public Guid? DeletedBy { get; set; }

        [AuditIgnore]
        public string Version { get; set; } = string.Empty;

        [AuditIgnore]
        public DateTimeOffset UpdatedAt { get; set; }
    }

    /// <summary>A stamp: the entity of the category that is not soft-deletable, to show that its delete is unchanged.</summary>
    internal sealed class Stamp : ITenantScoped, IVersioned
    {
        public Guid Id { get; set; }

        public Guid TenantId { get; set; }

        public string Title { get; set; } = string.Empty;

        public string? Label { get; set; }

        public DateTimeOffset CreatedAt { get; set; }

        [AuditIgnore]
        public string Version { get; set; } = string.Empty;

        [AuditIgnore]
        public DateTimeOffset UpdatedAt { get; set; }
    }
}

namespace Eolent.Samples.Minimal
{
    /// <summary>The sample's module of the soft delete category.</summary>
    internal sealed class NotesModule : EolentModule
    {
        public override ModuleManifest LoadManifest(ManifestOptions options) => SampleManifests.Load("modules/notes.module.json", options);

        public override void ConfigureServices(IServiceCollection services)
        {
            // The files of a note go with its row: hidden with it, back with a restore, removed by a purge.
            services.AddRecordFiles<Note>(NoteEndpoints.Module, static n => n.Id);
        }
    }

    internal sealed record NoteResponse(Guid Id, string Title, string? Code, string? Label, string Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? DeletedAt, Guid? DeletedBy);

    internal sealed record StampResponse(Guid Id, string Title, string? Label, string Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

    /// <summary>The operations of the notes module.</summary>
    internal static class NoteEndpoints
    {
        public const string Module = "notes";

        private const string CursorPurpose = "notes";
        private const int MaxTitle = 200;
        private const int MaxCode = 60;

        // The label that the module's rule keeps: a note with it can be neither changed nor deleted (the conformance category "many rows" needs a rule).
        private const string LockedLabel = "locked";

        private static readonly ListQuerySpec Spec = new()
        {
            Filterable = [SoftDeleteEndpoints.DeletedFilter],
            Sortable = ["createdAt", "code"],
            DefaultSort = new ListSort("createdAt", Descending: true),
            Searchable = true,
        };

        // A note may be without a code: notes without one come last, in both directions.
        private static readonly ListOrder<Note> Order = new ListOrder<Note>(static n => n.Id)
            .By("createdAt", static n => n.CreatedAt)
            .ByOptional("code", static n => n.Code);

        public static IEndpointRouteBuilder MapEolentNotes(this IEndpointRouteBuilder endpoints)
        {
            ArgumentNullException.ThrowIfNull(endpoints);
            endpoints.MapGet("/api/v1/notes", (Func<HttpContext, SampleContext, ListCursorCodec, Task<IResult>>)ListAsync)
                .RequirePermission("Notes.Notes.Read")
                .EolentOperation(Module, "notesNotesList", Tenancy.TenantScoped, "Note", "The notes of the current tenant; filter[deleted]=true lists the deleted ones (Restore or Purge).")
                .EolentList(Spec)
                .Produces<ListResponse<NoteResponse>>(StatusCodes.Status200OK);
            endpoints.MapPost("/api/v1/notes", (Func<HttpContext, SampleContext, IUnitOfWork, IIdGenerator, TimeProvider, Task<IResult>>)CreateAsync)
                .RequirePermission("Notes.Notes.Create")
                .EolentOperation(Module, "notesNotesCreate", Tenancy.TenantScoped, "Note", "Create a note.")
                .Accepts<NoteBody>("application/json")
                .EmitsETag()
                .Produces<NoteResponse>(StatusCodes.Status201Created);
            endpoints.MapGet("/api/v1/notes/{noteId}", (Func<string, HttpContext, SampleContext, Task<IResult>>)GetAsync)
                .RequirePermission("Notes.Notes.Read")
                .EolentOperation(Module, "notesNotesGet", Tenancy.TenantScoped, "Note", "One note of the current tenant.")
                .EmitsETag()
                .Produces<NoteResponse>(StatusCodes.Status200OK);
            endpoints.MapPatch("/api/v1/notes/{noteId}", (Func<string, HttpContext, SampleContext, IUnitOfWork, TimeProvider, Task<IResult>>)UpdateAsync)
                .RequirePermission("Notes.Notes.Update")
                .EolentOperation(Module, "notesNotesUpdate", Tenancy.TenantScoped, "Note", "Change a note (JSON Merge Patch).")
                .Accepts<NoteBody>("application/merge-patch+json", "application/json")
                .RequiresIfMatch()
                .EmitsETag()
                .Produces<NoteResponse>(StatusCodes.Status200OK);
            endpoints.MapDelete("/api/v1/notes/{noteId}", (Func<string, HttpContext, SampleContext, IUnitOfWork, Task<IResult>>)DeleteAsync)
                .RequirePermission("Notes.Notes.Delete")
                .EolentOperation(Module, "notesNotesDelete", Tenancy.TenantScoped, "Note", "Delete a note: it is hidden and can be restored until the retention period ends.")
                .RequiresIfMatch()
                .Produces(StatusCodes.Status204NoContent);

            endpoints.MapSoftDeleteActions(new SoftDeleteActions<NoteResponse>
            {
                Module = Module,
                Entity = "Note",
                RecordPath = "/api/v1/notes/{noteId}",
                OperationPrefix = "notesNotes",
                RestorePermission = "Notes.Notes.Restore",
                PurgePermission = "Notes.Notes.Purge",
                Restore = static async (context, id) => Show(await context.RequestServices.GetRequiredService<SoftDeleteOperations<SampleContext>>().RestoreAsync<Note>(id, context.RequestAborted).ConfigureAwait(false)),
                Purge = static (context, id) => context.RequestServices.GetRequiredService<SoftDeleteOperations<SampleContext>>().PurgeAsync<Note>(id, context.RequestAborted),
            });

            // Several notes at once (hub ADR 0051): each runs the same code as one note, and all of them or none are done.
            endpoints.MapBulk(new BulkActions
            {
                Module = Module,
                Entity = "Note",
                CollectionPath = "/api/v1/notes",
                OperationPrefix = "notesNotes",
                Delete = new BulkDelete
                {
                    Permission = "Notes.Notes.Delete",
                    ManyPermission = "Notes.Notes.DeleteMany",
                    Run = static async (services, id, version, cancellation) =>
                    {
                        var db = services.GetRequiredService<SampleContext>();
                        var note = await LoadNoteAsync(db, id, cancellation).ConfigureAwait(false);
                        EolentPreconditions.CheckVersion(note, version);
                        await RemoveNoteAsync(db, services.GetRequiredService<IUnitOfWork>(), note, cancellation).ConfigureAwait(false);
                        return note.IsDeleted ? note.Version : null;
                    },
                },
                Change = new BulkChange
                {
                    Permission = "Notes.Notes.Update",
                    ManyPermission = "Notes.Notes.ChangeMany",
                    Request = typeof(NoteBody),
                    // The code is a unique key: it cannot be given to several notes.
                    Excluded = ["code"],
                    Run = static async (services, id, version, set, cancellation) =>
                    {
                        var note = await LoadNoteAsync(services.GetRequiredService<SampleContext>(), id, cancellation).ConfigureAwait(false);
                        EolentPreconditions.CheckVersion(note, version);
                        await ChangeNoteAsync(services.GetRequiredService<IUnitOfWork>(), services.GetRequiredService<TimeProvider>(), note, set, cancellation).ConfigureAwait(false);
                        return note.Version;
                    },
                },
                Restore = new BulkRestore
                {
                    Permission = "Notes.Notes.Restore",
                    ManyPermission = "Notes.Notes.DeleteMany",
                    Run = static async (services, id, version, cancellation) => (await services.GetRequiredService<SoftDeleteOperations<SampleContext>>().RestoreAsync<Note>(id, version, cancellation).ConfigureAwait(false)).Version,
                },
            });

            // The files of a note: a deleted note is not found, so it has no files until it is restored.
            endpoints.MapRecordFiles(new RecordFilesOperations
            {
                Module = Module,
                Entity = "Note",
                RecordPath = "/api/v1/notes/{noteId}",
                OperationPrefix = "notesNoteFiles",
                ReadPermission = "Notes.Notes.Read",
                UpdatePermission = "Notes.Notes.Update",
                FindRecord = static async (context, noteId) =>
                {
                    var db = context.RequestServices.GetRequiredService<SampleContext>();
                    return Guid.TryParse(noteId, out var id) && await db.Notes.AsNoTracking().AnyAsync(n => n.Id == id, context.RequestAborted).ConfigureAwait(false) ? id.ToString("D") : null;
                },
            });

            endpoints.MapPost("/api/v1/stamps", (Func<HttpContext, SampleContext, IUnitOfWork, IIdGenerator, TimeProvider, Task<IResult>>)CreateStampAsync)
                .RequirePermission("Notes.Stamps.Create")
                .EolentOperation(Module, "notesStampsCreate", Tenancy.TenantScoped, "Stamp", "Create a stamp.")
                .Accepts<NoteBody>("application/json")
                .EmitsETag()
                .Produces<StampResponse>(StatusCodes.Status201Created);
            endpoints.MapGet("/api/v1/stamps/{stampId}", (Func<string, HttpContext, SampleContext, Task<IResult>>)GetStampAsync)
                .RequirePermission("Notes.Stamps.Read")
                .EolentOperation(Module, "notesStampsGet", Tenancy.TenantScoped, "Stamp", "One stamp of the current tenant.")
                .EmitsETag()
                .Produces<StampResponse>(StatusCodes.Status200OK);
            endpoints.MapDelete("/api/v1/stamps/{stampId}", (Func<string, HttpContext, SampleContext, IUnitOfWork, Task<IResult>>)DeleteStampAsync)
                .RequirePermission("Notes.Stamps.Delete")
                .EolentOperation(Module, "notesStampsDelete", Tenancy.TenantScoped, "Stamp", "Delete a stamp for good.")
                .RequiresIfMatch()
                .Produces(StatusCodes.Status204NoContent);
            endpoints.MapPatch("/api/v1/stamps/{stampId}", (Func<string, HttpContext, SampleContext, IUnitOfWork, TimeProvider, Task<IResult>>)UpdateStampAsync)
                .RequirePermission("Notes.Stamps.Update")
                .EolentOperation(Module, "notesStampsUpdate", Tenancy.TenantScoped, "Stamp", "Change a stamp (JSON Merge Patch).")
                .Accepts<StampBody>("application/merge-patch+json", "application/json")
                .RequiresIfMatch()
                .EmitsETag()
                .Produces<StampResponse>(StatusCodes.Status200OK);
            // Stamps have no soft delete, so there is no restore-many.
            endpoints.MapBulk(new BulkActions
            {
                Module = Module,
                Entity = "Stamp",
                CollectionPath = "/api/v1/stamps",
                OperationPrefix = "notesStamps",
                Delete = new BulkDelete
                {
                    Permission = "Notes.Stamps.Delete",
                    ManyPermission = "Notes.Stamps.DeleteMany",
                    Run = static async (services, id, version, cancellation) =>
                    {
                        var db = services.GetRequiredService<SampleContext>();
                        var stamp = await LoadStampAsync(db, id, cancellation).ConfigureAwait(false);
                        EolentPreconditions.CheckVersion(stamp, version);
                        db.Stamps.Remove(stamp);
                        await services.GetRequiredService<IUnitOfWork>().CommitAsync(cancellation).ConfigureAwait(false);
                        return null;
                    },
                },
                Change = new BulkChange
                {
                    Permission = "Notes.Stamps.Update",
                    ManyPermission = "Notes.Stamps.ChangeMany",
                    Request = typeof(StampBody),
                    Run = static async (services, id, version, set, cancellation) =>
                    {
                        var stamp = await LoadStampAsync(services.GetRequiredService<SampleContext>(), id, cancellation).ConfigureAwait(false);
                        EolentPreconditions.CheckVersion(stamp, version);
                        await ChangeStampAsync(services.GetRequiredService<IUnitOfWork>(), services.GetRequiredService<TimeProvider>(), stamp, set, cancellation).ConfigureAwait(false);
                        return stamp.Version;
                    },
                },
            });
            return endpoints;
        }

        private static NoteResponse Show(Note n) => new(n.Id, n.Title, n.Code, n.Label, n.Version, n.CreatedAt, n.UpdatedAt, n.DeletedAt, n.DeletedBy);

        private static StampResponse Show(Stamp s) => new(s.Id, s.Title, s.Label, s.Version, s.CreatedAt, s.UpdatedAt);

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

        private static bool TryId(string raw, out Guid id) => Guid.TryParse(raw, out id);

        private static async Task<IResult> ListAsync(HttpContext context, SampleContext db, ListCursorCodec codec)
        {
            var request = ListQueryParser.Parse(context.Request, Spec);
            // filter[deleted]=true needs Restore or Purge (403 otherwise); false is the same as no filter.
            var onlyDeleted = await SoftDeleteEndpoints.RequestsDeletedAsync(context, request, "Notes.Notes.Restore", "Notes.Notes.Purge").ConfigureAwait(false);
            var notes = (onlyDeleted ? db.Deleted<Note>() : db.Notes).AsNoTracking();
            if (!string.IsNullOrEmpty(request.Search))
            {
                var search = request.Search;
                notes = notes.Where(n => n.Title.Contains(search) || (n.Code != null && n.Code.Contains(search)));
            }

            if (request.Sort.Count > 1)
            {
                throw new EolentValidationException([ValidationItem.InvalidParameter("sort")]);
            }

            var sort = request.Sort[0];
            var cancellation = context.RequestAborted;
            int? total = request.IncludeTotal ? await notes.CountAsync(cancellation).ConfigureAwait(false) : null;
            var position = request.Cursor is null ? null : codec.Decode(CursorPurpose, request, request.Cursor);
            var after = Guid.Empty;
            if (position is not null && (position.Count != 2 || !Guid.TryParse(position[1], out after)))
            {
                throw new EolentValidationException([ValidationItem.InvalidParameter("cursor")]);
            }

            IQueryable<Note> ordered;
            try
            {
                ordered = Order.Apply(notes, sort.Property, !sort.Descending, position?[0], after);
            }
            catch (FormatException)
            {
                // The position is not one that KeyOf wrote.
                throw new EolentValidationException([ValidationItem.InvalidParameter("cursor")]);
            }

            var rows = await ordered.Take(request.Limit + 1).ToListAsync(cancellation).ConfigureAwait(false);
            var page = rows.Take(request.Limit).ToList();
            string? next = null;
            if (rows.Count > request.Limit)
            {
                var last = page[^1];
                next = codec.Encode(CursorPurpose, request, [Order.KeyOf(last, sort.Property), last.Id.ToString()]);
            }

            return Results.Json(new ListResponse<NoteResponse>([.. page.Select(Show)], next, total));
        }

        private static async Task<IResult> CreateAsync(HttpContext context, SampleContext db, IUnitOfWork unit, IIdGenerator ids, TimeProvider time)
        {
            var body = await ReadObjectAsync(context).ConfigureAwait(false);
            var title = Text(body, "title", required: true, MaxTitle)!;
            var code = Text(body, "code", required: false, MaxCode);
            var label = Text(body, "label", required: false, MaxCode);
            var now = time.GetUtcNow();
            var note = new Note { Id = ids.NewId(), Title = title, Code = code, Label = label, CreatedAt = now, UpdatedAt = now };
            db.Notes.Add(note);
            await CommitAsync(unit, code, context.RequestAborted).ConfigureAwait(false);
            context.Response.SetETag(note);
            return Results.Created($"/api/v1/notes/{note.Id}", Show(note));
        }

        private static async Task<IResult> GetAsync(string noteId, HttpContext context, SampleContext db)
        {
            var note = TryId(noteId, out var id) ? await db.Notes.AsNoTracking().SingleOrDefaultAsync(n => n.Id == id, context.RequestAborted).ConfigureAwait(false) : null;
            if (note is null)
            {
                throw EolentException.NotFound();
            }

            context.Response.SetETag(note);
            return Results.Ok(Show(note));
        }

        private static async Task<IResult> UpdateAsync(string noteId, HttpContext context, SampleContext db, IUnitOfWork unit, TimeProvider time)
        {
            var note = await LoadNoteAsync(db, noteId, context.RequestAborted).ConfigureAwait(false);
            context.Request.CheckIfMatch(note);
            var patch = await ReadObjectAsync(context).ConfigureAwait(false);
            await ChangeNoteAsync(unit, time, note, patch, context.RequestAborted).ConfigureAwait(false);
            context.Response.SetETag(note);
            return Results.Ok(Show(note));
        }

        private static async Task<IResult> DeleteAsync(string noteId, HttpContext context, SampleContext db, IUnitOfWork unit)
        {
            var note = await LoadNoteAsync(db, noteId, context.RequestAborted).ConfigureAwait(false);
            context.Request.CheckIfMatch(note);
            await RemoveNoteAsync(db, unit, note, context.RequestAborted).ConfigureAwait(false);
            return Results.NoContent();
        }

        private static async Task<Note> LoadNoteAsync(SampleContext db, string noteId, CancellationToken cancellation)
            => (TryId(noteId, out var id) ? await db.Notes.SingleOrDefaultAsync(n => n.Id == id, cancellation).ConfigureAwait(false) : null) ?? throw EolentException.NotFound();

        private static void RefuseLocked(Note note)
        {
            if (note.Label == LockedLabel)
            {
                throw EolentException.Of("Notes.Notes.Locked", 409);
            }
        }

        private static async Task ChangeNoteAsync(IUnitOfWork unit, TimeProvider time, Note note, JsonElement patch, CancellationToken cancellation)
        {
            RefuseLocked(note);
            if (patch.TryGetProperty("title", out _))
            {
                note.Title = Text(patch, "title", required: true, MaxTitle)!;
            }

            if (patch.TryGetProperty("code", out _))
            {
                note.Code = Text(patch, "code", required: false, MaxCode);
            }

            if (patch.TryGetProperty("label", out _))
            {
                note.Label = Text(patch, "label", required: false, MaxCode);
            }

            note.UpdatedAt = time.GetUtcNow();
            await CommitAsync(unit, note.Code, cancellation).ConfigureAwait(false);
        }

        private static async Task RemoveNoteAsync(SampleContext db, IUnitOfWork unit, Note note, CancellationToken cancellation)
        {
            RefuseLocked(note);
            // A plain Remove: the data layer turns it into the flag (hub ADR 0039).
            db.Notes.Remove(note);
            await unit.CommitAsync(cancellation).ConfigureAwait(false);
        }

        // The code is unique in the tenant, deleted notes included, and the answer names nothing of the note that has it (spec/soft-delete.md section 3).
        private static async Task CommitAsync(IUnitOfWork unit, string? code, CancellationToken cancellation)
        {
            try
            {
                await unit.CommitAsync(cancellation).ConfigureAwait(false);
            }
            catch (UniqueViolationException) when (code is not null)
            {
                throw EolentException.Of("Notes.Notes.CodeTaken", 409, ("code", code));
            }
        }

        private static async Task<IResult> CreateStampAsync(HttpContext context, SampleContext db, IUnitOfWork unit, IIdGenerator ids, TimeProvider time)
        {
            var body = await ReadObjectAsync(context).ConfigureAwait(false);
            var now = time.GetUtcNow();
            var stamp = new Stamp { Id = ids.NewId(), Title = Text(body, "title", required: true, MaxTitle)!, Label = Text(body, "label", required: false, MaxCode), CreatedAt = now, UpdatedAt = now };
            db.Stamps.Add(stamp);
            await unit.CommitAsync(context.RequestAborted).ConfigureAwait(false);
            context.Response.SetETag(stamp);
            return Results.Created($"/api/v1/stamps/{stamp.Id}", Show(stamp));
        }

        private static async Task<IResult> GetStampAsync(string stampId, HttpContext context, SampleContext db)
        {
            var stamp = TryId(stampId, out var id) ? await db.Stamps.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id, context.RequestAborted).ConfigureAwait(false) : null;
            if (stamp is null)
            {
                throw EolentException.NotFound();
            }

            context.Response.SetETag(stamp);
            return Results.Ok(Show(stamp));
        }

        private static async Task<IResult> UpdateStampAsync(string stampId, HttpContext context, SampleContext db, IUnitOfWork unit, TimeProvider time)
        {
            var stamp = await LoadStampAsync(db, stampId, context.RequestAborted).ConfigureAwait(false);
            context.Request.CheckIfMatch(stamp);
            var patch = await ReadObjectAsync(context).ConfigureAwait(false);
            await ChangeStampAsync(unit, time, stamp, patch, context.RequestAborted).ConfigureAwait(false);
            context.Response.SetETag(stamp);
            return Results.Ok(Show(stamp));
        }

        private static async Task<Stamp> LoadStampAsync(SampleContext db, string stampId, CancellationToken cancellation)
            => (TryId(stampId, out var id) ? await db.Stamps.SingleOrDefaultAsync(s => s.Id == id, cancellation).ConfigureAwait(false) : null) ?? throw EolentException.NotFound();

        private static async Task ChangeStampAsync(IUnitOfWork unit, TimeProvider time, Stamp stamp, JsonElement patch, CancellationToken cancellation)
        {
            if (patch.TryGetProperty("title", out _))
            {
                stamp.Title = Text(patch, "title", required: true, MaxTitle)!;
            }

            if (patch.TryGetProperty("label", out _))
            {
                stamp.Label = Text(patch, "label", required: false, MaxCode);
            }

            stamp.UpdatedAt = time.GetUtcNow();
            await unit.CommitAsync(cancellation).ConfigureAwait(false);
        }

        private static async Task<IResult> DeleteStampAsync(string stampId, HttpContext context, SampleContext db, IUnitOfWork unit)
        {
            var stamp = TryId(stampId, out var id) ? await db.Stamps.SingleOrDefaultAsync(s => s.Id == id, context.RequestAborted).ConfigureAwait(false) : null;
            if (stamp is null)
            {
                throw EolentException.NotFound();
            }

            context.Request.CheckIfMatch(stamp);
            db.Stamps.Remove(stamp);
            await unit.CommitAsync(context.RequestAborted).ConfigureAwait(false);
            return Results.NoContent();
        }
    }

    /// <summary>What a client sends for a note (description only; the body is read as JSON).</summary>
    internal sealed class NoteBody
    {
        public string Title { get; init; } = string.Empty;

        public string? Code { get; init; }

        public string? Label { get; init; }
    }

    /// <summary>What a client sends for a stamp (description only).</summary>
    internal sealed class StampBody
    {
        public string Title { get; init; } = string.Empty;

        public string? Label { get; init; }
    }
}
