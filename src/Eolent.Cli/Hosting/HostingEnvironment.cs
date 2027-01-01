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

    /// <summary>Asks a person at a terminal for one line; null when there is no terminal, and the answer then has to be given as an option.</summary>
    public Func<string, string?> Ask { get; init; } = static question =>
    {
        if (Console.IsInputRedirected)
        {
            return null;
        }

        Console.Error.Write(question);
        return Console.ReadLine();
    };

    /// <summary>Reads a secret a person types (not echoed); a test returns a value. Null when nobody can answer.</summary>
    public Func<string, string?> ReadSecret { get; init; } = static name =>
    {
        Console.Error.Write($"Value of the secret {name}: ");
        if (Console.IsInputRedirected)
        {
            return Console.In.ReadLine();
        }

        var text = new System.Text.StringBuilder();
        while (Console.ReadKey(intercept: true) is { } key && key.Key != ConsoleKey.Enter)
        {
            if (key.Key == ConsoleKey.Backspace)
            {
                if (text.Length > 0)
                {
                    text.Length--;
                }
            }
            else if (!char.IsControl(key.KeyChar))
            {
                text.Append(key.KeyChar);
            }
        }

        Console.Error.WriteLine();
        return text.ToString();
    };
}
