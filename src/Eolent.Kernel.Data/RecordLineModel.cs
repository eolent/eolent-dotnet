using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Microsoft.EntityFrameworkCore.Query;

namespace Eolent.Kernel.Data;

/// <summary>
/// Maps the lines entities of the manifests (<c>linesOf</c>, spec/lines.md): the reference of a line to its record, and a query filter next to the tenant filter that shows a line only when its
/// record is shown. The filter asks for the record through its own set, so the tenant, soft delete and record access filters of the record hold for its lines without a second rule.
/// </summary>
internal sealed class LinesModelConvention(IModuleCatalog? catalog) : IModelFinalizingConvention
{
    internal const string FilterName = "Lines";

    /// <summary>The annotation of the foreign key of a line to its record; its value is the resource type of the record (<c>Sales.Order</c>).</summary>
    internal const string Annotation = "Eolent:LinesOf";

    public void ProcessModelFinalizing(IConventionModelBuilder modelBuilder, IConventionContext<IConventionModelBuilder> conventionContext)
    {
        if (catalog is null)
        {
            return;
        }

        var problems = new List<string>();
        var mapped = modelBuilder.Metadata.GetEntityTypes().Where(static e => e.BaseType is null)
            .Select(e => (Type: e, Found: ModuleNamespaces.Find(catalog, e.ClrType))).ToList();
        foreach (var (type, found) in mapped)
        {
            var line = typeof(IRecordLine).IsAssignableFrom(type.ClrType);
            if (found is not var (module, entity) || entity.LinesOf is null)
            {
                if (line)
                {
                    problems.Add($"{type.ClrType.FullName} is a line (IRecordLine) but no manifest declares linesOf for it");
                }

                continue;
            }

            var name = entity.LinesOf[(entity.LinesOf.LastIndexOf('.') + 1)..];
            var parent = mapped.Where(m => m.Found is var (other, record) && other.Name == module.Name && record.Name == name).Select(static m => m.Type).FirstOrDefault();
            if (!line)
            {
                problems.Add($"{type.ClrType.FullName} has linesOf in the manifest of \"{module.Name}\" and must implement IRecordLine");
            }
            else if (parent is null)
            {
                problems.Add($"{type.ClrType.FullName} has linesOf \"{entity.LinesOf}\" but the context maps no class for \"{name}\"");
            }
            else if (!typeof(IVersioned).IsAssignableFrom(parent.ClrType))
            {
                problems.Add($"{parent.ClrType.FullName} has lines and must implement IVersioned: the version of a record covers its lines");
            }
            else
            {
                Map(type, parent, ManifestNaming.PascalModule(module.Name) + "." + name, name + "Id");
            }
        }

        if (problems.Count > 0)
        {
            throw new ManifestException("The data model", problems);
        }
    }

    private static void Map(IConventionEntityType line, IConventionEntityType parent, string resourceType, string property)
    {
        var parentId = line.FindProperty(property) ?? line.Builder.Property(typeof(Guid), property)?.Metadata
            ?? throw new InvalidOperationException($"{line.DisplayName()} has no {property} property.");
        parentId.Builder.IsRequired(true);
        var key = line.Builder.HasRelationship(parent, [parentId]) ?? throw new InvalidOperationException($"{line.DisplayName()}.{property} cannot reference {parent.DisplayName()}.");
        // Never a cascade: the delete of a soft-deletable record would remove its lines for good. LinesDeletionHandler removes them when the record really goes, each with its audit entry.
        // As a data annotation: EF's own convention, which gives a required key a cascade, runs after this one and would override a convention's choice.
        key.OnDelete(DeleteBehavior.NoAction, fromDataAnnotation: true);
        key.Metadata.Builder.HasAnnotation(Annotation, resourceType);
        var position = line.FindProperty(nameof(IRecordLine.Position)) ?? throw new InvalidOperationException($"{line.DisplayName()} has no mapped Position.");
        line.Builder.HasIndex([parentId, position]);
        line.SetQueryFilter(FilterName, Filter(line.ClrType, parent, property));
    }

    private static LambdaExpression Filter(Type line, IConventionEntityType parent, string property)
    {
        // line => <records>.Any(record => record.Id == line.ParentId). The query root is the set of the records, so every filter of the records applies.
        var outer = Expression.Parameter(line, "line");
        var inner = Expression.Parameter(parent.ClrType, "record");
        var same = Expression.Lambda(
            Expression.Equal(
                Expression.Call(typeof(EF), nameof(EF.Property), [typeof(Guid)], inner, Expression.Constant(parent.FindPrimaryKey()!.Properties[0].Name)),
                Expression.Call(typeof(EF), nameof(EF.Property), [typeof(Guid)], outer, Expression.Constant(property))),
            inner);
        var records = new EntityQueryRootExpression((IEntityType)parent);
        return Expression.Lambda(Expression.Call(typeof(Queryable), nameof(Queryable.Any), [parent.ClrType], records, Expression.Quote(same)), outer);
    }
}

