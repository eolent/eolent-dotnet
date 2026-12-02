using System;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Persistence;

namespace Eolent.Tenants.Application;

/// <summary>What <see cref="TenantProvisioner.EnsureAsync"/> did.</summary>
public enum ProvisionOutcome
{
    /// <summary>The tenant did not exist and was created (its event is published).</summary>
    Created,

    /// <summary>A tenant with this slug (and id, when one was given) already existed; nothing changed.</summary>
    Existed,
}

/// <summary>What <see cref="TenantProvisioner.EnsureAsync"/> did, and the id of the tenant that is there now.</summary>
/// <param name="Outcome">Created or existed.</param>
/// <param name="TenantId">The tenant's id (the operator needs it to name the tenant of its administrators).</param>
public sealed record Provisioned(ProvisionOutcome Outcome, Guid TenantId);

/// <summary>
/// Makes sure a tenant exists, for the code that has no operator: the bootstrap of a new installation, and samples and tests that need tenants with fixed ids. It creates through the same use case as the API,
/// so the event is published and the rules (slug, reserved labels, cooldown) apply. It is idempotent: a tenant with this slug that has the same id (or when no id is given) is left alone.
/// </summary>
public sealed class TenantProvisioner
{
    private readonly TenantService _service;
    private readonly ITenantStore _store;

    /// <summary>Creates the provisioner.</summary>
    public TenantProvisioner(TenantService service, ITenantStore store)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(store);
        _service = service;
        _store = store;
    }

    /// <summary>
    /// Ensures a tenant with this slug (and this id, when given) exists. A tenant with the slug but another id, or with the id but another slug, is a conflict and throws <see cref="InvalidOperationException"/>:
    /// the configuration names a tenant that cannot be created. A race with another instance that creates the same tenant ends as <see cref="ProvisionOutcome.Existed"/>.
    /// </summary>
    public async Task<Provisioned> EnsureAsync(Guid? id, string slug, string name, string? administratorEmail, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(slug);
        ArgumentNullException.ThrowIfNull(name);
        if (await FindAsync(id, slug, cancellationToken).ConfigureAwait(false) is { } existing)
        {
            return new Provisioned(ProvisionOutcome.Existed, existing);
        }

        var administrator = string.IsNullOrWhiteSpace(administratorEmail) ? null : new AdministratorRequest(administratorEmail);
        try
        {
            var created = await _service.CreateAsync(new CreateTenant(slug, name, administrator), id, cancellationToken).ConfigureAwait(false);
            return new Provisioned(ProvisionOutcome.Created, created.Id);
        }
        catch (Exception failure) when (failure is UniqueViolationException || (failure is EolentException { Code: TenantService.SlugTaken }))
        {
            // Another instance created it first (or the slug belongs to somebody else): the caller re-reads in a fresh unit of work, because this one is spoiled by the failed save.
            throw new TenantRaceException(slug, failure, true);
        }
    }

    /// <summary>Whether there is no tenant at all (the installation is new).</summary>
    public async Task<bool> IsEmptyAsync(CancellationToken cancellationToken) => await _store.CountAsync(null, null, cancellationToken).ConfigureAwait(false) == 0;

    /// <summary>
    /// After a <see cref="TenantRaceException"/>: true when a tenant with this slug (and this id, when given) exists now, which means another instance created the very tenant that was wanted. Call it in a fresh scope.
    /// </summary>
    public async Task<bool> ExistsAsync(Guid? id, string slug, CancellationToken cancellationToken) => await FindAsync(id, slug, cancellationToken).ConfigureAwait(false) is not null;

    /// <summary>The id of the tenant with this slug (and this id, when given), or null; a tenant with the slug but another id, or with the id but another slug, is an <see cref="InvalidOperationException"/>.</summary>
    public async Task<Guid?> FindAsync(Guid? id, string slug, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(slug);
        var bySlug = await _store.FindBySlugAsync(slug, cancellationToken).ConfigureAwait(false);
        if (bySlug is not null)
        {
            return id is null || bySlug.Id == id
                ? bySlug.Id
                : throw new InvalidOperationException($"A tenant with the slug \"{slug}\" exists with another id ({bySlug.Id}) than the configured {id}.");
        }

        if (id is { } wanted && await _store.GetAsync(wanted, cancellationToken).ConfigureAwait(false) is { } byId)
        {
            // The two reads are not one snapshot: another instance may have committed this very tenant between them (the slug read found nothing, the id read finds it). That is the tenant that was wanted, not a conflict. The slug is compared exactly, as the slug read compares it: a different spelling is not found by the slug read either.
            return string.Equals(byId.Slug, slug, StringComparison.Ordinal)
                ? byId.Id
                : throw new InvalidOperationException($"A tenant with the id {wanted} exists with another slug (\"{byId.Slug}\") than the configured \"{slug}\".");
        }

        return null;
    }
}

/// <summary>Another instance created the tenant (or its slug belongs to another tenant) while this one was creating it.</summary>
public sealed class TenantRaceException : Exception
{
    /// <summary>Creates the exception.</summary>
    public TenantRaceException()
        : base("Another instance created the tenant at the same time.")
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    public TenantRaceException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and the failure behind it.</summary>
    public TenantRaceException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Creates the exception for a slug.</summary>
    public TenantRaceException(string slug, Exception innerException, bool _)
        : base($"The slug \"{slug}\" was taken while the tenant was being created.", innerException)
    {
        Slug = slug;
    }

    /// <summary>The slug.</summary>
    public string? Slug { get; }
}
