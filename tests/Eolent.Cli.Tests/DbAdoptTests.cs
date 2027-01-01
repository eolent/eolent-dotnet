using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Eolent.Cli.Db;
using Eolent.Cli.Hosting;

namespace Eolent.Cli.Tests;

/// <summary><c>eolent db adopt</c> before it reaches a database. What it runs against one is in the data test projects.</summary>
public sealed class DbAdoptTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("eolent-db-adopt-").FullName;
    private readonly StringWriter _output = new();
    private int _asked;

    public DbAdoptTests()
    {
        File.WriteAllText(Path.Combine(_root, "Shop.sln"), "");
        Directory.CreateDirectory(Path.Combine(_root, "import"));
        File.WriteAllText(Path.Combine(_root, "import", "Shop.import.json"), new ImportReport { Module = "Shop", Database = "postgresql", Schema = "shop" }.ToJson());
    }

    public void Dispose()
    {
        _output.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private Task<int> RunAsync(params string[] words)
    {
        var hosting = new HostingEnvironment
        {
            Variable = _ => null,
            ReadSecret = _ =>
            {
                _asked++;
                return null;
            },
        };
        return new CliApp(new Runner(), _output, hosting).RunAsync(["db", "adopt", "--module", "Shop", .. words], _root);
    }

    [Theory]
    [InlineData]
    [InlineData("--apply")]
    [InlineData("--dry-run")]
    public async Task A_script_without_a_statement_asks_for_no_connection_string(params string[] words)
    {
        File.WriteAllText(Path.Combine(_root, "import", "Shop.adopt.postgresql.sql"), "-- nothing to add\n");

        Assert.Equal(0, await RunAsync(words));

        Assert.Equal(0, _asked);
        Assert.Contains("there is nothing to do", _output.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData]
    [InlineData("--rollback")]
    public async Task A_missing_script_asks_for_no_connection_string(params string[] words)
    {
        Assert.Equal(1, await RunAsync(words));

        Assert.Equal(0, _asked);
        Assert.Contains("there is no", _output.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--rollback", "--window")]
    [InlineData("--unknown")]
    public async Task A_wrong_command_line_asks_for_no_connection_string(params string[] words)
    {
        Assert.Equal(2, await RunAsync(words));

        Assert.Equal(0, _asked);
    }

    private sealed class Runner : IProcessRunner
    {
        public Task<(int ExitCode, string Output)> RunAsync(string file, IReadOnlyList<string> arguments, string workingDirectory) => Task.FromResult((0, ""));

        public Task<(int ExitCode, string Output)> RunAsync(string file, IReadOnlyList<string> arguments, string workingDirectory, IReadOnlyDictionary<string, string> environment) => Task.FromResult((0, ""));
    }
}
