using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Persistence;
using Eolent.Widgets.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Hosting;

namespace Eolent.Samples.Minimal;

/// <summary>
/// What the "work queue" category of the conformance suite needs (spec/jobs.md section 9): a queued job and a test-only operation that changes data and adds one entry per key in the same unit of
/// work, or refuses the change. The operation is outside <c>/api/</c>, needs a tenant principal, and is not mapped in Production.
/// </summary>
internal static class QueueConformance
{
    public const string Path = "/conformance/queue";

    public const string Job = "Widgets.Jobs.Queue";

    /// <summary>The body of the test-only operation.</summary>
    internal sealed record AddRequest(string[]? Keys, bool Refuse);

    public static void Map(IEndpointRouteBuilder endpoints, IHostEnvironment environment)
    {
        if (environment.IsProduction())
        {
            return;
        }

        endpoints.MapPost(Path, async (HttpContext context, IJobEntries queue, SampleContext db, IUnitOfWork unit, IIdGenerator ids, TimeProvider time) =>
        {
            var body = await context.Request.ReadFromJsonAsync<AddRequest>(context.RequestAborted) ?? throw new BadHttpRequestException("A body is needed.");
            var now = time.GetUtcNow();
            db.Widgets.Add(new Widget { Id = ids.NewId(), Name = "queued entries", CreatedAt = now, UpdatedAt = now });
            foreach (var key in body.Keys ?? [])
            {
                queue.Add(Job, key);
            }

            if (body.Refuse)
            {
                // The change and its entries are dropped together: nothing was committed.
                throw new EolentValidationException([new ValidationItem("Eolent.Validation.Invalid", "/refuse")]);
            }

            await unit.CommitAsync(context.RequestAborted);
            return Results.Ok();
        }).RequireAuthenticatedCaller();
    }
}

/// <summary>
/// Creates one widget for each entry it succeeds with. A key that starts with <c>fail-</c> fails every attempt; one that starts with <c>later-</c> fails every attempt of its first set, so it
/// succeeds once a person has run it again (counted in memory: the sample runs as one instance).
/// </summary>
internal sealed class QueueJob(SampleContext db, IUnitOfWork unit, IIdGenerator ids, TimeProvider time) : IJob
{
    private static readonly ConcurrentDictionary<Guid, int> Tried = new();

    public async Task RunAsync(JobContext context, CancellationToken cancellationToken)
    {
        var key = context.Key ?? string.Empty;
        if (key.StartsWith("fail-", StringComparison.Ordinal)
            || (key.StartsWith("later-", StringComparison.Ordinal) && Tried.AddOrUpdate(context.RunId, 1, static (_, n) => n + 1) <= context.MaxAttempts))
        {
            throw new InvalidOperationException("The sample entry fails on purpose.");
        }

        var now = time.GetUtcNow();
        db.Widgets.Add(new Widget { Id = ids.NewId(), Name = "made for an entry", CreatedAt = now, UpdatedAt = now });
        await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }
}
