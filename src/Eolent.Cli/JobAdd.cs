using System;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Eolent.Cli;

public sealed partial class CliApp
{
    private static readonly string[] Tenancies = ["perTenant", "host", "boundTenant"];

    private static readonly string[] BuiltInCalendars = ["workingDays", "workingDays:CZ", "workingDays:US"];

    [GeneratedRegex("^[A-Z][A-Za-z0-9]*(\\.[A-Z][A-Za-z0-9]*)*$")]
    private static partial Regex JobSegments();

    [GeneratedRegex(@"^(\*|\d+|[A-Za-z]{3})(-(\d+|[A-Za-z]{3}))?(/\d+)?(,(\*|\d+|[A-Za-z]{3})(-(\d+|[A-Za-z]{3}))?(/\d+)?)*$")]
    private static partial Regex CronField();

    [GeneratedRegex("^[a-z][A-Za-z0-9]*(:[A-Za-z0-9-]+)?$")]
    private static partial Regex CalendarName();

    private static string? JobAdd(Session session, Args args)
    {
        var problem = Check(args, ["tenancy", "cron", "time-zone", "calendar", "no-run-permission", "queue", "prefix"], 4);
        if (problem is not null)
        {
            return problem;
        }

        var module = args.Positional[2];
        var given = args.Positional[3];
        if (!PascalName().IsMatch(module))
        {
            return "give the module as one word starting with a capital letter (letters and digits only)";
        }

        // The job's name is the module prefix and PascalCase segments (spec/jobs.md section 2); the prefix may be given or left out.
        var rest = given.StartsWith(module + ".", StringComparison.Ordinal) ? given[(module.Length + 1)..] : given;
        if (!JobSegments().IsMatch(rest))
        {
            return "give the job's name as PascalCase segments separated by dots, for example Cnb.Load (the module prefix is added: " + module + ".Cnb.Load)";
        }

        var name = module + "." + rest;
        var tenancy = args.Get("tenancy") ?? "perTenant";
        if (!Tenancies.Contains(tenancy, StringComparer.Ordinal))
        {
            return "--tenancy is perTenant (the default: one run per active tenant), host (one run for the deployment) or boundTenant";
        }

        var cron = args.Get("cron");
        var zone = args.Get("time-zone");
        var calendar = args.Get("calendar");
        if (cron is null && (zone is not null || calendar is not null))
        {
            return "--time-zone and --calendar belong to a schedule: give --cron too (a job without --cron runs only when started)";
        }

        if (cron is not null)
        {
            var fields = cron.Split(' ');
            if (fields.Length != 5 || fields.Any(f => !CronField().IsMatch(f)))
            {
                return "--cron has five fields separated by single spaces (minute hour day-of-month month day-of-week), with numbers, three-letter names, *, lists, ranges and steps only, for example \"45 14 * * MON-FRI\"";
            }

            if (zone is not null && !TimeZoneInfo.TryFindSystemTimeZoneById(zone, out _))
            {
                return "--time-zone is an IANA time zone name, for example Europe/Prague (default UTC)";
            }

            if (calendar is not null && (!CalendarName().IsMatch(calendar) || (calendar.StartsWith("workingDays", StringComparison.Ordinal) && !BuiltInCalendars.Contains(calendar, StringComparer.Ordinal))))
            {
                return "--calendar is workingDays, workingDays:CZ, workingDays:US or a calendar the application registers (a name like company or company:prague that does not start with workingDays)";
            }
        }

        // A queued job runs one entry at a time, added by code (spec/jobs.md section 9): it has no times of its own, is always of a tenant, and a failed entry is run again with its run permission.
        var queue = args.Flag("queue");
        if (queue && cron is not null)
        {
            return "a queued job has no schedule: it runs one entry at a time, as code adds them; leave out --cron, --time-zone and --calendar";
        }

        if (queue && tenancy == "host")
        {
            return "a queued job is of a tenant: --tenancy is perTenant (the default) or boundTenant with --queue";
        }

        if (queue && args.Flag("no-run-permission"))
        {
            return "a queued job needs its run permission, which runs a failed entry again: leave out --no-run-permission";
        }

        var root = HostWiring.FindRoot(session.WorkingDirectory);
        if (root is null)
        {
            return "no solution file found here or above; run the command inside an application (eolent new)";
        }

        var (moduleFolder, prefix, _, moduleProblem) = FindModule(root, session.WorkingDirectory, module, args.Get("prefix"));
        if (moduleProblem is not null)
        {
            return moduleProblem;
        }

        var ns = prefix + "." + module;
        var moduleClass = Path.Combine(moduleFolder, ns + ".Api", module + "Module.cs");
        var manifest = Path.Combine(moduleFolder, ns + ".Api", "module.json");
        var application = Path.Combine(moduleFolder, ns + ".Application");
        var missing = new[] { moduleClass, manifest }.FirstOrDefault(static p => !File.Exists(p));
        if (missing is not null || !Directory.Exists(application))
        {
            session.Fail($"{missing ?? application} does not exist: this does not look like a module made from the eolent-module template.");
            return null;
        }

        var className = string.Concat(rest.Split('.')) + "Job";
        var job = new JobRequest(name, className, tenancy, cron, zone, calendar, !args.Flag("no-run-permission"), queue);

        // A job of that name with another definition stops the command before anything is written.
        try
        {
            _ = AddJobToManifest(File.ReadAllText(manifest), module, job);
        }
        catch (InvalidOperationException exception)
        {
            session.Fail(manifest + ": " + exception.Message);
            return null;
        }

        // The class is the author's once it exists: a repeat keeps it as it is, whatever it holds now.
        var classFile = Path.Combine(application, className + ".cs");
        if (File.Exists(classFile))
        {
            session.Skip("create", classFile, "the job's class exists and is kept as it is");
        }
        else
        {
            session.WriteFile(classFile, queue ? QueuedJobCode(ns, job) : JobCode(ns, job));
        }
        // The test shows how a test builds a JobContext; it is the author's once it exists, and a module without a test project gets none.
        var tests = Path.Combine(root, "tests", ns + ".Tests");
        var testFile = Path.Combine(tests, className + "Tests.cs");
        if (!Directory.Exists(tests))
        {
            session.Skip("create", testFile, "the module has no test project: no test was written");
        }
        else if (File.Exists(testFile))
        {
            session.Skip("create", testFile, "the job's test exists and is kept as it is");
        }
        else
        {
            session.WriteFile(testFile, queue ? QueuedJobTestCode(ns, job) : JobTestCode(ns, job));
        }

        session.Edit(moduleClass, "register " + className + " as the job " + name, code => AddJobRegistration(code, ns, className));
        session.Edit(manifest, "the job " + name + (job.RunPermission ? " and its run permission" : string.Empty), json => AddJobToManifest(json, module, job));
        if (session.Failed)
        {
            return null;
        }

        var wired = WireJobsIntoHost(session, root);
        if (session.Failed)
        {
            return null;
        }

        const string Migration = "eolent migrations add AddJobs   (the tables of the jobs module), then dotnet restore and commit the packages.lock.json files that change";
        if (queue)
        {
            session.Next.Add("write what one entry does in " + classFile + " (HandleAsync): through the module's services and the unit of work, safe to run again for the same key");
            session.Next.Add("add an entry where the change happens: take IJobEntries (Eolent.Kernel.Jobs) in the service and call entries.Add(" + className + ".Name, key) before it saves; the entry is saved with the change or not at all. The key says what to work on (the record's id); it must not hold personal data or a secret");
            if (wired)
            {
                session.Next.Add(Migration);
            }

            session.Next.Add("grant " + RunPermissionOf(module, tenancy) + " to the roles that may run a failed entry again: POST /api/v1/job-runs/{jobRunId}/actions/retry, or all failed entries with POST /api/v1/jobs/" + name + "/actions/retry-failed");
            session.Next.Add("each entry is a run with its key: list them with GET /api/v1/job-runs and read one with GET /api/v1/job-runs/{jobRunId}; both need Jobs.Runs.Read");
            return null;
        }

        session.Next.Add("write what the job does in " + classFile + " (ItemsAsync and RunItemAsync): through the module's services and the unit of work, safe to run again for the same occurrence");
        if (wired)
        {
            session.Next.Add(Migration);
        }

        var host = tenancy == "host";
        if (job.RunPermission)
        {
            session.Next.Add("grant " + RunPermissionOf(module, tenancy) + " to the roles that may start the job by hand: POST /api/v1/" + (host ? "host-jobs" : "jobs") + "/" + name + "/actions/run with an Idempotency-Key header (a new UUID per start; a repeat with the same key answers the same run), which answers 202 with the run");
        }

        session.Next.Add("read a run with GET /api/v1/" + (host ? "host-job-runs/{hostJobRunId}" : "job-runs/{jobRunId}") + " (the id of the run that the start answered) and list them with GET /api/v1/" + (host ? "host-job-runs" : "job-runs") + "; both need Jobs." + (host ? "HostRuns" : "Runs") + ".Read");
        return null;
    }

