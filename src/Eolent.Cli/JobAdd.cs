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
        var problem = Check(args, ["tenancy", "cron", "time-zone", "calendar", "no-run-permission", "prefix"], 4);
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
        var job = new JobRequest(name, className, tenancy, cron, zone, calendar, !args.Flag("no-run-permission"));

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
            session.WriteFile(classFile, JobCode(ns, job));
        }
        session.Edit(moduleClass, "register " + className + " as the job " + name, code => AddJobRegistration(code, ns, className));
        session.Edit(manifest, "the job " + name + (job.RunPermission ? " and its run permission" : string.Empty), json => AddJobToManifest(json, module, job));
        if (session.Failed)
        {
            return null;
        }

        session.Next.Add("write what the job does in " + Path.Combine(application, className + ".cs") + ": through the module's services and the unit of work, safe to run again for the same occurrence");
        if (HostWiring.FindHostProject(root, out _) is { } host && !File.ReadAllText(Path.Combine(Path.GetDirectoryName(host)!, "Program.cs")).Contains("AddEolentJobs", StringComparison.Ordinal))
        {
            session.Next.Add("the host runs no jobs yet: add the jobs module (modules.AddModule(new JobsModule()), package Eolent.Jobs), services.AddEolentJobs() and app.MapEolentJobs(), then eolent migrations add AddJobs");
        }

        if (job.RunPermission)
        {
            session.Next.Add("grant " + RunPermissionOf(module, tenancy) + " to the roles that may start the job by hand (POST /api/v1/" + (tenancy == "host" ? "host-jobs" : "jobs") + "/" + name + "/actions/run)");
        }

        return null;
    }

    private sealed record JobRequest(string Name, string ClassName, string Tenancy, string? Cron, string? TimeZone, string? Calendar, bool RunPermission);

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
            /// cancellation token: it is cancelled at the job's timeout and when the application stops.
            /// </remarks>
            public sealed class {{job.ClassName}} : IJob
            {
                /// <summary>The job's name in the manifest.</summary>
                public const string Name = "{{job.Name}}";

                /// <inheritdoc />
                public Task RunAsync(JobContext context, CancellationToken cancellationToken)
                {
                    ArgumentNullException.ThrowIfNull(context);

                    // The work of the job goes here: ask for the module's services in the constructor (the job is resolved from a scope of its own for every attempt).
                    return Task.CompletedTask;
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
