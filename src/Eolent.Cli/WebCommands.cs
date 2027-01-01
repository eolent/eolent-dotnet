using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Eolent.Cli;

/// <summary>The web project of an application (docs/plans/entity-add-ui.md): <c>eolent new --web</c>, <c>eolent web add</c> and <c>eolent web sync</c>.</summary>
public sealed partial class CliApp
{
    /// <summary>The folder of the web project in the solution folder.</summary>
    internal const string WebFolder = "web";

    /// <summary>The name of an application, from the solution file in its folder (<c>Acme.slnx</c> is <c>Acme</c>).</summary>
    internal static string? ApplicationName(string root)
        => Directory.EnumerateFiles(root).Where(static f => f.EndsWith(".slnx", StringComparison.Ordinal) || f.EndsWith(".sln", StringComparison.Ordinal))
            .Select(Path.GetFileNameWithoutExtension).FirstOrDefault();

    /// <summary>The address of the host in development that a new web project's development server passes the API to (the port of the template's host).</summary>
    internal const string DevelopmentApiUrl = "http://localhost:5000";

    /// <summary>
    /// Writes the web project into <c>web/</c> of the application in <paramref name="folder"/> with <c>@eolent/web add</c> (docs/plans/web-delegation.md); <paramref name="auth"/> is its sign-in: <c>own</c> for a host that
    /// issues its own tokens (a password form), <c>proxy</c> behind a proxy that signs people in and adds the token, <c>oidc</c> at an identity provider.
    /// </summary>
    private static Task<bool> AddWebProjectAsync(Session session, string folder, string name, string version, string auth)
        => WebTool.RunAsync(session, folder, version, "add", "--name", name, "--eolent-version", version, "--api-url", DevelopmentApiUrl, "--auth", auth);

    /// <summary>What the sign-in of a host with its own tokens still needs: the login, which is the application's own, and the access endpoint where the host has none.</summary>
    private static void AddOwnSignInNext(Session session, string? program)
    {
        session.Next.Add("write the login, POST /api/v1/login, in your host: your accounts and passwords, so it is yours to write (docs/agents/web-project.md, \"What the host must have\"); COMPOSE_PROFILES=web in deploy/.env serves the web project");
        if (program is not null && HostWiring.NeedsAccessEndpoint(program))
        {
            session.Next.Add("the host has no access endpoint (GET /api/v1/me/access), which the web project asks after the sign-in: `eolent module add` writes it with your first module; in an application that has modules, add app.MapEolentAccess(\"<module>\") to Program.cs and the operation <module>MeAccessGet to that module's module.json");
        }
    }

    // A host made with --auth own (or changed as the guide says) wires AddEolentOwnTokens: its web project signs in with a password form, not at an identity provider, which that host does not have.
    private static bool HostIssuesOwnTokens(string root)
        => Directory.Exists(Path.Combine(root, "src")) && Directory.EnumerateFiles(Path.Combine(root, "src"), "Program.cs", SearchOption.AllDirectories).Any(static p => IssuesOwnTokens(File.ReadAllText(p)));

    // The source of the template itself (a test, a copy before `dotnet new` ran) has the call inside a conditional block of the template engine: that is not a host.
    private static bool IssuesOwnTokens(string program)
        => program.Contains("AddEolentOwnTokens(", StringComparison.Ordinal) && !program.Contains("#if (AuthOwn)", StringComparison.Ordinal);

    private static async Task<string?> WebAddAsync(Session session, Args args)
    {
        var problem = Check(args, ["eolentVersion", "auth"], 2);
        if (problem is not null)
        {
            return problem;
        }

        // A host with its own tokens is found in its code; one behind a proxy looks like any host of an identity provider, so the person says so.
        var asked = args.Get("auth");
        if (asked is not (null or "oidc" or "proxy"))
        {
            return "--auth is oidc (sign in at the identity provider, the default) or proxy (your proxy in front of the application signs people in); a host that issues its own tokens is found by itself";
        }

        var root = HostWiring.FindRoot(session.WorkingDirectory);
        var name = root is null ? null : ApplicationName(root);
        if (root is null || name is null)
        {
            return "no solution file found here or above; run the command inside an application (eolent new)";
        }

        var folder = Path.Combine(root, WebFolder);
        if (File.Exists(Path.Combine(folder, "package.json")))
        {
            session.Skip("check", folder, "the web project already exists");
            return null;
        }

        if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any())
        {
            session.Fail($"{folder} exists, is not empty and is not a web project of Eolent; move it away or choose another folder.");
            return null;
        }

