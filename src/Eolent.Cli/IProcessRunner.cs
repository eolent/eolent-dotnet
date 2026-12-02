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

        ChildEnvironment.Apply(info.Environment, environment);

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
    /// <c>dnx</c>, so that the download of this tool is checked; it is not passed on to the programs the tool starts,
    /// because a restore with the check on fails on some packages that applications depend on (signed long ago, with
    /// a timestamp whose certificate chain macOS distrusts: <c>NU3037</c>, <c>NU3028</c>), and those restores
    /// should behave as when the person runs <c>dotnet build</c> themselves.
    /// </summary>
    public const string SignatureVerification = "DOTNET_NUGET_SIGNATURE_VERIFICATION";

    /// <summary>Removes the variables that stay with this process, then sets the ones the command asks for (which win).</summary>
    public static void Apply(IDictionary<string, string?> target, IReadOnlyDictionary<string, string> extra)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(extra);
        target.Remove(SignatureVerification);
        foreach (var (name, value) in extra)
        {
            target[name] = value;
        }
    }
}
