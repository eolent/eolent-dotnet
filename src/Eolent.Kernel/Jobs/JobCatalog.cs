using System;
using System.Collections.Generic;
using System.Linq;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;

namespace Eolent.Kernel.Jobs;

/// <summary>
/// The jobs of the running application: every manifest job with its registered class, and the calendars. Built once at startup by <see cref="JobsServiceCollectionExtensions.AddEolentJobs"/>;
/// a manifest job without a class, a class without a manifest job, and a calendar no code registers stop the application with one <see cref="ManifestException"/>.
/// </summary>
public sealed class JobCatalog
{
    private readonly Dictionary<string, JobDefinition> _jobs;
    private readonly Dictionary<string, Type> _types;
    private readonly Dictionary<string, IWorkingDayCalendar> _calendars;

    /// <summary>Builds the catalog and checks it.</summary>
    public JobCatalog(IModuleCatalog modules, IEnumerable<JobRegistration> registrations, IEnumerable<CalendarRegistration> calendars)
    {
        ArgumentNullException.ThrowIfNull(modules);
        ArgumentNullException.ThrowIfNull(registrations);
        ArgumentNullException.ThrowIfNull(calendars);
        var problems = new List<string>();

        _jobs = new Dictionary<string, JobDefinition>(StringComparer.Ordinal);
        foreach (var manifest in modules.Manifests)
        {
            foreach (var job in manifest.Jobs)
            {
                if (!_jobs.TryAdd(job.Name, new JobDefinition(manifest.Name, job)))
                {
                    problems.Add($"job \"{job.Name}\" is declared by more than one module");
                }
            }
        }

        _types = new Dictionary<string, Type>(StringComparer.Ordinal);
        foreach (var registration in registrations)
        {
            if (!_jobs.ContainsKey(registration.Name))
            {
                problems.Add($"job class {registration.JobType.FullName} is registered as \"{registration.Name}\", which no installed manifest declares");
            }
            else if (_types.TryGetValue(registration.Name, out var other) && other != registration.JobType)
            {
                problems.Add($"job \"{registration.Name}\" is registered twice, as {other.FullName} and {registration.JobType.FullName}");
            }
            else
            {
                _types[registration.Name] = registration.JobType;
            }
        }

        foreach (var job in _jobs.Values.Where(j => !_types.ContainsKey(j.Name)))
        {
            problems.Add($"job \"{job.Name}\" of module \"{job.Module}\" has no class; register one with services.AddEolentJob<TJob>(\"{job.Name}\")");
        }

        _calendars = new Dictionary<string, IWorkingDayCalendar>(StringComparer.Ordinal);
        foreach (var name in WorkingDayCalendars.BuiltInNames)
        {
            _calendars[name] = WorkingDayCalendars.BuiltIn(name)!;
        }

        foreach (var registration in calendars)
        {
            if (WorkingDayCalendars.IsReserved(registration.Name))
            {
                problems.Add($"calendar \"{registration.Name}\" cannot be registered: names starting with \"workingDays\" are reserved for the built-in calendars");
            }
            else if (!_calendars.TryAdd(registration.Name, registration.Calendar))
            {
                problems.Add($"calendar \"{registration.Name}\" is registered twice");
            }
        }

        foreach (var job in _jobs.Values.Where(j => j.Calendar is not null && !_calendars.ContainsKey(j.Calendar)))
        {
            problems.Add($"job \"{job.Name}\" names calendar \"{job.Calendar}\", which no code registers; register it with services.AddEolentCalendar(\"{job.Calendar}\", calendar)");
        }

        if (problems.Count > 0)
        {
            throw new ManifestException("background jobs", problems);
        }
    }

    /// <summary>Every job, in the order of the modules.</summary>
    public IReadOnlyCollection<JobDefinition> Jobs => _jobs.Values;

    /// <summary>The job of that name, or null.</summary>
    public JobDefinition? Find(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return _jobs.GetValueOrDefault(name);
    }

    /// <summary>The class of the job of that name.</summary>
    public Type TypeOf(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return _types[name];
    }

    /// <summary>The calendar of that name (built in or registered), or null.</summary>
    public IWorkingDayCalendar? Calendar(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return _calendars.GetValueOrDefault(name);
    }
}
