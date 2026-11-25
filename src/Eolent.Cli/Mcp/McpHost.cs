using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Eolent.Cli.Mcp;

/// <summary>The development-time MCP server (<c>eolent mcp</c>): the options, and the loop over stdio.</summary>
internal static class McpHost
{
    /// <summary>The server's options with its tools.</summary>
    public static McpServerOptions Options(string root, bool allowDatabase, IProcessRunner runner)
    {
        var files = new AppFiles(root);
        var docs = new DocIndex(files.AppRoot, Path.Combine(AppContext.BaseDirectory, "docs"));
        var tools = new EolentTools(files, runner, docs).Create(allowDatabase);
        return new McpServerOptions
        {
            ServerInfo = new Implementation { Name = "eolent", Version = typeof(McpHost).Assembly.GetName().Version?.ToString() ?? "0" },
            ServerInstructions = EolentTools.Instructions,
            ToolCollection = [.. tools],
        };
    }

    /// <summary>Serves one session over stdin and stdout until the client leaves. Stdout belongs to the protocol, so <c>Console.Out</c> is pointed at stderr first.</summary>
    public static async Task<int> RunAsync(string root, bool allowDatabase, IProcessRunner runner, CancellationToken cancellationToken)
    {
        Console.SetOut(Console.Error);
        await using var transport = new StdioServerTransport("eolent");
        await using var server = McpServer.Create(transport, Options(root, allowDatabase, runner));
        await server.RunAsync(cancellationToken).ConfigureAwait(false);
        return 0;
    }
}
