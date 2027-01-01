using System;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;

namespace Eolent.Kernel.Data;

/// <summary>A text column that the database compares by its characters, such as the <c>legacyId</c> of a record that was loaded from another system.</summary>
public static class ExactTextMapping
{
    private const string Annotation = "Eolent:ExactText";

    /// <summary>
    /// Makes the case of the property count on every database, also in a unique index: <c>ab</c> and <c>AB</c> are two values. PostgreSQL compares so by itself; on SQL Server the column gets a binary collation.
    /// SQL Server still does not tell two values apart that differ only in spaces at the end.
    /// </summary>
    public static PropertyBuilder<TProperty> HasExactText<TProperty>(this PropertyBuilder<TProperty> property)
    {
        ArgumentNullException.ThrowIfNull(property);
        return property.HasAnnotation(Annotation, true);
    }

    internal sealed class Convention(bool sqlServer) : IModelFinalizingConvention
    {
        public void ProcessModelFinalizing(IConventionModelBuilder modelBuilder, IConventionContext<IConventionModelBuilder> context)
        {
            foreach (var property in modelBuilder.Metadata.GetEntityTypes().SelectMany(static t => t.GetDeclaredProperties()).Where(static p => p.FindAnnotation(Annotation) is not null).ToList())
            {
                // The mark is not part of the model the migrations see.
                property.RemoveAnnotation(Annotation);
                if (sqlServer)
                {
                    property.SetCollation("Latin1_General_100_BIN2");
                }
            }
        }
    }
}
