using System;
using System.Linq;
using System.Linq.Expressions;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;

namespace Eolent.Kernel.Data;

/// <summary>How a module maps a table that has no tenant column and that another application may also write (hub ADR 0017 and 0018).</summary>
public static class BoundTenantModelExtensions
{
    internal const string Module = "Eolent:BoundTenant";

    internal const string Identifier = "Eolent:ImportedIdentifier";

    /// <summary>
    /// The rows of this table belong to the bound tenant of <paramref name="moduleName"/>: in any other tenant a query finds none and a save is refused. The class of a <c>boundTenant</c> entity of the
    /// manifest needs no call; the class of a further table of the same record (a part) does.
    /// </summary>
    public static EntityTypeBuilder<TEntity> HasBoundTenant<TEntity>(this EntityTypeBuilder<TEntity> builder, string moduleName)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(moduleName);
        builder.HasAnnotation(Module, moduleName);
        return builder;
    }

    /// <summary>
    /// The identifier the API uses for a row of an imported table (<c>eolent_id</c>): the database gives it and nothing writes it, so EF Core reads it after an insert and leaves it out of every statement.
    /// Map the key of the table as the key of the entity; it stays inside the application.
    /// </summary>
    public static PropertyBuilder<Guid> IsImportedIdentifier(this PropertyBuilder<Guid> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        // A default of the database, so EF Core makes no identifier of its own. What the default is stands in the table; the expression here is never run, the table being excluded from migrations.
        builder.ValueGeneratedOnAdd().HasDefaultValueSql("NULL");
        builder.Metadata.SetBeforeSaveBehavior(PropertySaveBehavior.Ignore);
        builder.Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
        builder.HasAnnotation(Identifier, true);
        return builder;
    }
}

/// <summary>Filters every bound-tenant entity by the tenant of the request (the filter has the name of the tenant filter, so the one cannot be switched off without the other).</summary>
internal sealed class BoundTenantModelConvention(EolentDbContext context, IModuleCatalog? catalog) : IModelFinalizingConvention
{
    public void ProcessModelFinalizing(IConventionModelBuilder modelBuilder, IConventionContext<IConventionModelBuilder> conventionContext)
    {
        foreach (var entityType in modelBuilder.Metadata.GetEntityTypes().Where(static e => e.BaseType is null).ToList())
        {
            var module = entityType.FindAnnotation(BoundTenantModelExtensions.Module)?.Value as string;
            if (catalog is not null && ModuleNamespaces.Find(catalog, entityType.ClrType) is var (manifest, entity) && entity.Tenancy == Tenancy.BoundTenant)
            {
                module = manifest.Name;
                entityType.Builder.HasAnnotation(BoundTenantModelExtensions.Module, module);
            }

            if (module is null)
            {
                continue;
            }

            if (typeof(ITenantScoped).IsAssignableFrom(entityType.ClrType))
            {
                throw new InvalidOperationException($"{entityType.DisplayName()} belongs to the bound tenant of \"{module}\" and implements ITenantScoped: a bound-tenant table has no tenant column.");
            }

            var parameter = Expression.Parameter(entityType.ClrType, "e");
            var sees = Expression.Call(Expression.Constant(context), nameof(EolentDbContext.SeesBoundRows), null, Expression.Constant(module));
            entityType.SetQueryFilter("Tenant", Expression.Lambda(sees, parameter));
        }
    }
}
