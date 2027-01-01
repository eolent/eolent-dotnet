namespace Eolent.Cli.Db;

/// <summary>
/// What a reference of the report can count on. A foreign key that the database enforces (validated, not disabled) means the record referred to is there; without one, old databases often hold
/// rows that name a record that is gone, so the generator makes such a property optional. The planner makes a reference only of a foreign key to the primary key of its target.
/// </summary>
internal static class ReferenceEnforcement
{
    public static void Mark(ImportReport report, DbSchema schema)
    {
        foreach (var table in report.Tables)
        {
            var read = schema.Tables.Find(t => t.Name == table.Table);
            foreach (var column in table.Columns)
            {
                if (column.References is { } reference)
                {
                    reference.Enforced = read?.ForeignKeys.Exists(f => f.Enforced && f.Table == reference.Table && f.Columns.Count == 1 && f.Columns[0] == column.Column) == true ? true : null;
                }
            }
        }
    }
}
