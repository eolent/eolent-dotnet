using System;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Kernel.Persistence;

/// <summary>
/// Repeats a piece of a use case that lost a race against a concurrency token, for code in the Application layer, which cannot use <c>ConflictRetry</c> of <c>Eolent.Kernel.Data</c> itself. The data
/// layer registers it (<c>AddEolentData</c>); the attempts and waits are <c>ConflictRetryOptions</c> (<c>services.Configure&lt;ConflictRetryOptions&gt;(...)</c>).
/// </summary>
/// <remarks>
/// <para>
/// The work runs in a <b>new DI scope per attempt</b>, because a unit of work whose commit failed cannot be used again: resolve the unit of work and the stores from the
/// <see cref="IServiceProvider"/> the work is given, not from the scope of the caller. Only <c>ConcurrencyConflictException</c> is repeated; when the attempts are used up the call throws
/// <c>EolentUnavailableException</c> (<c>503</c>) with the last conflict as its cause. The work must be repeatable: it loads, changes and commits from the start in every attempt.
/// </para>
/// <para>
/// A use case that calls an outside service between two commits runs each commit as its own call: the first records that the call is in flight and commits, the call is made with no
/// transaction open (never inside the work, which may run again), and the second loads the row again, records the result and commits. Each commit is repeated on its own when another
/// writer changed the row in between, without repeating the outside call.
/// </para>
/// </remarks>
public interface IConflictRetry
{
    /// <summary>Runs <paramref name="work"/> in a new scope, and again in another new scope after every lost race, up to the configured number of attempts.</summary>
    /// <typeparam name="T">What the work returns.</typeparam>
    /// <param name="work">Load, change, commit, with the services of the scope it is given. It must be repeatable.</param>
    /// <param name="cancellationToken">Cancels the waits and is passed to the work.</param>
    /// <returns>What the work of the attempt that committed returned.</returns>
    Task<T> RunAsync<T>(Func<IServiceProvider, CancellationToken, Task<T>> work, CancellationToken cancellationToken = default);

    /// <summary>The same for work that returns nothing.</summary>
    /// <param name="work">Load, change, commit, with the services of the scope it is given. It must be repeatable.</param>
    /// <param name="cancellationToken">Cancels the waits and is passed to the work.</param>
    Task RunAsync(Func<IServiceProvider, CancellationToken, Task> work, CancellationToken cancellationToken = default);
}
