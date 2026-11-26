using System;
using System.Diagnostics;
using System.IO;

namespace Eolent.ReferenceIdp.Claims.Tests;

public sealed class ProductionGuardTests
{
    [Fact]
    public void The_target_refuses_to_start_in_the_Production_environment()
    {
        var dll = Path.Combine(AppContext.BaseDirectory, "Eolent.ReferenceIdp.Claims.dll");
        var info = new ProcessStartInfo("dotnet") { RedirectStandardError = true, RedirectStandardOutput = true };
        info.ArgumentList.Add(dll);
        info.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        info.Environment["DOTNET_ENVIRONMENT"] = "Production";
        using var process = Process.Start(info)!;
        var error = process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(TimeSpan.FromSeconds(30)), "The target did not exit in Production.");
        Assert.Equal(1, process.ExitCode);
        Assert.Contains("local use only", error, StringComparison.Ordinal);
    }
}
