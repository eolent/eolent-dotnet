using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Eolent.Cli.Db;

/// <summary>
/// How the columns that the adoption adds are told from columns of the same name that somebody else made. The column is marked in the transaction that adds it (a column comment on PostgreSQL, the extended property
/// <c>eolent_adoption</c> on SQL Server), with the name of the module, so that an import without its earlier report still knows what a rollback may remove. The fixed names of the index and the constraints are a second sign.
/// </summary>
internal static class AdoptionMarks
{
    /// <summary>The text of the column comment on PostgreSQL, before the name of the module.</summary>
    public const string Comment = "eolent db import: added by the adoption of module ";

    /// <summary>The extended property on SQL Server; its value is the name of the module.</summary>
    public const string Property = "eolent_adoption";

    public static string IndexName(DbKind kind, string table) => kind == DbKind.PostgreSql ? Name(table, "_eolent_id_uq", 63) : Name("UX_" + table, "_eolent_id", 128);

    public static string CheckName(string table) => Name(table, "_eolent_id_nn", 63);

    public static string DefaultName(string table) => Name("DF_" + table, "_eolent_id", 128);

    /// <summary>Whether <c>eolent_id</c> of this table is one that the adoption of this module added.</summary>
    public static bool AddedIdentifier(DbKind kind, DbTable table, string module)
        => table.Column("eolent_id") is { } column && (column.AddedBy is null ? HasOurNames(kind, table, column) : column.AddedBy == module);

    /// <summary>Whether <c>eolent_version</c> of this table is a column that the adoption of this module added.</summary>
    public static bool AddedVersion(DbTable table, string module) => table.Column("eolent_version") is { BaseType: "rowversion" } column && column.AddedBy == module;

    private static bool HasOurNames(DbKind kind, DbTable table, DbColumn column)
        => table.Uniques.Any(u => u.Name == IndexName(kind, table.Name) && u.Columns is ["eolent_id"])
            || (kind == DbKind.PostgreSql ? table.Checks.Any(c => c.Name == CheckName(table.Name)) : column.DefaultName == DefaultName(table.Name));

    // A name that is too long for the database keeps its end and gets a hash of the whole.
    private static string Name(string table, string suffix, int limit)
    {
        var name = table + suffix;
        if (Encoding.UTF8.GetByteCount(name) <= limit)
        {
            return name;
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name)))[..8];
        var head = table;
        while (Encoding.UTF8.GetByteCount(head) > limit - suffix.Length - 9)
        {
            head = head[..^1];
        }

        return head + "_" + hash + suffix;
    }
}
