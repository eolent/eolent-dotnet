using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Eolent.Cli;

public sealed partial class CliApp
{
    [GeneratedRegex("^[A-Za-z][A-Za-z0-9-]*$")]
    private static partial Regex HeaderName();

    private sealed record ClientRequest(string Module, string Service, string BaseAddressSetting, string? BaseAddress, string Auth, string Header)
    {
        /// <summary>The secret setting of the key (auth key or bearer) or the password (auth basic); null without a credential.</summary>
        public string? SecretSetting => Auth switch
        {
            "key" or "bearer" => $"{Module}.{Service}.ApiKey",
            "basic" => $"{Module}.{Service}.Password",
            _ => null,
        };

        /// <summary>The setting of the user (auth basic).</summary>
        public string? UserSetting => Auth == "basic" ? $"{Module}.{Service}.User" : null;

        /// <summary>The option of the registration that authenticates the calls (hub plan docs/plans/outgoing-client-auth.md), or null.</summary>
        public string? AuthenticationOption => Auth switch
        {
            "key" => $"OutgoingAuthentication.ApiKeyHeader({Service}Client.ApiKeySetting, \"{Header}\")",
            "bearer" => $"OutgoingAuthentication.Bearer({Service}Client.ApiKeySetting)",
            "basic" => $"OutgoingAuthentication.Basic({Service}Client.UserSetting, {Service}Client.PasswordSetting)",
            _ => null,
        };

        /// <summary>How the credential is sent, for descriptions.</summary>
        public string Sent => Auth switch
        {
            "key" => $"sent in the header {Header}",
            "bearer" => "sent as Authorization: Bearer",
            "basic" => "sent with the user as Authorization: Basic",
            _ => string.Empty,
        };
    }

