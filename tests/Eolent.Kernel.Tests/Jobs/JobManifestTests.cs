using System;
using System.Linq;
using System.Text.Json.Nodes;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Manifests;

namespace Eolent.Kernel.Tests.Jobs;

public sealed class JobManifestTests
{
    [Fact]
    public void The_jobs_example_is_read_completely()
    {
        var manifest = ManifestLoader.Load(Samples.Json("jobs"), "jobs");

        var job = Assert.Single(manifest.Jobs);
        Assert.Equal("Jobs.Runs.Prune", job.Name);
        Assert.Equal(JobTenancy.Host, job.Tenancy);
        Assert.Equal("30 3 * * *", job.Schedule!.Cron);
        Assert.Equal("UTC", job.Schedule.TimeZone);
        Assert.Null(job.Schedule.Calendar);
        Assert.Equal("PT30M", job.Timeout);
        Assert.Equal(3, job.Retry.MaxAttempts);
        Assert.Equal("PT5M", job.Retry.Backoff);
        Assert.Equal(MissedRuns.RunOnce, job.MissedRuns);
        Assert.Equal("Jobs.HostRuns.Prune", job.RunPermission);

        var definition = new JobDefinition("jobs", job);
        Assert.Equal(TimeSpan.FromMinutes(30), definition.Timeout);
        Assert.Equal(TimeSpan.FromMinutes(5), definition.BackoffBefore(2));
        Assert.Equal(TimeSpan.FromMinutes(10), definition.BackoffBefore(3));
        Assert.Equal(TimeSpan.FromHours(1), definition.BackoffBefore(10));
    }

    [Fact]
    public void Defaults_of_a_job_apply_when_its_properties_are_absent()
    {
        var job = Load(new JsonObject { ["name"] = "Jobs.Things.Do", ["tenancy"] = "perTenant" }).Jobs.Single(j => j.Name == "Jobs.Things.Do");

        Assert.Null(job.Schedule);
        Assert.Equal("PT10M", job.Timeout);
        Assert.Equal(3, job.Retry.MaxAttempts);
        Assert.Equal("PT1M", job.Retry.Backoff);
        Assert.Equal(MissedRuns.RunOnce, job.MissedRuns);
        Assert.Equal(JobTenancy.PerTenant, job.Tenancy);
        Assert.Null(job.RunPermission);
    }

