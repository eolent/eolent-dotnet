using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace Eolent.Cli.Tests;

/// <summary><c>eolent job add</c>: a module made from the template (its Api files, taken from the template of the repository) gets a background job.</summary>
public sealed class JobAddTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "eolent-job-" + Guid.NewGuid().ToString("N"));
    private readonly NoProcesses _runner = new();
    private readonly StringWriter _output = new();

    public JobAddTests()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "Acme.slnx"), "<Solution />");
        var module = Path.Combine(_root, "src", "Acme.Rates");
        Directory.CreateDirectory(Path.Combine(module, "Acme.Rates.Domain"));
        Directory.CreateDirectory(Path.Combine(module, "Acme.Rates.Application"));
        var api = Path.Combine(module, "Acme.Rates.Api");
        Directory.CreateDirectory(api);
        foreach (var (from, to) in new[] { ("ModuleNameModule.cs", "RatesModule.cs"), ("module.json", "module.json") })
        {
            File.WriteAllText(Path.Combine(api, to), Template(from));
        }
    }

    public void Dispose() => Directory.Delete(_root, true);

    private static string Template(string file)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "templates", "eolent-module", "content", "src", "AppPrefix.ModuleName", "AppPrefix.ModuleName.Api", file);
            if (File.Exists(path))
            {
                return File.ReadAllText(path)
                    .Replace("AppPrefix", "Acme", StringComparison.Ordinal).Replace("ModuleName", "Rates", StringComparison.Ordinal)
                    .Replace("EntityName", "Rate", StringComparison.Ordinal).Replace("EntityPlural", "Rates", StringComparison.Ordinal)
                    .Replace("entityname", "rate", StringComparison.Ordinal).Replace("entityplural", "rates", StringComparison.Ordinal)
                    .Replace("modulekey", "rates", StringComparison.Ordinal);
            }
        }

        throw new FileNotFoundException(file);
    }

    private Task<int> RunAsync(params string[] words) => new CliApp(_runner, _output).RunAsync(words, _root);

    private string Module(string path) => Path.Combine(_root, "src", "Acme.Rates", path);

    [Fact]
    public async Task A_scheduled_job_gets_its_class_registration_manifest_entry_and_run_permission()
    {
        var code = await RunAsync("job", "add", "Rates", "Cnb.Load", "--cron", "45 14 * * *", "--time-zone", "Europe/Prague", "--calendar", "workingDays:CZ");

        Assert.Equal(0, code);
        var job = File.ReadAllText(Module("Acme.Rates.Application/CnbLoadJob.cs"));
        Assert.Contains("namespace Acme.Rates.Application;", job, StringComparison.Ordinal);
        Assert.Contains("public sealed class CnbLoadJob : IJob", job, StringComparison.Ordinal);
        Assert.Contains("public const string Name = \"Rates.Cnb.Load\";", job, StringComparison.Ordinal);
        var registration = File.ReadAllText(Module("Acme.Rates.Api/RatesModule.cs"));
        Assert.Contains("services.AddEolentJob<CnbLoadJob>(CnbLoadJob.Name);", registration, StringComparison.Ordinal);
        Assert.Contains("using Eolent.Kernel.Jobs;", registration, StringComparison.Ordinal);
        using var manifest = JsonDocument.Parse(File.ReadAllText(Module("Acme.Rates.Api/module.json")));
        var entry = Assert.Single(manifest.RootElement.GetProperty("jobs").EnumerateArray());
        Assert.Equal("Rates.Cnb.Load", entry.GetProperty("name").GetString());
        Assert.Equal("perTenant", entry.GetProperty("tenancy").GetString());
        Assert.Equal("45 14 * * *", entry.GetProperty("schedule").GetProperty("cron").GetString());
        Assert.Equal("Europe/Prague", entry.GetProperty("schedule").GetProperty("timeZone").GetString());
        Assert.Equal("workingDays:CZ", entry.GetProperty("schedule").GetProperty("calendar").GetString());
        Assert.Equal("Rates.Jobs.Run", entry.GetProperty("runPermission").GetString());
        var permissions = manifest.RootElement.GetProperty("permissions").EnumerateArray().ToList();
        Assert.Contains(permissions, static p => p.GetProperty("name").GetString() == "Rates.Jobs.Run" && p.GetProperty("parent").GetString() == "Rates.Jobs" && !p.TryGetProperty("scope", out _));

        // The schema's order: the jobs come before the operations.
        var keys = manifest.RootElement.EnumerateObject().Select(static p => p.Name).ToList();
        Assert.True(keys.IndexOf("jobs") < keys.IndexOf("operations"), string.Join(", ", keys));
    }

    [Fact]
    public async Task A_host_job_gets_a_host_run_permission_and_a_repeat_changes_nothing()
    {
        Assert.Equal(0, await RunAsync("job", "add", "Rates", "Rates.Cache.Prune", "--tenancy", "host"));
        var before = File.ReadAllText(Module("Acme.Rates.Api/module.json"));
        var registration = File.ReadAllText(Module("Acme.Rates.Api/RatesModule.cs"));

        Assert.Equal(0, await RunAsync("job", "add", "Rates", "Cache.Prune", "--tenancy", "host"));

        Assert.Equal(before, File.ReadAllText(Module("Acme.Rates.Api/module.json")));
        Assert.Equal(registration, File.ReadAllText(Module("Acme.Rates.Api/RatesModule.cs")));
        using var manifest = JsonDocument.Parse(before);
        var entry = Assert.Single(manifest.RootElement.GetProperty("jobs").EnumerateArray());
        Assert.Equal("host", entry.GetProperty("tenancy").GetString());
        Assert.False(entry.TryGetProperty("schedule", out _));
        Assert.Contains(manifest.RootElement.GetProperty("permissions").EnumerateArray(), static p => p.GetProperty("name").GetString() == "Rates.HostJobs.Run" && p.GetProperty("scope").GetString() == "host");
        Assert.Equal(2, registration.Split("AddEolentJob<CachePruneJob>").Length);
    }

    [Fact]
    public async Task A_job_that_exists_with_another_definition_is_not_changed()
    {
        Assert.Equal(0, await RunAsync("job", "add", "Rates", "Cnb.Load", "--cron", "45 14 * * *"));
        var before = File.ReadAllText(Module("Acme.Rates.Api/module.json"));

        Assert.Equal(1, await RunAsync("job", "add", "Rates", "Cnb.Load", "--cron", "0 15 * * *"));

        Assert.Equal(before, File.ReadAllText(Module("Acme.Rates.Api/module.json")));
        Assert.Contains("already in module.json with another definition", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_generated_class_has_its_usings_at_the_start_of_the_line()
    {
        Assert.Equal(0, await RunAsync("job", "add", "Rates", "Cnb.Load"));

        var lines = File.ReadAllLines(Module("Acme.Rates.Application/CnbLoadJob.cs"));
        Assert.Equal(["using System;", "using System.Collections.Generic;", "using System.Threading;", "using System.Threading.Tasks;", "using Eolent.Kernel.Jobs;"], lines.TakeWhile(static l => l.Length > 0));
    }

    [Fact]
    public async Task A_repeat_keeps_the_class_the_author_wrote()
    {
        Assert.Equal(0, await RunAsync("job", "add", "Rates", "Cnb.Load"));
        var path = Module("Acme.Rates.Application/CnbLoadJob.cs");
        File.WriteAllText(path, "// the author's work\n");

        Assert.Equal(0, await RunAsync("job", "add", "Rates", "Cnb.Load"));

        Assert.Equal("// the author's work\n", File.ReadAllText(path));
    }

    [Fact]
    public async Task Another_definition_stops_before_anything_is_written()
    {
        Assert.Equal(0, await RunAsync("job", "add", "Rates", "Cnb.Load", "--cron", "45 14 * * *"));
        var path = Module("Acme.Rates.Application/CnbLoadJob.cs");
        File.Delete(path);

        Assert.Equal(1, await RunAsync("job", "add", "Rates", "Cnb.Load", "--cron", "0 15 * * *"));

        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task The_registration_goes_into_ConfigureServices_even_when_a_method_follows_it()
    {
        var moduleClass = Module("Acme.Rates.Api/RatesModule.cs");
        var code = File.ReadAllText(moduleClass);
        var last = code.LastIndexOf("\n}", StringComparison.Ordinal);
        File.WriteAllText(moduleClass, code.Insert(last, "\n\n    private static void Helper()\n    {\n    }"));

        Assert.Equal(0, await RunAsync("job", "add", "Rates", "Cnb.Load"));

        var updated = File.ReadAllText(moduleClass);
        Assert.True(updated.IndexOf("AddEolentJob<CnbLoadJob>", StringComparison.Ordinal) < updated.IndexOf("Helper()", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Without_a_run_permission_the_manifest_declares_none()
    {
        Assert.Equal(0, await RunAsync("job", "add", "Rates", "Nightly", "--cron", "0 2 * * *", "--no-run-permission", "--dry-run"));
        Assert.False(File.Exists(Module("Acme.Rates.Application/NightlyJob.cs")), "a dry run writes nothing");

        Assert.Equal(0, await RunAsync("job", "add", "Rates", "Nightly", "--cron", "0 2 * * *", "--no-run-permission"));
        using var manifest = JsonDocument.Parse(File.ReadAllText(Module("Acme.Rates.Api/module.json")));
        Assert.False(Assert.Single(manifest.RootElement.GetProperty("jobs").EnumerateArray()).TryGetProperty("runPermission", out _));
        Assert.DoesNotContain(manifest.RootElement.GetProperty("permissions").EnumerateArray(), static p => p.GetProperty("name").GetString()!.Contains("Jobs", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_queued_job_gets_its_entry_class_manifest_entry_and_run_permission()
    {
        Assert.Equal(0, await RunAsync("job", "add", "Rates", "Erp.Send", "--queue"));

        var job = File.ReadAllText(Module("Acme.Rates.Application/ErpSendJob.cs"));
        Assert.Contains("public sealed class ErpSendJob : IJob", job, StringComparison.Ordinal);
        Assert.Contains("context.Key", job, StringComparison.Ordinal);
        Assert.Contains("HandleAsync(key, cancellationToken)", job, StringComparison.Ordinal);
        Assert.DoesNotContain("ItemsAsync", job, StringComparison.Ordinal);
        Assert.Contains("services.AddEolentJob<ErpSendJob>(ErpSendJob.Name);", File.ReadAllText(Module("Acme.Rates.Api/RatesModule.cs")), StringComparison.Ordinal);
        using var manifest = JsonDocument.Parse(File.ReadAllText(Module("Acme.Rates.Api/module.json")));
        var entry = Assert.Single(manifest.RootElement.GetProperty("jobs").EnumerateArray());
        Assert.Equal(["name", "tenancy", "queue", "runPermission"], entry.EnumerateObject().Select(static p => p.Name).ToArray());
        Assert.Equal("perTenant", entry.GetProperty("tenancy").GetString());
        Assert.True(entry.GetProperty("queue").GetBoolean());
        Assert.Equal("Rates.Jobs.Run", entry.GetProperty("runPermission").GetString());
        Assert.Contains("entries.Add(ErpSendJob.Name, key)", _output.ToString(), StringComparison.Ordinal);
        Assert.Contains("actions/retry-failed", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_queued_job_and_a_job_of_the_same_name_do_not_replace_each_other()
    {
        Assert.Equal(0, await RunAsync("job", "add", "Rates", "Erp.Send"));
        var before = File.ReadAllText(Module("Acme.Rates.Api/module.json"));

        Assert.Equal(1, await RunAsync("job", "add", "Rates", "Erp.Send", "--queue"));

        Assert.Equal(before, File.ReadAllText(Module("Acme.Rates.Api/module.json")));
    }

    [Theory]
    [InlineData("cnb.load")]
    [InlineData("Cnb.Load", "--queue", "--tenancy", "host")]
    [InlineData("Cnb.Load", "--queue", "--cron", "0 3 * * *")]
    [InlineData("Cnb.Load", "--queue", "--no-run-permission")]
    [InlineData("Cnb..Load")]
    [InlineData("Cnb.Load", "--tenancy", "everywhere")]
    [InlineData("Cnb.Load", "--cron", "0 0 L * *")]
    [InlineData("Cnb.Load", "--cron", "0 3 * *")]
    [InlineData("Cnb.Load", "--cron", "0 3 * * *", "--time-zone", "Mars/Olympus")]
    [InlineData("Cnb.Load", "--cron", "0 3 * * *", "--calendar", "workingDays:DE")]
    [InlineData("Cnb.Load", "--calendar", "workingDays")]
    public async Task A_wrong_command_line_changes_nothing_and_exits_2(string name, params string[] options)
    {
        var manifest = File.ReadAllText(Module("Acme.Rates.Api/module.json"));

        Assert.Equal(2, await RunAsync(["job", "add", "Rates", name, .. options]));

        Assert.Equal(manifest, File.ReadAllText(Module("Acme.Rates.Api/module.json")));
        Assert.Empty(Directory.EnumerateFiles(Module("Acme.Rates.Application")));
    }

    // job add runs no process; a call would be a mistake.
    private sealed class NoProcesses : IProcessRunner
    {
        public Task<(int ExitCode, string Output)> RunAsync(string file, System.Collections.Generic.IReadOnlyList<string> arguments, string workingDirectory) => throw new InvalidOperationException(file);

        public Task<(int ExitCode, string Output)> RunAsync(string file, System.Collections.Generic.IReadOnlyList<string> arguments, string workingDirectory, System.Collections.Generic.IReadOnlyDictionary<string, string> environment) => throw new InvalidOperationException(file);
    }
}
