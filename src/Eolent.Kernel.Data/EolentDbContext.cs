using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage;

namespace Eolent.Kernel.Data;

/// <summary>
/// The base of an Eolent database context. In shared-database mode (ADR 0006) it keeps the tenants apart without module code
/// doing anything: every query on an <see cref="ITenantScoped"/> entity is filtered by the current tenant, a row is stamped with
/// the current tenant when it is added and can never change tenant, and a query with no tenant established fails instead of
/// reading across tenants (spec/tenancy.md section 4). Derive from it and call <c>base.OnModelCreating</c>.
/// </summary>
public abstract class EolentDbContext : DbContext
{
    private readonly ITenantContext _tenant;
    private readonly IModuleCatalog? _catalog;
    private readonly IReadOnlyList<IModuleModel> _moduleModels;

    /// <summary>Creates the context.</summary>
    /// <param name="options">The EF options.</param>
    /// <param name="tenant">The current tenant.</param>
    /// <param name="catalog">When given, the model is checked against the manifests: an entity is <see cref="ITenantScoped"/> exactly when its manifest says <c>tenantScoped</c>.</param>
    /// <param name="moduleModels">The model configuration the modules ship; the context applies each (modules never ship migrations, the application does).</param>
    protected EolentDbContext(DbContextOptions options, ITenantContext tenant, IModuleCatalog? catalog = null, IEnumerable<IModuleModel>? moduleModels = null)
        : base(options)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        _tenant = tenant;
        _catalog = catalog;
        _moduleModels = [.. moduleModels ?? []];
    }

    /// <summary>The outbox of events committed with the changes (spec/events.md section 5). Written by the unit of work, read by the dispatcher.</summary>
    public DbSet<OutboxRow> Outbox => Set<OutboxRow>();

    /// <summary>The keys of <c>Idempotency-Key</c> requests and their stored responses.</summary>
    public DbSet<IdempotencyRow> Idempotency => Set<IdempotencyRow>();

    /// <summary>The tenant the query filters use. Throws when none is established, so no query runs across tenants. Public because EF evaluates the filter through it.</summary>
    /// <exception cref="TenantRequiredException">No tenant is established.</exception>
    public Guid CurrentTenantId => _tenant.RequireTenantId();

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        base.OnModelCreating(modelBuilder);

        OutboxRow.Configure(modelBuilder);
        IdempotencyRow.Configure(modelBuilder);
        foreach (var module in _moduleModels)
        {
            module.Configure(modelBuilder);
        }
    }

    /// <inheritdoc />
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        ArgumentNullException.ThrowIfNull(configurationBuilder);
        base.ConfigureConventions(configurationBuilder);

        // A finalizing convention runs once the whole model is built, so an entity that the application context adds after calling
        // base.OnModelCreating is isolated too.
        configurationBuilder.Conventions.Add(_ => new TenantModelConvention(this, _catalog));
        configurationBuilder.Conventions.Add(static _ => new VersionModelConvention());
    }

    /// <inheritdoc />
    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        EnforceAppendOnly();
        EnforceTenancy();
        EnforceMoneyScale();
        StampVersions();
        try
        {
            return base.SaveChanges(acceptAllChangesOnSuccess);
        }
        catch (RetryLimitExceededException exception)
        {
            throw Unavailable(exception);
        }
    }

    /// <inheritdoc />
    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        EnforceAppendOnly();
        EnforceTenancy();
        EnforceMoneyScale();
        StampVersions();
        return SaveWithMappedRetryAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    private async Task<int> SaveWithMappedRetryAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken)
    {
        try
        {
            return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken).ConfigureAwait(false);
        }
        catch (RetryLimitExceededException exception)
        {
            throw Unavailable(exception);
        }
    }

    // The database kept failing in ways that may pass and the retries of the provider are used up: every save of an Eolent context answers the same, 503 Eolent.Unavailable with the cause kept for the log,
    // so the client is asked to try again instead of getting a 500.
    private static EolentUnavailableException Unavailable(RetryLimitExceededException exception)
        => new("The database is temporarily unavailable; the retries are used up.", exception);

    // The database rounds an amount that has more decimals than the column silently, and overflows on one that is too large; the explicit rounding of the domain would be undone without anyone choosing it, or fail deep inside the
    // provider. Refuse such an amount before the save, with a clear message, wherever the money sits (a property of the entity or of a complex property inside another).
    private void EnforceMoneyScale()
    {
        foreach (var entry in ChangeTracker.Entries().Where(static e => e.State is EntityState.Added or EntityState.Modified))
        {
            foreach (var property in entry.Metadata.GetComplexProperties())
            {
                CheckMoney(entry.Metadata.DisplayName(), property, entry.ComplexProperty(property));
            }
        }
    }

    private static void CheckMoney(string owner, Microsoft.EntityFrameworkCore.Metadata.IComplexProperty property, Microsoft.EntityFrameworkCore.ChangeTracking.ComplexPropertyEntry entry)
    {
        var name = owner + "." + property.Name;
        if (property.ClrType == typeof(Eolent.Kernel.Monetary.Money))
        {
            var money = (Eolent.Kernel.Monetary.Money)entry.CurrentValue!;
            // Only the code of the currency is stored, so a currency that the code alone cannot carry (custom decimals) is refused here with a clear message, not deep inside the save.
            _ = money.Currency.CodeForTransport();
            if (money.Amount != decimal.Round(money.Amount, MoneyMapping.Scale))
            {
                throw new InvalidOperationException($"{name} is {money}, which has more than {MoneyMapping.Scale} decimals; the database would round it silently. Round money in the domain before saving.");
            }

            if (decimal.Abs(money.Amount) >= MoneyMapping.MaxAbsoluteAmount)
            {
                throw new InvalidOperationException($"{name} is {money}, which is too large for the column (less than {MoneyMapping.MaxAbsoluteAmount} in absolute value).");
            }

            return;
        }

        foreach (var nested in property.ComplexType.GetComplexProperties())
        {
            CheckMoney(name, nested, entry.ComplexProperty(nested));
        }
    }

    // Every added or changed row of a versioned entity gets a new version, which is the value the next change must name in If-Match. The old value stays as the original value of the
    // concurrency token, so the UPDATE only matches a row nobody else changed in the meantime.
    private void StampVersions()
    {
        ChangeTracker.DetectChanges();
        foreach (var entry in ChangeTracker.Entries<Eolent.Kernel.Domain.IVersioned>().Where(static e => e.State is EntityState.Added or EntityState.Modified))
        {
            entry.Entity.Version = Guid.NewGuid().ToString("N", System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private void EnforceAppendOnly()
    {
        var entry = ChangeTracker.Entries<Eolent.Kernel.Domain.IAppendOnly>().FirstOrDefault(static e => e.State is EntityState.Modified or EntityState.Deleted);
        if (entry is not null)
        {
            throw new InvalidOperationException($"{entry.Metadata.DisplayName()} is append-only: a row is written once and is never changed or deleted.");
        }
    }

    private void EnforceTenancy()
    {
        var entries = ChangeTracker.Entries<ITenantScoped>().Where(static e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted).ToList();
        if (entries.Count == 0)
        {
            return;
        }

        var tenant = _tenant.RequireTenantId();
        foreach (var entry in entries)
        {
            if (entry.State == EntityState.Added)
            {
                if (entry.Entity.TenantId == Guid.Empty)
                {
                    entry.Entity.TenantId = tenant;
                }
                else if (entry.Entity.TenantId != tenant)
                {
                    throw new InvalidOperationException($"{entry.Metadata.DisplayName()} is added for tenant {entry.Entity.TenantId} while the current tenant is {tenant}. A row belongs to the tenant that creates it.");
                }

                continue;
            }

            var original = (Guid)entry.Property(nameof(ITenantScoped.TenantId)).OriginalValue!;
            if (entry.State == EntityState.Modified && entry.Entity.TenantId != original)
            {
                throw new InvalidOperationException($"{entry.Metadata.DisplayName()} changes its tenant. The tenant of a row is immutable.");
            }

            if (original != tenant)
            {
                throw new InvalidOperationException($"{entry.Metadata.DisplayName()} belongs to tenant {original}, not to the current tenant {tenant}.");
            }
        }
    }
}

internal sealed class VersionModelConvention : IModelFinalizingConvention
{
    public void ProcessModelFinalizing(IConventionModelBuilder modelBuilder, IConventionContext<IConventionModelBuilder> conventionContext)
    {
        foreach (var entityType in modelBuilder.Metadata.GetEntityTypes().Where(static e => e.BaseType is null && typeof(Eolent.Kernel.Domain.IVersioned).IsAssignableFrom(e.ClrType)).ToList())
        {
            var version = entityType.FindProperty(nameof(Eolent.Kernel.Domain.IVersioned.Version))
                ?? entityType.Builder.Property(typeof(string), nameof(Eolent.Kernel.Domain.IVersioned.Version))?.Metadata
                ?? throw new InvalidOperationException($"{entityType.DisplayName()} implements IVersioned but has no Version property.");
            version.Builder.IsRequired(true);
            version.Builder.HasMaxLength(64);
            version.Builder.IsConcurrencyToken(true);
        }
    }
}

internal static class ManifestTenancy
{
    /// <summary>Compares entity classes with the manifests: a class in <c>Eolent.&lt;Module&gt;.Domain</c> named like a manifest entity must implement <see cref="ITenantScoped"/> exactly when the entity is tenant-scoped.</summary>
    public static IReadOnlyList<string> Check(IEnumerable<Type> clrTypes, IModuleCatalog catalog)
    {
        var problems = new List<string>();
        var types = clrTypes.ToList();
        foreach (var manifest in catalog.Manifests)
        {
            var prefix = "Eolent." + ManifestNaming.PascalModule(manifest.Name) + ".";
            foreach (var entity in manifest.Entities)
            {
                var type = types.FirstOrDefault(t => t.Name == entity.Name && t.Namespace is { } ns && ns.StartsWith(prefix, StringComparison.Ordinal));
                if (type is null)
                {
                    continue;
                }

                var scoped = typeof(ITenantScoped).IsAssignableFrom(type);
                if (entity.Tenancy == Tenancy.TenantScoped && !scoped)
                {
                    problems.Add($"{type.FullName} is tenantScoped in the manifest of \"{manifest.Name}\" but does not implement ITenantScoped, so its rows would not be isolated by tenant");
                }
                else if (entity.Tenancy == Tenancy.None && scoped)
                {
                    problems.Add($"{type.FullName} has tenancy none in the manifest of \"{manifest.Name}\" but implements ITenantScoped");
                }
            }
        }

        return problems;
    }
}

/// <summary>Isolates every <see cref="ITenantScoped"/> entity of the finished model and checks the model against the manifests.</summary>
internal sealed class TenantModelConvention(EolentDbContext context, IModuleCatalog? catalog) : IModelFinalizingConvention
{
    public void ProcessModelFinalizing(IConventionModelBuilder modelBuilder, IConventionContext<IConventionModelBuilder> conventionContext)
    {
        foreach (var entityType in modelBuilder.Metadata.GetEntityTypes().Where(static e => e.BaseType is null && typeof(ITenantScoped).IsAssignableFrom(e.ClrType)).ToList())
        {
            var tenantId = entityType.FindProperty(nameof(ITenantScoped.TenantId))
                ?? entityType.Builder.Property(typeof(Guid), nameof(ITenantScoped.TenantId))?.Metadata
                ?? throw new InvalidOperationException($"{entityType.DisplayName()} implements ITenantScoped but has no TenantId property.");

            // A concurrency token is part of the WHERE clause of every UPDATE and DELETE, so a write names the tenant in SQL: attaching an
            // entity by key with a forged TenantId cannot change a row of another tenant, the statement matches no row and EF throws
            // DbUpdateConcurrencyException, the same as for a row that does not exist.
            tenantId.Builder.IsRequired(true);
            tenantId.Builder.IsConcurrencyToken(true);
            entityType.Builder.HasIndex([tenantId]);
            entityType.SetQueryFilter(Filter(entityType.ClrType));
        }

        if (catalog is not null)
        {
            var problems = ManifestTenancy.Check(modelBuilder.Metadata.GetEntityTypes().Select(static e => e.ClrType), catalog);
            if (problems.Count > 0)
            {
                throw new ManifestException("The data model", problems);
            }
        }
    }

    private LambdaExpression Filter(Type entityType)
    {
        // e => EF.Property<Guid>(e, "TenantId") == context.CurrentTenantId. The model is cached per context type, so the context captured here is only a
        // placeholder: EF rewrites a DbContext constant to the instance that runs the query (the contract test "The_filter_follows_the_current_tenant_of_each_context_instance" pins this).
        var parameter = Expression.Parameter(entityType, "e");
        var tenantId = Expression.Call(typeof(EF), nameof(EF.Property), [typeof(Guid)], parameter, Expression.Constant(nameof(ITenantScoped.TenantId)));
        var current = Expression.Property(Expression.Constant(context), nameof(EolentDbContext.CurrentTenantId));
        return Expression.Lambda(Expression.Equal(tenantId, current), parameter);
    }
}
