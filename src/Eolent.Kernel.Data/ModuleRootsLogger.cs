using System;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Modules;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Eolent.Kernel.Data;

/// <summary>
/// At start, says in the log which modules are audited and checked under a namespace root other than <c>Eolent.&lt;Module&gt;.</c>, so an application that upgrades
/// and starts to get audit entries for such a module can see why (<see cref="ModuleNamespaces"/>). Registered by <c>AddEolentAudit</c>.
/// </summary>
internal sealed partial class ModuleRootsLogger(IModuleCatalog catalog, ILogger<ModuleRootsLogger> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var manifest in catalog.Manifests)
        {
            var root = catalog.RootOf(manifest.Name);
            if (!string.Equals(root, ModuleNamespaces.LegacyRoot(manifest.Name), StringComparison.Ordinal))
            {
                LogRoot(manifest.Name, root);
            }
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Information, Message = "The entities of module {Module} are audited and checked against its manifest under the namespace root {Root}")]
    private partial void LogRoot(string module, string root);
}
