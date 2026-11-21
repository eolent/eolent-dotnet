using System;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Tenants;

namespace Eolent.Kernel.Localization;

/// <summary>
/// Builds the <see cref="LocalizationContext"/> of a request: the culture chosen from <c>Accept-Language</c>, the tenant of the request and the default
/// cultures of the tenant and the deployment, which come from settings and are read asynchronously. Scoped, because the default culture provider is.
/// </summary>
public sealed class LocalizationContextFactory
{
    private readonly IMessageLocalizer _localizer;
    private readonly IDefaultCultureProvider _defaults;
    private readonly ITenantContext? _tenant;

    /// <summary>Creates the factory.</summary>
    public LocalizationContextFactory(IMessageLocalizer localizer, IDefaultCultureProvider defaults, ITenantContext? tenant = null)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(defaults);
        _localizer = localizer;
        _defaults = defaults;
        _tenant = tenant;
    }

    /// <summary>The context of a request that sent <paramref name="acceptLanguage"/>, for the tenant of the current request or job.</summary>
    public Task<LocalizationContext> CreateAsync(string? acceptLanguage, CancellationToken cancellationToken)
        => CreateAsync(acceptLanguage, _tenant?.CurrentTenantId, cancellationToken);

    /// <summary>The context for an explicit tenant (null for none), for callers that run outside a request.</summary>
    public async Task<LocalizationContext> CreateAsync(string? acceptLanguage, Guid? tenantId, CancellationToken cancellationToken)
    {
        var deployment = await _defaults.GetDeploymentDefaultAsync(cancellationToken).ConfigureAwait(false);
        var tenantDefault = await _defaults.GetTenantDefaultAsync(tenantId, cancellationToken).ConfigureAwait(false);
        return new LocalizationContext(_localizer.ChooseCulture(acceptLanguage), tenantId, tenantDefault, deployment);
    }
}
