using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Cli.Hosting;

/// <summary>What the person asked <c>eolent deploy</c> to do.</summary>
public sealed record DeployOptions
{
    /// <summary>The application's folder.</summary>
    public required string Folder { get; init; }

    /// <summary>The Console's address, when named.</summary>
    public string? Server { get; init; }

    /// <summary>The application's short name, when named.</summary>
    public string? App { get; init; }

    /// <summary>Settings as <c>NAME=value</c>.</summary>
    public IReadOnlyList<string> Settings { get; init; } = [];

    /// <summary>Names of secrets, read from the environment or asked for.</summary>
    public IReadOnlyList<string> Secrets { get; init; } = [];

    /// <summary>Send the confirmation of a rollback that has newer migrations behind it.</summary>
    public bool ConfirmMigrations { get; init; }

    /// <summary>Do not follow the deployment.</summary>
    public bool NoWait { get; init; }

    /// <summary>Refuse to create the application.</summary>
    public bool NoCreate { get; init; }

    /// <summary>Pack files larger than 20 MB.</summary>
    public bool IncludeLarge { get; init; }

    /// <summary>How long to follow a deployment.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>Pack and check, change nothing.</summary>
    public bool DryRun { get; init; }
}

/// <summary>
/// <c>eolent deploy</c> (B8a, D4 to D10): packs the folder, finds or creates the application, sets what was asked, uploads, starts the deployment, follows it and says where it is online or why
/// it is not. Exit codes: 0 online (or started with <c>--no-wait</c>), 1 failed, 2 the command line is wrong, 3 not signed in or refused.
/// </summary>
public sealed partial class DeployCommand(HostingEnvironment environment)
{
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(2);
    private readonly CredentialStore _store = new(environment);

    /// <summary>Runs it.</summary>
    public async Task<(Report Report, int ExitCode)> RunAsync(DeployOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        var steps = new List<ReportStep>();
        (Report, int) Fail(string message, int code, string[]? next = null, IReadOnlyDictionary<string, string>? data = null)
            => (new Report("deploy", false, options.DryRun, steps, message, next) { Data = data }, code);

        // The application's name first: it needs nothing from the network.
        var (slug, slugProblem) = ChooseApplication(options);
        if (slug is null)
        {
            return Fail(slugProblem!, 2);
        }

        var (setValues, secretNames, optionProblem) = ReadValues(options);
        if (optionProblem is not null)
        {
            return Fail(optionProblem, 2);
        }

        PackedSource packed;
        try
        {
            packed = SourcePacker.Pack(options.Folder, options.IncludeLarge);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            return Fail($"The folder {options.Folder} could not be read: {exception.Message}", 2);
        }

        var sha = Convert.ToHexString(SHA256.HashData(packed.Archive)).ToLowerInvariant();
        steps.Add(new ReportStep("run", $"pack {options.Folder}", options.DryRun ? "planned" : "done", $"{packed.Files} files, {packed.Archive.Length / 1024} KB, sha256 {sha[..12]}" + (packed.Left.Count == 0 ? string.Empty : "\nleft out:\n" + string.Join("\n", packed.Left))));
        if (packed.Files == 0)
        {
            return Fail("There is nothing to pack: the folder holds no source files.", 2);
        }

        var (server, serverProblem, serverCode) = ChooseServer(options);
        if (server is null)
        {
            return Fail(serverProblem!, serverCode, ["eolent login <Console address>"]);
        }

        if (options.DryRun)
        {
            steps.Add(new ReportStep("check", $"{server}: find the application {slug} (created when it does not exist)", "planned"));
            steps.Add(new ReportStep("run", $"set {setValues.Count} setting(s) and {secretNames.Count} secret(s)", "planned"));
            steps.Add(new ReportStep("run", "upload the source and start the deployment", "planned"));
            return (new Report("deploy", true, true, steps, null), 0);
        }

        string? token;
        try
        {
            token = await _store.TokenAsync(server, cancellationToken).ConfigureAwait(false);
        }
        catch (LoginException exception)
        {
            return Fail(exception.Message, 3, [$"eolent login {server}"]);
        }

        if (token is null)
        {
            return Fail($"Not signed in at {server}.", 3, [$"eolent login {server}"]);
        }

        var secretValues = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in secretNames)
        {
            var value = environment.Variable(name) is { Length: > 0 } fromEnvironment ? fromEnvironment : environment.ReadSecret(name);
            if (string.IsNullOrEmpty(value))
            {
                return Fail($"No value for the secret {name}: set the environment variable {name}, or run the command where someone can type it.", 2);
            }

            secretValues[name] = value;
        }

