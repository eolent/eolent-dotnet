using System;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Tenants.Application;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Eolent.Tenants.Api;

/// <summary>
/// Creates the first tenant of a new installation (<c>Tenants:Bootstrap</c>), so the first run has a tenant to sign in to. It runs when the host starts, after the application has applied its migrations and
/// before the host accepts requests. It does nothing unless <c>Tenants:Bootstrap:Enabled</c> is true and the tenants table is empty; with several instances starting at once the one whose insert committed
/// publishes the event and the others see the same tenant and carry on. Any other failure stops the startup with a message that names the setting.
/// </summary>
public sealed partial class TenantsBootstrap : IHostedService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly TenantsOptions _options;
    private readonly ILogger<TenantsBootstrap> _logger;

    /// <summary>Creates the bootstrap.</summary>
    public TenantsBootstrap(IServiceScopeFactory scopes, TenantsOptions options, ILogger<TenantsBootstrap> logger)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        _scopes = scopes;
        _options = options;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var bootstrap = _options.Bootstrap;
        if (!bootstrap.Enabled)
        {
            return;
        }

        bool empty;
        try
        {
            await using var probe = _scopes.CreateAsyncScope();
            empty = await probe.ServiceProvider.GetRequiredService<TenantProvisioner>().IsEmptyAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            throw new InvalidOperationException("Tenants:Bootstrap:Enabled is true but the tenants table cannot be read. Apply the application's migrations before the host starts (the module creates no tables).", failure);
        }

        if (!empty)
        {
            // An installation that already has tenants: nothing to do, and the configured administrator is not used.
            return;
        }

        if (string.IsNullOrWhiteSpace(bootstrap.AdministratorEmail) && bootstrap.RequireAdministrator)
        {
            throw new InvalidOperationException("Tenants:Bootstrap:AdministratorEmail is required when Tenants:Bootstrap:Enabled is true and the installation has no tenant yet: the first run needs an account to sign in with. An application that signs people in itself and has no identity module sets Tenants:Bootstrap:RequireAdministrator to false.");
        }

        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            var result = await scope.ServiceProvider.GetRequiredService<TenantProvisioner>().EnsureAsync(bootstrap.Id, bootstrap.Slug, bootstrap.Name, bootstrap.AdministratorEmail, cancellationToken).ConfigureAwait(false);
            LogOutcome(_logger, bootstrap.Slug, result.TenantId, result.Outcome);
        }
        catch (TenantRaceException)
        {
            // Another instance won the race: success only when the tenant that exists now is the one configured (a fresh scope re-reads; the failed one is spoiled).
            await using var again = _scopes.CreateAsyncScope();
            var winner = await again.ServiceProvider.GetRequiredService<TenantProvisioner>().FindAsync(bootstrap.Id, bootstrap.Slug, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Tenants:Bootstrap could not create the tenant \"{bootstrap.Slug}\": the slug is taken or reserved. Check Tenants:Bootstrap:Slug.");
            LogOutcome(_logger, bootstrap.Slug, winner, ProvisionOutcome.Existed);
        }
        catch (Exception failure) when (failure is Eolent.Kernel.Errors.EolentException or InvalidOperationException)
        {
            throw new InvalidOperationException($"Tenants:Bootstrap could not create the tenant \"{bootstrap.Slug}\": {failure.Message} Check the Tenants:Bootstrap settings.", failure);
        }
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    // The id is logged because the configured administrators and host operators of a host name the tenant by it; the administrator's address is not.
    [LoggerMessage(Level = LogLevel.Information, Message = "Tenants:Bootstrap: the tenant {Slug} is there with the id {TenantId} ({Outcome}).")]
    private static partial void LogOutcome(ILogger logger, string slug, Guid tenantId, ProvisionOutcome outcome);
}
