using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Loading;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Numbering;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.RecordAccess;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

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

    /// <summary>The series of gap-free numbers of the tenants.</summary>
    public DbSet<SequenceRow> Sequences => Set<SequenceRow>();

    /// <summary>The tenant the query filters use. Throws when none is established, so no query runs across tenants. Public because EF evaluates the filter through it.</summary>
    /// <exception cref="TenantRequiredException">No tenant is established.</exception>
    public Guid CurrentTenantId => _tenant.RequireTenantId();

#pragma warning disable CA1822 // Instance members on purpose: EF rewrites the context constant of a query filter to the running instance, and only a member of it is evaluated per query.
    /// <summary>The user whose rows the record access filter lets through; null when the caller is no user or there is no scope. Public because EF evaluates the filter through it.</summary>
    public Guid? CurrentUserId => AmbientRecordScope.Current?.UserId;

    /// <summary>The departments whose rows the record access filter lets through. Public because EF evaluates the filter through it.</summary>
    public IReadOnlyList<Guid?> CurrentDepartmentIds => AmbientRecordScope.Current?.DepartmentIds ?? [];

    /// <summary>Whether the caller sees every row of the owned entity (ReadAll, or the explicit system context). Public because EF evaluates the filter through it.</summary>
    public bool SeesAll(string entity) => AmbientRecordScope.Current?.SeesAll(entity) == true;
