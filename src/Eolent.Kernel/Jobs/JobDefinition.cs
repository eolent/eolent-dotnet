using System;
using System.Text.RegularExpressions;
using System.Xml;
using Eolent.Kernel.Manifests;

namespace Eolent.Kernel.Jobs;

/// <summary>ISO 8601 durations in days, hours, minutes and seconds, the form the manifest uses (<c>PT5M</c>, <c>P1D</c>).</summary>
public static partial class IsoDuration
{
    /// <summary>Reads a duration of the manifest's form; false for anything else (years, months, weeks, fractions, a negative sign).</summary>
    public static bool TryParse(string? text, out TimeSpan duration)
    {
        duration = TimeSpan.Zero;
        if (text is null || !Form().IsMatch(text))
        {
            return false;
        }

        try
        {
            duration = XmlConvert.ToTimeSpan(text);
            return true;
        }
        catch (Exception exception) when (exception is FormatException or OverflowException)
        {
            return false;
        }
    }

    /// <summary>Reads a duration; throws <see cref="FormatException"/> when it is not of the manifest's form.</summary>
    public static TimeSpan Parse(string text) => TryParse(text, out var duration) ? duration : throw new FormatException($"\"{text}\" is not an ISO 8601 duration in days, hours, minutes and seconds.");

    [GeneratedRegex(@"^P(?!$)(\d+D)?(T(?=\d)(\d+H)?(\d+M)?(\d+S)?)?$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Form();
}

/// <summary>A job of a manifest with its values read: the schedule, the timeout and the retry policy (spec/jobs.md section 2).</summary>
public sealed class JobDefinition
{
    /// <summary>The longest wait between two attempts.</summary>
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromHours(1);

    /// <summary>Reads <paramref name="job"/> of the module <paramref name="module"/>. The manifest has passed its checks, so the values can be read.</summary>
    public JobDefinition(string module, ManifestJob job)
    {
        ArgumentException.ThrowIfNullOrEmpty(module);
        ArgumentNullException.ThrowIfNull(job);
        Module = module;
        Manifest = job;
        Schedule = job.Schedule is { } schedule ? JobSchedule.Parse(schedule.Cron, schedule.TimeZone) : null;
        Timeout = IsoDuration.Parse(job.Timeout);
        Backoff = IsoDuration.Parse(job.Retry.Backoff);
    }

    /// <summary>The module that declares the job.</summary>
    public string Module { get; }

    /// <summary>The job as the manifest declares it.</summary>
    public ManifestJob Manifest { get; }

    /// <summary>The job's name.</summary>
    public string Name => Manifest.Name;

    /// <summary>The job's tenancy.</summary>
    public JobTenancy Tenancy => Manifest.Tenancy;

    /// <summary>Whether it is a queued job, which works through entries (spec/jobs.md section 9).</summary>
    public bool IsQueue => Manifest.Queue;

    /// <summary>The schedule, or null when the job runs only when started.</summary>
    public JobSchedule? Schedule { get; }

    /// <summary>The calendar of the schedule, or null.</summary>
    public string? Calendar => Manifest.Schedule?.Calendar;

    /// <summary>How long one attempt may take.</summary>
    public TimeSpan Timeout { get; }

    /// <summary>The wait before the second attempt.</summary>
    public TimeSpan Backoff { get; }

    /// <summary>The number of attempts, the first included.</summary>
    public int MaxAttempts => Manifest.Retry.MaxAttempts;

    /// <summary>The wait before attempt <paramref name="attempt"/> (2 or more): <c>backoff × 2^(attempt − 2)</c>, at most one hour.</summary>
    public TimeSpan BackoffBefore(int attempt)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 2);
        var ticks = Backoff.Ticks * Math.Pow(2, Math.Min(attempt - 2, 40));
        return TimeSpan.FromTicks((long)Math.Min(MaxBackoff.Ticks, ticks));
    }

    /// <summary>The manifest's word for a tenancy.</summary>
    public static string TenancyName(JobTenancy tenancy) => tenancy switch
    {
        JobTenancy.Host => "host",
        JobTenancy.PerTenant => "perTenant",
        _ => "boundTenant",
    };
}
