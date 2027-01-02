using System;
using System.Linq;
using Eolent.Kernel.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Eolent.Kernel.Data;

// A value that is not acceptable is never saved: it reaches this only when an endpoint did not ask JsonField.Check, which is a mistake of the code, not of the caller.
internal sealed class JsonFieldToString() : ValueConverter<JsonField, string>(static value => Stored(value), static text => JsonField.Parse(text))
{
    private static string Stored(JsonField value)
        => value.IsAcceptable ? value.Text : throw new InvalidOperationException("A value that is not a value of a JSON field is not saved: check it with JsonField.Check first.");
}

// The value does not change, so the snapshot is the value itself; equal as JSON is equal, so that a database that reorders members makes no change.
internal sealed class JsonFieldComparer() : ValueComparer<JsonField>(
    static (left, right) => left == null ? right == null : left.Equals(right),
    static value => value.GetHashCode(),
    static value => value);

// The column of a JSON field: jsonb in PostgreSQL; in SQL Server a text that a check keeps JSON (spec/api-conventions.md section 4, hub ADR 0050).
internal sealed class JsonFieldModelConvention(string? provider) : IModelFinalizingConvention
{
    public void ProcessModelFinalizing(IConventionModelBuilder modelBuilder, IConventionContext<IConventionModelBuilder> conventionContext)
    {
        var npgsql = provider?.Contains("Npgsql", StringComparison.Ordinal) == true;
        var sqlServer = provider?.Contains("SqlServer", StringComparison.Ordinal) == true;
        if (!npgsql && !sqlServer)
        {
            return;
        }

        foreach (var entityType in modelBuilder.Metadata.GetEntityTypes().ToList())
        {
            foreach (var property in entityType.GetDeclaredProperties().Where(static p => p.ClrType == typeof(JsonField)).ToList())
            {
                property.Builder.HasColumnType(npgsql ? "jsonb" : "nvarchar(max)");
                if (sqlServer && entityType.GetTableName() is { } table && property.GetColumnName() is { } column)
                {
                    entityType.Builder.HasCheckConstraint($"CK_{table}_{column}_json", $"ISJSON([{column.Replace("]", "]]", StringComparison.Ordinal)}]) = 1");
                }
            }
        }
    }
}
