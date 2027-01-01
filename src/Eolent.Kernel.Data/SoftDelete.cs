using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;

namespace Eolent.Kernel.Data;

/// <summary>
/// The names and the scope of soft delete in the data layer (hub ADR 0039, spec/soft-delete.md). The one place that may bypass the <see cref="FilterName"/> filter is this assembly:
/// an architecture test fails when another project names it in <c>IgnoreQueryFilters</c>.
/// </summary>
public static class SoftDelete
{
    /// <summary>The name of the query filter that hides deleted rows.</summary>
    public const string FilterName = "SoftDelete";

    private static readonly AsyncLocal<int> PurgeDepth = new();

    /// <summary>True while a <see cref="EolentDbContextSoftDelete.Purging"/> scope is open on this flow of execution.</summary>
    internal static bool IsPurging => PurgeDepth.Value > 0;

    /// <summary>Opens a purge scope: see <see cref="EolentDbContextSoftDelete.Purging"/>. For a save the caller starts later, in the same flow of execution.</summary>
    public static IDisposable Purging()
    {
        PurgeDepth.Value++;
        return new EndPurge();
    }

    private sealed class EndPurge : IDisposable
    {
        private bool _done;

        public void Dispose()
        {
            if (!_done)
            {
                _done = true;
                PurgeDepth.Value--;
            }
        }
    }
}

/// <summary>
/// The retention period of soft-deleted records in days (hub ADR 0039): the one value of the deployment. The jobs module implements it over its setting <c>Jobs.SoftDelete.RetentionDays</c> (default 30);
/// without it the period is 30. <c>0</c> purges at once: a delete saved through the unit of work stays a real delete, so nothing is left to restore.
/// </summary>
public interface ISoftDeleteRetention
{
    /// <summary>The retention period in days, 0 or more.</summary>
    Task<int> GetDaysAsync(CancellationToken cancellationToken);
}

/// <summary>Reading deleted rows, and the purge scope, on the context.</summary>
public static class EolentDbContextSoftDelete
{
    /// <summary>Every row of <typeparamref name="T"/> the other filters let through, deleted or not.</summary>
    public static IQueryable<T> IncludingDeleted<T>(this EolentDbContext context)
        where T : class, ISoftDeletable
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Set<T>().IgnoreQueryFilters([SoftDelete.FilterName]);
    }

    /// <summary>Only the deleted rows of <typeparamref name="T"/> that the other filters (tenant, record access) let through.</summary>
    public static IQueryable<T> Deleted<T>(this EolentDbContext context)
        where T : class, ISoftDeletable
        => context.IncludingDeleted<T>().Where(static e => e.IsDeleted);

    /// <summary>
    /// Opens a scope in which a tracked delete of a soft-deletable row stays a real delete: the deletion handlers run, the row (and what is stored in it) goes, and the audit entry
    /// is a <c>delete</c> with the action <c>purge</c>. Commit inside the scope. Only the purge of a record by hand and the retention job use it.
    /// </summary>
    public static IDisposable Purging(this EolentDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return SoftDelete.Purging();
    }
}

