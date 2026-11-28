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

    /// <summary>The arguments of <c>dotnet new eolent-web</c> for a web project in <paramref name="folder"/>.</summary>
    private static string[] WebTemplateArguments(string name, string folder, string? version)
    {
        var arguments = new List<string> { "new", "eolent-web", "-n", name, "-o", folder };
        if (version is not null)
        {
            arguments.AddRange(["--eolentVersion", version]);
        }

        return [.. arguments];
    }

    // A host made with --auth own (or changed as the guide says) wires AddEolentOwnTokens: the web project of the template signs in at an identity provider, which that host does not have.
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

        if (HostIssuesOwnTokens(root))
        {
            return OwnWithWeb;
        }

        if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any())
        {
            session.Fail($"{folder} exists, is not empty and is not a web project of Eolent; move it away or choose another folder.");
            return null;
        }

        await session.RunAsync(root, "dotnet", WebTemplateArguments(name, WebFolder, args.Get("eolentVersion"))).ConfigureAwait(false);
        if (session.Failed)
        {
            session.Hint("If the template is missing: dotnet new install Eolent.Templates");
            return null;
        }

        session.Next.Add("cd web && npm install && cp .env.example .env.local");
        session.Next.Add("eolent web sync");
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
        if (!await session.RunAsync(root, "dotnet", "run", "--project", host, "--", "--openapi=" + description).ConfigureAwait(false))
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
