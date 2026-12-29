using System;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Eolent.Kernel.Data;

/// <summary>How <see cref="ConflictRetry"/> repeats a use case that lost a race.</summary>
public sealed class ConflictRetryOptions
{
    /// <summary>
    /// The most attempts, the first included. Every failed attempt means another writer of the row committed in between and each writer commits once, so a row with at most N overlapping writers needs at most
    /// N attempts for each of them to succeed. The default (8) is how much overlap on one row is expected to be absorbed; more is contention the caller should see as <c>503</c>. Default 8.
    /// </summary>
    public int MaxAttempts { get; set; } = 8;

    /// <summary>The wait after the first lost attempt; it doubles with every further one, up to <see cref="MaxDelay"/>, and is jittered (a random part of the wait, from half to all of it). Default 20 ms.</summary>
    public TimeSpan InitialDelay { get; set; } = TimeSpan.FromMilliseconds(20);

    /// <summary>The longest wait between two attempts, before jitter. Default 500 ms.</summary>
    public TimeSpan MaxDelay { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>The clock the waits use; null is <see cref="TimeProvider.System"/>. A test passes a fake one.</summary>
    public TimeProvider? TimeProvider { get; set; }
}

/// <summary>
/// Repeats a use case that has no precondition of its own when it loses a race against a concurrency token. An entity that implements <c>IVersioned</c> makes every save conditional, and
/// <c>EfUnitOfWork</c> reports a lost race as <see cref="ConcurrencyConflictException"/> (<c>412 Eolent.PreconditionFailed</c>). For an operation whose contract has a precondition (<c>If-Match</c>) that
/// 412 is the contract and nothing here applies. For an operation without one (a plain update that is meant to be last-write-wins) the same loss is not the client's fault, and the use case
/// is run again from a fresh read: <see cref="RunAsync{T}"/> runs it in a <b>new DI scope per attempt</b>, because a unit of work whose commit failed cannot be used again.
/// </summary>
/// <remarks>
/// <para>
/// The work must be repeatable. It runs from the start in every attempt: it loads what it needs, changes it and commits. Only <see cref="ConcurrencyConflictException"/> is retried; every other exception, and the plain
/// <c>PreconditionFailed</c> of <c>CheckIfMatch</c>, ends the call at once. A concurrent delete is a conflict too; the next attempt finds no row and the work answers <c>404</c> in its own words. So is the loss of a row without a version: every tenant-scoped row carries the tenant as a concurrency token, so changing a row (a join row, say) that a concurrent change deleted is the same typed conflict, not a 500. And so is a serializable transaction (<c>ExecuteSerializableAsync</c>) that the database rejected with a serialization failure after the provider's own retries.
/// </para>
/// <para>
/// What a repeat repeats: domain event handlers run before the save, so a lost race runs every handler of the failed attempt again; their in-process side effects (a call, a message, a counter) are not rolled back.
/// Keep handlers free of side effects that cannot be repeated, or make them idempotent. The rows and the outbox messages of a failed attempt are rolled back with its transaction.
/// </para>
/// <para>
/// Code of the Application layer, which may not use this package, uses the same through <see cref="IConflictRetry"/>, which <c>AddEolentData</c> registers with the options of
/// <c>services.Configure&lt;ConflictRetryOptions&gt;(...)</c>.
/// </para>
/// <para>
/// The ambient tenant, caller and event context are <c>AsyncLocal</c> values and flow into the new scope. When the attempts are used up the call throws <see cref="EolentUnavailableException"/> (<c>503
/// Eolent.Unavailable</c> with <c>Retry-After</c>, the last conflict as its cause): the operation has no precondition, so a 412 is not an answer its contract can express, and the contention is transient.
/// </para>
/// </remarks>
public static class ConflictRetry
{
    /// <summary>Runs <paramref name="work"/> in a new scope, and again in another new scope after every <see cref="ConcurrencyConflictException"/>, up to <see cref="ConflictRetryOptions.MaxAttempts"/> times.</summary>
    /// <typeparam name="T">What the work returns.</typeparam>
    /// <param name="scopes">Creates the scope of an attempt; the work resolves the unit of work, the context and the services it needs from the scope it is given.</param>
    /// <param name="work">The whole use case: load, change, commit. It must be repeatable.</param>
    /// <param name="options">The attempts and waits; null uses the defaults.</param>
    /// <param name="cancellationToken">Cancels the waits and is passed to the work.</param>
    /// <returns>What the work of the attempt that committed returned.</returns>
    /// <exception cref="EolentUnavailableException">Every attempt lost a race.</exception>
    public static async Task<T> RunAsync<T>(IServiceScopeFactory scopes, Func<IServiceProvider, CancellationToken, Task<T>> work, ConflictRetryOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(work);
        if (BatchScope.IsOpen)
        {
            // Its scopes have connections of their own: what they commit would stay when the batch is rolled back.
            throw new InvalidOperationException("ConflictRetry cannot run inside a batch of the unit of work: it commits in scopes of its own.");
        }

        options ??= new ConflictRetryOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxAttempts, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.InitialDelay, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxDelay, options.InitialDelay);
        var time = options.TimeProvider ?? TimeProvider.System;

        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ConcurrencyConflictException conflict;
            var scope = scopes.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                try
                {
                    return await work(scope.ServiceProvider, cancellationToken).ConfigureAwait(false);
                }
                catch (ConcurrencyConflictException lost)
                {
                    conflict = lost;
                }
            }

