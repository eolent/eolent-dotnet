using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Eolent.Jobs.Application;
using Eolent.Jobs.Domain;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Manifests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Eolent.Jobs.Api;

/// <summary>Who started a run by hand.</summary>
/// <param name="Type">The actor type: <c>user</c> or <c>agent</c>.</param>
/// <param name="Id">The actor's id.</param>
public sealed record JobStartedByResponse(string Type, Guid? Id);

/// <summary>A run as the API shows it (spec/jobs.md section 4).</summary>
public sealed record JobRunResponse(
    Guid Id,
    string Job,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? TenantId,
    DateTimeOffset ScheduledAt,
    string Trigger,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JobStartedByResponse? StartedBy,
    string Status,
    int Attempt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? StartedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? FinishedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? NextAttemptAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Error,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Traceparent,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Key = null);

/// <summary>How many failed entries a call put back in their queue.</summary>
public sealed record JobRetryFailedResponse(int Count);

/// <summary>A list of runs (spec/api-conventions.md section 5).</summary>
public sealed record JobRunListResponse(IReadOnlyList<JobRunResponse> Items, string? NextCursor, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TotalCount = null);

/// <summary>The schedule of a job.</summary>
public sealed record JobScheduleResponse(string Cron, string TimeZone, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Calendar);

/// <summary>A job as the API shows it: its declaration, its next occurrence and whether its schedule is paused here.</summary>
public sealed record JobResponse(
    string Name,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DisplayName,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Description,
    string Tenancy,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JobScheduleResponse? Schedule,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? NextOccurrenceAt,
    bool Paused,
    bool CanBeStarted,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Queue = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool CanRetry = false);

/// <summary>The jobs (all of them on one page).</summary>
public sealed record JobListResponse(IReadOnlyList<JobResponse> Items, string? NextCursor);

/// <summary>A holiday override (spec/jobs.md section 6).</summary>
public sealed record HolidayResponse(Guid Id, string Date, string Calendar, string Kind, DateTimeOffset CreatedAt);

/// <summary>The holiday overrides of the tenant (all of them on one page).</summary>
public sealed record HolidayListResponse(IReadOnlyList<HolidayResponse> Items, string? NextCursor);

/// <summary>
/// The operations of the jobs module (spec/jobs.md section 5), declared once with <c>EolentOperation</c>: the OpenAPI description and the manifest <c>operations</c> are generated from them
/// (run the module's tests with <c>EOLENT_UPDATE_MANIFESTS=1</c> to rewrite <c>module.json</c>). The tenant operations show <c>perTenant</c> and <c>boundTenant</c> jobs and their runs in the
/// current tenant; the host operations (<c>/api/v1/host-jobs</c>, <c>/api/v1/host-job-runs</c>, tenancy <c>none</c>, host permissions) show <c>host</c> jobs only.
/// </summary>
public static class JobsEndpoints
{
    /// <summary>The module's manifest name.</summary>
    public const string Module = "jobs";

    private static readonly ListQuerySpec RunSpec = new()
    {
        Filterable =
        [
            new("job"),
            new("status"),
            new("scheduledAt", ListFilterType.Timestamp, Range: true),
        ],
        Sortable = ["scheduledAt"],
        DefaultSort = new ListSort("scheduledAt", Descending: true),
    };

    /// <summary>Maps the operations of the module. Call <c>AddEolentListQueries()</c> for the cursors of the run lists.</summary>
    public static IEndpointRouteBuilder MapEolentJobs(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        MapJobs(endpoints, host: false);
        MapJobs(endpoints, host: true);

        endpoints.MapGet("/api/v1/holidays", (Func<HttpContext, HolidayService, Task<IResult>>)ListHolidaysAsync)
            .RequirePermission("Jobs.Runs.Read")
            .EolentOperation(Module, "jobsHolidaysList", Tenancy.TenantScoped, "Holiday", "The holiday overrides of the current tenant.")
            .Produces<HolidayListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/holidays", (Func<HttpContext, HolidayService, Task<IResult>>)CreateHolidayAsync)
            .RequirePermission("Jobs.Calendars.Manage")
            .EolentOperation(Module, "jobsHolidaysCreate", Tenancy.TenantScoped, "Holiday", "Add a holiday override: a day that is not a working day (add) or is one (remove) in a calendar.")
            .Accepts<CreateHoliday>("application/json")
            .Produces<HolidayResponse>(StatusCodes.Status201Created);
        endpoints.MapDelete("/api/v1/holidays/{holidayId}", (Func<string, HttpContext, HolidayService, Task<IResult>>)DeleteHolidayAsync)
            .RequirePermission("Jobs.Calendars.Manage")
            .EolentOperation(Module, "jobsHolidaysDelete", Tenancy.TenantScoped, "Holiday", "Remove a holiday override.")
            .Produces(StatusCodes.Status204NoContent);
        return endpoints;
    }

