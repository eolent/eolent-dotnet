using System;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Jobs;

namespace Eolent.Jobs.Application;

/// <summary><c>Jobs.Runs.Prune</c> (host, daily): removes the runs that ended longer ago than <see cref="JobsOptions.RunRetention"/>, in batches (spec/jobs.md section 4). Safe to repeat.</summary>
public sealed class PruneJob : IJob
{
    /// <summary>The job's manifest name.</summary>
    public const string Name = "Jobs.Runs.Prune";

    private const int Batch = 1000;

    private readonly IJobRunPruner _pruner;
    private readonly JobsOptions _options;
    private readonly TimeProvider _time;

    /// <summary>Creates the job.</summary>
    public PruneJob(IJobRunPruner pruner, JobsOptions options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(pruner);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        _pruner = pruner;
        _options = options;
        _time = time;
    }

    /// <inheritdoc />
    public async Task RunAsync(JobContext context, CancellationToken cancellationToken)
    {
        var before = _time.GetUtcNow() - _options.RunRetention;
        while (await _pruner.PruneAsync(before, Batch, cancellationToken).ConfigureAwait(false) == Batch)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
    }
}
