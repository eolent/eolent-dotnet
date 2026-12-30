using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Validation;
using Eolent.Tenants.Contracts;
using Eolent.Tenants.Domain;

namespace Eolent.Tenants.Application;

/// <summary>The use cases of the tenants module. A use case validates, changes the tenant and commits through the unit of work; the Api layer only translates HTTP.</summary>
public sealed class TenantService : ITenantLookup, ITenantAdministratorHandover
{
    /// <summary>The module code of a slug that another tenant has, or has just given up.</summary>
    public const string SlugTaken = "Tenants.Tenants.SlugTaken";

    private readonly ITenantStore _store;
    private readonly IUnitOfWork _unit;
    private readonly IIdGenerator _ids;
    private readonly TimeProvider _time;
    private readonly IOutbox _outbox;
    private readonly IReservedSlugs _reserved;
    private readonly ITenantCacheInvalidator _cache;
    private readonly TenantsOptions _options;

    /// <summary>Creates the service.</summary>
    public TenantService(ITenantStore store, IUnitOfWork unit, IIdGenerator ids, TimeProvider time, IOutbox outbox, IReservedSlugs reserved, ITenantCacheInvalidator cache, TenantsOptions options)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(reserved);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(options);
        _store = store;
        _unit = unit;
        _ids = ids;
        _time = time;
        _outbox = outbox;
        _reserved = reserved;
        _cache = cache;
        _options = options;
    }

    /// <summary>Creates a tenant. With an administrator, the address waits for the identity module (see <see cref="ITenantAdministratorHandover"/>).</summary>
    public Task<Tenant> CreateAsync(CreateTenant request, CancellationToken cancellationToken) => CreateAsync(request, null, cancellationToken);

    /// <summary>Creates a tenant with the id <paramref name="id"/> (a deployment that must keep a fixed one: the bootstrap, the samples); a new UUIDv7 when null.</summary>
    public async Task<Tenant> CreateAsync(CreateTenant request, Guid? id, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        new CreateTenantValidator().Validate(request).ThrowIfInvalid();
        var now = _time.GetUtcNow();
        await EnsureSlugAvailableAsync(request.Slug, null, now, cancellationToken).ConfigureAwait(false);
        var tenant = new Tenant { Id = id ?? _ids.NewId(), Slug = request.Slug, Name = request.Name, Status = TenantStatus.Active, CreatedAt = now, UpdatedAt = now };
        _store.Add(tenant);
        if (request.Administrator is { } administrator)
        {
            foreach (var expired in await _store.GetExpiredPendingAdministratorsAsync(now - _options.PendingAdministratorLifetime, cancellationToken).ConfigureAwait(false))
            {
                _store.RemovePendingAdministrator(expired);
            }

            _store.AddPendingAdministrator(new PendingAdministrator { Id = tenant.Id, Email = administrator.Email.Trim().ToLowerInvariant(), CreatedAt = now });
        }

        _outbox.Publish(TenantEvents.Created, new TenantCreatedData(tenant.Id, tenant.Slug, tenant.Name, request.Administrator is not null), tenant.Id.ToString());
        await CommitAsync(request.Slug, cancellationToken).ConfigureAwait(false);
        _cache.Invalidate(tenant.Id, tenant.Slug);
        return tenant;
    }

    /// <summary>One tenant; <see cref="EolentException.NotFound"/> when there is none.</summary>
    public async Task<Tenant> GetRequiredAsync(Guid id, CancellationToken cancellationToken)
        => await _store.GetAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();

    /// <summary>Applies a change to a loaded tenant and saves it. The caller has already checked the precondition of the version.</summary>
    public async Task UpdateAsync(Tenant tenant, UpdateTenant change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentNullException.ThrowIfNull(change);
        new UpdateTenantValidator().Validate(change).ThrowIfInvalid();
        var now = _time.GetUtcNow();
        var oldSlug = tenant.Slug;
        var changed = false;
        if (change.Name is not null && change.Name != tenant.Name)
        {
            tenant.Name = change.Name;
            changed = true;
        }

        if (change.Slug is not null && change.Slug != tenant.Slug)
        {
            await EnsureSlugAvailableAsync(change.Slug, tenant.Id, now, cancellationToken).ConfigureAwait(false);
            var released = await _store.GetReleasedAsync(oldSlug, cancellationToken).ConfigureAwait(false);
            if (released is null)
            {
                _store.AddReleased(new ReleasedSlug { Slug = oldSlug, TenantId = tenant.Id, ReleasedAt = now });
            }
            else
            {
                released.TenantId = tenant.Id;
                released.ReleasedAt = now;
            }

            tenant.Slug = change.Slug;
            changed = true;
        }

        if (!changed)
        {
            return;
        }

        tenant.UpdatedAt = now;
        _outbox.Publish(TenantEvents.Updated, new TenantUpdatedData(tenant.Id, tenant.Slug, tenant.Name), tenant.Id.ToString());
        await CommitAsync(tenant.Slug, cancellationToken).ConfigureAwait(false);
        _cache.Invalidate(tenant.Id, oldSlug, tenant.Slug);
    }

    /// <summary>Suspends a tenant. Suspending a suspended tenant changes nothing and publishes nothing.</summary>
    public Task SuspendAsync(Tenant tenant, CancellationToken cancellationToken) => SetStatusAsync(tenant, TenantStatus.Suspended, cancellationToken);

    /// <summary>Reactivates a tenant. Reactivating an active tenant changes nothing and publishes nothing.</summary>
    public Task ReactivateAsync(Tenant tenant, CancellationToken cancellationToken) => SetStatusAsync(tenant, TenantStatus.Active, cancellationToken);

    /// <summary>How many tenants match the status (all when null) and the text (slug or name, ignoring case).</summary>
    public Task<int> CountAsync(TenantStatus? status, string? text, CancellationToken cancellationToken) => _store.CountAsync(status, text, cancellationToken);

    /// <summary>A page of the list.</summary>
    public Task<TenantPage> ListAsync(int limit, TenantPosition? after, TenantStatus? status, string? text, CancellationToken cancellationToken)
        => _store.ListAsync(limit, after, status, text, cancellationToken);

    /// <inheritdoc />
    public async Task<TenantSummary?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var tenant = await _store.GetAsync(id, cancellationToken).ConfigureAwait(false);
        return tenant is null ? null : Summary(tenant);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TenantSummary>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(ids.Count, ITenantLookup.MaxItems);
        var found = await _store.GetManyAsync(ids, cancellationToken).ConfigureAwait(false);
        return [.. found.Select(Summary)];
    }

    /// <inheritdoc />
    public async Task<string?> FindAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var pending = await _store.GetPendingAdministratorAsync(tenantId, cancellationToken).ConfigureAwait(false);
        return pending is not null && pending.CreatedAt + _options.PendingAdministratorLifetime > _time.GetUtcNow() ? pending.Email : null;
    }

    /// <inheritdoc />
    public async Task CompleteAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var pending = await _store.GetPendingAdministratorAsync(tenantId, cancellationToken).ConfigureAwait(false);
        if (pending is null)
        {
            return;
        }

        _store.RemovePendingAdministrator(pending);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task SetStatusAsync(Tenant tenant, TenantStatus status, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        if (tenant.Status == status)
        {
            return;
        }

        var now = _time.GetUtcNow();
        tenant.Status = status;
        tenant.SuspendedAt = status == TenantStatus.Suspended ? now : null;
        tenant.UpdatedAt = now;
        _outbox.Publish(status == TenantStatus.Suspended ? TenantEvents.Suspended : TenantEvents.Reactivated, new TenantStatusData(tenant.Id), tenant.Id.ToString());
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        _cache.Invalidate(tenant.Id, tenant.Slug);
    }

    // The slug rules that need data: reserved labels, another tenant that has it, a slug another tenant gave up less than the cooldown ago. A tenant may take back a slug it gave up.
    private async Task EnsureSlugAvailableAsync(string slug, Guid? self, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (_reserved.IsReserved(slug))
        {
            throw new EolentValidationException([ValidationItem.Invalid("/slug")]);
        }

        var existing = await _store.FindBySlugAsync(slug, cancellationToken).ConfigureAwait(false);
        if (existing is not null && existing.Id != self)
        {
            throw Taken(slug);
        }

        var released = await _store.GetReleasedAsync(slug, cancellationToken).ConfigureAwait(false);
        if (released is null)
        {
            return;
        }

        if (released.TenantId != self && released.ReleasedAt + _options.EffectiveSlugReuseCooldown > now)
        {
            throw Taken(slug);
        }

        // The row is stale or ours again: it goes away with this save.
        _store.RemoveReleased(released);
    }

    private async Task CommitAsync(string slug, CancellationToken cancellationToken)
    {
        try
        {
            await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (UniqueViolationException violation) when (violation.ConstraintName is null || violation.ConstraintName.Contains("Slug", StringComparison.OrdinalIgnoreCase))
        {
            // Two requests raced past the check: the unique index of the slug (or of the released slugs) decided. A database that does not report the constraint is taken for the slug, the only unique rule a
            // create or a rename can meet; a violation of anything else (a duplicate id) is not a slug conflict and is not caught here.
            throw Taken(slug);
        }
    }

    private static EolentException Taken(string slug) => EolentException.Of(SlugTaken, 409, ("slug", slug));

    private static TenantSummary Summary(Tenant tenant) => new(tenant.Id, tenant.Slug, tenant.Name, tenant.Status == TenantStatus.Suspended);

    /// <summary>The status named by a filter value (<c>active</c> or <c>suspended</c>), or null for an unknown one.</summary>
    public static TenantStatus? ParseStatus(string? text) => text?.ToLower(CultureInfo.InvariantCulture) switch
    {
        "active" => TenantStatus.Active,
        "suspended" => TenantStatus.Suspended,
        _ => null,
    };

    /// <summary>The name of a status as the API shows it.</summary>
    public static string StatusName(TenantStatus status) => status == TenantStatus.Suspended ? "suspended" : "active";
}
