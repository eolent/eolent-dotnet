using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Cli.Hosting;

/// <summary><c>eolent login &lt;console&gt;</c>, <c>eolent login status</c> and <c>eolent logout [&lt;console&gt;]</c>: who the command line is signed in as, and where (B8a).</summary>
public sealed class LoginCommands(HostingEnvironment environment)
{
    private readonly CredentialStore _store = new(environment);

    /// <summary>Signs in at a Console.</summary>
    public async Task<Report> LoginAsync(string server, bool dryRun, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);
        server = CredentialStore.Normalize(server);
        var credentials = Path.Combine(environment.HomeFolder, "credentials.json");
        if (dryRun)
        {
            return new Report("login", true, true,
            [
                new ReportStep("check", server + "/api/v1/cli/configuration", "planned"),
                new ReportStep("run", "sign in at the identity provider with the device flow (a code and an address are shown)", "planned"),
                new ReportStep("edit", credentials, "planned"),
            ], null);
        }

        var steps = new List<ReportStep>();
        try
        {
            var login = await DeviceLogin.RunAsync(environment, server, cancellationToken).ConfigureAwait(false);
            steps.Add(new ReportStep("check", server + "/api/v1/cli/configuration", "done"));
            steps.Add(new ReportStep("run", "sign in at the identity provider with the device flow", "done"));
            _store.Save(login);
            steps.Add(new ReportStep("edit", credentials, "done", "readable by you alone; renewed without asking until the provider ends it"));
            return new Report("login", true, false, steps, null, ["eolent deploy"]);
        }
        catch (LoginException exception)
        {
            steps.Add(new ReportStep("run", "sign in at " + server, "failed", exception.Message));
            return new Report("login", false, false, steps, exception.Message);
        }
        catch (HttpRequestException exception)
        {
            var message = $"{server} could not be reached ({exception.Message}).";
            steps.Add(new ReportStep("check", server, "failed", message));
            return new Report("login", false, false, steps, message);
        }
    }

    /// <summary>What the command line is signed in to (the tool server's <c>login_status</c>).</summary>
    public Report Status()
    {
        try
        {
            var all = _store.All();
            var now = environment.Now();
            var steps = all.Select(l => new ReportStep(
                "check",
                l.Server,
                "done",
                l.ExpiresAt > now ? "signed in; the access token ends " + l.ExpiresAt.ToString("u", CultureInfo.InvariantCulture) + (l.RefreshToken is null ? " (no refresh token: sign in again then)" : ", renewed when used") : "the access token has ended" + (l.RefreshToken is null ? ": sign in again" : "; renewed when used")))
                .ToList();
            if (environment.Variable("EOLENT_TOKEN") is { Length: > 0 })
            {
                steps.Add(new ReportStep("check", "EOLENT_TOKEN", "done", "set: it is used instead of a stored sign-in"));
            }

            return new Report("login status", true, false, steps, all.Count == 0 && steps.Count == 0 ? "Not signed in. Run `eolent login <console address>`." : null, all.Count == 0 && steps.Count == 0 ? ["eolent login <console address>"] : null);
        }
        catch (LoginException exception)
        {
            return new Report("login status", false, false, [], exception.Message);
        }
    }

    /// <summary>Forgets the sign-in at a Console, or at the only one there is.</summary>
    public Report Logout(string? server, bool dryRun)
    {
        try
        {
            var all = _store.All();
            var target = server is not null ? CredentialStore.Normalize(server) : all.Count == 1 ? all[0].Server : null;
            if (target is null)
            {
                return new Report("logout", false, dryRun, [], all.Count == 0 ? "Not signed in anywhere." : "Signed in at several Consoles: give the address of the one to leave (" + string.Join(", ", all.Select(static l => l.Server)) + ").");
            }

            var credentials = Path.Combine(environment.HomeFolder, "credentials.json");
            if (_store.Find(target) is null)
            {
                return new Report("logout", true, dryRun, [new ReportStep("edit", credentials, "skipped", "not signed in at " + target)], null);
            }

            if (dryRun)
            {
                return new Report("logout", true, true, [new ReportStep("edit", credentials, "planned", "forget the sign-in at " + target)], null);
            }

            _ = _store.Remove(target);
            return new Report("logout", true, false, [new ReportStep("edit", credentials, "done", "forgot the sign-in at " + target + " (the tokens at the provider are not revoked)")], null);
        }
        catch (LoginException exception)
        {
            return new Report("logout", false, dryRun, [], exception.Message);
        }
    }
}
