using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Cli.Hosting;

/// <summary>
/// What the commands that talk to a Console (<c>login</c>, <c>logout</c>, <c>deploy</c>) reach outside the process: the network, the home folder, the clock, the waiting and a place for the
/// prompts. Tests replace each of them; the real ones are the defaults.
/// </summary>
public sealed class HostingEnvironment
{
    /// <summary>The HTTP client: a test gives one with a handler of its own.</summary>
    public HttpClient Http { get; init; } = new() { Timeout = TimeSpan.FromSeconds(60) };

    /// <summary>The folder that holds <c>credentials.json</c>: <c>~/.eolent</c> unless a test says otherwise.</summary>
    public string HomeFolder { get; init; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".eolent");

    /// <summary>The time now.</summary>
    public Func<DateTimeOffset> Now { get; init; } = static () => DateTimeOffset.UtcNow;

    /// <summary>Waits; a test returns at once.</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = static (span, token) => Task.Delay(span, token);

    /// <summary>
    /// Where the instructions to a person go ("open this address and enter this code"). With <c>--json</c> the output is one report, so these go to the error stream, which an agent that
    /// starts the command can read while the command waits.
    /// </summary>
    public TextWriter Prompt { get; init; } = Console.Error;

    /// <summary>An environment variable of the process.</summary>
    public Func<string, string?> Variable { get; init; } = static name => Environment.GetEnvironmentVariable(name);
}
