using System;
using Eolent.Cli;

return await new CliApp(new ProcessRunner(), Console.Out).RunAsync(args, Environment.CurrentDirectory).ConfigureAwait(false);