    [Theory]
    [InlineData("""{ "name": "Other.Things.Do", "tenancy": "host" }""", "job \"Other.Things.Do\" must start with \"Jobs.\"")]
    [InlineData("""{ "name": "Jobs.Runs.Prune", "tenancy": "host" }""", "duplicate job \"Jobs.Runs.Prune\"")]
    [InlineData("""{ "name": "Jobs.Things.Do", "tenancy": "perTenant", "runPermission": "Jobs.Missing" }""", "job \"Jobs.Things.Do\" names undeclared run permission \"Jobs.Missing\"")]
    [InlineData("""{ "name": "Jobs.Things.Do", "tenancy": "perTenant", "runPermission": "Jobs.HostRuns.Prune" }""", "job \"Jobs.Things.Do\" has tenancy \"perTenant\" but its run permission \"Jobs.HostRuns.Prune\" has scope \"host\"; it must be tenant")]
    [InlineData("""{ "name": "Jobs.Things.Do", "tenancy": "host", "runPermission": "Jobs.Runs.Read" }""", "job \"Jobs.Things.Do\" has tenancy \"host\" but its run permission \"Jobs.Runs.Read\" has scope \"tenant\"; it must be host")]
    [InlineData("""{ "name": "Jobs.Things.Do", "tenancy": "host", "schedule": { "cron": "0 0 L * *" } }""", "job \"Jobs.Things.Do\": cron \"0 0 L * *\" has the field \"L\", which is not part of the contract (numbers, three-letter names, *, lists, ranges and steps only)")]
    [InlineData("""{ "name": "Jobs.Things.Do", "tenancy": "host", "schedule": { "cron": "0 0 * * 1#2" } }""", "job \"Jobs.Things.Do\": cron \"0 0 * * 1#2\" has the field \"1#2\", which is not part of the contract (numbers, three-letter names, *, lists, ranges and steps only)")]
    [InlineData("""{ "name": "Jobs.Things.Do", "tenancy": "host", "schedule": { "cron": "0 25 * * *" } }""", "job \"Jobs.Things.Do\": cron \"0 25 * * *\" cannot be read")]
    [InlineData("""{ "name": "Jobs.Things.Do", "tenancy": "host", "schedule": { "cron": "0 3 * * *", "timeZone": "Mars/Olympus" } }""", "job \"Jobs.Things.Do\": time zone \"Mars/Olympus\" is not a known IANA time zone name")]
    [InlineData("""{ "name": "Jobs.Things.Do", "tenancy": "host", "schedule": { "cron": "0 3 * * *", "calendar": "workingDays:DE" } }""", "job \"Jobs.Things.Do\" names calendar \"workingDays:DE\": names starting with \"workingDays\" are reserved for the built-in calendars")]
    [InlineData("""{ "name": "Jobs.Things.Do", "tenancy": "host", "schedule": { "cron": "0 3 * * *", "calendar": "workingDaysPlus" } }""", "job \"Jobs.Things.Do\" names calendar \"workingDaysPlus\": names starting with \"workingDays\" are reserved")]
    [InlineData("""{ "name": "Jobs.Things.Do", "tenancy": "host", "schedule": { "cron": "0 3 * * *", "calendar": "workingDays:cz" } }""", "job \"Jobs.Things.Do\" names calendar \"workingDays:cz\": names starting with \"workingDays\" are reserved for the built-in calendars, written exactly so, with the country code in upper case")]
    [InlineData("""{ "name": "Jobs.Things.Do", "tenancy": "host", "timeout": "PT0S" }""", "job \"Jobs.Things.Do\" has timeout \"PT0S\", which is not a positive ISO 8601 duration")]
    public void A_job_that_breaks_a_rule_stops_the_manifest(string job, string problem)
    {
        var exception = Assert.Throws<ManifestException>(() => Load(JsonNode.Parse(job)!.AsObject()));

        Assert.Contains(exception.Problems, p => p.StartsWith(problem, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""{ "name": "Jobs.Things.Do", "tenancy": "host", "schedule": { "cron": "*/5 * * * * *" } }""")]
    [InlineData("""{ "name": "Jobs.Things.Do", "tenancy": "host", "schedule": { "cron": "0 3 * * *", "calendar": "Company" } }""")]
    [InlineData("""{ "name": "Jobs.Things.Do", "tenancy": "host", "timeout": "P1Y" }""")]
    [InlineData("""{ "name": "Jobs.Things.Do", "tenancy": "everywhere" }""")]
    [InlineData("""{ "name": "Jobs.Things.Do", "tenancy": "host", "retry": { "maxAttempts": 21 } }""")]
    public void The_schema_refuses_what_is_not_a_job(string job)
    {
        Assert.Throws<ManifestException>(() => Load(JsonNode.Parse(job)!.AsObject()));
    }

    [Theory]
    [InlineData("45 14 * * *", "Europe/Prague", "workingDays:CZ")]
    [InlineData("0 9 * * MON-FRI", "America/New_York", "workingDays:US")]
    [InlineData("*/15 8-17 1,15 JAN-JUN 0,7", "UTC", "workingDays")]
    [InlineData("0 3 * * *", "UTC", "company:prague-office")]
    public void A_valid_schedule_loads(string cron, string zone, string calendar)
    {
        var manifest = Load(new JsonObject
        {
            ["name"] = "Jobs.Things.Do",
            ["tenancy"] = "perTenant",
            ["schedule"] = new JsonObject { ["cron"] = cron, ["timeZone"] = zone, ["calendar"] = calendar },
        });

        Assert.Equal(calendar, manifest.Jobs.Single(j => j.Name == "Jobs.Things.Do").Schedule!.Calendar);
    }

    private static ModuleManifest Load(JsonObject job) =>
        ManifestLoader.Load(Samples.Changed("jobs", m => m["jobs"]!.AsArray().Add(job)), "jobs");
}
