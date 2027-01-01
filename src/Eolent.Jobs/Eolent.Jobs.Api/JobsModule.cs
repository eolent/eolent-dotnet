using System;
using Eolent.Jobs.Application;
using Eolent.Jobs.Infrastructure;
using Eolent.Kernel.Data;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Modules;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Eolent.Jobs.Api;

/// <summary>
/// The jobs module (spec/jobs.md, ADR 0019): it owns the runs, the paused state of the schedules and the holiday overrides, and supplies the scheduler's store. Add it with
/// <c>builder.AddModule(new JobsModule())</c> together with <c>AddEolentJobs()</c> (the scheduler), <c>AddEolentData</c>, <c>AddEolentAudit()</c> and <c>AddEolentOutbox()</c>; the application's context
/// is given the module's model (<c>IModuleModel</c>), which this registers, and its migrations create the tables. Map the operations with <c>endpoints.MapEolentJobs()</c> and call
/// <c>AddEolentListQueries()</c> for the cursors of the run lists.
/// </summary>
public sealed class JobsModule : EolentModule
{
    /// <inheritdoc />
    public override void ConfigureServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IModuleModel, JobsModel>());
        services.TryAddScoped<IJobRunStore, EfJobRunStore>();
        services.TryAddScoped<IJobRunReader, JobRunQueries>();
        services.TryAddScoped<IJobRunWriter, EfJobRunWriter>();
        services.TryAddScoped<IJobRunPruner, EfJobRunPruner>();
        services.TryAddScoped<IHolidayStore, EfHolidayStore>();
        services.TryAddScoped<IHolidayOverrides, EfHolidayOverrides>();
        services.TryAddScoped<JobService>();
        services.TryAddScoped<IJobStarter>(static provider => provider.GetRequiredService<JobService>());
        services.TryAddScoped<IJobEntries, JobEntries>();
        services.TryAddScoped<HolidayService>();
        services.TryAddScoped<ISoftDeleteRetention, SettingsSoftDeleteRetention>();
        services.TryAddScoped<ISoftDeletePurger, EfSoftDeletePurger>();
        services.AddEolentJob<PruneJob>(PruneJob.Name);
        services.AddEolentJob<SoftDeletePurgeJob>(SoftDeletePurgeJob.Name);
    }
}
