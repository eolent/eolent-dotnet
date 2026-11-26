using System;

namespace Eolent.Kernel.Testing;

/// <summary>
/// The environment a sample host runs in. The identity module refuses a seed and pass-through issuers in Production, and a sample needs both, so a sample runs in Development unless the environment says otherwise
/// (<c>ASPNETCORE_ENVIRONMENT</c>, then <c>DOTNET_ENVIRONMENT</c>, the variables the host builder reads): a sample started as <c>Production</c> stops at startup with the module's message. One place, so no sample
/// chooses on its own. FOR SAMPLES AND TESTS ONLY.
/// </summary>
public static class SampleEnvironment
{
    /// <summary>The environment name: the one the environment variables name, or <c>Development</c> when they name none.</summary>
    public static string Name
    {
        get
        {
            foreach (var variable in new[] { "ASPNETCORE_ENVIRONMENT", "DOTNET_ENVIRONMENT" })
            {
                if (Environment.GetEnvironmentVariable(variable) is { Length: > 0 } value)
                {
                    return value;
                }
            }

            return "Development";
        }
    }
}
