using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Eolent.Cli.Db;

/// <summary>
/// What the screens call the entities and fields of a report (<c>labels</c>): proposals from what is known, which the owner corrects in one place. Nothing is translated: a name stays in the language of the database.
/// </summary>
internal static class ImportLabels
{
    public const string English = "en";
    public const string Other = "other";

    private const int MaxLength = 60;

    // Words that are written in capitals: abbreviations of names, of taxes and of standards.
    private static readonly HashSet<string> Capitals = new(StringComparer.Ordinal) { "id", "url", "sku", "vat", "iban", "ean", "cpf", "cnpj", "cep", "uf", "rg", "ncm", "cfop", "icms", "ipi", "pis", "eori", "ico", "dic", "gtin", "isbn" };

    // Words of table and column names that are not English. Two of them say that an English plural would be wrong; none of them is translated.
    private static readonly HashSet<string> NotEnglish = new(StringComparer.Ordinal)
    {
        // Portuguese and Spanish
        "nome", "nombre", "codigo", "valor", "preco", "precio", "quantidade", "cantidad", "endereco", "direccion", "numero", "telefone", "telefono", "cidade", "ciudad", "venda", "venta", "compra", "produto", "producto",
        "cliente", "fornecedor", "proveedor", "empresa", "descricao", "descripcion", "criacao", "cadastro", "pedido", "fecha", "bairro", "estoque", "pagamento", "pago",
        // German
        "kunde", "menge", "betrag", "datum", "anzahl", "rechnung", "artikel", "strasse", "bezeichnung",
        // French
        "nom", "prix", "montant", "quantite", "adresse", "facture", "produit", "commande", "ville",
        // Czech, Slovak, Polish
        "nazev", "jmeno", "cena", "pocet", "castka", "zakaznik", "faktura", "nazwa", "ilosc", "klient", "adresa",
        // Italian, Dutch
        "prezzo", "quantita", "indirizzo", "naam", "prijs", "aantal", "klant",
    };

    private static readonly Dictionary<string, string> Irregular = new(StringComparer.Ordinal) { ["person"] = "people", ["child"] = "children", ["man"] = "men", ["woman"] = "women" };

    /// <summary>The words of a name as a label: the first with a capital, abbreviations in capitals; null where there is no word.</summary>
    public static string? Words(string name, bool dropId = false)
    {
        var words = Naming.Words(name);
        if (dropId && words.Count > 1 && words[^1] == "id")
        {
            words.RemoveAt(words.Count - 1);
        }

        if (words.Count == 0)
        {
            return null;
        }

        var text = new StringBuilder();
        foreach (var word in words)
        {
            var written = Capitals.Contains(word) ? word.ToUpperInvariant() : word;
            text.Append(text.Length == 0 ? char.ToUpperInvariant(written[0]) + written[1..] : " " + written);
        }

        return text.ToString();
    }

    /// <summary>Whether <paramref name="label"/> can be written on a screen: one line of at most 60 characters that ends no text of the generated code.</summary>
    public static bool IsLabel(string label)
        => label.Length is > 0 and <= MaxLength && label.Trim() == label && !label.Any(c => char.IsControl(c) || c is '"' or '\'' or '`' or '\\' or '<' or '>' or '{' or '}' or '$');

    /// <summary><c>other</c> where two words of the names are plainly not English, or a name holds a letter that English does not have.</summary>
    public static string Language(ImportReport report)
    {
        var names = report.Tables.Where(t => t.Decision == "import").SelectMany(t => t.Columns.Select(static c => c.Column).Prepend(t.Table)).ToList();
        if (names.Exists(static n => n.Any(static c => char.IsLetter(c) && !char.IsAscii(c))))
        {
            return Other;
        }

        var words = names.SelectMany(Naming.Words).Select(Naming.Singular).Distinct(StringComparer.Ordinal);
        return words.Count(NotEnglish.Contains) >= 2 ? Other : English;
    }

