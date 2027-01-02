using System;
using System.Collections.Generic;

namespace Eolent.Cli.Db;

internal enum DbKind
{
    PostgreSql,
    SqlServer,
}

/// <summary>What the reader found in one schema of one database: the catalogue, and a few counts and codes taken from the rows.</summary>
internal sealed class DbSchema
{
    public required DbKind Kind { get; init; }

    public required string ServerVersion { get; init; }

    public required int MajorVersion { get; init; }

    /// <summary>SQL Server only: whether an index can be built online (Enterprise, Developer and Azure editions).</summary>
    public bool OnlineIndexes { get; init; } = true;

    public required string Schema { get; init; }

    public List<DbTable> Tables { get; } = [];

    public List<DbView> Views { get; } = [];

    /// <summary>For tables that share a key: the counts that help the owner say what belongs together.</summary>
    public List<DbSharedKey> SharedKeys { get; } = [];

    /// <summary>For each table that others share the key of: how many of its rows have no row in any of them.</summary>
    public Dictionary<string, long> RowsWithoutPart { get; } = new(System.StringComparer.Ordinal);

    /// <summary>What the reader could not read (no right, a timeout).</summary>
    public List<DbNote> Notes { get; } = [];

    /// <summary>What the reader did not look at, because a table has too many rows to be read through.</summary>
    public List<DbNote> Unchecked { get; } = [];

    /// <summary>The rows of a column that name no row of the table it is said to refer to.</summary>
    public Dictionary<(string Table, string Column, string Target), long> MissingTargets { get; } = [];
}

/// <summary>A sentence for the report about a table; it is not said when the table is left out.</summary>
internal sealed record DbNote(string Table, string Text);

internal sealed record DbView(string Name);

internal sealed class DbTable
{
    public required string Name { get; init; }

    public long Rows { get; set; }

    public bool RowsExact { get; set; }

    public long Bytes { get; set; }

    public string? Comment { get; set; }

    /// <summary>What the other application calls one row of the table, where it says so in the database (Django's permission names).</summary>
    public string? VerboseName { get; set; }

    /// <summary>PostgreSQL only: row-level security applies to the user that reads, so it may see only some of the rows.</summary>
    public bool RowSecurity { get; set; }

    /// <summary>Why the reader cannot import such a table at all (partitioned, temporal, foreign); null when it can.</summary>
    public string? Unsupported { get; set; }

    public List<DbColumn> Columns { get; } = [];

    public List<string> PrimaryKey { get; } = [];

    public List<DbForeignKey> ForeignKeys { get; } = [];

    public List<DbUnique> Uniques { get; } = [];

    /// <summary>The columns that lead an index of the whole table (the primary key's among them): a list can be sorted and filtered by them without a scan.</summary>
    public HashSet<string> LeadingColumns { get; } = new(StringComparer.Ordinal);

    public List<DbCheck> Checks { get; } = [];

    public List<string> Triggers { get; } = [];

    public DbColumn? Column(string name) => Columns.Find(c => c.Name == name);
}

internal sealed class DbColumn
{
    public required string Name { get; init; }

    /// <summary>The type as the database writes it, for example <c>numeric(10,2)</c>.</summary>
    public required string Type { get; init; }

    /// <summary>The base type name without length, lower case (<c>varchar</c>, <c>int4</c>, <c>nvarchar</c>).</summary>
    public required string BaseType { get; init; }

    public int? Length { get; init; }

    public int? Precision { get; init; }

    public int? Scale { get; init; }

    public bool Nullable { get; init; }

    public string? Default { get; init; }

    /// <summary>The database generates the value: an identity or a sequence.</summary>
    public bool Identity { get; init; }

    public bool Computed { get; init; }

    public string? Comment { get; init; }

    /// <summary>The distinct short codes of the column: from its check constraint, else seen in the rows. Null when the column does not hold codes.</summary>
    public List<string>? Codes { get; set; }

    /// <summary>The module whose adoption added the column, from its mark; null without one.</summary>
    public string? AddedBy { get; set; }

    /// <summary>The name of the default constraint (SQL Server).</summary>
    public string? DefaultName { get; set; }
}

internal sealed record DbForeignKey(string Name, IReadOnlyList<string> Columns, string Schema, string Table, IReadOnlyList<string> ReferencedColumns)
{
    /// <summary>The database holds every row to it: it is validated and not switched off.</summary>
    public bool Enforced { get; init; } = true;
}

internal sealed record DbUnique(string Name, IReadOnlyList<string> Columns, bool Valid);

internal sealed record DbCheck(string Name, string Definition, IReadOnlyList<string> Columns);

/// <summary>A table whose primary key is also a foreign key to another table's primary key.</summary>
internal sealed class DbSharedKey
{
    public required string Child { get; init; }

    public required string Parent { get; init; }

    /// <summary>For each code column of the root: the codes of the root rows that have a row in the child, with how many.</summary>
    public SortedDictionary<string, SortedDictionary<string, long>> SeenWith { get; } = new(System.StringComparer.Ordinal);
}
