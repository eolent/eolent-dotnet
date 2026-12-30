using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Events;

namespace Eolent.Kernel.Jobs;

/// <summary>
/// The code of a job (spec/jobs.md section 1). A module registers it with <see cref="JobsServiceCollectionExtensions.AddEolentJob{TJob}"/> under the name its manifest declares; the
/// scheduler resolves it from a new scope for every attempt, with the tenant context of the run (none for a <c>host</c> job) and the <c>system</c> actor already set.
/// </summary>
/// <remarks>
/// A job must be safe to run again for the same occurrence (upsert on a natural key, pass an outside service's idempotency key), because an interrupted attempt is run again. A
/// <c>perTenant</c> or <c>boundTenant</c> job uses the tenant context it is given and never loops over tenants itself (ADR 0019, R2). Observe the cancellation token: it is
/// cancelled when the attempt's timeout passes, when another instance took the attempt over, and when the application stops.
/// </remarks>
public interface IJob
{
    /// <summary>Runs one attempt.</summary>
    Task RunAsync(JobContext context, CancellationToken cancellationToken);
}

/// <summary>How a run was started (spec/jobs.md section 4).</summary>
public enum JobTrigger
{
    /// <summary>By the schedule.</summary>
    Schedule,

    /// <summary>By a person, through the jobs module's operations.</summary>
    Manual,

    /// <summary>By the module's own code.</summary>
    Code,

    /// <summary>An entry of a queued job, added with a change (spec/jobs.md section 9).</summary>
    Queue,
}

/// <summary>The status of a run (spec/jobs.md section 4).</summary>
public enum JobRunStatus
{
    /// <summary>Waiting for its first attempt.</summary>
    Queued,

    /// <summary>An attempt is running.</summary>
    Running,

    /// <summary>An attempt failed and the next one waits for its time.</summary>
    RetryWaiting,

    /// <summary>The last attempt succeeded.</summary>
    Succeeded,

    /// <summary>The last allowed attempt failed.</summary>
    Failed,

    /// <summary>A scheduled occurrence that fell while another run of the job was in progress.</summary>
    Skipped,
}

/// <summary>What a job knows about the attempt it runs.</summary>
/// <param name="Job">The job's name.</param>
/// <param name="RunId">The run.</param>
/// <param name="TenantId">The tenant of the run; null for a <c>host</c> job.</param>
/// <param name="ScheduledAt">The occurrence, or the time a person or code asked for the run.</param>
/// <param name="Trigger">How the run was started.</param>
/// <param name="Attempt">The number of this attempt, starting at 1.</param>
/// <param name="MaxAttempts">The number of attempts the job allows.</param>
public sealed record JobContext(string Job, Guid RunId, Guid? TenantId, DateTimeOffset ScheduledAt, JobTrigger Trigger, int Attempt, int MaxAttempts)
{
    /// <summary>For an entry of a queued job, what to work on (spec/jobs.md section 9); null otherwise.</summary>
    public string? Key { get; init; }

    /// <summary>Whether a failure of this attempt is the run's last.</summary>
    public bool IsLastAttempt => Attempt >= MaxAttempts;
}

/// <summary>The tenant key of a run: the tenant's id, or the nil UUID for a <c>host</c> job, so the unique key of a run never holds NULL (spec/jobs.md section 4).</summary>
public static class JobTenantKey
{
    /// <summary>The key of host runs: the nil UUID, which is never a tenant's id.</summary>
    public static readonly Guid Host = Guid.Empty;

    /// <summary>The key of a run for <paramref name="tenantId"/> (null for a host run).</summary>
    public static Guid Of(Guid? tenantId) => tenantId ?? Host;

    /// <summary>The tenant of a key; null for the host key.</summary>
    public static Guid? TenantOf(Guid key) => key == Host ? null : key;
}

/// <summary>Who started a run by hand (spec/jobs.md section 4, as in spec/audit.md section 3).</summary>
/// <param name="Type">The actor type.</param>
/// <param name="Id">The actor's id.</param>
public sealed record JobStartedBy(ActorType Type, Guid? Id);

/// <summary>A job class registered under a manifest job name.</summary>
/// <param name="Name">The manifest name.</param>
/// <param name="JobType">The class, which implements <see cref="IJob"/>.</param>
public sealed record JobRegistration(string Name, Type JobType);

/// <summary>A working-day calendar an application registers under a name of its own (spec/jobs.md section 6).</summary>
/// <param name="Name">The name, <c>&lt;name&gt;</c> or <c>&lt;name&gt;:&lt;qualifier&gt;</c>, not starting with <c>workingDays</c>.</param>
/// <param name="Calendar">The calendar.</param>
public sealed record CalendarRegistration(string Name, IWorkingDayCalendar Calendar);