    /// <summary>The plural that is proposed: in English the last word is made plural; in any other language the label itself, as no plural is guessed.</summary>
    public static string Many(string one, string language)
    {
        if (language != English)
        {
            return one;
        }

        var at = one.LastIndexOf(' ') + 1;
        var last = one[at..];
        // An abbreviation takes a small s.
        if (last.Length > 1 && last.All(static c => char.IsUpper(c)))
        {
            return one + "s";
        }

        var lower = last.ToLowerInvariant();
        var many = Irregular.TryGetValue(lower, out var irregular) ? irregular : Naming.Plural(lower);
        return one[..at] + (char.IsUpper(last[0]) ? char.ToUpperInvariant(many[0]) + many[1..] : many);
    }

    /// <summary>
    /// The proposals for a report, from its own names and from what the database and the description say: a name that the description gives, else what the other application calls it (Django), else the column's short comment,
    /// else the words of the name.
    /// </summary>
    public static ReportLabels Propose(ImportReport report, DbSchema schema, ImportDescription? description, string? language = null)
    {
        var said = language is English or Other ? language : Language(report);
        var labels = new ReportLabels { Language = said };
        var tables = schema.Tables.ToDictionary(static t => t.Name, StringComparer.Ordinal);
        var noted = new ReportGiven();
        TableDescription? Described(string table) => description is null ? null
            : description.Tables.GetValueOrDefault($"{report.Module}.{table}") ?? description.Tables.GetValueOrDefault(table);

        foreach (var entity in report.Entities)
        {
            // The table that makes the entity what it is: its last required part, else the root.
            var own = entity.RequiredParts.Count > 0 ? entity.RequiredParts[^1] : entity.Root;
            var label = EntityLabel(entity, Described(own), tables.GetValueOrDefault(own)?.VerboseName, said);
            labels.Entities[entity.Name] = label;
            var plain = EntityLabel(entity, null, null, said);
            if (label.One != plain.One || label.Many != plain.Many)
            {
                noted.Entities[entity.Name] = new ReportEntityLabel { One = label.One, Many = label.Many };
            }
        }

        foreach (var table in report.Tables.Where(t => t.Decision == "import"))
        {
            var given = Described(table.Table);
            foreach (var column in table.Columns.Where(static c => c.Property is not null))
            {
                if (FieldLabel(column, given, tables.GetValueOrDefault(table.Table)?.Column(column.Column)?.Comment) is not { } label)
                {
                    continue;
                }

                labels.Fields[Key(table.Table, column.Column)] = label;
                if (label != FieldLabel(column, null, null))
                {
                    noted.Fields[Key(table.Table, column.Column)] = label;
                }
            }
        }

        labels.Given = noted.Entities.Count > 0 || noted.Fields.Count > 0 ? noted : null;
        return labels;
    }

    private static ReportEntityLabel EntityLabel(ReportEntity entity, TableDescription? given, string? verboseName, string language)
    {
        var one = Fit(given?.Label) ?? (given?.Entity is null ? Fit(Capital(verboseName)) : null) ?? Words(entity.Name) ?? entity.Name;
        return new ReportEntityLabel { One = one, Many = Fit(given?.PluralLabel) ?? Fit(Many(one, language)) ?? one };
    }

    private static string? FieldLabel(ReportColumn column, TableDescription? given, string? comment)
        => Fit(given?.Columns.GetValueOrDefault(column.Column)?.Label) ?? Short(comment) ?? Words(column.Property!, column.Use == "reference");