    private static void MapJobs(IEndpointRouteBuilder endpoints, bool host)
    {
        var jobs = host ? "/api/v1/host-jobs" : "/api/v1/jobs";
        var runs = host ? "/api/v1/host-job-runs" : "/api/v1/job-runs";
        var prefix = host ? "jobsHost" : "jobs";
        var tenancy = host ? Tenancy.None : Tenancy.TenantScoped;
        var read = host ? "Jobs.HostRuns.Read" : "Jobs.Runs.Read";
        var manage = host ? "Jobs.HostSchedules.Manage" : "Jobs.Schedules.Manage";
        var runEntity = host ? "HostJobRun" : "JobRun";
        var jobEntity = host ? "HostJobSchedule" : "JobSchedule";

        var whose = host ? "the host" : "the current tenant";

        endpoints.MapGet(jobs, (HttpContext context, JobService service) => ListJobsAsync(context, service, host))
            .RequirePermission(read)
            .EolentOperation(Module, prefix + "JobsList", tenancy, null, $"The jobs of {whose}, with their next occurrence and whether their schedule is paused.")
            .Produces<JobListResponse>(StatusCodes.Status200OK);

        var run = endpoints.MapPost(jobs + "/{jobName}/actions/run", (string jobName, HttpContext context, JobService service) => RunAsync(jobName, context, service, host))
            .RequirePermission(read)
            .EolentOperation(Module, prefix + "JobsRun", tenancy, jobEntity, $"Start a run of a job of {whose} now; needs the job's own run permission and an Idempotency-Key. 409 Jobs.Runs.AlreadyRunning when a run of the job is in progress, Jobs.Runs.QueuedJob for a queued job.");
        if (!host)
        {
            // The platform's idempotency store is tenant-scoped; a host run keeps its key with the run instead (JobService.StartManualAsync).
            run.Idempotent();
        }

        run.ProducesProblem(StatusCodes.Status409Conflict).Produces<JobRunResponse>(StatusCodes.Status202Accepted);

        endpoints.MapPost(jobs + "/{jobName}/actions/pause", (string jobName, HttpContext context, JobService service) => PauseAsync(jobName, context, service, host, paused: true))
            .RequirePermission(manage)
            .EolentOperation(Module, prefix + "JobsPause", tenancy, jobEntity, $"Pause the schedule of a job of {whose}; a run in progress continues.")
            .Produces<JobResponse>(StatusCodes.Status200OK);
        endpoints.MapPost(jobs + "/{jobName}/actions/resume", (string jobName, HttpContext context, JobService service) => PauseAsync(jobName, context, service, host, paused: false))
            .RequirePermission(manage)
            .EolentOperation(Module, prefix + "JobsResume", tenancy, jobEntity, $"Resume the schedule of a job of {whose}; occurrences that fell while it was paused do not run.")
            .Produces<JobResponse>(StatusCodes.Status200OK);

        endpoints.MapGet(runs, (HttpContext context, JobService service, ListCursorCodec codec) => ListRunsAsync(context, service, codec, host))
            .RequirePermission(read)
            .EolentOperation(Module, prefix + "JobRunsList", tenancy, runEntity, $"The runs of the jobs of {whose}, newest first.")
            .EolentList(RunSpec)
            .Produces<JobRunListResponse>(StatusCodes.Status200OK);
        endpoints.MapGet(runs + (host ? "/{hostJobRunId}" : "/{jobRunId}"), (HttpContext context, JobService service) => GetRunAsync(context, service, host))
            .RequirePermission(read)
            .EolentOperation(Module, prefix + "JobRunsGet", tenancy, runEntity, $"One run of a job of {whose}.")
            .Produces<JobRunResponse>(StatusCodes.Status200OK);

        // Queued jobs are always of a tenant (spec/jobs.md section 9), so the host has nothing to run again.
        if (host)
        {
            return;
        }

        endpoints.MapPost(jobs + "/{jobName}/actions/retry-failed", (string jobName, HttpContext context, JobService service) => RetryFailedAsync(jobName, context, service))
            .RequirePermission(read)
            .EolentOperation(Module, prefix + "JobsRetryFailed", tenancy, jobEntity, "Run every failed entry of a queued job again; needs the job's own run permission. 404 for a job that is not queued.")
            .Produces<JobRetryFailedResponse>(StatusCodes.Status202Accepted);
        endpoints.MapPost(runs + "/{jobRunId}/actions/retry", (string jobRunId, HttpContext context, JobService service) => RetryAsync(jobRunId, context, service))
            .RequirePermission(read)
            .EolentOperation(Module, prefix + "JobRunsRetry", tenancy, runEntity, "Run a failed entry of a queued job again; needs the job's own run permission. 409 Jobs.Runs.NotFailed for anything else.")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .Produces<JobRunResponse>(StatusCodes.Status202Accepted);
    }

