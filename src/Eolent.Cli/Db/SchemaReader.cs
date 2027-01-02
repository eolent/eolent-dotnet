using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Cli.Db;

/// <summary>
/// Reads one schema of an existing database. It only reads: every statement is a SELECT (and the settings of the session), with a statement timeout and a lock timeout. Of the rows it reads counts, and the distinct values of
/// columns that can hold only short codes (never a column that looks like a name, an address, an e-mail address, free text, a secret, or who did something).
/// </summary>
internal abstract partial class SchemaReader(DbConnection connection, string schema, long exactCountBelow)
{
    /// <summary>The longest code and the most distinct codes a column may hold to be listed.</summary>
    public const int MaxCodeLength = 10;

    public const int MaxCodes = 12;

    /// <summary>The most rows looked at when the codes of a column are collected.</summary>
    public const int CodeSample = 100_000;

    /// <summary>A table that the database estimates to hold this many rows or more is not read through: the estimate is reported.</summary>
    public const long ExactCountBelow = 2_000_000;

    protected DbConnection Connection { get; } = connection;

    protected string Schema { get; } = schema;

    protected DbTransaction? Transaction { get; set; }

    public static SchemaReader Create(DbKind kind, DbConnection connection, string schema, long exactCountBelow = ExactCountBelow)
        => kind == DbKind.PostgreSql ? new PostgreSqlSchemaReader(connection, schema, exactCountBelow) : new SqlServerSchemaReader(connection, schema, exactCountBelow);

    public abstract Task<DbSchema> ReadAsync(CancellationToken cancellationToken);

    /// <summary>Runs what reads after <see cref="ReadAsync"/> as that did.</summary>
    protected virtual Task ReadOnlyAsync(Func<Task> work, CancellationToken cancellationToken) => work();

