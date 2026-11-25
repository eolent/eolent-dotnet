using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Identity.Application;
using Eolent.Kernel.Tenants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Eolent.Identity.Api;

/// <summary>
/// Checks the settings when the host starts and runs the development seed. A Production host refuses to start with the seed enabled or with issuers whose subject is the principal id (they are for tests, samples
/// and conformance runs). The seed registers principals with their grants, per tenant, through the same use cases as the API; it runs after the application's schema exists and before the host accepts requests.
/// </summary>
public sealed class IdentityStartup : IHostedService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly IdentityOptions _options;
    private readonly IHostEnvironment _environment;

    /// <summary>Creates the startup step.</summary>
    public IdentityStartup(IServiceScopeFactory scopes, IdentityOptions options, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(environment);
        _scopes = scopes;
        _options = options;
        _environment = environment;
    }

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var problems = _options.Problems(_environment.IsProduction());
        if (problems.Count > 0)
        {
            throw new InvalidOperationException(string.Join(" ", problems));
        }

        if (!_options.Seed.Enabled)
        {
            return;
        }

        foreach (var principal in _options.Seed.Principals.OrderBy(static p => p.TenantId))
        {
            await using var scope = _scopes.CreateAsyncScope();
            using var tenant = AmbientTenantContext.Use(principal.TenantId);
            var service = scope.ServiceProvider.GetRequiredService<IdentityService>();
            await service.SeedAsync(principal.PrincipalId, principal.Email, principal.Administrator, [.. principal.Permissions], cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
