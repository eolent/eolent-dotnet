using System;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Jobs;

namespace Eolent.Jobs.Application;

/// <summary>Removes the soft-deleted records that are older than the retention period, for good, in every tenant (hub ADR 0039, spec/soft-delete.md section 5).</summary>
public interface ISoftDeletePurger
{
    /// <summary>Purges every soft-deletable entity of the application's data, tenant by tenant, in batches; returns how many records it removed.</summary>
    Task<int> PurgeExpiredAsync(CancellationToken cancellationToken);
}

/// <summary><c>Jobs.SoftDelete.Purge</c> (host, daily): the purge of records deleted longer ago than the retention period (the setting <c>Jobs.SoftDelete.RetentionDays</c>, 30 by default). Safe to repeat.</summary>
public sealed class SoftDeletePurgeJob : IJob
{
    /// <summary>The job's manifest name.</summary>
    public const string Name = "Jobs.SoftDelete.Purge";

    private readonly ISoftDeletePurger _purger;

    /// <summary>Creates the job.</summary>
    public SoftDeletePurgeJob(ISoftDeletePurger purger)
    {
        ArgumentNullException.ThrowIfNull(purger);
        _purger = purger;
    }

    /// <inheritdoc />
    public async Task RunAsync(JobContext context, CancellationToken cancellationToken)
        => _ = await _purger.PurgeExpiredAsync(cancellationToken).ConfigureAwait(false);
}
