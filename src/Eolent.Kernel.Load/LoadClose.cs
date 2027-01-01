using System;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Load;

/// <summary>What one close closes.</summary>
public sealed class LoadCloseRequest
{
    /// <summary>The mapping of the last check.</summary>
    public required LoadMapping Mapping { get; init; }

    /// <summary>The tenant.</summary>
    public required Guid TenantId { get; init; }

    /// <summary>Asked before anything is changed: true closes. A command line asks the person here, and never answers for them.</summary>
    public required Func<CancellationToken, Task<bool>> Confirm { get; init; }

    /// <summary>Only says whether the load can be closed: nothing is asked and nothing is changed.</summary>
    public bool DryRun { get; init; }
}

public static partial class LoadRunner
{
    /// <summary>
    /// Closes a load (spec/load.md section 9.5): raises each number series above the highest old number, and refuses further runs unless they say that they reopen it. It is refused unless the last check passed, with this
    /// mapping, and no run came after it.
    /// </summary>
    /// <exception cref="LoadRefusedException">The load cannot be closed, or it was not confirmed.</exception>
    /// <exception cref="LoadFailedException">The close stopped; it can be repeated.</exception>
    public static async Task CloseAsync(IServiceProvider services, LoadCloseRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(request);
        await InTenantAsync(
            services,
            static () => 0,
            request.TenantId,
            async _ =>
            {
                var scope = services.CreateAsyncScope();
                await using (scope.ConfigureAwait(false))
                {
                    var db = scope.ServiceProvider.GetRequiredService<EolentDbContext>();
                    var source = request.Mapping.Source;
                    var state = await db.Set<LoadStateRow>().SingleOrDefaultAsync(s => s.Source == source, cancellationToken).ConfigureAwait(false);
                    var reason = state switch
                    {
                        null => "nothing was loaded",
                        { Closed: true } => "it is closed already",
                        { Finished: false } => "the last run did not finish",
                        _ when state.CheckedRun != state.Run => "there is no check after the last run",
                        { Passed: false } => "the last check did not pass",
                        _ when state.CheckedMapping != request.Mapping.Fingerprint => "the mapping is not the one of the last check",
                        _ => null,
                    };
                    if (reason is not null)
                    {
                        throw new LoadRefusedException($"The load of \"{source}\" cannot be closed: {reason}.");
                    }

                    if (request.DryRun)
                    {
                        return 0;
                    }

                    if (!await request.Confirm(cancellationToken).ConfigureAwait(false))
                    {
                        throw new LoadRefusedException("The close was not confirmed, and nothing was changed.");
                    }

                    // The run raised them already; a series is never lowered, so this only makes up for one that was made or moved since.
                    await LoadSeriesNumbers.RaiseAsync(services, LoadOutcome.Parse(state!.Outcome!).Series, cancellationToken).ConfigureAwait(false);
                    state.Closed = true;
                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                    return 0;
                }
            },
            cancellationToken).ConfigureAwait(false);
    }
}