    // eolent client add <Module> <Service> [--base-address <url>] [--auth none|key|bearer|basic] [--header <name>] [--prefix <Prefix>]
    private static string? ClientAdd(Session session, Args args)
    {
        var problem = Check(args, ["base-address", "auth", "header", "prefix"], 4);
        if (problem is not null)
        {
            return problem;
        }

        var module = args.Positional[2];
        var service = args.Positional[3];
        if (!PascalName().IsMatch(module) || !PascalName().IsMatch(service))
        {
            return "give the module and the service as one word each starting with a capital letter (letters and digits only), for example: eolent client add Rates Cnb";
        }

        var auth = args.Get("auth") ?? "none";
        if (auth is not ("none" or "key" or "bearer" or "basic"))
        {
            return "--auth is none (the default), key (an API key in a secret setting, sent as it is in a header), bearer (sent as Authorization: Bearer) or basic (a user and a secret password, sent as Authorization: Basic)";
        }

        var header = args.Get("header") ?? "X-Api-Key";
        if (!HeaderName().IsMatch(header) || (auth != "key" && args.Get("header") is not null))
        {
            return auth != "key" ? "--header belongs to --auth key" : "--header is an HTTP header name, for example X-Api-Key";
        }

        var baseAddress = args.Get("base-address");
        if (baseAddress is not null && (!Uri.TryCreate(baseAddress, UriKind.Absolute, out var parsed) || parsed.Scheme != Uri.UriSchemeHttps))
        {
            return "--base-address is an absolute https address, for example https://api.example.com/v1/ (it becomes the default of the base address setting)";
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
        var infrastructure = Path.Combine(moduleFolder, ns + ".Infrastructure");
        var missing = new[] { moduleClass, manifest }.FirstOrDefault(static p => !File.Exists(p))
            ?? new[] { application, infrastructure }.FirstOrDefault(static d => !Directory.Exists(d));
        if (missing is not null)
        {
            session.Fail($"{missing} does not exist: this does not look like a module made from the eolent-module template.");
            return null;
        }

        var request = new ClientRequest(module, service, $"{module}.{service}.BaseAddress", baseAddress, auth, header);

        // A setting of that name with another definition stops the command before anything is written.
        try
        {
            _ = AddClientSettings(File.ReadAllText(manifest), request);
        }
        catch (InvalidOperationException exception)
        {
            session.Fail(manifest + ": " + exception.Message);
            return null;
        }

        var external = prefix != "Eolent";
        var tests = Path.Combine(root, "tests", ns + ".Tests");
        var props = Path.Combine(root, "Directory.Packages.props");

        // An application of its own references Eolent.Kernel.Http without a version: central package management must name it, or the restore fails later. Checked before anything is written.
        if (external && !File.Exists(props))
        {
            session.Fail($"{props} does not exist: the application does not use central package management, so Eolent.Kernel.Http would have no version. Add the reference with its version by hand.");
            return null;
        }

        // Every edit that follows is tried on the current text first, so a file it cannot change stops the command before anything is written.
        System.Collections.Generic.List<string> projects = [Path.Combine(moduleFolder, $"{ns}.Infrastructure", $"{ns}.Infrastructure.csproj"), Path.Combine(moduleFolder, $"{ns}.Api", $"{ns}.Api.csproj")];
        var preChecks = projects.Select(project => (project, (Func<string, string>)(xml => AddKernelHttpReference(xml, external)))).ToList();
        if (external)
        {
            preChecks.Add((props, AddKernelHttpVersion));
        }

        preChecks.Add((moduleClass, code => AddClientRegistration(code, ns, service, request.AuthenticationOption)));
        foreach (var (path, edit) in preChecks)
        {
            if (!File.Exists(path))
            {
                session.Fail($"{path} does not exist: this does not look like a module made from the eolent-module template.");
                return null;
            }

            try
            {
                _ = edit(File.ReadAllText(path));
            }
            catch (InvalidOperationException exception)
            {
                session.Fail(path + ": " + exception.Message);
                return null;
            }
        }

        WriteOnce(session, Path.Combine(application, $"I{service}Client.cs"), ClientInterfaceCode(ns, request));
        WriteOnce(session, Path.Combine(infrastructure, $"{service}Client.cs"), ClientCode(ns, request));
        var testFile = Path.Combine(tests, $"{service}ClientTests.cs");
        if (Directory.Exists(tests))
        {
            WriteOnce(session, testFile, ClientTestCode(ns, request));
        }
        else
        {
            session.Skip("create", testFile, $"the module has no test project ({tests}): no test was written");
            session.Next.Add($"write a test of {service}Client against recorded answers (docs/integrations.md): the module has no test project at {tests}");
        }

        foreach (var project in projects)
        {
            session.Edit(project, "reference Eolent.Kernel.Http", xml => AddKernelHttpReference(xml, external));
        }

        if (external)
        {
            session.Edit(props, "the version of Eolent.Kernel.Http", AddKernelHttpVersion);
        }

        session.Edit(moduleClass, $"register the client {service}Client", code => AddClientRegistration(code, ns, service, request.AuthenticationOption));
        session.Edit(manifest, "the settings of the client" + (request.SecretSetting is null ? string.Empty : " and its credential"), json => AddClientSettings(json, request));
        if (session.Failed)
        {
            return null;
        }

        session.Next.Add($"write the calls of {service} in {Path.Combine(infrastructure, service + "Client.cs")} and its interface, with a test for each failure the caller must survive (docs/integrations.md)");
        session.Next.Add(baseAddress is null
            ? $"set the setting {request.BaseAddressSetting} (PUT /api/v1/host-settings/{request.BaseAddressSetting}), or run again with --base-address for its default"
            : $"a test or a staging deployment points the client elsewhere with the setting {request.BaseAddressSetting}");
        if (request.SecretSetting is not null)
        {
            var user = request.UserSetting is null ? string.Empty : $" and the user the setting {request.UserSetting}";
            session.Next.Add($"the credential is the secret setting {request.SecretSetting}{user}: an operator sets it (PUT /api/v1/settings/{request.SecretSetting}); it never goes into code or a configuration file. The kernel sends it ({request.Sent}) only to the base address; the client's code does not touch it");
        }

        session.Next.Add("dotnet restore, then commit the packages.lock.json files that change");
        return null;
    }

    private static void WriteOnce(Session session, string path, string content)
    {
        if (File.Exists(path))
        {
            session.Skip("create", path, "the file exists and is kept as it is");
        }
        else
        {
            session.WriteFile(path, content);
        }
    }

    /// <summary>Adds the reference to <c>Eolent.Kernel.Http</c>: a package reference in an application, a project reference in the repository of Eolent itself.</summary>
    internal static string AddKernelHttpReference(string xml, bool external)
    {
        ArgumentNullException.ThrowIfNull(xml);
        if (xml.Contains("Eolent.Kernel.Http", StringComparison.Ordinal))
        {
            return xml;
        }

        var line = external ? "    <PackageReference Include=\"Eolent.Kernel.Http\" />" : "    <ProjectReference Include=\"..\\..\\Eolent.Kernel.Http\\Eolent.Kernel.Http.csproj\" />";
        var anchor = xml.IndexOf("  <ItemGroup>", StringComparison.Ordinal);
        if (anchor < 0)
        {
            throw new InvalidOperationException("the project has no ItemGroup; add " + line.Trim() + " by hand.");
        }

        var end = xml.IndexOf('\n', anchor);
        return xml.Insert(end + 1, line + "\n");
    }

    /// <summary>Adds <c>Eolent.Kernel.Http</c> at the Eolent version to central package management, after the other Eolent packages.</summary>
    internal static string AddKernelHttpVersion(string xml)
    {
        ArgumentNullException.ThrowIfNull(xml);
        if (xml.Contains("\"Eolent.Kernel.Http\"", StringComparison.Ordinal))
        {
            return xml;
        }

        var lines = xml.Split('\n').ToList();
        var index = lines.FindLastIndex(static l => l.Contains("<PackageVersion Include=\"Eolent.", StringComparison.Ordinal));
        if (index < 0)
        {
            throw new InvalidOperationException("Directory.Packages.props names no Eolent package; add <PackageVersion Include=\"Eolent.Kernel.Http\" Version=\"$(EolentVersion)\" /> by hand.");
        }

        var indent = lines[index][..(lines[index].Length - lines[index].TrimStart().Length)];
        lines.Insert(index + 1, indent + "<PackageVersion Include=\"Eolent.Kernel.Http\" Version=\"$(EolentVersion)\" />");
        return string.Join('\n', lines);
    }

    /// <summary>Adds the registration of the typed client at the end of <c>ConfigureServices</c>, with its usings.</summary>
    internal static string AddClientRegistration(string code, string ns, string service, string? authentication = null)
    {
        ArgumentNullException.ThrowIfNull(code);
        var call = authentication is null
            ? $"services.AddEolentHttpClient<I{service}Client, {service}Client>({service}Client.Name, static o => o.BaseAddressSetting = {service}Client.BaseAddressSetting);"
            : $"services.AddEolentHttpClient<I{service}Client, {service}Client>({service}Client.Name, static o =>\n        {{\n            o.BaseAddressSetting = {service}Client.BaseAddressSetting;\n            o.Authentication = {authentication};\n        }});";
        if (code.Contains(call, StringComparison.Ordinal))
        {
            return code;
        }

        var signature = code.IndexOf("ConfigureServices(IServiceCollection services)", StringComparison.Ordinal);
        var end = signature < 0 ? -1 : code.IndexOf("\n    }\n", signature, StringComparison.Ordinal);
        if (end < 0)
        {
            throw new InvalidOperationException($"this does not look like the module class of the template; add {call} to ConfigureServices by hand.");
        }

        code = code.Insert(end, "\n        " + call);
        foreach (var using_ in new[] { "using Eolent.Kernel.Http;", $"using {ns}.Application;", $"using {ns}.Infrastructure;" })
        {
            if (code.Contains(using_ + "\n", StringComparison.Ordinal) || code.Contains(using_ + "\r\n", StringComparison.Ordinal))
            {
                continue;
            }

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

    /// <summary>Adds the base address setting (and the settings of the credential) to the manifest; a setting of that name with the same definition is left as it is.</summary>
    private static string AddClientSettings(string json, ClientRequest request)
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

        var wanted = new JsonArray();
        var address = new JsonObject
        {
            ["name"] = request.BaseAddressSetting,
            ["displayName"] = $"Address of {request.Service}",
            ["description"] = $"The base address of the outside service {request.Service}; a test or a staging deployment points the client elsewhere with it.",
            ["valueType"] = "string",
            ["scope"] = "tenant",
        };
        if (request.BaseAddress is not null)
        {
            address["default"] = request.BaseAddress;
        }

        wanted.Add(address);
        if (request.UserSetting is not null)
        {
            wanted.Add(new JsonObject
            {
                ["name"] = request.UserSetting,
                ["displayName"] = $"User at {request.Service}",
                ["description"] = $"The user the application signs in to {request.Service} with; its password is the secret setting {request.SecretSetting}.",
                ["valueType"] = "string",
                ["scope"] = "tenant",
            });
        }

        if (request.SecretSetting is not null)
        {
            wanted.Add(new JsonObject
            {
                ["name"] = request.SecretSetting,
                ["displayName"] = request.Auth == "basic" ? $"Password at {request.Service}" : $"API key of {request.Service}",
                ["description"] = $"The {(request.Auth == "basic" ? "password" : "API key")} of {request.Service}, {request.Sent} by the kernel to the base address only; encrypted, never returned by the API.",
                ["valueType"] = "secret",
                ["scope"] = "tenant",
            });
        }

        var settings = manifest["settings"] as JsonArray;
        var changed = false;
        foreach (var setting in wanted)
        {
            var name = setting!["name"]!.GetValue<string>();
            if (settings?.FirstOrDefault(s => s?["name"]?.GetValue<string>() == name) is { } existing)
            {
                if (!JsonNode.DeepEquals(existing, setting))
                {
                    throw new InvalidOperationException($"the setting {name} is already in module.json with another definition ({existing.ToJsonString()}); change it there by hand");
                }

                continue;
            }

            if (settings is null)
            {
                // The settings go before the entities (the order of the schema); rebuild the object to put them there.
                settings = [];
                var rebuilt = new JsonObject();
                var placed = false;
                foreach (var (key, value) in manifest.ToList())
                {
                    manifest.Remove(key);
                    if (!placed && key is "entities" or "events" or "jobs" or "operations" or "agentTools" or "errors" or "ui" or "localization")
                    {
                        rebuilt["settings"] = settings;
                        placed = true;
                    }

                    rebuilt[key] = value;
                }

                if (!placed)
                {
                    rebuilt["settings"] = settings;
                }

                manifest = rebuilt;
            }

            settings.Add(setting.DeepClone());
            changed = true;
        }

        if (!changed)
        {
            return json;
        }

        var text = manifest.ToJsonString(JobManifestJson);
        return json.EndsWith('\n') ? text + "\n" : text;
    }

    private static string ClientInterfaceCode(string ns, ClientRequest request) => $$"""
        using System.Threading;
        using System.Threading.Tasks;

        namespace {{ns}}.Application;

        /// <summary>
        /// The outside service {{request.Service}} as the module uses it (docs/integrations.md). The implementation is in the Infrastructure layer; replace the sample call with the calls the module
        /// needs, each returning the module's own types, never the service's wire format.
        /// A call that fails throws <c>OutgoingCallException</c> (<c>Eolent.Kernel.Outgoing</c>, in the core kernel): the client lets it through, and the use case catches it and switches on its
        /// <c>Kind</c>. <c>NoAnswer</c>: the service may have done the work, so check its state later; <c>Refused</c>: it did not (the status is on the exception); <c>NotConfigured</c> and
        /// <c>CircuitOpen</c>: nothing was sent.
        /// </summary>
        public interface I{{request.Service}}Client
        {
            /// <summary>Reads <paramref name="path"/> (relative to the base address) and returns the body. A sample call: replace it.</summary>
            Task<string> GetTextAsync(string path, CancellationToken cancellationToken);
        }

        """.Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string ClientCode(string ns, ClientRequest request)
    {
        var constants = request.Auth switch
        {
            "key" or "bearer" => $"\n\n    /// <summary>The secret setting with the API key; the kernel sends it ({request.Sent}) to the base address only.</summary>\n    public const string ApiKeySetting = \"{request.SecretSetting}\";",
            "basic" => $"\n\n    /// <summary>The setting with the user; the kernel sends it with the password ({request.Sent}) to the base address only.</summary>\n    public const string UserSetting = \"{request.UserSetting}\";\n\n    /// <summary>The secret setting with the password.</summary>\n    public const string PasswordSetting = \"{request.SecretSetting}\";",
            _ => string.Empty,
        };
        var credential = request.SecretSetting is null ? string.Empty : "\n/// The credential is added by the kernel (the registration's <c>Authentication</c> option): this code never reads or sends it.";
        return $$"""
            using System;
            using System.Net.Http;
            using System.Threading;
            using System.Threading.Tasks;
            using Eolent.Kernel.Http;
            using {{ns}}.Application;

            namespace {{ns}}.Infrastructure;

            /// <summary>
            /// The client of {{request.Service}}, registered with <c>AddEolentHttpClient</c>: timeouts, retries of safe calls, a circuit breaker and logs without headers come from there (docs/integrations.md).
            /// The base address is the setting <c>{{request.BaseAddressSetting}}</c>, read for each request.{{credential}}
            /// </summary>
            public sealed class {{request.Service}}Client(HttpClient http) : I{{request.Service}}Client
            {
                /// <summary>The client's name in logs and metrics.</summary>
                public const string Name = "{{request.Module}}.{{request.Service}}";

                /// <summary>The setting with the base address.</summary>
                public const string BaseAddressSetting = "{{request.BaseAddressSetting}}";{{constants}}

                /// <inheritdoc />
                public async Task<string> GetTextAsync(string path, CancellationToken cancellationToken)
                {
                    ArgumentException.ThrowIfNullOrEmpty(path);
                    using var request = new HttpRequestMessage(HttpMethod.Get, path);
                    using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                    // An answer that is not a success is an OutgoingCallException of the kind Refused, with the status and the start of the body: let it through to the use case (docs/integrations.md).
                    await response.EnsureSuccessOrThrowAsync(cancellationToken).ConfigureAwait(false);
                    return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            """.Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    private static string ClientTestCode(string ns, ClientRequest request)
    {
        var create = $"new {request.Service}Client(http)";
        return $$"""
            using System;
            using System.Collections.Concurrent;
            using System.Net;
            using System.Net.Http;
            using System.Threading;
            using System.Threading.Tasks;
            using Eolent.Kernel.Outgoing;
            using {{ns}}.Infrastructure;

            namespace {{ns}}.Tests;

            /// <summary>
            /// The client of {{request.Service}} against recorded answers (docs/integrations.md): one test for each answer the module must handle. Put real answers of the service (without personal data
            /// or credentials) into the stub; the resilience pipeline is tested in Eolent.Kernel.Http, so these tests call the client on a plain HttpClient.
            /// </summary>
            public sealed class {{request.Service}}ClientTests
            {
                /// <summary>Answers each request with the next recorded answer and keeps the requests.</summary>
                private sealed class Recorded(params (HttpStatusCode Status, string Body)[] answers) : HttpMessageHandler
                {
                    private int _next;

                    public ConcurrentQueue<HttpRequestMessage> Requests { get; } = new();

                    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                    {
                        Requests.Enqueue(request);
                        var (status, body) = answers[Math.Min(Interlocked.Increment(ref _next) - 1, answers.Length - 1)];
                        return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
                    }
                }

                [Fact]
                public async Task A_recorded_answer_is_read()
                {
                    var stub = new Recorded((HttpStatusCode.OK, "recorded body"));
                    using var http = new HttpClient(stub) { BaseAddress = new Uri("https://service.test/") };

                    var body = await {{create}}.GetTextAsync("status", CancellationToken.None);

                    Assert.Equal("recorded body", body);
                    Assert.Equal("https://service.test/status", Assert.Single(stub.Requests).RequestUri!.ToString());
                }

                [Fact]
                public async Task A_failing_answer_is_an_error_the_caller_sees()
                {
                    var stub = new Recorded((HttpStatusCode.ServiceUnavailable, string.Empty));
                    using var http = new HttpClient(stub) { BaseAddress = new Uri("https://service.test/") };

                    var failure = await Assert.ThrowsAsync<OutgoingCallException>(() => {{create}}.GetTextAsync("status", CancellationToken.None));
                    Assert.Equal(OutgoingCallFailureKind.Refused, failure.Kind);
                    Assert.Equal(HttpStatusCode.ServiceUnavailable, failure.StatusCode);
                }
            }

            """.Replace("\r\n", "\n", StringComparison.Ordinal);
    }
}