        var client = new ConsoleClient(environment.Http, server, token);
        try
        {
            return await RunWithClientAsync(options, client, slug, setValues, secretValues, packed, sha, steps, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException exception)
        {
            steps.Add(new ReportStep("check", server, "failed", exception.Message));
            return Fail($"{server} could not be reached ({exception.Message}). Run the same command again: nothing is repeated that is already done.", 1);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Fail($"{server} did not answer in time. Run the same command again: nothing is repeated that is already done.", 1);
        }
    }

    [GeneratedRegex("^[a-z][a-z0-9-]{0,38}[a-z0-9]$")]
    private static partial Regex ShortName();

    private static bool IsShortName(string name) => ShortName().IsMatch(name) && !name.StartsWith("xn--", StringComparison.Ordinal) && name is not ("console" or "www" or "api" or "internal");

    private static (string? Slug, string? Problem) ChooseApplication(DeployOptions options)
    {
        if (options.App is not null)
        {
            return IsShortName(options.App) ? (options.App, null) : (null, $"--app {options.App} is not a short name: 2 to 40 lower-case letters, digits and hyphens, starting with a letter, not ending with a hyphen, and not console, www, api or internal.");
        }

        var named = ReadManifest(options.Folder)?["hosting"]?["application"]?.GetValue<string>();
        if (named is not null)
        {
            return IsShortName(named) ? (named, null) : (null, $"eolent.json names the application \"{named}\" under hosting.application, which is not a short name. Fix it or pass --app.");
        }

        var folder = Path.GetFileName(Path.GetFullPath(options.Folder)).ToLowerInvariant();
        return IsShortName(folder) ? (folder, null) : (null, $"The folder name \"{folder}\" is not a short name, and the name of an application never changes, so none is chosen for you. Pass --app <short name>: 2 to 40 lower-case letters, digits and hyphens, starting with a letter.");
    }

