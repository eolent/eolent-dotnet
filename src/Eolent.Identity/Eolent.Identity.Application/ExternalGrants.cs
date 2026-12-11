using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Identity.Domain;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Tenants;

namespace Eolent.Identity.Application;

/// <summary>One question to the company's permission service: may the person do <paramref name="Verb"/> on <paramref name="Resource"/>?</summary>
/// <param name="Resource">The resource.</param>
/// <param name="Verb">The verb.</param>
public sealed record ExternalCheck(string Resource, string Verb);

/// <summary>The person the permission service knows: the issuer and subject of the identity provider's token, and the tenant when there is one.</summary>
/// <param name="Issuer">The issuer.</param>
/// <param name="Subject">The subject.</param>
/// <param name="TenantId">The tenant, or null for a host operator.</param>
public sealed record ExternalSubject(string Issuer, string Subject, Guid? TenantId);

/// <summary>The permission service could not answer; the check that needed it fails with <c>503</c>, never passes.</summary>
public sealed class ExternalGrantsUnavailableException : Exception
{
    /// <summary>Creates the exception.</summary>
    public ExternalGrantsUnavailableException()
    {
    }

    /// <summary>Creates the exception.</summary>
    public ExternalGrantsUnavailableException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception.</summary>
    public ExternalGrantsUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Asks the company's permission service which checks a person passes.</summary>
public interface IExternalGrantSource
{
    /// <summary>The checks of <paramref name="checks"/> that <paramref name="subject"/> passes; throws <see cref="ExternalGrantsUnavailableException"/> when it cannot tell.</summary>
    Task<IReadOnlySet<ExternalCheck>> AllowedAsync(ExternalSubject subject, IReadOnlyCollection<ExternalCheck> checks, CancellationToken cancellationToken);
}

/// <summary>
/// The <see cref="IGrantStore"/> of a deployment that takes grants from an external source (hub <c>spec/permissions.md</c> section 2, ADR 0016): the ordinary permissions of users and host operators come
/// from the permission service through <see cref="ExternalGrantOptions.Mapping"/>; who is an administrator stays the identity module's (<see cref="IdentityGrantStore"/>), and so do the grants of a
/// principal that is not a user (an agent). A user that has never signed in or is disabled holds nothing from the service. The permission checker keeps the answer for its cache duration (at most 60
/// seconds). When the service cannot answer the check fails with <c>503 Eolent.Unavailable</c>.
/// </summary>
public sealed class ExternalGrantStore : IGrantStore
{
    private readonly IdentityGrantStore _identity;
    private readonly IExternalGrantSource _source;
    private readonly IIdentityStore _store;
    private readonly IHostStore _host;
    private readonly IPermissionCatalog _catalog;
    private readonly IdentityOptions _options;
    private readonly IGroupMappingRecorder? _recorder;

    /// <summary>Creates the store.</summary>
    public ExternalGrantStore(IdentityGrantStore identity, IExternalGrantSource source, IIdentityStore store, IHostStore host, IPermissionCatalog catalog, IdentityOptions options, IGroupMappingRecorder? recorder = null)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(options);
        _identity = identity;
        _source = source;
        _store = store;
        _host = host;
        _catalog = catalog;
        _options = options;
        _recorder = recorder;
    }

    /// <inheritdoc />
    public async Task<Grants> GetGrantsAsync(Guid principalId, Guid? tenantId, CancellationToken cancellationToken)
    {
        if (tenantId is not { } tenant)
        {
            // A host operator: the host administrator holds every host permission (the identity module decides who that is); the rest comes from the service.
            var found = await _host.GetOperatorAsync(principalId, cancellationToken).ConfigureAwait(false);
            if (found is null)
            {
                return Grants.None;
            }

            var effective = await _host.GetEffectiveGrantsAsync(principalId, cancellationToken).ConfigureAwait(false);
            var administrator = effective.IsTenantAdministrator ? _catalog.Permissions.Where(static p => p.Scope == PermissionScope.Host).Select(static p => p.Name) : [];
            var external = found.Status == PrincipalStatus.Disabled ? [] : await GrantedAsync(new ExternalSubject(found.Issuer, found.Subject, null), host: true, cancellationToken).ConfigureAwait(false);
            return new Grants(false, administrator.Concat(external).ToFrozenSet(StringComparer.Ordinal));
        }

        using var scope = AmbientTenantContext.Use(tenant);
        var user = await _store.GetPrincipalAsync(principalId, cancellationToken).ConfigureAwait(false);
        var grants = await _identity.GetGrantsAsync(principalId, tenantId, cancellationToken).ConfigureAwait(false);
        if (user is null || user.Kind != PrincipalKinds.User)
        {
            // Not a user of the tenant (an agent): its grants stay the identity module's.
            return grants;
        }

        if (user.Status != PrincipalStatus.Active || user.Issuer is null || user.Subject is null)
        {
            return new Grants(grants.IsTenantAdministrator, FrozenSet<string>.Empty);
        }

        var permissions = await GrantedAsync(new ExternalSubject(user.Issuer, user.Subject, tenant), host: false, cancellationToken).ConfigureAwait(false);
        return new Grants(grants.IsTenantAdministrator, permissions.ToFrozenSet(StringComparer.Ordinal));
    }

    private async Task<IEnumerable<string>> GrantedAsync(ExternalSubject subject, bool host, CancellationToken cancellationToken)
    {
        var rows = _options.ExternalGrants.Mapping.Where(r => r.IsHost == host).ToList();
        var checks = rows.Select(static r => new ExternalCheck(r.Resource, r.Verb)).Distinct().ToList();
        if (checks.Count == 0)
        {
            return [];
        }

        IReadOnlySet<ExternalCheck> passed;
        try
        {
            passed = await _source.AllowedAsync(subject, checks, cancellationToken).ConfigureAwait(false);
        }
        catch (ExternalGrantsUnavailableException failure)
        {
            throw new EolentUnavailableException("The permission service did not answer.", failure);
        }

        // What the source said about each row, for the report of the mapping.
        foreach (var row in rows)
        {
            _recorder?.RecordExternal(host ? "host" : "tenant", new ExternalCheck(row.Resource, row.Verb), passed.Contains(new ExternalCheck(row.Resource, row.Verb)));
        }

        // A name no installed module declares grants nothing (exact permission names).
        return rows.Where(r => passed.Contains(new ExternalCheck(r.Resource, r.Verb))).SelectMany(static r => r.Grants).Where(n => _catalog.FindPermission(n) is not null).Distinct(StringComparer.Ordinal);
    }
}
