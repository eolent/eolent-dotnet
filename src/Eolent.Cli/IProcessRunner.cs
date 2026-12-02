using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;

namespace Eolent.Cli;

/// <summary>Runs another program. A seam so that the commands are testable without <c>dotnet</c>.</summary>
public interface IProcessRunner
{
    /// <summary>Runs <paramref name="file"/> with the arguments in the folder and returns the exit code and what it wrote.</summary>
    Task<(int ExitCode, string Output)> RunAsync(string file, IReadOnlyList<string> arguments, string workingDirectory);

    /// <summary>Runs <paramref name="file"/> with the arguments and these extra environment variables.</summary>
    Task<(int ExitCode, string Output)> RunAsync(string file, IReadOnlyList<string> arguments, string workingDirectory, IReadOnlyDictionary<string, string> environment);
}

/// <summary>Starts a real process.</summary>
public sealed class ProcessRunner : IProcessRunner
{
    /// <summary>
    /// Whether the started programs lose <see cref="ChildEnvironment.SignatureVerification"/>. True for the MCP server
    /// (<c>eolent mcp</c>), whose environment comes from an application's <c>.mcp.json</c>, which sets the variable for
    /// <c>dnx</c> only; false from a shell, where the variable is the person's own setting and is passed on unchanged.
    /// </summary>
    public bool DropsSignatureVerification { get; init; }

    /// <inheritdoc />
    public Task<(int ExitCode, string Output)> RunAsync(string file, IReadOnlyList<string> arguments, string workingDirectory)
        => RunAsync(file, arguments, workingDirectory, new Dictionary<string, string>());

    /// <inheritdoc />
    public async Task<(int ExitCode, string Output)> RunAsync(string file, IReadOnlyList<string> arguments, string workingDirectory, IReadOnlyDictionary<string, string> environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        var info = new ProcessStartInfo(file)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        ChildEnvironment.Apply(info.Environment, environment, DropsSignatureVerification);

        try
        {
            using var process = Process.Start(info)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().ConfigureAwait(false);
            return (process.ExitCode, (await output.ConfigureAwait(false) + await error.ConfigureAwait(false)).Trim());
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            return (127, exception.Message);
        }
    }
}

/// <summary>The environment of a program the command line starts.</summary>
internal static class ChildEnvironment
{
    /// <summary>
    /// The variable that turns on NuGet's package signature check. An application's <c>.mcp.json</c> sets it for
    /// <c>dnx</c>, so that the download of this tool is checked; the MCP server does not pass it on to the programs it
    /// starts, because a restore with the check on fails on some packages that applications depend on (signed long ago,
    /// with a timestamp whose certificate chain macOS distrusts: <c>NU3037</c>, <c>NU3028</c>).
    /// </summary>
    public const string SignatureVerification = "DOTNET_NUGET_SIGNATURE_VERIFICATION";

    /// <summary>Removes the signature variable when asked to, then sets the ones the command asks for (which win).</summary>
    public static void Apply(IDictionary<string, string?> target, IReadOnlyDictionary<string, string> extra, bool dropSignatureVerification)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(extra);
        if (dropSignatureVerification)
        {
            target.Remove(SignatureVerification);
        }

        foreach (var (name, value) in extra)
        {
            target[name] = value;
        }
    }
}