    private static JsonNode? ReadManifest(string folder)
    {
        var path = Path.Combine(folder, "eolent.json");
        try
        {
            return File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static (IReadOnlyList<(string Name, string Value)> Settings, IReadOnlyList<string> Secrets, string? Problem) ReadValues(DeployOptions options)
    {
        var settings = new List<(string, string)>();
        foreach (var text in options.Settings)
        {
            var eq = text.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0)
            {
                return ([], [], $"--set {text} is not NAME=value.");
            }

            settings.Add((text[..eq], text[(eq + 1)..]));
        }

        var duplicates = settings.Select(static s => s.Item1).Concat(options.Secrets).GroupBy(static n => n, StringComparer.Ordinal).FirstOrDefault(static g => g.Count() > 1);
        return duplicates is null ? (settings, options.Secrets, null) : ([], [], $"{duplicates.Key} is named twice: a name is a setting or a secret, once.");
    }

    private (string? Server, string? Problem, int Code) ChooseServer(DeployOptions options)
    {
        var named = options.Server ?? (environment.Variable("EOLENT_SERVER") is { Length: > 0 } fromEnvironment ? fromEnvironment : null);
        if (named is not null)
        {
            try
            {
                var address = CredentialStore.Normalize(named);
                DeviceLogin.RequireSecure(address);
                return (address, null, 0);
            }
            catch (LoginException exception)
            {
                return (null, exception.Message, 2);
            }
        }

        try
        {
            var all = _store.All();
            return all.Count switch
            {
                1 => (all[0].Server, null, 0),
                0 when environment.Variable("EOLENT_TOKEN") is { Length: > 0 } => (null, "Name the Console with --server or the variable EOLENT_SERVER.", 2),
                0 => (null, "Not signed in. Run `eolent login <Console address>`.", 3),
                _ => (null, "Signed in at several Consoles (" + string.Join(", ", all.Select(static l => l.Server)) + "): name one with --server or the variable EOLENT_SERVER.", 2),
            };
        }
        catch (LoginException exception)
        {
            return (null, exception.Message, 3);
        }
    }

    private async Task<(Report, int)> RunWithClientAsync(
        DeployOptions options, ConsoleClient client, string slug, IReadOnlyList<(string Name, string Value)> settings, IReadOnlyDictionary<string, string> secrets, PackedSource packed, string sha, List<ReportStep> steps, CancellationToken token)
    {
        (Report, int) Fail(string message, int code, string[]? next = null, IReadOnlyDictionary<string, string>? data = null)
            => (new Report("deploy", false, false, steps, message, next) { Data = data }, code);
        (Report, int) Refused(ConsoleAnswer answer, string what)
        {
            steps.Add(new ReportStep("run", what, "failed", answer.Message));
            return answer.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                ? Fail(answer.Status == HttpStatusCode.Unauthorized ? "The Console did not accept the sign-in. Sign in again." : "You are not allowed to do this at the Console: " + answer.Message, 3, ["eolent login <Console address>"])
                : Fail(answer.Message, 1);
        }

        // The application.
        var list = await client.GetAsync("/api/v1/applications?limit=200&q=" + Uri.EscapeDataString(slug), token).ConfigureAwait(false);
        if (!list.Success)
        {
            return Refused(list, "find the application " + slug);
        }

        var found = list.Body?.GetProperty("items").EnumerateArray().FirstOrDefault(i => i.GetProperty("slug").GetString() == slug);
        string applicationId;
        if (found is { ValueKind: JsonValueKind.Object } existing)
        {
            applicationId = existing.GetProperty("id").GetString()!;
            steps.Add(new ReportStep("check", "application " + slug, "skipped", "it exists"));
        }
        else
        {
            if (options.NoCreate)
            {
                return Fail($"There is no application {slug} at this Console, and --no-create is set.", 1);
            }

            var manifest = ReadManifest(options.Folder);
            var body = new Dictionary<string, object?>
            {
                ["name"] = manifest?["name"]?.GetValue<string>() is { Length: > 0 } name ? name : slug,
                ["slug"] = slug,
                ["tenancyMode"] = manifest?["tenancy"]?.GetValue<string>()?.ToLowerInvariant() switch { "multi" => "Multi", "single" => "Single", _ => null },
                ["signInMode"] = manifest?["auth"]?.GetValue<string>()?.ToLowerInvariant() switch { "own" => "Own", "oidc" => "Oidc", _ => null },
            };
            var created = await client.JsonAsync(HttpMethod.Post, "/api/v1/applications", body.Where(static p => p.Value is not null).ToDictionary(static p => p.Key, static p => p.Value), Guid.NewGuid().ToString("N"), null, token).ConfigureAwait(false);
            if (!created.Success)
            {
                return Refused(created, "create the application " + slug);
            }

            applicationId = created.Text("id")!;
            steps.Add(new ReportStep("run", "create the application " + slug, "done", "the name never changes"));
        }

        var root = $"/api/v1/applications/{applicationId}";

        // Settings and secrets: what the person gave, added or changed.
        foreach (var (kind, values) in new[] { ("settings", settings.ToDictionary(static s => s.Name, static s => s.Value)), ("secrets", secrets.ToDictionary(static s => s.Key, static s => s.Value)) })
        {
            if (values.Count == 0)
            {
                continue;
            }

            var have = await client.GetAsync($"{root}/{kind}", token).ConfigureAwait(false);
            if (!have.Success)
            {
                return Refused(have, "read the " + kind);
            }

            foreach (var (name, value) in values)
            {
                var item = have.Body?.GetProperty("items").EnumerateArray().FirstOrDefault(i => i.GetProperty("name").GetString() == name);
                var secret = kind == "secrets";
                if (!secret && item is { ValueKind: JsonValueKind.Object } same && same.GetProperty("value").GetString() == value)
                {
                    steps.Add(new ReportStep("check", $"setting {name}", "skipped", "already has this value"));
                    continue;
                }

                var answer = item is { ValueKind: JsonValueKind.Object } present
                    ? await client.JsonAsync(HttpMethod.Patch, $"{root}/{kind}/{present.GetProperty("id").GetString()}", new { value }, null, present.GetProperty("version").GetString(), token).ConfigureAwait(false)
                    : await client.JsonAsync(HttpMethod.Post, $"{root}/{kind}", new { name, value }, null, null, token).ConfigureAwait(false);
                if (!answer.Success)
                {
                    return Refused(answer, $"{(secret ? "secret" : "setting")} {name}");
                }

                steps.Add(new ReportStep("run", $"{(secret ? "secret" : "setting")} {name}", "done"));
            }
        }

        // The source.
        var upload = await client.SendAsync(HttpMethod.Post, $"{root}/uploads", Gzip(packed.Archive), null, null, token).ConfigureAwait(false);
        if (!upload.Success)
        {
            return Refused(upload, "upload the source");
        }

        var uploadId = upload.Text("id")!;
        steps.Add(new ReportStep("run", "upload the source", "done", upload.Status == HttpStatusCode.OK ? "the Console already had this exact source" : $"{packed.Archive.Length / 1024} KB, sha256 {sha[..12]}"));
        if (upload.Body is { } uploaded && uploaded.TryGetProperty("unusedFiles", out var unused) && unused.GetArrayLength() > 0)
        {
            steps.Add(new ReportStep("check", "files the build does not use", "done", string.Join(", ", unused.EnumerateArray().Select(static u => u.GetString()))));
        }

        // The deployment.
        var started = await client.JsonAsync(HttpMethod.Post, $"{root}/deployments", new { uploadId, confirmMigrations = options.ConfirmMigrations }, Guid.NewGuid().ToString("N"), null, token).ConfigureAwait(false);
        if (!started.Success)
        {
            if (started.Code == "Applications.Deployments.SettingsMissing")
            {
                var names = started.Text("names") ?? "some settings";
                steps.Add(new ReportStep("run", "start the deployment", "failed", $"settings are missing: {names}"));
                return Fail($"The application needs values for: {names}. Run the command again with --set NAME=value for a setting, or --secret NAME for a secret.", 1, [$"eolent deploy --app {slug} --set {names.Split(',')[0].Trim()}=<value>"], new Dictionary<string, string> { ["failureCode"] = started.Code, ["missing"] = names });
            }

            return Refused(started, "start the deployment");
        }

        var deploymentId = started.Text("id")!;
        var release = started.Body?.TryGetProperty("release", out var number) == true ? number.ToString() : "?";
        steps.Add(new ReportStep("run", $"start the deployment of release {release}", "done", "id " + deploymentId));
        if (options.NoWait)
        {
            return (new Report("deploy", true, false, steps, null) { Data = new Dictionary<string, string> { ["deploymentId"] = deploymentId, ["application"] = slug } }, 0);
        }

        return await FollowAsync(options, client, root, deploymentId, slug, steps, token).ConfigureAwait(false);
    }

    private async Task<(Report, int)> FollowAsync(DeployOptions options, ConsoleClient client, string root, string deploymentId, string slug, List<ReportStep> steps, CancellationToken token)
    {
        var deadline = environment.Now() + options.Timeout;
        var shown = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            var answer = await client.GetAsync($"{root}/deployments/{deploymentId}", token).ConfigureAwait(false);
            if (!answer.Success)
            {
                steps.Add(new ReportStep("check", "follow the deployment", "failed", answer.Message));
                return (new Report("deploy", false, false, steps, "The deployment could not be followed: " + answer.Message + $" It may still be running at the Console (id {deploymentId}).") { Data = new Dictionary<string, string> { ["deploymentId"] = deploymentId } }, answer.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ? 3 : 1);
            }

            var body = answer.Body!.Value;
            if (body.TryGetProperty("steps", out var list))
            {
                foreach (var step in list.EnumerateArray())
                {
                    var name = step.GetProperty("step").GetString()!;
                    if (shown.Add(name))
                    {
                        environment.Prompt.WriteLine("  " + name);
                    }
                }
            }

            var state = answer.Text("state");
            if (state is "Succeeded" or "Failed" or "Cancelled" or "Superseded")
            {
                var data = new Dictionary<string, string> { ["deploymentId"] = deploymentId, ["application"] = slug, ["state"] = state };
                foreach (var key in new[] { "step", "failureCode", "logTail", "address" })
                {
                    if (answer.Text(key) is { Length: > 0 } text)
                    {
                        data[key] = text;
                    }
                }

                var restored = body.TryGetProperty("restoredPrevious", out var r) && r.ValueKind == JsonValueKind.True;
                if (state == "Succeeded")
                {
                    steps.Add(new ReportStep("run", "deployment", "done", data.TryGetValue("address", out var address) ? "online at " + (address.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || address.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? address : "https://" + address) : "online"));
                    var recorded = RecordApplication(options.Folder, slug);
                    if (recorded)
                    {
                        steps.Add(new ReportStep("edit", Path.Combine(options.Folder, "eolent.json"), "done", "hosting.application names the application, so the next deploy needs no --app"));
                    }

                    return (new Report("deploy", true, false, steps, null) { Data = data }, 0);
                }

                var where = data.TryGetValue("step", out var failedStep) ? $" at the step {failedStep}" : string.Empty;
                var code = data.TryGetValue("failureCode", out var failure) ? $" ({failure})" : string.Empty;
                steps.Add(new ReportStep("run", "deployment", "failed", $"{state}{where}{code}" + (restored ? "; the previous release is running again" : string.Empty) + (data.TryGetValue("logTail", out var tail) ? "\n" + tail : string.Empty)));
                return (new Report("deploy", false, false, steps, $"The deployment {state.ToLowerInvariant()}{where}{code}. The end of its log is above and in data.logTail: fix the cause and run `eolent deploy` again.") { Data = data }, 1);
            }

            if (environment.Now() + Poll > deadline)
            {
                steps.Add(new ReportStep("check", "deployment", "failed", $"still {state?.ToLowerInvariant()} after {options.Timeout.TotalMinutes.ToString("0", CultureInfo.InvariantCulture)} minutes"));
                return (new Report("deploy", false, false, steps, $"The deployment is still running at the Console after the time allowed (id {deploymentId}); it is not stopped.") { Data = new Dictionary<string, string> { ["deploymentId"] = deploymentId, ["state"] = state ?? "unknown" } }, 1);
            }

            await environment.Delay(Poll, token).ConfigureAwait(false);
        }
    }

    private static ByteArrayContent Gzip(byte[] archive)
    {
        var content = new ByteArrayContent(archive);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/gzip");
        return content;
    }

    private static bool RecordApplication(string folder, string slug)
    {
        var path = Path.Combine(folder, "eolent.json");
        try
        {
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject manifest || manifest["hosting"]?["application"] is not null)
            {
                return false;
            }

            var hosting = manifest["hosting"] as JsonObject ?? [];
            hosting["application"] = slug;
            manifest["hosting"] = hosting;
            File.WriteAllText(path, manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }
}
