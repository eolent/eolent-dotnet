namespace Eolent.Cli.Tests;

/// <summary>The test classes that set <see cref="WebTool.Environment"/>, which is static: they do not run in parallel with each other.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class WebToolTests
{
    /// <summary>The collection's name.</summary>
    public const string Name = "WebTool";
}