/// <summary>Restore and purge of a soft-deleted record, for the endpoints and the retention job (hub ADR 0039). Both commit through the unit of work, so the audit entry and the events travel with the change.</summary>
/// <typeparam name="TContext">The application's context.</typeparam>
public sealed class SoftDeleteOperations<TContext>(TContext context, IUnitOfWork unitOfWork)
    where TContext : EolentDbContext
{
    /// <summary>Clears the deletion of the record with this key. The record access and tenant filters still apply.</summary>
    /// <exception cref="EolentException">404: there is no deleted record with that key that the caller sees.</exception>
    public async Task<T> RestoreAsync<T>(object id, CancellationToken cancellationToken)
        where T : class, ISoftDeletable
    {
        var entity = await FindDeletedAsync<T>(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();
        entity.IsDeleted = false;
        entity.DeletedAt = null;
        entity.DeletedBy = null;
        await unitOfWork.CommitAsync(cancellationToken).ConfigureAwait(false);
        return entity;
    }

    /// <summary>Restores like <see cref="RestoreAsync{T}(object, CancellationToken)"/>, when the deleted record still has the version the person saw (spec/many-rows.md section 4).</summary>
    /// <exception cref="EolentException">404: there is no deleted record with that key that the caller sees. 412: it has another version.</exception>
    public async Task<T> RestoreAsync<T>(object id, string version, CancellationToken cancellationToken)
        where T : class, ISoftDeletable, IVersioned
    {
        var entity = await FindDeletedAsync<T>(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();
        return string.Equals(entity.Version, version, StringComparison.Ordinal) ? await RestoreAsync<T>(id, cancellationToken).ConfigureAwait(false) : throw EolentException.PreconditionFailed();
    }

    /// <summary>Removes the deleted record with this key for good, running the deletion handlers (the files of the record go with it).</summary>
    /// <exception cref="EolentException">404: there is no deleted record with that key that the caller sees.</exception>
    public async Task PurgeAsync<T>(object id, CancellationToken cancellationToken)
        where T : class, ISoftDeletable
    {
        var entity = await FindDeletedAsync<T>(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();
        using (context.Purging())
        {
            context.Remove(entity);
            await unitOfWork.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The deleted record with this key, tracked, or null (also for an id that is not a valid key, such as a malformed route value).</summary>
    public async Task<T?> FindDeletedAsync<T>(object id, CancellationToken cancellationToken)
        where T : class, ISoftDeletable
    {
        ArgumentNullException.ThrowIfNull(id);
        var key = context.Model.FindEntityType(typeof(T))?.FindPrimaryKey() is { Properties.Count: 1 } primary
            ? primary.Properties[0]
            : throw new InvalidOperationException($"{typeof(T).Name} has no single-column key.");
        var parameter = Expression.Parameter(typeof(T), "e");
        var property = Expression.Call(typeof(EF), nameof(EF.Property), [key.ClrType], parameter, Expression.Constant(key.Name));
        if (!TryConvertKey(id, key.ClrType, out var value))
        {
            // An id that cannot be the key (a malformed route value) names no record.
            return null;
        }

        var predicate = Expression.Lambda<Func<T, bool>>(Expression.Equal(property, Expression.Constant(value, key.ClrType)), parameter);
        return await context.Deleted<T>().Where(predicate).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    private static bool TryConvertKey(object id, Type keyType, out object? value)
    {
        var target = Nullable.GetUnderlyingType(keyType) ?? keyType;
        value = null;
        if (target.IsInstanceOfType(id))
        {
            value = id;
            return true;
        }

        try
        {
            if (id is string text)
            {
                if (target == typeof(Guid))
                {
                    var parsed = Guid.TryParse(text, out var guid);
                    value = guid;
                    return parsed;
                }

                value = System.ComponentModel.TypeDescriptor.GetConverter(target).ConvertFromInvariantString(text);
                return value is not null;
            }

            value = Convert.ChangeType(id, target, System.Globalization.CultureInfo.InvariantCulture);
            return true;
        }
        catch (Exception exception) when (exception is FormatException or InvalidCastException or OverflowException or NotSupportedException or ArgumentException)
        {
            return false;
        }
    }
}

/// <summary>Adds the <see cref="SoftDelete.FilterName"/> filter to every root <see cref="ISoftDeletable"/> entity of the finished model and checks the model against the manifests.</summary>
internal sealed class SoftDeleteModelConvention : IModelFinalizingConvention
{
    public void ProcessModelFinalizing(IConventionModelBuilder modelBuilder, IConventionContext<IConventionModelBuilder> conventionContext)
    {
        foreach (var entityType in modelBuilder.Metadata.GetEntityTypes().Where(static e => e.BaseType is null && typeof(ISoftDeletable).IsAssignableFrom(e.ClrType)).ToList())
        {
            var isDeleted = entityType.FindProperty(nameof(ISoftDeletable.IsDeleted))
                ?? entityType.Builder.Property(typeof(bool), nameof(ISoftDeletable.IsDeleted))?.Metadata
                ?? throw new InvalidOperationException($"{entityType.DisplayName()} implements ISoftDeletable but has no IsDeleted property.");
            isDeleted.Builder.IsRequired(true);
            if (entityType.FindProperty(nameof(ISoftDeletable.DeletedAt)) is null)
            {
                entityType.Builder.Property(typeof(DateTimeOffset?), nameof(ISoftDeletable.DeletedAt));
            }

            if (entityType.FindProperty(nameof(ISoftDeletable.DeletedBy)) is null)
            {
                entityType.Builder.Property(typeof(Guid?), nameof(ISoftDeletable.DeletedBy));
            }

            // e => !e.IsDeleted
            var parameter = Expression.Parameter(entityType.ClrType, "e");
            var flag = Expression.Call(typeof(EF), nameof(EF.Property), [typeof(bool)], parameter, Expression.Constant(nameof(ISoftDeletable.IsDeleted)));
            entityType.SetQueryFilter(SoftDelete.FilterName, Expression.Lambda(Expression.Not(flag), parameter));
        }
    }
}

internal static class SoftDeleteChecks
{
    /// <summary>An entity is <see cref="ISoftDeletable"/> exactly when its manifest sets <c>softDelete</c>.</summary>
    public static IEnumerable<string> Check(IEnumerable<Type> clrTypes, Eolent.Kernel.Modules.IModuleCatalog catalog)
    {
        foreach (var type in clrTypes)
        {
            if (Eolent.Kernel.Modules.ModuleNamespaces.Find(catalog, type) is not var (manifest, entity))
            {
                continue;
            }

            var soft = typeof(ISoftDeletable).IsAssignableFrom(type);
            if (entity.SoftDelete && !soft)
            {
                yield return $"{type.FullName} has softDelete in the manifest of \"{manifest.Name}\" but does not implement ISoftDeletable, so deleting it would remove the row";
            }
            else if (!entity.SoftDelete && soft)
            {
                yield return $"{type.FullName} implements ISoftDeletable but the manifest of \"{manifest.Name}\" does not set softDelete for it";
            }
        }
    }
}
