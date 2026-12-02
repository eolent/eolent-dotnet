using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Eolent.Cli.Tests;

/// <summary>The environment of the programs the command line starts.</summary>
public sealed class ChildEnvironmentTests
{
    [Fact]
    public void The_signature_check_of_dnx_is_not_passed_on()
    {
        var target = new Dictionary<string, string?> { [ChildEnvironment.SignatureVerification] = "true", ["PATH"] = "/usr/bin" };

        ChildEnvironment.Apply(target, new Dictionary<string, string>());

        Assert.False(target.ContainsKey(ChildEnvironment.SignatureVerification));
        Assert.Equal("/usr/bin", target["PATH"]);
    }

    [Fact]
    public void A_command_that_asks_for_the_variable_gets_it()
    {
        var target = new Dictionary<string, string?> { [ChildEnvironment.SignatureVerification] = "true" };

        ChildEnvironment.Apply(target, new Dictionary<string, string> { [ChildEnvironment.SignatureVerification] = "false", ["EOLENT_UPDATE_MANIFESTS"] = "1" });

        Assert.Equal("false", target[ChildEnvironment.SignatureVerification]);
        Assert.Equal("1", target["EOLENT_UPDATE_MANIFESTS"]);
    }

    [Fact]
    public async Task A_started_program_does_not_see_the_variable()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // `env` is a Unix program; the logic above is the same on every platform.
        }

        Environment.SetEnvironmentVariable(ChildEnvironment.SignatureVerification, "true");
        try
        {
            var (exitCode, output) = await new ProcessRunner().RunAsync("env", [], Environment.CurrentDirectory);

            Assert.Equal(0, exitCode);
            Assert.DoesNotContain(ChildEnvironment.SignatureVerification + "=", output, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(ChildEnvironment.SignatureVerification, null);
        }
    }
}
