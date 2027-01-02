using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Identity.Application;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Eolent.Identity.Api;

/// <summary>
/// Checks the settings when the host starts and runs the development seed. A Production host refuses to start with the seed enabled or with issuers whose subject is the principal id (they are for tests, samples
/// and conformance runs). The seed registers principals with their grants, per tenant, through the same use cases as the API; it runs after the application's schema exists and before the host accepts requests.
/// </summary>
public sealed partial class IdentityStartup : IHostedService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly IdentityOptions _options;
    private readonly IHostEnvironment _environment;
    private readonly IPermissionCatalog? _catalog;
    private readonly ITenancyMode? _tenancy;
    private readonly TimeProvider _time;
    private readonly ILogger<IdentityStartup>? _logger;
    private readonly IOptionsMonitor<JwtBearerOptions>? _bearer;
    private readonly IAuthenticationSchemeProvider? _schemes;

    /// <summary>Creates the startup step.</summary>
    public IdentityStartup(IServiceScopeFactory scopes, IdentityOptions options, IHostEnvironment environment, IPermissionCatalog? catalog = null, ITenancyMode? tenancy = null, TimeProvider? time = null, ILogger<IdentityStartup>? logger = null, IOptionsMonitor<JwtBearerOptions>? bearer = null, IAuthenticationSchemeProvider? schemes = null)
    {
        _time = time ?? TimeProvider.System;
        _logger = logger;
        _bearer = bearer;
        _schemes = schemes;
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
        problems.AddRange(await FormerIssuerProblemsAsync().ConfigureAwait(false));
        if (problems.Count > 0)
        {
            throw new InvalidOperationException(string.Join(" ", problems));
        }

        WarnAboutFormerIssuer();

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
            await service.SeedAsync(principal.PrincipalId, principal.Email, principal.DisplayName, principal.Administrator, [.. principal.Permissions], principal.Disabled, cancellationToken).ConfigureAwait(false);
        }
    }

    // The start-up checks of the former-issuer rule (plan change-of-issuer section 3): the pair and the 90 days, the former issuer is not the configured one, and the issuer of tokens is verified at all (without that
    // the rule could not tell the two issuers apart).
    private async Task<IReadOnlyList<string>> FormerIssuerProblemsAsync()
    {
        var rule = _options.FormerIssuer;
        var problems = rule.Problems(_time.GetUtcNow()).ToList();
        if (!rule.IsConfigured || string.IsNullOrWhiteSpace(rule.Issuer))
        {
            return problems;
        }

        var bearer = await BearerOptionsAsync().ConfigureAwait(false);
        var parameters = bearer.TokenValidationParameters;
        var verified = parameters.ValidateIssuer
            && (parameters.IssuerValidator is not null || parameters.IssuerValidatorUsingConfiguration is not null || !string.IsNullOrEmpty(parameters.ValidIssuer) || parameters.ValidIssuers?.Any() == true
                || !string.IsNullOrEmpty(bearer.Authority) || bearer.Configuration?.Issuer is { Length: > 0 });
        if (!verified)
        {
            problems.Add("Identity:FormerIssuer is set but the issuer of tokens is not verified (JWT bearer with an Authority or ValidIssuer and ValidateIssuer on): without it the former issuer and the new one cannot be told apart.");
            return problems;
        }

        var configured = new List<string?> { parameters.ValidIssuer, bearer.Authority, bearer.Configuration?.Issuer };
        configured.AddRange(parameters.ValidIssuers ?? []);
        configured.AddRange(_options.Issuers.Select(static i => i.Issuer));
        if (configured.Any(rule.IsFormer))
        {
            problems.Add("Identity:FormerIssuer:Issuer is the issuer that tokens are verified against now: name the issuer people come from, not the one they move to.");
        }

        return problems;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Identity:FormerIssuer:Until has passed: nobody is moved from the former issuer any more. Remove Identity:FormerIssuer from the settings.")]
    private static partial void LogUntilPassed(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Identity:FormerIssuer:Administrators lists no address: no tenant administrator can be moved, so nobody who administers gets in until an address is listed and the host is restarted (or an administrator is named under Identity:Bootstrap:TenantAdministrators in a single deployment, or invited by a host operator in a multi one).")]
    private static partial void LogNoAdministrators(ILogger logger);

    private async Task<JwtBearerOptions> BearerOptionsAsync()
    {
        if (_bearer is null)
        {
            return new JwtBearerOptions();
        }

        var scheme = _schemes is null ? null : await _schemes.GetDefaultAuthenticateSchemeAsync().ConfigureAwait(false);
        return _bearer.Get(scheme?.Name ?? JwtBearerDefaults.AuthenticationScheme);
    }

    private void WarnAboutFormerIssuer()
    {
        var rule = _options.FormerIssuer;
        if (!rule.IsConfigured || _logger is null)
        {
            return;
        }

        if (!rule.IsOn(_time.GetUtcNow()))
        {
            LogUntilPassed(_logger);
            return;
        }

        if (rule.ListedAdministrators().Count == 0)
        {
            LogNoAdministrators(_logger);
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
