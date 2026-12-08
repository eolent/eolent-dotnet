using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Identity.Application;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Persistence;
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
    private readonly IPermissionCatalog? _catalog;
    private readonly ITenancyMode? _tenancy;

    /// <summary>Creates the startup step.</summary>
    public IdentityStartup(IServiceScopeFactory scopes, IdentityOptions options, IHostEnvironment environment, IPermissionCatalog? catalog = null, ITenancyMode? tenancy = null)
    {
        _catalog = catalog;
        _tenancy = tenancy;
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
        var single = _tenancy is { Mode: TenancyMode.SingleTenant };
        var problems = _options.Problems(_environment.IsProduction(), single).Concat(_catalog is null ? [] : ExternalGrantChecks.Problems(_options.ExternalGrants, _catalog)).ToList();
        if (problems.Count > 0)
        {
            throw new InvalidOperationException(string.Join(" ", problems));
        }

        if (single)
        {
            await BootstrapBuiltInTenantAsync(_tenancy!.BuiltInTenantId!.Value, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await BootstrapHostOperatorsAsync(cancellationToken).ConfigureAwait(false);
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

    // A single deployment (hub ADR 0017): no tenants.tenant.created event will ever come, so the built-in tenant's administrator role is ensured here, and its first administrators are invited from
    // Identity:Bootstrap:TenantAdministrators. Both are idempotent, so several instances starting together are fine: one that loses the race on a unique index tries once more and finds the winner's row.
    private async Task BootstrapBuiltInTenantAsync(Guid builtIn, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var scope = _scopes.CreateAsyncScope();
                using var tenant = AmbientTenantContext.Use(builtIn);
                var service = scope.ServiceProvider.GetRequiredService<IdentityService>();
                await service.EnsureAdministratorRoleAsync(cancellationToken).ConfigureAwait(false);
                foreach (var address in _options.Bootstrap.ConfiguredAdministrators())
                {
                    await service.BootstrapAdministratorAsync(address, cancellationToken).ConfigureAwait(false);
                }

                return;
            }
            catch (UniqueViolationException) when (attempt == 1)
            {
                // Another instance wrote the same row first: a new scope sees it.
            }
            catch (Exception failure) when (failure is not OperationCanceledException)
            {
                throw new InvalidOperationException("The built-in tenant's administrator role or Identity:Bootstrap:TenantAdministrators could not be set up. Apply the application's migrations before the host starts (the module creates no tables).", failure);
            }
        }
    }

    // The first host operators of a new installation, only while there is none. Several instances starting together: the one whose insert committed creates them, the others meet the unique index and carry on.
    private async Task BootstrapHostOperatorsAsync(CancellationToken cancellationToken)
    {
        var operators = _options.Bootstrap.ConfiguredOperators();
        if (operators.Count == 0)
        {
            return;
        }

        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<HostService>().BootstrapAsync([.. operators], cancellationToken).ConfigureAwait(false);
        }
        catch (UniqueViolationException)
        {
            // Another instance created them first. Make sure of it: a host that starts with no operator at all cannot be administered, and nothing would say why.
            await using var check = _scopes.CreateAsyncScope();
            if (await check.ServiceProvider.GetRequiredService<HostService>().AnyOperatorAsync(cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            throw new InvalidOperationException("Identity:Bootstrap:HostOperators could not be created: the unique index refused them and no host operator exists.");
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            throw new InvalidOperationException("Identity:Bootstrap:HostOperators could not be created. Apply the application's migrations before the host starts (the module creates no tables).", failure);
        }
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
