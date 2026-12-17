using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.RecordAccess;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;

namespace Eolent.Kernel.Data;

/// <summary>
/// Adds the second filter of ADR 0034 next to the tenant filter: a caller sees the rows of an owned entity that belong to it (<see cref="IOwnedByPerson"/>) or to one of its
/// departments (<see cref="IOwnedByDepartment"/>), and every row when it holds the entity's ReadAll permission. With no scope the filter matches nothing (fails closed).
/// </summary>
internal sealed class RecordAccessModelConvention(EolentDbContext context, IModuleCatalog? catalog) : IModelFinalizingConvention
{
    internal const string FilterName = "RecordAccess";

    public void ProcessModelFinalizing(IConventionModelBuilder modelBuilder, IConventionContext<IConventionModelBuilder> conventionContext)
    {
        foreach (var entityType in modelBuilder.Metadata.GetEntityTypes().Where(static e => e.BaseType is null && Owned(e.ClrType)).ToList())
        {
            if (catalog is null || ModuleNamespaces.Find(catalog, entityType.ClrType) is not var (module, entity) || entity.RecordAccess is null)
            {
                // Without the manifest the entity's name for ReadAll is unknown; the check of the model names the entity that disagrees.
                continue;
            }

            var key = EntityKey(module, entity);
            var person = typeof(IOwnedByPerson).IsAssignableFrom(entityType.ClrType);
            var name = person ? nameof(IOwnedByPerson.OwnerUserId) : nameof(IOwnedByDepartment.DepartmentId);
            var property = entityType.FindProperty(name) ?? entityType.Builder.Property(typeof(Guid?), name)?.Metadata
                ?? throw new InvalidOperationException($"{entityType.DisplayName()} is owned but has no {name} property.");
            property.Builder.IsRequired(false);
            entityType.Builder.HasIndex([entityType.FindProperty(nameof(Eolent.Kernel.Tenants.ITenantScoped.TenantId))!, property]);
            entityType.SetQueryFilter(FilterName, Filter(entityType.ClrType, key, name, person));
        }
    }

    internal static bool Owned(Type type) => typeof(IOwnedByPerson).IsAssignableFrom(type) || typeof(IOwnedByDepartment).IsAssignableFrom(type);

    internal static string EntityKey(ModuleManifest module, ManifestEntity entity) => $"{module.Name}.{entity.Name}";

    private LambdaExpression Filter(Type clr, string key, string property, bool person)
    {
        // e => ctx.SeesAll(key) || (EF.Property<Guid?>(e, p) != null && <the person's id or the department's ids> match). The context is a placeholder that EF replaces by the running instance.
        var parameter = Expression.Parameter(clr, "e");
        var owner = Expression.Call(typeof(EF), nameof(EF.Property), [typeof(Guid?)], parameter, Expression.Constant(property));
        var ctx = Expression.Constant(context);
        var seesAll = Expression.Call(ctx, typeof(EolentDbContext).GetMethod(nameof(EolentDbContext.SeesAll))!, Expression.Constant(key));
        Expression match = person
            ? Expression.Equal(owner, Expression.Property(ctx, nameof(EolentDbContext.CurrentUserId)))
            : Expression.Call(typeof(Enumerable), nameof(Enumerable.Contains), [typeof(Guid?)], Expression.Property(ctx, nameof(EolentDbContext.CurrentDepartmentIds)), owner);
        var own = Expression.AndAlso(Expression.NotEqual(owner, Expression.Constant(null, typeof(Guid?))), match);
        return Expression.Lambda(Expression.OrElse(seesAll, own), parameter);
    }
}

internal static class RecordAccessChecks
{
    /// <summary>The entity's classes agree with the manifest: an entity with recordAccess implements the interface of its rule, and a class that is owned has recordAccess in its manifest.</summary>
    public static IEnumerable<string> Check(IEnumerable<Type> clrTypes, IModuleCatalog catalog)
    {
        foreach (var type in clrTypes)
        {
            if (ModuleNamespaces.Find(catalog, type) is not var (manifest, entity))
            {
                continue;
            }

            var person = typeof(IOwnedByPerson).IsAssignableFrom(type);
            var department = typeof(IOwnedByDepartment).IsAssignableFrom(type);
            switch (entity.RecordAccess?.Rule)
            {
                case null when person || department:
                    yield return $"{type.FullName} is owned (IOwnedBy...) but the manifest of \"{manifest.Name}\" declares no recordAccess for it";
                    break;
                case RecordRule.Person when !person || department:
                    yield return $"{type.FullName} has recordAccess rule person in the manifest of \"{manifest.Name}\" and must implement IOwnedByPerson only";
                    break;
                case RecordRule.Department when !department || person:
                    yield return $"{type.FullName} has recordAccess rule department in the manifest of \"{manifest.Name}\" and must implement IOwnedByDepartment only";
                    break;
                default:
                    break;
            }
        }
    }

    /// <summary>Stamps the owner of the rows added, and refuses the changes that the caller's scope does not allow (spec/record-access.md section 4).</summary>
    public static void Enforce(EolentDbContext context, IModuleCatalog? catalog)
    {
        var entries = context.ChangeTracker.Entries().Where(static e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted && RecordAccessModelConvention.Owned(e.Entity.GetType())).ToList();
        if (entries.Count == 0)
        {
            return;
        }

        var scope = AmbientRecordScope.Current;
        foreach (var entry in entries)
        {
            var person = entry.Entity is IOwnedByPerson;
            var name = person ? nameof(IOwnedByPerson.OwnerUserId) : nameof(IOwnedByDepartment.DepartmentId);
            var key = catalog is not null && ModuleNamespaces.Find(catalog, entry.Entity.GetType()) is var (module, entity) ? $"{module.Name}.{entity.Name}" : entry.Metadata.DisplayName();
            var property = entry.Property(name);
            if (entry.State == EntityState.Added)
            {
                if (person && entry.Entity is IOwnedByPerson owned && owned.OwnerUserId is null && scope?.UserId is { } user)
                {
                    owned.OwnerUserId = user;
                }

                if (property.CurrentValue is null && scope is not { IsSystem: true })
                {
                    throw new InvalidOperationException($"{entry.Metadata.DisplayName()} is owned and the row has no {name}: code with no caller and no system context cannot add one.");
                }

                // Creating a row for somebody else (another person, a department the caller is not in) is giving it away: it needs WriteAll.
                // No scope is not the system context: it has no own rows and no WriteAll.
                if (property.CurrentValue is Guid given
                    && !(scope is not null && (scope.WritesAll(key) || (person ? given == scope.UserId : scope.DepartmentIds.Contains(given)))))
                {
                    throw EolentException.Forbidden();
                }

                continue;
            }

            if (scope is null)
            {
                throw EolentException.Forbidden();
            }

            if (scope.WritesAll(key))
            {
                continue;
            }

            // The owner as the database has it, not as the entry's snapshot says: a row attached without loading it (Update or Remove of a new instance) has the caller's own values as its original.
            var original = (Guid?)entry.GetDatabaseValues()?[name];
            var theirs = original is not null && (person ? original == scope.UserId : scope.DepartmentIds.Contains(original));
            if (!theirs || (entry.State == EntityState.Modified && !Equals(property.CurrentValue, original)))
            {
                // A row that the caller sees only through ReadAll, or an attempt to give a row away, needs WriteAll.
                throw EolentException.Forbidden();
            }
        }
    }
}
