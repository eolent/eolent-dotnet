using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Eolent.Cli.Tests;

/// <summary>The environment of the programs the command line starts.</summary>
[Collection(ProcessEnvironmentTests.Name)]
public sealed class ChildEnvironmentTests
{
    [Fact]
    public void The_server_does_not_pass_on_the_signature_check_of_dnx()
    {
        var target = new Dictionary<string, string?> { [ChildEnvironment.SignatureVerification] = "true", ["PATH"] = "/usr/bin" };

        ChildEnvironment.Apply(target, new Dictionary<string, string>(), dropSignatureVerification: true);

        Assert.False(target.ContainsKey(ChildEnvironment.SignatureVerification));
        Assert.Equal("/usr/bin", target["PATH"]);
    }

    [Fact]
    public void From_a_shell_the_persons_own_setting_is_passed_on()
    {
        var target = new Dictionary<string, string?> { [ChildEnvironment.SignatureVerification] = "false" };

        ChildEnvironment.Apply(target, new Dictionary<string, string>(), dropSignatureVerification: false);

        Assert.Equal("false", target[ChildEnvironment.SignatureVerification]);
    }

    [Fact]
    public void The_mcp_server_gets_a_runner_that_drops_the_variable()
    {
        var server = Assert.IsType<ProcessRunner>(CliApp.ServerRunner(new ProcessRunner()));

        Assert.True(server.DropsSignatureVerification);
        Assert.False(new ProcessRunner().DropsSignatureVerification); // the shell commands keep the person's own setting
    }

    [Fact]
    public void A_command_that_asks_for_the_variable_gets_it()
    {
        var target = new Dictionary<string, string?> { [ChildEnvironment.SignatureVerification] = "true" };

        ChildEnvironment.Apply(target, new Dictionary<string, string> { [ChildEnvironment.SignatureVerification] = "false", ["EOLENT_UPDATE_MANIFESTS"] = "1" }, dropSignatureVerification: true);

        Assert.Equal("false", target[ChildEnvironment.SignatureVerification]);
        Assert.Equal("1", target["EOLENT_UPDATE_MANIFESTS"]);
    }

    [Fact]
    public async Task A_program_the_server_starts_does_not_see_the_variable_and_one_from_a_shell_does()
    {
        // `env` lists the environment on Unix, `cmd /c set` on Windows.
        var (file, arguments) = OperatingSystem.IsWindows() ? ("cmd", new[] { "/c", "set" }) : ("env", Array.Empty<string>());

        // A process-wide variable: this class runs in a collection that is never parallel with the others.
        Environment.SetEnvironmentVariable(ChildEnvironment.SignatureVerification, "true");
        try
        {
            var (serverExit, serverOutput) = await new ProcessRunner { DropsSignatureVerification = true }.RunAsync(file, arguments, Environment.CurrentDirectory);
            var (shellExit, shellOutput) = await new ProcessRunner().RunAsync(file, arguments, Environment.CurrentDirectory);

            Assert.Equal(0, serverExit);
            Assert.DoesNotContain(ChildEnvironment.SignatureVerification + "=", serverOutput, StringComparison.Ordinal);
            Assert.Equal(0, shellExit);
            Assert.Contains(ChildEnvironment.SignatureVerification + "=true", shellOutput, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(ChildEnvironment.SignatureVerification, null);
        }
    }
}

/// <summary>Tests that change the environment of the test process: never run in parallel with other tests.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessEnvironmentTests
{
    /// <summary>The collection's name.</summary>
    public const string Name = "Process environment";
}
