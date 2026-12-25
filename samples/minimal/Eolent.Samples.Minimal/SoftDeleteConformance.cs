using System;
using Eolent.Jobs.Application;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Data;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Persistence;
using Eolent.Notes.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;

namespace Eolent.Samples.Minimal;

/// <summary>
/// What the retention test of the "soft delete" category needs (spec/soft-delete.md section 5): two test-only operations outside <c>/api/</c>, for a caller who holds <c>Notes.Notes.Purge</c>, not mapped in Production. One moves
/// <c>deletedAt</c> of a deleted note into the past, the other runs the purge job once over every tenant, as the scheduler would.
/// </summary>
internal static class SoftDeleteConformance
{
    public const string BackdatePath = "/conformance/soft-delete/backdate";
    // Only a caller who may purge notes can call them (the suite's tenant A user), so a signed-in person without that permission cannot start a purge of every tenant on a shared non-production host.
    private const string Permission = "Notes.Notes.Purge";

    public const string RunPath = "/conformance/soft-delete/run-retention";

    internal sealed record BackdateRequest(Guid? Id, double? DaysAgo);

    public static void Map(IEndpointRouteBuilder endpoints, IHostEnvironment environment)
    {
        if (environment.IsProduction())
        {
            return;
        }

        endpoints.MapPost(BackdatePath, async (HttpContext context, SampleContext db, IUnitOfWork unit, TimeProvider time) =>
        {
            var body = await context.Request.ReadFromJsonAsync<BackdateRequest>(context.RequestAborted) ?? throw new BadHttpRequestException("A body is needed.");
            if (body.Id is not { } id || body.DaysAgo is not { } days)
            {
                throw new BadHttpRequestException("id and daysAgo are needed.");
            }

            var note = await db.Deleted<Note>().SingleOrDefaultAsync(n => n.Id == id, context.RequestAborted) ?? throw EolentException.NotFound();
            note.DeletedAt = time.GetUtcNow().AddDays(-days);
            await unit.CommitAsync(context.RequestAborted);
            return Results.NoContent();
        }).RequirePermission(Permission);

        endpoints.MapPost(RunPath, async (HttpContext context, ISoftDeletePurger purger) =>
        {
            await purger.PurgeExpiredAsync(context.RequestAborted);
            return Results.NoContent();
        }).RequirePermission(Permission);
    }
}