    /// <summary>
    /// Wires the jobs module into the host the first time a job is added (hub plan client-of-an-outside-service, decision 3): the package reference of the host and its version, the module line, the scheduler, the
    /// mapping of its operations, the usings and the licence row in <c>THIRD-PARTY.md</c>. A host that has <c>AddEolentJobs</c> is left alone; no host (the eolent-dotnet repository) is reported. True when
    /// the host was wired by this run (so a migration follows).
    /// </summary>
    private static bool WireJobsIntoHost(Session session, string root)
    {
        if (HostWiring.FindHostProject(root, out _) is not { } host)
        {
            session.Skip("edit", "host project", "no *.Host project under src: the host that runs the jobs needs the jobs module (modules.AddModule(new JobsModule()), services.AddEolentJobs(), app.MapEolentJobs(); package Eolent.Jobs)");
            return false;
        }

        var program = Path.Combine(Path.GetDirectoryName(host)!, "Program.cs");
        if (!File.Exists(program))
        {
            session.Skip("edit", program, "the host has no Program.cs: add the jobs module, services.AddEolentJobs() and app.MapEolentJobs() by hand");
            return false;
        }

        if (File.ReadAllText(program).Contains("AddEolentJobs", StringComparison.Ordinal))
        {
            session.Skip("edit", program, "the host runs jobs already");
            return false;
        }

        session.Edit(host, "reference Eolent.Jobs", static xml => HostWiring.AddPackageReference(xml, "Eolent.Jobs"));
        var props = Path.Combine(root, "Directory.Packages.props");
        if (File.Exists(props) && File.ReadAllText(props).Contains("<PackageVersion Include=\"Eolent.", StringComparison.Ordinal))
        {
            session.Edit(props, "the version of Eolent.Jobs", static xml => HostWiring.AddPackageVersion(xml, "Eolent.Jobs"));
        }

        session.Edit(program, "the jobs module, the scheduler and the jobs' operations", HostWiring.AddJobs);
        var notice = Path.Combine(root, "THIRD-PARTY.md");
        if (File.Exists(notice))
        {
            session.Edit(notice, "the licence of Eolent.Jobs", text => HostWiring.AddLicenceRow(text, "Eolent.Jobs", "Apache-2.0", "the jobs module: the scheduler's runs and their operations"));
        }
        else
        {
            session.Skip("edit", notice, "the application has no THIRD-PARTY.md (an application made before the template wrote one): list Eolent.Jobs (Apache-2.0) in your licence list");
        }

        return !session.Failed;
    }