/// <summary>What the data layer does about the lines of the records that are being saved.</summary>
internal static class LineRecords
{
    /// <summary>The foreign key of a line to its record; null for an entity that is no line.</summary>
    public static IReadOnlyForeignKey? RecordOf(IReadOnlyEntityType type)
        => type.GetForeignKeys().FirstOrDefault(static k => k.FindAnnotation(LinesModelConvention.Annotation) is not null);

    /// <summary>The id of the record of a tracked line.</summary>
    public static Guid RecordId(EntityEntry line, IReadOnlyForeignKey key) => (Guid)line.Property(key.Properties[0].Name).CurrentValue!;

    /// <summary>
    /// Every change of the lines is a change of their record: a tracked record that is otherwise unchanged is marked so that its version moves, its concurrency token is checked and the
    /// rules of who may write it hold. A line is saved only together with its record.
    /// </summary>
    /// <exception cref="InvalidOperationException">A line is saved whose record the context does not track, or a line moves to another record.</exception>
    public static void Touch(DbContext context)
    {
        context.ChangeTracker.DetectChanges();
        var lines = context.ChangeTracker.Entries<IRecordLine>().Where(static e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted).ToList();
        if (lines.Count == 0)
        {
            return;
        }

        var records = new Dictionary<IReadOnlyEntityType, Dictionary<Guid, EntityEntry>>();
        foreach (var line in lines)
        {
            if (RecordOf(line.Metadata) is not { } key)
            {
                continue;
            }

            var id = RecordId(line, key);
            if (line.State == EntityState.Modified && !Equals(line.Property(key.Properties[0].Name).OriginalValue, id))
            {
                throw new InvalidOperationException($"{line.Metadata.DisplayName()} moves to another record. A line belongs to the record it was added to: remove it there and add a new line to the other record.");
            }

            if (!records.TryGetValue(key.PrincipalEntityType, out var tracked))
            {
                var primary = key.PrincipalKey.Properties[0].Name;
                tracked = context.ChangeTracker.Entries().Where(e => e.Metadata == key.PrincipalEntityType).ToDictionary(e => (Guid)e.Property(primary).CurrentValue!);
                records[key.PrincipalEntityType] = tracked;
            }

            if (!tracked.TryGetValue(id, out var record))
            {
                throw new InvalidOperationException(
                    $"{line.Metadata.DisplayName()} is saved, but its record {key.PrincipalEntityType.DisplayName()} is not tracked by this context. Load the record first, with a tracking query of the same context " +
                    $"(not AsNoTracking), and then add, change or remove its lines and save them together: every change of a line is a change of its record, which gets a new version.");
            }

            if (record.State == EntityState.Unchanged)
            {
                record.Property(nameof(IVersioned.Version)).IsModified = true;
            }
        }
    }
}

/// <summary>Removes the lines of a record that is removed for good (spec/lines.md section 7); a soft delete leaves them, hidden with their record.</summary>
internal sealed class LinesDeletionHandler<TContext>(TContext context) : IDeletionHandler
    where TContext : EolentDbContext
{
    private static readonly MethodInfo LoadMethod = typeof(LinesDeletionHandler<TContext>).GetMethod(nameof(LoadAsync), BindingFlags.Instance | BindingFlags.NonPublic)!;

    public async Task DeletingAsync(IReadOnlyList<object> deleted, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(deleted);
        foreach (var group in deleted.GroupBy(static e => e.GetType()))
        {
            if (context.Model.FindEntityType(group.Key) is not { } record)
            {
                continue;
            }

            foreach (var key in record.GetReferencingForeignKeys().Where(static k => k.FindAnnotation(LinesModelConvention.Annotation) is not null))
            {
                var primary = key.PrincipalKey.Properties[0].Name;
                var ids = group.Select(e => (Guid)context.Entry(e).Property(primary).CurrentValue!).ToList();
                await ((Task)LoadMethod.MakeGenericMethod(key.DeclaringEntityType.ClrType).Invoke(this, [key.Properties[0].Name, ids, cancellationToken])!).ConfigureAwait(false);
            }
        }
    }

    // The record is still in the database, and a soft-deleted record that is purged hides its lines: only the filter of the lines is lifted, the tenant filter stays.
    private async Task LoadAsync<TLine>(string property, List<Guid> ids, CancellationToken cancellationToken)
        where TLine : class
    {
        var lines = await context.Set<TLine>().IgnoreQueryFilters([LinesModelConvention.FilterName]).Where(l => ids.Contains(EF.Property<Guid>(l, property))).ToListAsync(cancellationToken).ConfigureAwait(false);
        context.RemoveRange(lines);
    }
}
