using System;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Persistence;
using Eolent.Widgets.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Eolent.Samples.Minimal;

// The sample's jobs (spec/jobs.md): the ones the conformance suite starts by hand, and one scheduled job as an example. Each runs with the tenant context and the system actor that the
// scheduler gives it, and changes data only through the unit of work, so its changes are audited and isolated like any other.

/// <summary>Creates one widget in the tenant of the run. A repeat of the same run creates another widget, which the sample accepts; a real job would upsert on a natural key.</summary>
internal sealed class TouchJob(SampleContext db, IUnitOfWork unit, IIdGenerator ids, TimeProvider time) : IJob
{
    public async Task RunAsync(JobContext context, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        db.Widgets.Add(new Widget { Id = ids.NewId(), Name = "touched by run " + context.RunId, CreatedAt = now, UpdatedAt = now });
        await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Takes three seconds, so a second start finds it in progress.</summary>
internal sealed class SlowJob : IJob
{
    public Task RunAsync(JobContext context, CancellationToken cancellationToken) => Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
}

/// <summary>Fails every attempt.</summary>
internal sealed class FailJob : IJob
{
    public Task RunAsync(JobContext context, CancellationToken cancellationToken) => throw new InvalidOperationException("The sample job fails on purpose.");
}

/// <summary>Does nothing; the restricted job and the host job exist for their permissions.</summary>
internal sealed class NothingJob : IJob
{
    public Task RunAsync(JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>The scheduled example: logs how many widgets the tenant has.</summary>
internal sealed partial class DailyJob(SampleContext db, ILogger<DailyJob> logger) : IJob
{
    public async Task RunAsync(JobContext context, CancellationToken cancellationToken)
    {
        var count = await db.Widgets.CountAsync(cancellationToken).ConfigureAwait(false);
        LogCount(context.TenantId, count);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Tenant {TenantId} has {Count} widgets")]
    private partial void LogCount(Guid? tenantId, int count);
}