    private sealed record JobRequest(string Name, string ClassName, string Tenancy, string? Cron, string? TimeZone, string? Calendar, bool RunPermission, bool Queue);

    private static string RunPermissionOf(string module, string tenancy) => tenancy == "host" ? module + ".HostJobs.Run" : module + ".Jobs.Run";

    private static string JobCode(string ns, JobRequest job)
    {
        var tenancy = job.Tenancy switch
        {
            "host" => "It runs once for the deployment, with no tenant context: it touches only data that is not tenant-scoped.",
            "boundTenant" => "It runs once, in the bound tenant of the module, with that tenant's context.",
            _ => "It runs once per active tenant, each run in that tenant's context: never loop over tenants here.",
        };
        var schedule = job.Cron is null
            ? "It has no schedule: it runs when a person starts it" + (job.RunPermission ? " (its run permission)" : string.Empty) + " or when code calls IJobStarter."
            : $"It runs on the schedule \"{job.Cron}\" ({job.TimeZone ?? "UTC"}{(job.Calendar is null ? string.Empty : ", calendar " + job.Calendar)}).";
        return $$"""
            using System;
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Eolent.Kernel.Jobs;

            namespace {{ns}}.Application;

            /// <summary>
            /// The job <c>{{job.Name}}</c> (spec/jobs.md). {{tenancy}} {{schedule}}
            /// </summary>
            /// <remarks>
            /// Do the work through the module's services and save through the unit of work, so validation, events and audit apply (the changes are audited with the <c>system</c> actor naming the job).
            /// The work must be safe to run again for the same occurrence (upsert on a natural key, pass an outside service's idempotency key): an attempt that was interrupted runs again. Observe the
            /// cancellation token: it is cancelled at the job's timeout and when the application stops. One item that fails does not stop the others: the run goes on, and fails at the end, so the scheduler
            /// records it as failed (and tries it again while attempts are left) and the items that succeeded keep their work.
            /// </remarks>
            public sealed class {{job.ClassName}} : IJob
            {
                /// <summary>The job's name in the manifest.</summary>
                public const string Name = "{{job.Name}}";

                /// <inheritdoc />
                public async Task RunAsync(JobContext context, CancellationToken cancellationToken)
                {
                    ArgumentNullException.ThrowIfNull(context);
                    // A run cancelled before it starts (the timeout, the application stopping) does no work at all.
                    cancellationToken.ThrowIfCancellationRequested();
                    var items = await ItemsAsync(cancellationToken).ConfigureAwait(false);
                    var failures = new List<Exception>();
                    foreach (var item in items)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        try
                        {
                            await RunItemAsync(item, cancellationToken).ConfigureAwait(false);
                        }
            #pragma warning disable CA1031 // One item's failure, whatever it is, must not stop the others; it fails the run at the end.
                        catch (Exception exception) when (exception is not OperationCanceledException)
            #pragma warning restore CA1031
                        {
                            failures.Add(exception);
                        }
                    }

                    if (failures.Count > 0)
                    {
                        // The run is recorded as failed with this message; each item's failure is kept as an inner exception for the log.
                        throw new AggregateException($"{failures.Count} of {items.Count} items of {Name} failed; the others were done.", failures);
                    }
                }

                // The items of one run (the rows to refresh, the pages of the other side): ask for the module's services in the constructor (the job is resolved from a scope of its own for every attempt).
                private static Task<IReadOnlyList<string>> ItemsAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<string>>([]);

                // The work of one item, committed on its own through the unit of work, so a later failure does not undo it.
                private static Task RunItemAsync(string item, CancellationToken cancellationToken) => Task.CompletedTask;
            }

            """.Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    private static string JobTestCode(string ns, JobRequest job)
    {
        var tenant = job.Tenancy == "host" ? "null" : "Guid.Parse(\"aaaaaaaa-0000-4000-8000-000000000001\")";
        return $$"""
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Eolent.Kernel.Jobs;
            using {{ns}}.Application;

            namespace {{ns}}.Tests;

            /// <summary>The job <c>{{job.Name}}</c> run directly, the way the scheduler runs one attempt: a test builds the <see cref="JobContext"/> itself.</summary>
            public sealed class {{job.ClassName}}Tests
            {
                // What the scheduler passes: the job's name, the run, the tenant ({{(job.Tenancy == "host" ? "none for a host job" : "the run's tenant; set it with AmbientTenantContext.Use when the work reads tenant data")}}), the occurrence, how it was started, and the attempt of the attempts allowed.
                private static JobContext Context(int attempt = 1) => new({{job.ClassName}}.Name, Guid.CreateVersion7(), {{tenant}}, DateTimeOffset.UtcNow, JobTrigger.Manual, attempt, 3);

                [Fact]
                public async Task A_run_with_nothing_to_do_succeeds()
                {
                    var job = new {{job.ClassName}}();
                    // Completes without an exception: a failed item would make the run fail (AggregateException).
                    await job.RunAsync(Context(), CancellationToken.None);
                }

                [Fact]
                public async Task A_cancelled_run_stops()
                {
                    using var cancelled = new CancellationTokenSource();
                    await cancelled.CancelAsync();
                    var job = new {{job.ClassName}}();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => job.RunAsync(Context(), cancelled.Token));
                }
            }

            """.Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    private static string QueuedJobCode(string ns, JobRequest job)
    {
        var tenancy = job.Tenancy == "boundTenant"
            ? "Its entries are of the bound tenant of the module, and each runs with that tenant's context."
            : "Each entry is of the tenant that added it and runs in that tenant's context: never loop over tenants here.";
        return $$"""
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Eolent.Kernel.Jobs;

            namespace {{ns}}.Application;

            /// <summary>
            /// The queued job <c>{{job.Name}}</c> (spec/jobs.md section 9): one entry is one run, with a key that says what to work on. {{tenancy}} Code adds an entry with
            /// <see cref="IJobEntries"/> in the unit of work of the change that causes it.
            /// </summary>
            /// <remarks>
            /// Do the work through the module's services and save through the unit of work, so validation, events and audit apply (the changes are audited with the <c>system</c> actor naming the job).
            /// The work must be safe to run again for the same key (upsert on a natural key, pass an outside service's idempotency key): an attempt that was interrupted runs again, and a person may run
            /// a failed entry again. Entries have no order among themselves. A failed attempt is an exception; after the last attempt the entry stays failed. Observe the cancellation token: it is
            /// cancelled at the job's timeout and when the application stops.
            /// </remarks>
            public sealed class {{job.ClassName}} : IJob
            {
                /// <summary>The job's name in the manifest.</summary>
                public const string Name = "{{job.Name}}";

                /// <inheritdoc />
                public async Task RunAsync(JobContext context, CancellationToken cancellationToken)
                {
                    ArgumentNullException.ThrowIfNull(context);
                    cancellationToken.ThrowIfCancellationRequested();
                    var key = context.Key ?? throw new InvalidOperationException($"{Name} is a queued job: it runs one entry, which has a key.");
                    await HandleAsync(key, cancellationToken).ConfigureAwait(false);
                }

                // The work of one entry: ask for the module's services in the constructor (the job is resolved from a scope of its own for every attempt). A record that is gone by now is not a failure.
                private static Task HandleAsync(string key, CancellationToken cancellationToken) => Task.CompletedTask;
            }

            """.Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    private static string QueuedJobTestCode(string ns, JobRequest job)
    {
        return $$"""
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Eolent.Kernel.Jobs;
            using {{ns}}.Application;

            namespace {{ns}}.Tests;

            /// <summary>One entry of the queued job <c>{{job.Name}}</c> run directly, the way the scheduler runs one attempt: a test builds the <see cref="JobContext"/> itself.</summary>
            public sealed class {{job.ClassName}}Tests
            {
                // What the scheduler passes: the job's name, the run, the tenant of the entry (set it with AmbientTenantContext.Use when the work reads tenant data), when the entry was added, the attempt of the attempts allowed, and the key.
                private static JobContext Context(string? key, int attempt = 1) => new({{job.ClassName}}.Name, Guid.CreateVersion7(), Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001"), DateTimeOffset.UtcNow, JobTrigger.Queue, attempt, 3) { Key = key };

                [Fact]
                public async Task An_entry_succeeds()
                {
                    var job = new {{job.ClassName}}();
                    await job.RunAsync(Context("key-1"), CancellationToken.None);
                }

                [Fact]
                public async Task A_run_without_a_key_fails()
                {
                    var job = new {{job.ClassName}}();
                    await Assert.ThrowsAsync<InvalidOperationException>(() => job.RunAsync(Context(null), CancellationToken.None));
                }

                [Fact]
                public async Task A_cancelled_run_stops()
                {
                    using var cancelled = new CancellationTokenSource();
                    await cancelled.CancelAsync();
                    var job = new {{job.ClassName}}();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => job.RunAsync(Context("key-1"), cancelled.Token));
                }
            }

            """.Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    /// <summary>Adds <c>services.AddEolentJob&lt;TJob&gt;(TJob.Name);</c> at the end of <c>ConfigureServices</c>, and the using of the kernel's jobs.</summary>
    internal static string AddJobRegistration(string code, string ns, string className)
    {
        ArgumentNullException.ThrowIfNull(code);
        var call = $"services.AddEolentJob<{className}>({className}.Name);";
        if (code.Contains(call, StringComparison.Ordinal))
        {
            return code;
        }

        // The end of ConfigureServices: the first line that closes a method ("    }") after its signature, so a method that follows it is never touched.
        var signature = code.IndexOf("ConfigureServices(IServiceCollection services)", StringComparison.Ordinal);
        var end = signature < 0 ? -1 : code.IndexOf("\n    }\n", signature, StringComparison.Ordinal);
        if (end < 0)
        {
            throw new InvalidOperationException($"this does not look like the module class of the template; add {call} to ConfigureServices by hand.");
        }

        code = code.Insert(end, "\n        " + call);
        foreach (var using_ in new[] { "using Eolent.Kernel.Jobs;", $"using {ns}.Application;" })
        {
            if (code.Contains(using_ + "\n", StringComparison.Ordinal) || code.Contains(using_ + "\r\n", StringComparison.Ordinal))
            {
                continue;
            }

            // After the last using of the same root, so the usings stay grouped as the template has them.
            var lines = code.Split('\n').ToList();
            var rootName = using_.Split(' ')[1].Split('.')[0];
            var index = lines.FindLastIndex(l => l.StartsWith("using " + rootName + ".", StringComparison.Ordinal) && string.CompareOrdinal(l.TrimEnd('\r'), using_) < 0);
            if (index < 0)
            {
                index = lines.FindLastIndex(static l => l.StartsWith("using ", StringComparison.Ordinal) && !l.StartsWith("using Microsoft", StringComparison.Ordinal));
            }

            lines.Insert(index + 1, using_);
            code = string.Join('\n', lines);
        }

        return code;
    }

    private static JsonObject Entry(JobRequest job, string permission)
    {
        var entry = new JsonObject { ["name"] = job.Name };
        if (job.Cron is not null)
        {
            var schedule = new JsonObject { ["cron"] = job.Cron };
            if (job.TimeZone is not null)
            {
                schedule["timeZone"] = job.TimeZone;
            }

            if (job.Calendar is not null)
            {
                schedule["calendar"] = job.Calendar;
            }

            entry["schedule"] = schedule;
        }

        entry["tenancy"] = job.Tenancy;
        if (job.Queue)
        {
            entry["queue"] = true;
        }

        if (job.RunPermission)
        {
            entry["runPermission"] = permission;
        }

        return entry;
    }

    private static readonly JsonSerializerOptions JobManifestJson = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Adds the job and, unless left out, its run permission (and the permission's parent) to the manifest; a job of that name already there is left as it is.</summary>
    private static string AddJobToManifest(string json, string module, JobRequest job)
    {
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(json);
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException("module.json is not JSON: " + exception.Message);
        }

        if (parsed is not JsonObject manifest)
        {
            throw new InvalidOperationException("module.json is not a JSON object.");
        }

        var jobs = manifest["jobs"] as JsonArray;
        var host = job.Tenancy == "host";
        var permission = RunPermissionOf(module, job.Tenancy);
        var entry = Entry(job, permission);
        if (jobs?.FirstOrDefault(j => j?["name"]?.GetValue<string>() == job.Name) is { } existing)
        {
            // A repeat with the same definition changes nothing; another definition is not merged silently.
            return JsonNode.DeepEquals(existing, entry)
                ? json
                : throw new InvalidOperationException($"the job {job.Name} is already in module.json with another definition ({existing.ToJsonString()}); change it there by hand");
        }

        if (job.RunPermission)
        {
            var permissions = manifest["permissions"] as JsonArray ?? [];
            manifest["permissions"] ??= permissions;
            var names = permissions.Select(static p => p?["name"]?.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
            var parent = permission[..permission.LastIndexOf('.')];
            void Add(string name, string display, string? parentName)
            {
                if (names.Contains(name))
                {
                    return;
                }

                var item = new JsonObject { ["name"] = name, ["displayName"] = display };
                if (parentName is not null)
                {
                    item["parent"] = parentName;
                }

                if (host)
                {
                    item["scope"] = "host";
                }

                permissions.Add(item);
            }

            Add(parent, host ? "Host jobs" : "Jobs", null);
            Add(permission, host ? "Start the host jobs" : "Start the jobs", parent);
        }

        if (jobs is null)
        {
            // The jobs go after the events (the order of the schema); rebuild the object to put them there.
            jobs = [];
            var rebuilt = new JsonObject();
            var placed = false;
            foreach (var (key, value) in manifest.ToList())
            {
                manifest.Remove(key);
                if (!placed && key is "operations" or "agentTools" or "errors" or "ui" or "localization")
                {
                    rebuilt["jobs"] = jobs;
                    placed = true;
                }

                rebuilt[key] = value;
            }

            if (!placed)
            {
                rebuilt["jobs"] = jobs;
            }

            manifest = rebuilt;
        }

        jobs.Add(entry);
        var text = manifest.ToJsonString(JobManifestJson);
        return json.EndsWith('\n') ? text + "\n" : text;
    }
}
