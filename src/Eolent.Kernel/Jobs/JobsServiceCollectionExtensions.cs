using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Identifiers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Eolent.Kernel.Jobs;

/// <summary>Registration of jobs, calendars and the scheduler.</summary>
public static class JobsServiceCollectionExtensions
{
    /// <summary>
    /// Registers <typeparamref name="TJob"/> as the code of the manifest job <paramref name="name"/> (scoped: one instance per attempt). A module calls it in its
    /// <c>ConfigureServices</c> for each job its manifest declares.
    /// </summary>
    public static IServiceCollection AddEolentJob<TJob>(this IServiceCollection services, string name)
        where TJob : class, IJob
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrEmpty(name);
        services.TryAddScoped<TJob>();
        services.AddSingleton(new JobRegistration(name, typeof(TJob)));
        return services;
    }

    /// <summary>Registers a working-day calendar of the application under <paramref name="name"/>, which must not start with <c>workingDays</c> (spec/jobs.md section 6).</summary>
    public static IServiceCollection AddEolentCalendar(this IServiceCollection services, string name, IWorkingDayCalendar calendar)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(calendar);
        services.AddSingleton(new CalendarRegistration(name, calendar));
        return services;
    }

    /// <summary>
    /// Adds the scheduler (spec/jobs.md, ADR 0019): the catalog of the installed modules' jobs, checked at startup, and the background service that claims and runs them. It needs the
    /// jobs module, which supplies the <see cref="IJobRunStore"/> over the application's database, and the data layer. <see cref="JobsOptions.Enabled"/> false keeps the catalog and
    /// leaves the running of jobs to the other instances.
    /// </summary>
    public static IServiceCollection AddEolentJobs(this IServiceCollection services, Action<JobsOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (services.Any(static d => d.ServiceType == typeof(JobsOptions)))
        {
            throw new InvalidOperationException("AddEolentJobs was already called for this service collection; call it once.");
        }

        var options = new JobsOptions();
        configure?.Invoke(options);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.PollInterval, TimeSpan.Zero, nameof(options.PollInterval));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxConcurrentRuns, 1, nameof(options.MaxConcurrentRuns));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxConcurrentEntries, 1, nameof(options.MaxConcurrentEntries));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.MaxHeartbeatInterval, TimeSpan.Zero, nameof(options.MaxHeartbeatInterval));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.RunRetention, TimeSpan.Zero, nameof(options.RunRetention));
        services.AddSingleton(options);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IIdGenerator, GuidV7IdGenerator>();
        services.TryAddSingleton<JobSignal>();
        services.TryAddSingleton(static sp => new JobCatalog(
            sp.GetRequiredService<Modules.IModuleCatalog>(),
            sp.GetServices<JobRegistration>(),
            sp.GetServices<CalendarRegistration>()));
        services.TryAddSingleton<IBoundTenantProvider, SingleTenantBoundTenantProvider>();
        services.TryAddSingleton<JobScheduler>();
        services.AddHostedService<JobSchedulerService>();
        return services;
    }

    private sealed class SingleTenantBoundTenantProvider(IServiceProvider services) : IBoundTenantProvider
    {
        public Guid? BoundTenantOf(string moduleName) => JobScheduler.SingleTenantOf(services);
    }
}

/// <summary>Runs the <see cref="JobScheduler"/> in the background of the host, every poll interval or sooner when a run was asked for.</summary>
public sealed partial class JobSchedulerService : BackgroundService
{
    private readonly JobScheduler _scheduler;
    private readonly JobSignal _signal;
    private readonly JobsOptions _options;
    private readonly IServiceProvider _services;
    private readonly ILogger<JobSchedulerService> _logger;

    /// <summary>Creates the service. The catalog is built here, so a job without a class or an unknown calendar stops the application at startup.</summary>
    public JobSchedulerService(JobScheduler scheduler, JobSignal signal, JobsOptions options, IServiceProvider services, ILogger<JobSchedulerService> logger)
    {
        ArgumentNullException.ThrowIfNull(scheduler);
        ArgumentNullException.ThrowIfNull(signal);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(logger);
        _scheduler = scheduler;
        _signal = signal;
        _options = options;
        _services = services;
        _logger = logger;
    }

    /// <inheritdoc />
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _scheduler.CheckHost(_services);
        return base.StartAsync(cancellationToken);
    }

    /// <inheritdoc />
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        await _scheduler.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "A round of the job scheduler failed; the next round tries again")]
    private partial void LogRoundFailed(Exception exception);

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _scheduler.TickAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                LogRoundFailed(exception);
            }

            try
            {
                await _signal.WaitAsync(_options.PollInterval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