    private static async Task<IResult> RetryFailedAsync(string jobName, HttpContext context, JobService service)
    {
        var count = await service.RetryFailedAsync(jobName, context.RequestAborted).ConfigureAwait(false);
        return Results.Json(new JobRetryFailedResponse(count), statusCode: StatusCodes.Status202Accepted);
    }

    private static async Task<IResult> RetryAsync(string jobRunId, HttpContext context, JobService service)
    {
        var id = Guid.TryParse(jobRunId, out var parsed) ? parsed : throw EolentException.NotFound();
        var run = await service.RetryAsync(id, context.RequestAborted).ConfigureAwait(false);
        return Results.Json(Show(run), statusCode: StatusCodes.Status202Accepted);
    }

    private static async Task<IResult> ListJobsAsync(HttpContext context, JobService service, bool host)
    {
        var jobs = await service.ListAsync(host, context.RequestAborted).ConfigureAwait(false);
        return Results.Json(new JobListResponse([.. jobs.Select(Show)], null));
    }

    private static async Task<IResult> RunAsync(string jobName, HttpContext context, JobService service, bool host)
    {
        var key = context.Request.Headers["Idempotency-Key"];
        if (key.Count != 1 || string.IsNullOrEmpty(key[0]))
        {
            // Starting a run requires the key (spec/jobs.md section 5); a key that is present but not valid is refused by the platform's filter before this point.
            throw new EolentValidationException([new ValidationItem("Eolent.Validation.Required", null, "Idempotency-Key")]);
        }

        var run = await service.StartManualAsync(jobName, host, key[0]!, context.RequestAborted).ConfigureAwait(false);
        return Results.Json(Show(run), statusCode: StatusCodes.Status202Accepted);
    }

    private static async Task<IResult> PauseAsync(string jobName, HttpContext context, JobService service, bool host, bool paused)
    {
        var job = await service.SetPausedAsync(jobName, host, paused, context.RequestAborted).ConfigureAwait(false);
        return Results.Json(Show(job));
    }

    private static async Task<IResult> GetRunAsync(HttpContext context, JobService service, bool host)
    {
        var text = context.Request.RouteValues[host ? "hostJobRunId" : "jobRunId"] as string;

        // An id that is not a UUID names nothing, like an id of another tenant: the same 404.
        var id = Guid.TryParse(text, out var parsed) ? parsed : throw EolentException.NotFound();
        var run = await service.GetRunAsync(id, host, context.RequestAborted).ConfigureAwait(false);
        context.Response.Headers.CacheControl = "private, no-store";
        return Results.Json(Show(run));
    }

    private static async Task<IResult> ListRunsAsync(HttpContext context, JobService service, ListCursorCodec codec, bool host)
    {
        var request = ListQueryParser.Parse(context.Request, RunSpec);
        var purpose = host ? "jobs-host-job-runs" : "jobs-job-runs";
        var ascending = !request.Sort[0].Descending;
        JobRunPosition? after = null;
        if (request.Cursor is not null)
        {
            var position = codec.Decode(purpose, request, request.Cursor);
            after = position.Count == 2
                && DateTimeOffset.TryParse(position[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at)
                && Guid.TryParse(position[1], out var id)
                    ? new JobRunPosition(at, id)
                    : throw new EolentValidationException([ValidationItem.InvalidParameter("cursor")]);
        }

        var page = await service.ListRunsAsync(host, Filter(request), request.Limit, ascending, after, request.IncludeTotal, context.RequestAborted).ConfigureAwait(false);
        var next = page.HasMore && page.Items.Count > 0
            ? codec.Encode(purpose, request, [page.Items[^1].ScheduledAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture), page.Items[^1].Id.ToString()])
            : null;
        context.Response.Headers.CacheControl = "private, no-store";
        return Results.Json(new JobRunListResponse([.. page.Items.Select(Show)], next, page.Total));
    }