            if (attempt >= options.MaxAttempts)
            {
                throw new EolentUnavailableException($"The update lost a race against another writer in all {options.MaxAttempts} attempts.", conflict);
            }

            var delay = DelayAfter(attempt, options);
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, time, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The same for a use case that returns nothing.</summary>
    /// <param name="scopes">Creates the scope of an attempt.</param>
    /// <param name="work">The whole use case: load, change, commit. It must be repeatable.</param>
    /// <param name="options">The attempts and waits; null uses the defaults.</param>
    /// <param name="cancellationToken">Cancels the waits and is passed to the work.</param>
    /// <exception cref="EolentUnavailableException">Every attempt lost a race.</exception>
    public static Task RunAsync(IServiceScopeFactory scopes, Func<IServiceProvider, CancellationToken, Task> work, ConflictRetryOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        return RunAsync<bool>(scopes, async (services, token) =>
        {
            await work(services, token).ConfigureAwait(false);
            return true;
        }, options, cancellationToken);
    }

    // Exponential, capped, and jittered between half and all of the step, so writers that lost together do not collide again together.
    private static TimeSpan DelayAfter(int attempt, ConflictRetryOptions options)
    {
        var step = options.InitialDelay.TotalMilliseconds * Math.Pow(2, Math.Min(attempt - 1, 20));
        var capped = Math.Min(step, options.MaxDelay.TotalMilliseconds);
        var jitter = 0.5 + (RandomNumberGenerator.GetInt32(0, 1001) / 2000.0);
        return TimeSpan.FromMilliseconds(capped * jitter);
    }
}

/// <summary><see cref="IConflictRetry"/> over <see cref="ConflictRetry"/>, with the options the application configured.</summary>
internal sealed class ConflictRetryService(IServiceScopeFactory scopes, IOptions<ConflictRetryOptions> options) : IConflictRetry
{
    public Task<T> RunAsync<T>(Func<IServiceProvider, CancellationToken, Task<T>> work, CancellationToken cancellationToken = default)
        => ConflictRetry.RunAsync(scopes, work, options.Value, cancellationToken);

    public Task RunAsync(Func<IServiceProvider, CancellationToken, Task> work, CancellationToken cancellationToken = default)
        => ConflictRetry.RunAsync(scopes, work, options.Value, cancellationToken);
}