/// <summary>The active tenants, for <c>perTenant</c> jobs: one run per active tenant. The tenants module implements it; suspended tenants are not listed (spec/jobs.md section 4).</summary>
public interface IActiveTenantList
{
    /// <summary>The ids of the tenants whose status is active.</summary>
    Task<IReadOnlyList<Guid>> ListActiveAsync(CancellationToken cancellationToken);
}

/// <summary>The bound tenant of a module, for its <c>boundTenant</c> jobs (ADR 0017). The default gives the built-in tenant of a single deployment; a multi deployment with bound modules registers its own until the per-module setting of ADR 0017 is built.</summary>
public interface IBoundTenantProvider
{
    /// <summary>The bound tenant of <paramref name="moduleName"/>, or null when none is configured.</summary>
    Guid? BoundTenantOf(string moduleName);
}

/// <summary>The holiday overrides of a tenant (spec/jobs.md section 6). The jobs module implements it over its <c>Holiday</c> entity.</summary>
public interface IHolidayOverrides
{
    /// <summary>
    /// The overrides of <paramref name="calendar"/> in <paramref name="tenantId"/> between <paramref name="first"/> and <paramref name="last"/> (both included): for each date with an
    /// override, whether it is a working day (<c>remove</c> makes a holiday a working day, <c>add</c> makes a day a holiday).
    /// </summary>
    Task<IReadOnlyDictionary<DateOnly, bool>> GetAsync(Guid tenantId, string calendar, DateOnly first, DateOnly last, CancellationToken cancellationToken);
}

/// <summary>Settings of the scheduler.</summary>
public sealed class JobsOptions
{
    /// <summary>Whether this instance runs the scheduler. False keeps the jobs module's operations (and runs started by hand are run by the instances that have it on). Default true.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How often the scheduler looks for due occurrences, due attempts and stopped attempts. Default 15 seconds.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>The most attempts this instance runs at the same time, entries of queued jobs aside. Default 4.</summary>
    public int MaxConcurrentRuns { get; set; } = 4;

    /// <summary>
    /// The most entries of queued jobs this instance works on at the same time. It is a share of its own, so waiting entries never keep scheduled and manual runs from starting
    /// (spec/jobs.md section 9). Default 4.
    /// </summary>
    public int MaxConcurrentEntries { get; set; } = 4;

    /// <summary>The longest wait between two heartbeats of an attempt; it is shorter for a job whose timeout is short (a third of the timeout). Default 30 seconds.</summary>
    public TimeSpan MaxHeartbeatInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How late a scheduled occurrence may be claimed and still count as on time rather than missed: an occurrence older than this when an instance first sees it is a missed run
    /// (<c>missedRuns</c> decides). Default one minute, and never less than two poll intervals.
    /// </summary>
    public TimeSpan OnTime { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>How long runs that ended are kept before <c>Jobs.Runs.Prune</c> removes them. Default 30 days.</summary>
    public TimeSpan RunRetention { get; set; } = TimeSpan.FromDays(30);

    /// <summary>The name of this instance in the runs it owns, for the logs. Default the machine name and the process id.</summary>
    public string InstanceName { get; set; } = Environment.MachineName + ":" + Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>Starts a run of a job from a module's own code (spec/jobs.md section 1, trigger <c>code</c>), for example from an event handler. The jobs module implements it.</summary>
public interface IJobStarter
{
    /// <summary>
    /// Queues a run of <paramref name="job"/> in the current tenant (none for a <c>host</c> job) and saves it with the unit of work; the scheduler runs it. A run in progress is
    /// <c>409 Jobs.Runs.AlreadyRunning</c>.
    /// </summary>
    /// <returns>The run's id.</returns>
    Task<Guid> StartAsync(string job, CancellationToken cancellationToken);
}

/// <summary>
/// Adds entries to queued jobs (spec/jobs.md section 9). The jobs module implements it. An entry is saved by the unit of work of the change that causes it: either both are committed or
/// neither is.
/// </summary>
public interface IJobEntries
{
    /// <summary>The longest key of an entry.</summary>
    public const int MaxKeyLength = 200;

    /// <summary>
    /// Adds an entry of the queued job <paramref name="job"/> in the current tenant; the caller's unit of work saves it. The key says what to work on, normally the id of a record; it must
    /// not hold personal data or a secret.
    /// </summary>
    /// <exception cref="ArgumentException">No installed module declares the job as a queued job, or the key is empty or longer than <see cref="MaxKeyLength"/>.</exception>
    /// <exception cref="Tenants.TenantRequiredException">There is no current tenant.</exception>
    void Add(string job, string key);
}