    /// <summary>Counts, for columns that are said to hold the key of a table without a foreign key, the rows that name no row of it.</summary>
    public Task CountMissingTargetsAsync(DbSchema result, IReadOnlyCollection<(string Table, string Column, string Target)> references, CancellationToken cancellationToken)
        => ReadOnlyAsync(
            async () =>
            {
                foreach (var reference in references)
                {
                    var table = result.Tables.Single(t => t.Name == reference.Table);
                    var target = result.Tables.Single(t => t.Name == reference.Target);
                    var name = $"{reference.Table}.{reference.Column}";
                    // Where policies hide rows of the target, a hidden row would look like a missing one; where they hide rows that refer to it, the count would be too low.
                    var hidden = string.Join(" and ", new[] { table, target }.Where(static t => t.RowSecurity).Select(static t => t.Name).Distinct());
                    if (hidden.Length > 0 || TooLarge(table) || TooLarge(target))
                    {
                        var cause = hidden.Length > 0 ? $"row-level security may hide rows of {hidden}" : "too many rows to read through";
                        result.Unchecked.Add(new DbNote(table.Name, $"{name}: {cause}, so its rows that name no row of {target.Name} were not counted"));
                        continue;
                    }

                    var column = "r." + Quote(reference.Column);
                    var sql = $"SELECT COUNT(*) FROM {Table(table.Name)} AS r WHERE {column} IS NOT NULL AND NOT EXISTS (SELECT 1 FROM {Table(target.Name)} AS c WHERE c.{Quote(target.PrimaryKey[0])} = {column})";
                    if (!await TryAsync(async () => result.MissingTargets[reference] = (await QueryAsync(sql, r => Convert.ToInt64(r.GetValue(0), CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false))[0], cancellationToken).ConfigureAwait(false))
                    {
                        result.Unchecked.Add(new DbNote(table.Name, $"{name}: its rows that name no row of {target.Name} could not be counted"));
                    }
                }
            },
            cancellationToken);

    protected abstract string Quote(string name);

    /// <summary>A query of at most <paramref name="rows"/> rows of <paramref name="from"/>.</summary>
    protected abstract string Top(int rows, string select, string from);

    /// <summary>Runs a query that may fail without ending the reading: false when it did.</summary>
    protected abstract Task<bool> TryAsync(Func<Task> work, CancellationToken cancellationToken);

    protected string Table(string name) => Quote(Schema) + "." + Quote(name);

    protected async Task<int> ExecuteAsync(string sql, CancellationToken cancellationToken)
    {
        await using var command = Command(sql);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    protected async Task<List<T>> QueryAsync<T>(string sql, Func<DbDataReader, T> map, CancellationToken cancellationToken)
    {
        await using var command = Command(sql);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var rows = new List<T>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(map(reader));
        }

        return rows;
    }

    private DbCommand Command(string sql)
    {
        var command = Connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = Transaction;
        command.CommandTimeout = 60;
        var parameter = command.CreateParameter();
        parameter.ParameterName = "schema";
        parameter.Value = Schema;
        command.Parameters.Add(parameter);
        return command;
    }

    /// <summary>Counts, codes and the facts about shared keys, once the catalogue has been read.</summary>
    protected async Task ReadRowsAsync(DbSchema result, CancellationToken cancellationToken)
    {
        foreach (var table in result.Tables.Where(t => t.Unsupported is null))
        {
            if (TooLarge(table))
            {
                continue;
            }

            var estimate = table.Rows;
            if (!await TryAsync(async () => table.Rows = (await QueryAsync("SELECT COUNT(*) FROM " + Table(table.Name), r => Convert.ToInt64(r.GetValue(0), CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false))[0], cancellationToken).ConfigureAwait(false))
            {
                result.Notes.Add(new DbNote(table.Name, $"{table.Name}: the rows could not be counted"));
                table.Rows = Math.Max(table.Rows, 0);
                continue;
            }

            // A count under row-level security is of the visible rows only; the estimate is of all of them.
            table.RowsExact = !table.RowSecurity;
            table.Rows = table.RowSecurity ? Math.Max(estimate, table.Rows) : table.Rows;
        }

        foreach (var table in result.Tables.Where(t => t.Unsupported is null))
        {
            foreach (var column in table.Columns.Where(c => CanHoldCodes(table, c)))
            {
                await ReadCodesAsync(result, table, column, cancellationToken).ConfigureAwait(false);
            }
        }

        await ReadSharedKeysAsync(result, cancellationToken).ConfigureAwait(false);
        await ReadVerboseNamesAsync(result, cancellationToken).ConfigureAwait(false);
    }

    // Django writes the name of each model into its permissions ("Can add itens venda"): the words of a table name that joins them.
    private async Task ReadVerboseNamesAsync(DbSchema result, CancellationToken cancellationToken)
    {
        if (!result.Tables.Exists(static t => t.Name == "django_content_type") || !result.Tables.Exists(static t => t.Name == "auth_permission"))
        {
            return;
        }

        const string add = "Can add ";
        var sql = "SELECT c.app_label, c.model, p.name FROM " + Table("django_content_type") + " c JOIN " + Table("auth_permission") + " p ON p.content_type_id = c.id WHERE p.codename = CONCAT('add_', c.model)";
        List<(string App, string Model, string Name)> names = [];
        if (!await TryAsync(async () => names = await QueryAsync(sql, r => (r.GetString(0), r.GetString(1), r.GetString(2)), cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        foreach (var (app, model, name) in names.Where(static n => n.Name.StartsWith(add, StringComparison.Ordinal)))
        {
            if (result.Tables.Find(t => t.Name == app + "_" + model) is { } table)
            {
                table.VerboseName = name[add.Length..];
            }
        }
    }

    private bool TooLarge(DbTable table) => table.Rows >= 0 && table.Rows >= exactCountBelow;

    private static bool CanHoldCodes(DbTable table, DbColumn column)
        => column.BaseType is "varchar" or "bpchar" or "nvarchar" or "char" or "nchar"
            && !column.Computed
            && !table.PrimaryKey.Contains(column.Name)
            && !table.ForeignKeys.Any(f => f.Columns.Contains(column.Name))
            && !table.Uniques.Any(u => u.Columns.Contains(column.Name))
            && !Sensitive.LooksPersonalOrSecret(column.Name)
            && (column.Length is > 0 and <= MaxCodeLength || CodesOfCheck(table, column) is not null);

    private async Task ReadCodesAsync(DbSchema result, DbTable table, DbColumn column, CancellationToken cancellationToken)
    {
        if (CodesOfCheck(table, column) is { } declared)
        {
            column.Codes = declared;
            return;
        }

        var name = Quote(column.Name);
        var sample = Top(CodeSample, name + " AS v", Table(table.Name) + " WHERE " + name + " IS NOT NULL");
        var sql = Top(MaxCodes + 1, "v, COUNT(*) AS n", "(" + sample + ") AS s GROUP BY v");
        List<(string Value, long Count)> values = [];
        if (!await TryAsync(async () => values = await QueryAsync(sql, r => (r.GetString(0).TrimEnd(), Convert.ToInt64(r.GetValue(1), CultureInfo.InvariantCulture)), cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false))
        {
            result.Notes.Add(new DbNote(table.Name, $"{table.Name}.{column.Name}: its codes could not be read"));
            return;
        }

        // Codes repeat. A column whose values are mostly different (a plate, initials, a number) is not listed: a value of it could name a person.
        if (values.Count is > 0 and <= MaxCodes && values.Sum(v => v.Count) >= values.Count * 2 && values.All(v => CodeValue().IsMatch(v.Value)))
        {
            column.Codes = [.. values.Select(v => v.Value).Distinct().Order(StringComparer.Ordinal)];
        }
    }

    [GeneratedRegex("^[A-Za-z0-9_+.-]{1,10}$")]
    private static partial Regex CodeValue();

    [GeneratedRegex("N?'((?:[^']|'')*)'")]
    private static partial Regex Literal();

    [GeneratedRegex(@"\b(NOT|LIKE|AND|BETWEEN)\b|<|>|!=", RegexOptions.IgnoreCase)]
    private static partial Regex NotAList();

    /// <summary>The list of a check such as <c>status IN ('new', 'paid')</c>, in either database's spelling of it; null for any other check.</summary>
    internal static List<string>? CodesOfCheck(DbTable table, DbColumn column)
    {
        foreach (var check in table.Checks.Where(c => c.Columns.Count == 1 && c.Columns[0] == column.Name))
        {
            if (NotAList().IsMatch(Literal().Replace(check.Definition, "''")))
            {
                continue;
            }

            var values = Literal().Matches(check.Definition).Select(m => m.Groups[1].Value.Replace("''", "'", StringComparison.Ordinal)).Distinct().Order(StringComparer.Ordinal).ToList();
            if (values.Count > 0 && values.All(v => CodeValue().IsMatch(v)))
            {
                return values;
            }
        }

        return null;
    }

    private async Task ReadSharedKeysAsync(DbSchema result, CancellationToken cancellationToken)
    {
        var tables = result.Tables.Where(t => t.Unsupported is null && t.PrimaryKey.Count == 1).ToDictionary(t => t.Name, StringComparer.Ordinal);
        foreach (var child in tables.Values)
        {
            var link = child.ForeignKeys.Find(f => f.Schema == Schema && f.Columns.Count == 1 && f.Columns[0] == child.PrimaryKey[0]
                && f.Table != child.Name && tables.TryGetValue(f.Table, out var target) && target.PrimaryKey[0] == f.ReferencedColumns[0]);
            if (link is not null)
            {
                result.SharedKeys.Add(new DbSharedKey { Child = child.Name, Parent = link.Table });
            }
        }

        foreach (var parent in result.SharedKeys.Select(s => s.Parent).Distinct().Where(p => !result.SharedKeys.Exists(s => s.Child == p)))
        {
            var children = result.SharedKeys.Where(s => s.Parent == parent).Select(s => s.Child).ToList();
            if (children.Append(parent).Any(t => TooLarge(tables[t])))
            {
                result.Unchecked.Add(new DbNote(parent, $"{parent}: too many rows to read through, so its rows without a row in {string.Join(", ", children)} were not counted"));
                continue;
            }

            var none = result.SharedKeys.Where(s => s.Parent == parent).Select(s => $"NOT EXISTS (SELECT 1 FROM {Table(s.Child)} AS c WHERE c.{Quote(tables[s.Child].PrimaryKey[0])} = r.{Quote(tables[parent].PrimaryKey[0])})");
            var count = $"SELECT COUNT(*) FROM {Table(parent)} AS r WHERE " + string.Join(" AND ", none);
            await TryAsync(async () => result.RowsWithoutPart[parent] = (await QueryAsync(count, r => Convert.ToInt64(r.GetValue(0), CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false))[0], cancellationToken).ConfigureAwait(false);
        }

        foreach (var shared in result.SharedKeys)
        {
            var root = shared.Parent;
            for (var steps = 0; steps < result.SharedKeys.Count && result.SharedKeys.Find(s => s.Child == root) is { } up; steps++)
            {
                root = up.Parent;
            }

            var coded = tables[root].Columns.Where(c => c.Codes is not null).ToList();
            if (coded.Count > 0 && (TooLarge(tables[root]) || TooLarge(tables[shared.Child])))
            {
                result.Unchecked.Add(new DbNote(shared.Child, $"{shared.Child}: too many rows to read through, so it was not looked up which values of {string.Join(", ", coded.Select(c => root + "." + c.Name))} its rows go with"));
                continue;
            }

            var key = Quote(tables[root].PrimaryKey[0]);
            var childKey = Quote(tables[shared.Child].PrimaryKey[0]);
            foreach (var column in coded)
            {
                var sql = $"SELECT r.{Quote(column.Name)}, COUNT(*) FROM {Table(root)} AS r INNER JOIN {Table(shared.Child)} AS c ON c.{childKey} = r.{key} WHERE r.{Quote(column.Name)} IS NOT NULL GROUP BY r.{Quote(column.Name)}";
                await TryAsync(
                    async () =>
                    {
                        var counts = await QueryAsync(sql, r => (r.GetString(0).TrimEnd(), Convert.ToInt64(r.GetValue(1), CultureInfo.InvariantCulture)), cancellationToken).ConfigureAwait(false);
                        // Only codes already listed: any other value of the column stays unread.
                        shared.SeenWith[column.Name] = new SortedDictionary<string, long>(counts.Where(c => column.Codes!.Contains(c.Item1)).ToDictionary(c => c.Item1, c => c.Item2), StringComparer.Ordinal);
                    },
                    cancellationToken).ConfigureAwait(false);
            }
        }
    }
}

/// <summary>Column names that say a column holds personal data, a secret, or who did something.</summary>
internal static class Sensitive
{
    private static readonly string[] SecretParts = ["password", "passwd", "secret", "token", "apikey", "api_key", "privatekey", "private_key", "credential"];
    private static readonly string[] SecretWords = ["pwd", "salt", "hash", "pin", "cvv", "cvc", "senha"];
    private static readonly string[] PersonalParts = ["name", "nome", "mail", "addr", "endereco", "phone", "birth", "ssn", "cpf", "cnpj", "iban", "passport", "licen"];
    private static readonly string[] PersonalWords = ["tel", "fax", "street", "city", "zip", "cep", "note", "notes", "comment", "text", "description", "descricao", "desc", "obs", "observation", "contact", "login", "user", "first", "last", "surname", "account", "initials", "person", "number", "no"];

    // Who did something, or whose it is: such a column holds persons, often as initials that look like codes. A name that only suggests it is held back too.
    private static readonly string[] ActorParts = ["owner", "assign", "agent", "author", "creator", "operator", "approver", "reviewer", "manager", "responsible", "salesrep", "salesman", "salesperson", "employee", "technician", "autor", "responsavel", "vendedor", "usuario"];
    private static readonly string[] ActorWords = ["by", "who", "whom", "rep", "staff", "member", "editor", "handler", "seller", "buyer", "clerk", "cashier", "supervisor", "requester", "requestor", "reporter", "submitter", "signer", "inspector", "auditor", "driver", "teacher", "doctor", "nurse", "consultant", "advisor", "adviser", "broker", "worker"];

    public static bool LooksSecret(string column)
    {
        var lower = column.ToLowerInvariant();
        return SecretParts.Any(p => lower.Contains(p, StringComparison.Ordinal)) || Naming.Words(column).Any(w => SecretWords.Contains(w) || w.EndsWith("hash", StringComparison.Ordinal));
    }

    public static bool LooksPersonalOrSecret(string column)
    {
        var lower = column.ToLowerInvariant();
        // "createdby" is one word.
        return LooksSecret(column) || PersonalParts.Concat(ActorParts).Any(p => lower.Contains(p, StringComparison.Ordinal))
            || Naming.Words(column).Any(w => PersonalWords.Contains(w) || ActorWords.Contains(w) || w.EndsWith("by", StringComparison.Ordinal));
    }
}
