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

    /// <summary>The arguments of <c>dotnet new eolent-web</c> for a web project in <paramref name="folder"/>; <paramref name="own"/> is a host that issues its own tokens: the project signs in with a password form.</summary>
    private static string[] WebTemplateArguments(string name, string folder, string? version, bool own = false)
    {
        var arguments = new List<string> { "new", "eolent-web", "-n", name, "-o", folder };
        if (version is not null)
        {
            arguments.AddRange(["--eolentVersion", version]);
        }

        if (own)
        {
            arguments.AddRange(["--auth", "own"]);
        }

        return [.. arguments];
    }

    // A host made with --auth own (or changed as the guide says) wires AddEolentOwnTokens: its web project signs in with a password form, not at an identity provider, which that host does not have.
    private static bool HostIssuesOwnTokens(string root)
        => Directory.Exists(Path.Combine(root, "src")) && Directory.EnumerateFiles(Path.Combine(root, "src"), "Program.cs", SearchOption.AllDirectories).Any(static p => IssuesOwnTokens(File.ReadAllText(p)));

    // The source of the template itself (a test, a copy before `dotnet new` ran) has the call inside a conditional block of the template engine: that is not a host.
    private static bool IssuesOwnTokens(string program)
        => program.Contains("AddEolentOwnTokens(", StringComparison.Ordinal) && !program.Contains("#if (AuthOwn)", StringComparison.Ordinal);

    private static async Task<string?> WebAddAsync(Session session, Args args)
    {
        var problem = Check(args, ["eolentVersion"], 2);
        if (problem is not null)
        {
            return problem;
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
        await session.RunAsync(root, "dotnet", WebTemplateArguments(name, WebFolder, args.Get("eolentVersion"), own)).ConfigureAwait(false);
        if (session.Failed)
        {
            session.Hint("If the template is missing: dotnet new install Eolent.Templates");
            return null;
        }

        session.Next.Add(own ? "cd web && npm install" : "cd web && npm install && cp .env.example .env.local   (the settings of your identity provider; for the reference provider the web-env.sh of its folder writes the file: see deploy/reference-idp/README.md of the eolent-dotnet clone)");
        session.Next.Add("eolent web sync");
        if (own)
        {
            session.Next.Add("write the login (POST /api/v1/login) and the access endpoint (app.MapEolentAccess) of your host; COMPOSE_PROFILES=web in deploy/.env serves the web project");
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

        var description = Path.Combine(web, "openapi", "v1.json");
        // `dotnet run` without a launch profile is a Production run, and a host that issues its own tokens refuses to start in Production without a real signing key: the description does not depend on the environment, so it is asked for in Development.
        var described = HostIssuesOwnTokens(root)
            ? await session.RunWithEnvironmentAsync(root, "dotnet", new Dictionary<string, string> { ["ASPNETCORE_ENVIRONMENT"] = "Development" }, "run", "--project", host, "--", "--openapi=" + description).ConfigureAwait(false)
            : await session.RunAsync(root, "dotnet", "run", "--project", host, "--", "--openapi=" + description).ConfigureAwait(false);
        if (!described)
        {
            session.Hint("The host must build and start far enough to describe its API; fix its build first.");
            return null;
        }

        if (await session.RunAsync(web, "npm", "run", "api:generate").ConfigureAwait(false))
        {
            session.Next.Add("cd web && npm run typecheck");
        }

        return null;
    }
}
