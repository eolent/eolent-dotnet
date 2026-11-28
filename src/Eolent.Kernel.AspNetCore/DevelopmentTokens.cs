using System;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Eolent.Kernel.AspNetCore;

/// <summary>
/// The command line of a host that issues its own tokens (<see cref="OwnTokens"/>) for a person at a terminal, a test or the conformance suite: <c>--mint-token sub=&lt;uuid&gt; tenant=&lt;uuid&gt;|none</c>
/// prints a token signed with the host's own key and exits. There is no endpoint for it, and outside Development it refuses.
/// </summary>
public static class EolentDevelopmentTokens
{
    /// <summary>The argument that asks for a token.</summary>
    public const string Argument = "--mint-token";

    /// <summary>
    /// When <paramref name="args"/> contain <c>--mint-token</c>, handles it and returns true with the exit code the host should return (0 and the token on the output; 2 and a message on the error output for a
    /// host outside Development or a bad argument). Otherwise returns false. Call it after <c>Build()</c> and before <c>Run()</c>.
    /// </summary>
    /// <param name="args">The command line.</param>
    /// <param name="services">The services of the built host (they must have <see cref="IOwnTokenIssuer"/>).</param>
    /// <param name="environment">The host environment.</param>
    /// <param name="exitCode">The exit code, when the argument was there.</param>
    /// <param name="output">Where the token goes; the console when null.</param>
    /// <param name="error">Where a refusal goes; the console error when null.</param>
    /// <returns>Whether the command line asked for a token.</returns>
    public static bool TryRun(string[] args, IServiceProvider services, IHostEnvironment environment, out int exitCode, TextWriter? output = null, TextWriter? error = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(environment);
        exitCode = 0;
        if (Array.IndexOf(args, Argument) < 0)
        {
            return false;
        }

        output ??= Console.Out;
        error ??= Console.Error;
        if (!environment.IsDevelopment())
        {
            error.WriteLine($"{Argument} works in the Development environment only.");
            exitCode = 2;
            return true;
        }

        if (!Guid.TryParse(Value(args, "sub"), out var subject))
        {
            error.WriteLine($"{Argument} needs sub=<uuid> and tenant=<uuid>|none.");
            exitCode = 2;
            return true;
        }

        Guid? tenant;
        switch (Value(args, "tenant"))
        {
            case "none":
                tenant = null;
                break;
            case { } text when Guid.TryParse(text, out var id):
                tenant = id;
                break;
            default:
                error.WriteLine($"{Argument} needs sub=<uuid> and tenant=<uuid>|none.");
                exitCode = 2;
                return true;
        }

        output.WriteLine(services.GetRequiredService<IOwnTokenIssuer>().Issue(subject, tenant, TimeSpan.FromHours(2)));
        return true;
    }

    private static string? Value(string[] args, string name)
    {
        foreach (var arg in args)
        {
            if (arg.StartsWith(name + "=", StringComparison.Ordinal))
            {
                return arg[(name.Length + 1)..];
            }
        }

        return null;
    }
}