        var own = HostIssuesOwnTokens(root);
        if (own && asked is not null)
        {
            session.Fail("this host issues its own tokens (AddEolentOwnTokens): its web project signs in with a password form, so leave out --auth. A host of an identity provider or behind a proxy verifies their tokens instead.");
            return null;
        }

        var auth = own ? "own" : asked ?? "oidc";
        var version = args.Get("eolentVersion") ?? WebTool.ApplicationVersion(root);
        if (auth == "proxy" && WebTool.ProxyProblem(version) is { } proxyProblem)
        {
            session.Fail(proxyProblem);
            return null;
        }

        if (!session.DryRun && await WebTool.ProblemAsync(session, root, version).ConfigureAwait(false) is { } webProblem)
        {
            session.Fail(webProblem);
            return null;
        }

        if (!await AddWebProjectAsync(session, root, name, version, auth).ConfigureAwait(false))
        {
            return null;
        }

        session.Next.Add(auth switch
        {
            "own" => "cd web && npm install",
            "proxy" => "cd web && npm install   (the proxy's login and logout pages are /login and /logout; .env.example says how to change them)",
            _ => "cd web && npm install && cp .env.example .env.local   (the settings of your identity provider; for the reference provider the web-env.sh of its folder writes the file: see deploy/reference-idp/README.md of the eolent-dotnet clone)",
        });
        session.Next.Add("eolent web sync");
        if (own)
        {
            var host = HostWiring.FindHostProject(root, out _);
            AddOwnSignInNext(session, host is null ? null : Path.Combine(Path.GetDirectoryName(host)!, "Program.cs"));
        }
        else if (auth == "proxy")
        {
            session.Next.Add("set Authentication:Authority and Authentication:Audience of the host to your proxy's issuer and audience, and put the proxy in front of the web project and the host (the hub's guide \"Using your company's sign-in and permission services\")");
        }

        return null;
    }

    private static async Task<string?> WebSyncAsync(Session session, Args args)
    {
        var problem = Check(args, ["host"], 2);
        if (problem is not null)
        {
            return problem;
        }

        var root = HostWiring.FindRoot(session.WorkingDirectory);
        if (root is null)
        {
            return "no solution file found here or above; run the command inside an application (eolent new)";
        }

        var web = Path.Combine(root, WebFolder);
        if (!File.Exists(Path.Combine(web, "package.json")))
        {
            session.Fail($"there is no web project at {web}. Create it with `eolent web add` (or `eolent new <Name> --web`).");
            return null;
        }

        var host = FindHost(session, args);
        if (host is null)
        {
            return null;
        }

        // The host writes its OpenAPI description and exits (it needs no database), then the types of the typed client are generated from it. Both steps need what they need; a missing one is said, not guessed.
        if (!session.DryRun && !Directory.Exists(Path.Combine(web, "node_modules", "openapi-typescript")))
        {
            session.Fail($"the web project has no installed dependencies: run `npm install` in {web}, then `eolent web sync` again.");
            return null;
        }

        // Node and the version first: nothing is written (not even the host's description) when @eolent/web cannot run.
        if (!session.DryRun && await WebTool.ProblemAsync(session, root, WebTool.ApplicationVersion(root)).ConfigureAwait(false) is { } nodeProblem)
        {
            session.Fail(nodeProblem);
            return null;
        }

        // The host writes the description outside the web project; @eolent/web sync copies it to web/openapi/v1.json and generates the typed client from it.
        var description = Path.Combine(root, "obj", "eolent", "openapi.v1.json");
        if (!session.DryRun)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(description)!);
        }
        // `dotnet run` without a launch profile is a Production run, and a host that issues its own tokens refuses to start in Production without a real signing key: the description does not depend on the environment, so it is asked for in Development.
        var described = HostIssuesOwnTokens(root)
            ? await session.RunWithEnvironmentAsync(root, "dotnet", new Dictionary<string, string> { ["ASPNETCORE_ENVIRONMENT"] = "Development" }, "run", "--project", host, "--", "--openapi=" + description).ConfigureAwait(false)
            : await session.RunAsync(root, "dotnet", "run", "--project", host, "--", "--openapi=" + description).ConfigureAwait(false);
        if (!described)
        {
            session.Hint("The host must build and start far enough to describe its API; fix its build first.");
            return null;
        }

        if (await WebTool.RunAsync(session, root, WebTool.ApplicationVersion(root), "sync", "--openapi", description, "--web", web).ConfigureAwait(false))
        {
            await AddImportButtonsAsync(session, root).ConfigureAwait(false);
            // A button that could not be written is an error: no next step reads as if all went well.
            if (!session.Failed)
            {
                session.Next.Add("cd web && npm run typecheck");
            }
        }

        return null;
    }
}