#pragma warning restore CA1822

    /// <summary>Whether the current tenant is the bound tenant of <paramref name="module"/>; with no tenant established it throws. Public because EF evaluates the filter through it.</summary>
    public bool SeesBoundRows(string module) => CurrentTenantId == BoundTenantOf(module);

    // The provider of the application, from the services the context was registered in; with none (a context made by hand) no tenant is the bound one, so nothing is shown.
    private Guid? BoundTenantOf(string module)
        => this.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider?.GetService<IBoundTenantProvider>()?.BoundTenantOf(module);

    // A row of a bound-tenant table is written only in the bound tenant (spec/tenancy.md section 4); in another one the request is refused like any it has no permission for.
    private void EnforceBoundTenant()
    {
        foreach (var entry in ChangeTracker.Entries().Where(static e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted))
        {
            if (entry.Metadata.FindAnnotation(BoundTenantModelExtensions.Module)?.Value is string module && !SeesBoundRows(module))
            {
                throw EolentException.Forbidden();
            }
        }
    }

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        base.OnModelCreating(modelBuilder);

        OutboxRow.Configure(modelBuilder);
        IdempotencyRow.Configure(modelBuilder);
        SequenceRow.Configure(modelBuilder);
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
        configurationBuilder.Conventions.Add(_ => new RecordAccessModelConvention(this, _catalog));
        configurationBuilder.Conventions.Add(static _ => new SoftDeleteModelConvention());
        configurationBuilder.Conventions.Add(static _ => new VersionModelConvention());
        configurationBuilder.Conventions.Add(_ => new BoundTenantModelConvention(this, _catalog));
        var sqlServer = Database.ProviderName?.Contains("SqlServer", StringComparison.Ordinal) == true;
        configurationBuilder.Conventions.Add(_ => new ExactTextMapping.Convention(sqlServer));
        configurationBuilder.Properties<JsonField>().HaveConversion<JsonFieldToString, JsonFieldComparer>();
        configurationBuilder.Conventions.Add(_ => new JsonFieldModelConvention(Database.ProviderName));
        configurationBuilder.Conventions.Add(_ => new LinesModelConvention(_catalog));
    }

    // Work that needs the numbers of the save (an event whose data carries a document number): run once the counters are taken and before the rows are written, in the same transaction.
    internal List<Action> AfterNumbering { get; } = [];

    private void RunAfterNumbering()
    {
        foreach (var hook in AfterNumbering)
        {
            hook();
        }
    }

    // Whether a save since the unit of work began wrote a row of an imported entity. A deleted row leaves the change tracker, so a rule that is checked only at the commit could not be traced to it otherwise.
    internal bool WroteImported { get; set; }

    private void RecordImportedWrites()
        => WroteImported = WroteImported || ChangeTracker.Entries().Any(static e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted && e.Metadata.FindAnnotation(BoundTenantModelExtensions.Module) is not null);

    /// <inheritdoc />
    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        SilenceLoad();
        ApplySoftDeletes();
        LineRecords.Touch(this);
        EnforceAppendOnly();
        EnforceTenancy();
        EnforceBoundTenant();
        RecordAccessChecks.Enforce(this, _catalog);
        EnforceMoneyScale();
        StampVersions();
        CheckLoadedRecords();
        RecordImportedWrites();
        if (NumberRequests().Count > 0)
        {
            // The counters are taken inside an asynchronous transaction with the save; a synchronous save would have to block on it.
            throw new NotSupportedException("An entity that waits for a number from a sequence (IRequiresNumber) is saved with SaveChangesAsync, or through the unit of work.");
        }

        try
        {
            RunAfterNumbering();
            return base.SaveChanges(acceptAllChangesOnSuccess);
        }
        catch (RetryLimitExceededException exception)
        {
            throw Unavailable(exception);
        }
        catch (DbUpdateException exception) when (UniqueViolations.Read(exception) is { } violation)
        {
            throw Named(violation, exception);
        }
        catch (DbUpdateException exception) when (Refused(exception) is { } refused)
        {
            throw refused;
        }
        finally
        {
            AfterNumbering.Clear();
        }
    }

    /// <inheritdoc />
    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        SilenceLoad();
        ApplySoftDeletes();
        LineRecords.Touch(this);
        EnforceAppendOnly();
        EnforceTenancy();
        EnforceBoundTenant();
        RecordAccessChecks.Enforce(this, _catalog);
        EnforceMoneyScale();
        StampVersions();
        CheckLoadedRecords();
        RecordImportedWrites();
        return SaveWithMappedRetryAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    private async Task<int> SaveWithMappedRetryAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken)
    {
        try
        {
            var numbered = NumberRequests();
            if (numbered.Count == 0)
            {
                RunAfterNumbering();
                return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken).ConfigureAwait(false);
            }

            return await SaveNumberedAsync(numbered, acceptAllChangesOnSuccess, cancellationToken).ConfigureAwait(false);
        }
        catch (RetryLimitExceededException exception)
        {
            throw Unavailable(exception);
        }
        catch (DbUpdateException exception) when (UniqueViolations.Read(exception) is { } violation)
        {
            // Another request got there first: a typed error, so the application can answer with the message of its own check.
            throw Named(violation, exception);
        }
        catch (DbUpdateException exception) when (Refused(exception) is { } refused)
        {
            throw refused;
        }
        finally
        {
            AfterNumbering.Clear();
        }
    }

    // The properties of the index or key the database named, looked up in the model: the rows of the save first, so that a name two tables share is read from the table that was written.
    private UniqueViolationException Named(UniqueViolationException violation, DbUpdateException exception)
    {
        if (violation.ConstraintName is not { } name)
        {
            return violation;
        }

        var rule = exception.Entries.Select(static entry => entry.Metadata).Concat(Model.GetEntityTypes())
            .Select(type => (Type: type, Properties: type.GetIndexes().FirstOrDefault(index => index.GetDatabaseName() == name)?.Properties
                ?? type.GetKeys().FirstOrDefault(key => key.GetName() == name)?.Properties))
            .FirstOrDefault(static found => found.Properties is not null);
        if (rule.Properties is null)
        {
            // The model does not know this rule (an index added by hand in a migration), so it is not known to leave the tenant out: a 409 that names nothing (spec/error-format.md section 4a).
            return violation;
        }

        // The keys that tie a table an entity owns beside its own (an owned collection, the link table of a many-to-many) to the tenant-scoped row: such a table has no tenant column, and a rule of it
        // that holds the key of an owning row is a rule of that row. Without one it is judged as a rule of the entity's own table without the tenant.
        var owners = Owners(rule.Type).Where(static key => IsTenantData(key.PrincipalEntityType)).ToList();
        var held = owners.Where(key => key.Properties.All(rule.Properties.Contains)).SelectMany(static key => key.Properties).ToList();
        var tenantData = typeof(ITenantScoped).IsAssignableFrom(rule.Type.ClrType) || owners.Count > 0;
        return new UniqueViolationException(violation.Message, violation.InnerException!)
        {
            ConstraintName = name,
            Properties = [.. rule.Properties.Where(property => property.Name != nameof(ITenantScoped.TenantId) && !held.Contains(property)).Select(static property => property.Name)],
            AcrossTenants = tenantData && held.Count == 0 && !rule.Properties.Any(static property => property.Name == nameof(ITenantScoped.TenantId)),
        };
    }

    private static IEnumerable<IReadOnlyForeignKey> Owners(IReadOnlyEntityType type)
        => type.FindOwnership() is { } ownership
            ? [ownership]
            : type.GetForeignKeys().Where(key => key.PrincipalEntityType.GetSkipNavigations().Any(navigation => navigation.JoinEntityType == type));

    private static bool IsTenantData(IReadOnlyEntityType type)
        => typeof(ITenantScoped).IsAssignableFrom(type.ClrType) || (type.FindOwnership() is { } ownership && IsTenantData(ownership.PrincipalEntityType));

    // What a batch of the unit of work must undo outside the database when it rolls back; null outside a batch.
    internal List<Func<Task>>? UndoOnRollback { get; set; }

    /// <summary>
    /// Registers how to undo an effect that the transaction cannot roll back, such as content written to a store, for a batch of the unit of work (<see cref="Eolent.Kernel.Persistence.IUnitOfWork.ExecuteBatchAsync{T}"/>):
    /// it runs when the item or the whole batch is rolled back. Outside a batch nothing is registered. <paramref name="undo"/> must not throw for what it cannot undo.
    /// </summary>
    public void OnBatchRollback(Func<Task> undo)
    {
        ArgumentNullException.ThrowIfNull(undo);
        UndoOnRollback?.Add(undo);
    }

    // Undoes what was registered after the first `from` entries, newest first.
    internal async Task UndoAsync(int from)
    {
        while (UndoOnRollback is { } list && list.Count > from)
        {
            var undo = list[^1];
            list.RemoveAt(list.Count - 1);
            await undo().ConfigureAwait(false);
        }
    }

    // True while the unit of work saves with a retention period of 0: a delete of a soft-deletable row then stays a delete (a purge at once).
    internal bool PurgeAtOnce { get; set; }

    /// <summary>
    /// The only place that turns the delete of a soft-deletable row into the flag (hub ADR 0039): the entry becomes a change of <c>IsDeleted</c>, <c>DeletedAt</c> and <c>DeletedBy</c> (the caller, none for the system).
    /// Inside a <see cref="EolentDbContextSoftDelete.Purging"/> scope, or while a retention period of 0 purges at once, it does nothing, so the delete stays a delete. Called first by every save and by the unit of work before it runs the deletion handlers.
    /// </summary>
    /// <remarks>Idempotent: a converted entry is no longer <c>Deleted</c>, so the second call (the unit of work's, then the save's) finds nothing; the handler loop in <c>EfUnitOfWork</c> relies on that order.</remarks>
    /// <param name="now">The time to stamp; the system clock for a save that does not go through the unit of work.</param>
    internal void ApplySoftDeletes(DateTimeOffset? now = null)
    {
        if (SoftDelete.IsPurging || PurgeAtOnce)
        {
            return;
        }

        ChangeTracker.DetectChanges();
        var entries = ChangeTracker.Entries<Eolent.Kernel.Domain.ISoftDeletable>().Where(static e => e.State == EntityState.Deleted).ToList();
        if (entries.Count == 0)
        {
            return;
        }

        var at = now ?? DateTimeOffset.UtcNow;
        var by = CallerId();
        foreach (var entry in entries)
        {
            // Unchanged first: only the three properties are written, not the whole row.
            entry.State = EntityState.Unchanged;
            entry.Entity.IsDeleted = true;
            entry.Entity.DeletedAt = at;
            entry.Entity.DeletedBy = by;
            entry.Property(nameof(Eolent.Kernel.Domain.ISoftDeletable.IsDeleted)).IsModified = true;
            entry.Property(nameof(Eolent.Kernel.Domain.ISoftDeletable.DeletedAt)).IsModified = true;
            entry.Property(nameof(Eolent.Kernel.Domain.ISoftDeletable.DeletedBy)).IsModified = true;
        }
    }

    // The principal for DeletedBy (spec/soft-delete.md section 2): the caller itself, whose token made the request. For an agent that is the agent, never the user it acts for (the audit entry
    // names that user), and for a host principal the operator. Null for the system. A scope with no caller (code that sets a record scope by hand) names its user. A scope whose grants could not
    // be resolved throws when asked for the user (RecordScope); a delete of a row that nobody owns is still served in that case, so the stamp is then left empty like the system's rather than
    // failing an unrelated save.
    private static Guid? CallerId()
    {
        if (new AmbientCaller().Current is { } caller)
        {
            return caller.Id;
        }

        try
        {
            return AmbientRecordScope.Current?.UserId;
        }
        catch (EolentUnavailableException)
        {
            return null;
        }
    }

    private List<(IRequiresNumber Entity, string Key)> NumberRequests()
        => [.. ChangeTracker.Entries<IRequiresNumber>().Where(static e => e.State is EntityState.Added or EntityState.Modified && e.Entity.NumberSequenceKey is not null).Select(static e => (e.Entity, e.Entity.NumberSequenceKey!))];

    // Entities that need a number from a gap-free series: the counters are taken and the entities saved in ONE transaction. The statement that advances a counter locks its row until the transaction ends, so
    // concurrent savers of the same series queue up, and a save that fails rolls the counter back: no number is ever lost to a failed save. A transient failure repeats the whole attempt, numbers included.
    private async Task<int> SaveNumberedAsync(List<(IRequiresNumber Entity, string Key)> requests, bool acceptAllChangesOnSuccess, CancellationToken cancellationToken)
    {
        var tenant = _tenant.RequireTenantId();
        if (Database.CurrentTransaction is not null)
        {
            // The caller has a transaction of its own (and, with a retrying strategy, runs inside an execution strategy it owns): the counters are taken and the entities saved in it, and the caller commits or rolls back.
            await AssignNumbersAsync(requests, tenant, cancellationToken).ConfigureAwait(false);
            RunAfterNumbering();
            return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken).ConfigureAwait(false);
        }

        if (Database.ProviderName?.Contains("InMemory", StringComparison.Ordinal) == true)
        {
            // No transactions here (tests only): the counter is a tracked change saved with the entity.
            await AssignNumbersAsync(requests, tenant, cancellationToken).ConfigureAwait(false);
            RunAfterNumbering();
            return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken).ConfigureAwait(false);
        }

        // Series created in this unit of work take their numbers from the tracked row, which an attempt advances: remember where each started so that a repeated attempt starts there too.
        var created = ChangeTracker.Entries<SequenceRow>().Where(static e => e.State == EntityState.Added).Select(static e => (e.Entity, e.Entity.Current)).ToList();
        return await Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            foreach (var (row, start) in created)
            {
                row.Current = start;
            }

            var transaction = await Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                await AssignNumbersAsync(requests, tenant, cancellationToken).ConfigureAwait(false);
                RunAfterNumbering();
                // The changes are accepted only after the commit succeeded: if the commit fails and the strategy repeats the attempt, the tracker still holds what has to be written again.
                var saved = await base.SaveChangesAsync(false, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                if (acceptAllChangesOnSuccess)
                {
                    ChangeTracker.AcceptAllChanges();
                }

                return saved;
            }
        }).ConfigureAwait(false);
    }

    private async Task AssignNumbersAsync(List<(IRequiresNumber Entity, string Key)> requests, Guid tenant, CancellationToken cancellationToken)
    {
        // Every saver locks the series in the same order (by key), so two saves that number from the same pair of series cannot deadlock; the entities keep their own order for the save itself.
        foreach (var (entity, key) in requests.OrderBy(static r => r.Key, StringComparer.Ordinal))
        {
            SequenceLimits.ValidateKey(key);
            entity.AssignNumber(await SequenceCounter.NextAsync(this, tenant, key, cancellationToken).ConfigureAwait(false));
        }
    }

    // A rule of the other application's database refused a write to its tables: an answer of its own, not a fault.
    private static DatabaseRefusedException? Refused(DbUpdateException exception)
        => DatabaseRefusals.Imported([.. exception.Entries]) ? DatabaseRefusals.Read(exception) : null;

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

    // Inside a load nothing is saved that would leave the process (spec/load.md section 6), whoever added it.
    private void SilenceLoad()
    {
        if (!LoadScope.IsActive)
        {
            return;
        }

        var audited = LoadScope.Current!.Audited;
        foreach (var entry in ChangeTracker.Entries<IOutboundRow>().Where(static e => e.State == EntityState.Added).ToList())
        {
            if (audited && entry.Entity is OutboxRow { Type: Eolent.Kernel.Audit.AuditEntryFactory.EntryEvent })
            {
                continue;
            }

            entry.State = EntityState.Detached;
        }
    }

    // What a load has to check before a row is written: a database rounds a decimal with too many places without a word, a number from a series would be a new one in place of the old one,
    // and the load map needs the version that the record got.
    private void CheckLoadedRecords()
    {
        if (LoadScope.Current is not { } load)
        {
            return;
        }

        if (NumberRequests().Count > 0)
        {
            throw new InvalidOperationException("The create assigns a number from a series. A loaded record keeps its old number, so such an entity is not loaded by its normal create (spec/load.md section 5.3).");
        }

        // A record that is removed for good: its version before, so a delete over a change that was made meanwhile is seen.
        foreach (var entry in ChangeTracker.Entries<Eolent.Kernel.Domain.IVersioned>().Where(static e => e.State == EntityState.Deleted))
        {
            if (load.RecordId is { } removed && entry.Metadata.FindPrimaryKey() is { Properties: [var key] } && entry.Property(key.Name).CurrentValue is Guid value && value == removed)
            {
                load.RecordBefore ??= entry.Property(nameof(Eolent.Kernel.Domain.IVersioned.Version)).OriginalValue as string;
            }
        }

        foreach (var entry in ChangeTracker.Entries().Where(static e => e.State is EntityState.Added or EntityState.Modified))
        {
            CheckDecimals("", entry.Properties, entry.ComplexProperties);

            if (load.RecordId is { } record && entry.Metadata.FindPrimaryKey() is { Properties: [var id] } && entry.Property(id.Name).CurrentValue is Guid recordKey && recordKey == record)
            {
                load.Unowned = entry.Entity is IOwnedByPerson or IOwnedByDepartment
                    && entry.Entity is not IOwnedByPerson { OwnerUserId: not null } && entry.Entity is not IOwnedByDepartment { DepartmentId: not null };
            }

            if (entry.Entity is Eolent.Kernel.Domain.IRecordLine line && line.Id == load.RecordId)
            {
                load.RecordVersion = LineFingerprint.Of(entry.Metadata, line);
            }

            if (entry.Entity is Eolent.Kernel.Domain.IVersioned versioned && entry.Metadata.FindPrimaryKey() is { Properties: [var key] } && entry.Property(key.Name).CurrentValue is Guid own)
            {
                if (own == load.RecordId)
                {
                    if (entry.State == EntityState.Modified)
                    {
                        load.RecordBefore ??= entry.Property(nameof(Eolent.Kernel.Domain.IVersioned.Version)).OriginalValue as string;
                    }

                    load.RecordVersion = versioned.Version;
                }
                else if (entry.State == EntityState.Modified && entry.Property(nameof(Eolent.Kernel.Domain.IVersioned.Version)).OriginalValue is string before)
                {
                    load.Change(own, before, versioned.Version);
                }
            }
        }
    }

    // A decimal with more places than its column keeps would be rounded by the database without a word. A decimal has 28 places at most, so a column that keeps more needs no check. Money has a check of its own (CheckMoney).
    private static void CheckDecimals(string path, IEnumerable<Microsoft.EntityFrameworkCore.ChangeTracking.PropertyEntry> properties, IEnumerable<Microsoft.EntityFrameworkCore.ChangeTracking.ComplexPropertyEntry> nested)
    {
        static string PointerOf(string path, string name) => path + "/" + char.ToLowerInvariant(name[0]) + name[1..];
        foreach (var property in properties)
        {
            if (property.CurrentValue is decimal value && ScaleOf(property.Metadata) is { } scale and <= 28 && decimal.Round(value, scale) != value)
            {
                throw new EolentValidationException([new ValidationItem("Eolent.Validation.Invalid", PointerOf(path, property.Metadata.Name))]);
            }
        }

        foreach (var part in nested.Where(static p => p.Metadata.ClrType != typeof(Eolent.Kernel.Monetary.Money)))
        {
            CheckDecimals(PointerOf(path, part.Metadata.Name), part.Properties, part.ComplexProperties);
        }
    }

    // The decimal places the column keeps, from the type it was mapped to; null when the column keeps them all.
    internal static int? ScaleOf(Microsoft.EntityFrameworkCore.Metadata.IReadOnlyProperty property)
    {
        var type = property.FindRelationalTypeMapping()?.StoreType;
        var open = type?.IndexOf('(', StringComparison.Ordinal) ?? -1;
        if (open < 0)
        {
            return property.GetScale();
        }

        var parts = type![(open + 1)..type!.IndexOf(')', open)].Split(',');
        return parts.Length == 2 ? int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture) : 0;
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
    /// <summary>
    /// Compares entity classes with the manifests: a class in the namespace root of its module (<see cref="ModuleNamespaces"/>) named like a manifest entity must implement
    /// <see cref="ITenantScoped"/> exactly when the entity is tenant-scoped. A class in an assembly of a module that is named like its entity but is under no module root is refused.
    /// </summary>
    public static IReadOnlyList<string> Check(IEnumerable<Type> clrTypes, IModuleCatalog catalog)
    {
        var problems = new List<string>();
        var types = clrTypes.ToList();
        problems.AddRange(ModuleNamespaces.Misplaced(catalog, types));
        problems.AddRange(RecordAccessChecks.Check(types, catalog));
        problems.AddRange(SoftDeleteChecks.Check(types, catalog));
        foreach (var type in types)
        {
            if (ModuleNamespaces.Find(catalog, type) is not var (manifest, entity))
            {
                continue;
            }

            var scoped = typeof(ITenantScoped).IsAssignableFrom(type);
            if (entity.Tenancy == Tenancy.TenantScoped && !scoped)
            {
                problems.Add($"{type.FullName} is tenantScoped in the manifest of \"{manifest.Name}\" but does not implement ITenantScoped, so its rows would not be isolated by tenant");
            }
            else if (entity.Tenancy != Tenancy.TenantScoped && scoped)
            {
                var declared = entity.Tenancy == Tenancy.None ? "none" : "boundTenant";
                problems.Add($"{type.FullName} has tenancy {declared} in the manifest of \"{manifest.Name}\" but implements ITenantScoped");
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
            entityType.SetQueryFilter("Tenant", Filter(entityType.ClrType));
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