    /// <summary>The labels of the names file for the tables of <paramref name="report"/> that no screen can write, by table or <c>table.column</c>.</summary>
    public static IEnumerable<string> Unfit(ImportReport report, ImportDescription? description)
    {
        foreach (var table in report.Tables.Where(t => t.Decision == "import"))
        {
            if ((description?.Tables.GetValueOrDefault($"{report.Module}.{table.Table}") ?? description?.Tables.GetValueOrDefault(table.Table)) is not { } given)
            {
                continue;
            }

            var said = new[] { (table.Table, given.Label), (table.Table, given.PluralLabel) }.Concat(given.Columns.Select(c => (Key(table.Table, c.Key), c.Value.Label)));
            foreach (var name in said.Where(static l => l.Item2 is not null && Fit(l.Item2) is null).Select(static l => l.Item1).Distinct(StringComparer.Ordinal))
            {
                yield return name;
            }
        }
    }

    /// <summary>The key of a column's label in <see cref="ReportLabels.Fields"/>.</summary>
    public static string Key(string table, string column) => table + "." + column;

    /// <summary>
    /// The labels of a repeat: what the owner changed in the report before stays, what is still as it was proposed then is proposed anew. What was proposed then is what the report notes as given by the names file or the
    /// database, else the words of the names.
    /// </summary>
    public static ReportLabels Merge(ImportReport previous, ImportReport now, DbSchema schema, ImportDescription? description)
    {
        var before = previous.Labels;
        var wasLanguage = Language(previous);
        var language = before is null || before.Language == wasLanguage ? null : before.Language;
        var proposed = Propose(now, schema, description, language);
        if (before is null)
        {
            return proposed;
        }

        var bare = new DbSchema { Kind = schema.Kind, ServerVersion = schema.ServerVersion, MajorVersion = schema.MajorVersion, Schema = schema.Schema };
        var was = Propose(previous, bare, null, before.Language);
        foreach (var (name, label) in before.Given?.Entities ?? [])
        {
            was.Entities[name] = label;
        }

        foreach (var (key, label) in before.Given?.Fields ?? [])
        {
            was.Fields[key] = label;
        }

        foreach (var (name, label) in before.Entities)
        {
            if (!proposed.Entities.TryGetValue(name, out var next))
            {
                // An entity that the owner renamed is found by its tables.
                var old = previous.Entities.Find(e => e.Name == name);
                var renamed = old is null ? null : now.Entities.Find(e => e.Root == old.Root && e.AllTables().Order(StringComparer.Ordinal).SequenceEqual(old.AllTables().Order(StringComparer.Ordinal), StringComparer.Ordinal) && !before.Entities.ContainsKey(e.Name));
                if (renamed is null)
                {
                    continue;
                }

                next = proposed.Entities[renamed.Name];
            }

            var usual = was.Entities.GetValueOrDefault(name);
            var (saidOne, saidMany) = (Typographic(label.One), Typographic(label.Many));
            var one = saidOne != usual?.One ? saidOne : next.One;
            // A plural that the owner left follows the one they changed.
            next.Many = saidMany != usual?.Many && saidMany != Many(saidOne, before.Language) ? saidMany : one == next.One ? next.Many : Many(one, proposed.Language);
            next.One = one;
        }

        foreach (var (key, label) in before.Fields)
        {
            var said = Typographic(label);
            if (proposed.Fields.ContainsKey(key) && said != was.Fields.GetValueOrDefault(key))
            {
                proposed.Fields[key] = said;
            }
        }

        return proposed;
    }

    // The screens write a label into string literals, so an apostrophe is written as the typographic one.
    private static string Typographic(string label) => label.Replace('\'', '’');

    private static string? Fit(string? label) => label?.Trim() is { } text && IsLabel(Typographic(text)) ? Typographic(text) : null;

    // A comment is a label only when it reads as one: short, no sentence.
    private static string? Short(string? comment)
        => Fit(comment) is { Length: <= 30 } text && text.Split(' ').Length <= 4 && !text.Any(static c => c is '.' or ',' or ':' or ';' or '=' or '(') && text.Any(char.IsLetter) ? Capital(text) : null;

    private static string? Capital(string? text) => string.IsNullOrEmpty(text) ? null : char.ToUpperInvariant(text[0]) + text[1..];
}