    private static JobRunFilter Filter(ListRequest request)
    {
        DateTimeOffset? Bound(string op) => request.Ranges.FirstOrDefault(r => r.Property == "scheduledAt" && r.Operator == op)?.Value is DateTimeOffset at ? at : null;
        IReadOnlyList<string> Values(string property) => request.Equal.TryGetValue(property, out var values) ? [.. values.Cast<string>()] : [];
        var statuses = new List<JobRunStatus>();
        foreach (var status in Values("status"))
        {
            statuses.Add(ParseStatus(status) ?? throw new EolentValidationException([ValidationItem.InvalidParameter("filter[status]")]));
        }

        return new JobRunFilter
        {
            Jobs = Values("job"),
            Statuses = statuses,
            ScheduledAtGte = Bound("gte"),
            ScheduledAtGt = Bound("gt"),
            ScheduledAtLte = Bound("lte"),
            ScheduledAtLt = Bound("lt"),
        };
    }

    private static async Task<IResult> ListHolidaysAsync(HttpContext context, HolidayService service)
    {
        var holidays = await service.ListAsync(context.RequestAborted).ConfigureAwait(false);
        return Results.Json(new HolidayListResponse([.. holidays.Select(Show)], null));
    }

    private static async Task<IResult> CreateHolidayAsync(HttpContext context, HolidayService service)
    {
        CreateHoliday? request;
        try
        {
            request = await context.Request.ReadFromJsonAsync<CreateHoliday>(context.RequestAborted).ConfigureAwait(false);
        }
        catch (System.Text.Json.JsonException)
        {
            // An empty or broken body is the client's mistake: 400 Malformed, not a 500.
            request = null;
        }

        if (request is null)
        {
            throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        }

        var holiday = await service.CreateAsync(request, context.RequestAborted).ConfigureAwait(false);
        return Results.Created($"/api/v1/holidays/{holiday.Id}", Show(holiday));
    }

    private static async Task<IResult> DeleteHolidayAsync(string holidayId, HttpContext context, HolidayService service)
    {
        await service.DeleteAsync(Guid.TryParse(holidayId, out var id) ? id : throw EolentException.NotFound(), context.RequestAborted).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static JobRunResponse Show(JobRun run) => new(
        run.Id,
        run.Job,
        run.TenantId,
        run.ScheduledAt,
        Name(run.Trigger),
        run.StartedBy is { } by ? new JobStartedByResponse(by.Type.ToString().ToLowerInvariant(), by.Id) : null,
        Name(run.Status),
        Math.Max(1, run.Attempt),
        run.StartedAt,
        run.FinishedAt,
        run.NextAttemptAt,
        run.Error,
        run.Traceparent,
        run.Key);

    private static JobResponse Show(JobView view) => new(
        view.Job.Name,
        view.Job.Manifest.DisplayName,
        view.Job.Manifest.Description,
        JobDefinition.TenancyName(view.Job.Tenancy),
        view.Job.Manifest.Schedule is { } schedule ? new JobScheduleResponse(schedule.Cron, schedule.TimeZone, schedule.Calendar) : null,
        view.NextOccurrenceAt,
        view.Paused,
        view.Job.Manifest.RunPermission is not null && !view.Job.IsQueue,
        view.Job.IsQueue,
        view.CanRetry);

    private static HolidayResponse Show(Holiday holiday) => new(
        holiday.Id,
        holiday.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        holiday.Calendar,
        holiday.Kind == HolidayKind.Add ? "add" : "remove",
        holiday.CreatedAt);

    private static string Name(JobTrigger trigger) => trigger switch
    {
        JobTrigger.Schedule => "schedule",
        JobTrigger.Manual => "manual",
        JobTrigger.Queue => "queue",
        _ => "code",
    };

    private static string Name(JobRunStatus status) => status switch
    {
        JobRunStatus.Queued => "queued",
        JobRunStatus.Running => "running",
        JobRunStatus.RetryWaiting => "retryWaiting",
        JobRunStatus.Succeeded => "succeeded",
        JobRunStatus.Failed => "failed",
        _ => "skipped",
    };

    private static JobRunStatus? ParseStatus(string text) => text switch
    {
        "queued" => JobRunStatus.Queued,
        "running" => JobRunStatus.Running,
        "retryWaiting" => JobRunStatus.RetryWaiting,
        "succeeded" => JobRunStatus.Succeeded,
        "failed" => JobRunStatus.Failed,
        "skipped" => JobRunStatus.Skipped,
        _ => null,
    };
}
