using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Eolent.Cli;

/// <summary>
/// The screens of one entity for the web project of an application (docs/plans/entity-add-ui.md): a page with the list, the create form and the detail, its texts, and its tests, as text; and the idempotent
/// edits that register them in the module's <c>index.ts</c> and in <c>src/modules/index.ts</c>. The text templates are embedded files (<c>WebTemplates/*.txt</c>) with <c>@Placeholder@</c> words; the
/// reference they follow is <c>@eolent/parties</c>, and CI type-checks, tests and builds what this writes.
/// </summary>
internal static partial class WebEntityGenerator
{
    /// <summary>How many fields the list shows as columns.</summary>
    private const int Columns = 5;

    /// <summary>The names the screens of an entity have.</summary>
    internal sealed record Names(string Module, EntityDefinition Entity)
    {
        /// <summary>The key of the module in message keys and in the catalog (<c>tracker</c>).</summary>
        public string ModuleKey => Module.ToLowerInvariant();

        /// <summary>The folder of the module under <c>src/modules</c> (<c>tracker</c>, <c>billing-admin</c>).</summary>
        public string ModuleFolder => Kebab(Module);

        /// <summary>The file name of the entity without extension (<c>order-line</c>).</summary>
        public string File => Kebab(Entity.Name);

        /// <summary>The entity as a variable and in message keys (<c>orderLine</c>).</summary>
        public string Camel => char.ToLowerInvariant(Entity.Name[0]) + Entity.Name[1..];

        /// <summary>The path of the screens (<c>order-lines</c>).</summary>
        public string Route => Kebab(Entity.Plural);

        /// <summary>The name in the words of a sentence (<c>order line</c>).</summary>
        public string Words => Humanize(Entity.Name).ToLowerInvariant();

        /// <summary>The plural in the words of a sentence (<c>order lines</c>).</summary>
        public string PluralWords => Humanize(Entity.Plural).ToLowerInvariant();
    }

    /// <summary>The words of a PascalCase or camelCase name, the first one with a capital (<c>DueDate</c> becomes <c>Due date</c>).</summary>
    internal static string Humanize(string name)
    {
        var words = WordBoundary().Replace(name, " $1").Trim();
        return words.Length == 0 ? name : char.ToUpperInvariant(words[0]) + words[1..].ToLowerInvariant();
    }

    /// <summary>
    /// The label of a field: its words (<see cref="Humanize"/>). A reference drops the trailing "id" (<c>ticketId</c> becomes <c>Ticket</c>), because the picker shows the record's name, not its id.
    /// It keeps the "id" when another field of the entity would then have the same label (<c>ticket</c> beside <c>ticketId</c>): two boxes of one form must not be called the same.
    /// </summary>
    internal static string FieldLabel(EntityField field, IEnumerable<EntityField> fields)
    {
        var label = Humanize(field.Name);
        if (field.Reference is null || !label.EndsWith(" id", StringComparison.Ordinal))
        {
            return label;
        }

        var shorter = label[..^3];
        return fields.Any(other => !ReferenceEquals(other, field) && string.Equals(Humanize(other.Name), shorter, StringComparison.Ordinal)) ? label : shorter;
    }

    /// <summary>
    /// The regular expression body that finds a field by its label in a generated test: the label as a prefix (as it always was), and anchored at the end when a reference is looked for or when another field's label starts with the same words
    /// ("Ticket" and "Ticket note"), because a lookup that finds two elements throws.
    /// </summary>
    private static string LabelPattern(EntityField field, IEnumerable<EntityField> fields)
    {
        var label = FieldLabel(field, fields);
        var anchored = field.Reference is not null || fields.Any(other => !ReferenceEquals(other, field) && FieldLabel(other, fields).StartsWith(label, StringComparison.Ordinal));
        return "^" + Regex.Escape(label) + (anchored ? "$" : string.Empty);
    }

    /// <summary>The lower-case, hyphenated form of a PascalCase name (<c>OrderLine</c> becomes <c>order-line</c>).</summary>
    internal static string Kebab(string name) => WordBoundary().Replace(name, "-$1").Trim('-').ToLowerInvariant();

    [GeneratedRegex("(?<!^)([A-Z][a-z]|(?<=[a-z0-9])[A-Z])")]
    private static partial Regex WordBoundary();

    [GeneratedRegex(@"^[ \t]*@@(REMOVE_\w+)@@\r?\n", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex RemoveMarker();

    // A block between @CreateBegin@ and @CreateEnd@ (and the same for Update, Edit = create or update, NoUpdate = no update) stays only for an entity that has that operation (--no-create, --no-update take it out): the markers always go.
    [GeneratedRegex(@"^@(Create|Update|Edit|NoUpdate)Begin@\r?\n(?<body>[\s\S]*?)^@\1End@\r?\n", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex OperationBlock();

    private static bool Keeps(string block, EntityDefinition entity) => block switch
    {
        "Create" => entity.Create,
        "Update" => entity.Update,
        "Edit" => entity.Create || entity.Update,
        _ => !entity.Update,
    };

    /// <summary>The files of the entity, as paths relative to <c>web/src/modules/&lt;module folder&gt;</c>.</summary>
    public static IReadOnlyList<(string Path, string Text)> Files(string module, EntityDefinition entity, IReadOnlyDictionary<string, ReferenceTarget>? targets = null)
    {
        ArgumentNullException.ThrowIfNull(entity);
        var names = new Names(module, entity);
        targets ??= new Dictionary<string, ReferenceTarget>();
        var files = new List<(string Path, string Text)>
        {
            ($"{names.File}.tsx", Page(names, targets)),
            ($"{names.File}.messages.ts", Messages(names)),
            ($"{names.File}.test.tsx", Test(names, targets)),
        };
        // One picker per entity that is referenced, shared by every entity of the module that holds its id (the same text each time, so a second entity that references it finds the file as it should be).
        files.AddRange(targets.Values.DistinctBy(static t => t.Entity).Select(t => (t.PickerFile, Picker(t))));
        return files;
    }

    /// <summary>The module's <c>index.ts</c> before any entity is registered in it.</summary>
    public static string ModuleIndex(string module) => Fill(Resource("module-index.ts"), new Names(module, new EntityDefinition("Placeholder", "Placeholders", [])), new Dictionary<string, string>());

    /// <summary>Registers the entity in the module's <c>index.ts</c>: its import, routes, menu entry, create entry and messages, each at its marker line and only if it is not there yet.</summary>
    public static string RegisterInModule(string text, string module, EntityDefinition entity)
    {
        var names = new Names(module, entity);
        var key = names.ModuleKey;
        var camel = names.Camel;
        var file = names.File;
        var plural = entity.Plural;
        var route = names.Route;
        var routeBase = $"{key}.{camel}";
        text = InsertBefore(text, "// eolent:imports", $"import {{ {entity.Name}Page }} from \"./{file}.tsx\";", $"import {{ {camel}Messages }} from \"./{file}.messages.ts\";");
        text = InsertBefore(text, "// eolent:routes",
            $"{{ id: \"{key}.{route}\", path: \"/{route}\", component: {entity.Name}Page, permission: \"{module}.{plural}.Read\" }},",
            $"{{ id: \"{key}.{route}.record\", path: \"/{route}/:id\", component: {entity.Name}Page, permission: \"{module}.{plural}.Read\" }},");
        text = InsertBefore(text, "// eolent:menu", $"{{ id: \"{key}.menu.{route}\", label: \"{routeBase}.menu\", route: \"{key}.{route}\", permission: \"{module}.{plural}.Read\" }},");
        if (entity.Create)
        {
            text = InsertBefore(text, "// eolent:create", $"{{ id: \"{key}.create.{route}\", label: \"{routeBase}.new\", route: \"{key}.{route}\", permission: \"{module}.{plural}.Create\" }},");
        }

        text = InsertBefore(text, "// eolent:messages-en", $"...{camel}Messages.en,");
        return InsertBefore(text, "// eolent:messages-cs", $"...{camel}Messages.cs,");
    }

    /// <summary>Registers the module in <c>src/modules/index.ts</c>: its import, the route and menu registration and its messages.</summary>
    public static string RegisterModule(string text, string module)
    {
        var key = module.ToLowerInvariant();
        text = InsertBefore(text, "// eolent:imports", $"import {{ {key}Messages, {key}Module }} from \"./{Kebab(module)}/index.ts\";");
        return InsertBefore(text, "// eolent:register", $"registry.register({key}Module());", $"catalog.register(\"{key}\", {key}Messages);");
    }

    /// <summary>
    /// Inserts lines before the line that holds <paramref name="marker"/>, with that line's indentation, unless the first of them is in the text already. A text without the marker is a text that was not made from
    /// the template, which the command reports.
    /// </summary>
    private static string InsertBefore(string text, string marker, params string[] lines)
    {
        if (text.Contains(lines[0], StringComparison.Ordinal))
        {
            return text;
        }

        var at = text.IndexOf(marker, StringComparison.Ordinal);
        if (at < 0)
        {
            throw new InvalidOperationException($"the marker \"{marker}\" is not there: this file was not made from the Eolent web template (or the line was removed); add the registration by hand");
        }

        var lineStart = text.LastIndexOf('\n', at) + 1;
        var indent = text[lineStart..at];
        return text.Insert(lineStart, string.Concat(lines.Select(l => indent + l + "\n")));
    }

    private static string Page(Names names, IReadOnlyDictionary<string, ReferenceTarget> targets)
    {
        var fields = names.Entity.Fields;
        var e = names.Entity;
        var used = new SortedSet<string>(StringComparer.Ordinal) { "textOf", "valuesOfRecord" };
        if (e.Create)
        {
            used.Add("createBodyOf");
        }

        if (e.Update)
        {
            used.Add("patchBodyOf");
        }

        if (e.Create || e.Update)
        {
            // The converters are what the two bodies are made with.
            foreach (var field in fields)
            {
                used.Add(Converter(field));
            }
        }

        var key = $"{names.ModuleKey}.{names.Camel}";
        // The columns: the field that names a row first (it is the link to the record, wherever it is in the list of fields), then the others in their order.
        var columns = fields.Where(f => f == names.Entity.Display).Concat(fields.Where(f => f != names.Entity.Display)).Take(Columns).ToList();
        var heads = string.Join('\n', columns.Select(f => $"                <TableHead>{{t(\"{key}.field.{f.Wire}\")}}</TableHead>"));
        var cells = string.Join('\n', columns.Select(f => Cell(names, f, f == names.Entity.Display, key)));
        var tokens = new Dictionary<string, string>
        {
            ["@@IMPORTS@@"] = Imports(e, used, targets),
            ["@@REFERENCE_FIELDS@@"] = targets.Count == 0
                ? string.Empty
                : "/** The fields that hold the id of another record: each has a picker of that record, not a text box. */\nconst referenceFields: ReadonlySet<string> = new Set([" + string.Join(", ", fields.Where(f => targets.ContainsKey(f.Name)).Select(static f => $"\"{f.Wire}\"")) + "]);\n",
            ["@@PLAIN_SPECS@@"] = targets.Count == 0 ? "specs" : "specs.filter((spec) => !referenceFields.has(spec.name))",
            ["@@NEW_PICKERS@@"] = Pickers(names, targets, PickerMode.New),
            ["@@FORM_PICKERS@@"] = Pickers(names, targets, PickerMode.Form),
            ["@@VIEW_PICKERS@@"] = Pickers(names, targets, PickerMode.View),
            ["@@VIEW_T@@"] = targets.Count == 0 ? string.Empty : "  const t = useT();",
            ["@@VIEW_OPEN@@"] = targets.Count == 0 ? string.Empty : "    <>",
            ["@@VIEW_CLOSE@@"] = targets.Count == 0 ? string.Empty : "    </>",
            ["@@A_FORM@@"] = e.Create ? "a form to create one, " : string.Empty,
            ["@@THE_FORM@@"] = e.Create ? "the form of a new one, " : string.Empty,
            ["@@CONVERTERS@@"] = string.Join('\n', fields.Select(f => $"  {f.Wire}: {Converter(f)},")),
            ["@@KINDS@@"] = string.Join('\n', fields.Select(f => $"  {f.Wire}: \"{(f.Type == FieldType.DateTime ? "datetime" : "text")}\",")),
            ["@@SPECS@@"] = string.Join('\n', fields.Select(f => "    " + Spec(f, key))),
            ["@@HEADS@@"] = heads,
            ["@@CELLS@@"] = cells,
            ["@@DEFAULTS@@"] = fields.Any(static f => f.Type == FieldType.Bool) ? " " + string.Join(", ", fields.Where(static f => f.Type == FieldType.Bool).Select(static f => $"{f.Wire}: \"false\"")) + " " : string.Empty,
            ["@@REMOVE_PERMISSION@@"] = RemovePermission,
            ["@@REMOVE_PANEL@@"] = RemovePanel,
            ["@@REMOVE_COMPONENT@@"] = RemoveComponent,
        };
        return Fill(Resource("page.tsx"), names, tokens);
    }

    /// <summary>
    /// The import lines of the page: for an entity with every operation they are the lines the template always had, and an operation that is left out takes out its imports with it
    /// (an import nothing uses is an error of the web project's checks).
    /// </summary>
    private static string Imports(EntityDefinition e, SortedSet<string> used, IReadOnlyDictionary<string, ReferenceTarget> targets)
    {
        var edit = e.Create || e.Update;
        var lines = new List<string>();
        if (edit)
        {
            lines.Add("import { useState } from \"react\";");
        }

        lines.Add("import type { ReactNode } from \"react\";");
        if (e.Update || e.Delete)
        {
            lines.Add("import { ifMatch } from \"@eolent/api-client\";");
        }

        var core = new List<string>();
        if (edit || e.Delete)
        {
            core.Add("Allowed");
        }

        if (e.Update)
        {
            core.Add("usePermission");
        }

        if (core.Count > 0)
        {
            lines.Add($"import {{ {string.Join(", ", core)} }} from \"@eolent/core/react\";");
        }

        var shell = new List<string> { "ProblemAlert", "RecordLink" };
        if (e.Delete)
        {
            shell.Add("useAsk");
        }

        if (e.Create)
        {
            shell.Add("useCreateRequest");
        }

        shell.AddRange(["useSelectedRecord", "useT"]);
        if (e.Update)
        {
            shell.Add("useUnsavedChanges");
        }

        lines.Add($"import {{ {string.Join(", ", shell)} }} from \"@eolent/shell\";");
        var forms = new List<string> { "Fields" };
        if (e.Create)
        {
            forms.Add("FormActions");
        }

        if (e.Update || e.Delete)
        {
            forms.Add("StaleNotice");
        }

        lines.Add($"import {{ {string.Join(", ", forms)} }} from \"@eolent/shell/forms\";");
        if (edit)
        {
            lines.Add("import { useValidation } from \"@eolent/shell/forms\";");
        }

        lines.Add(edit ? "import type { FieldSpec, Values } from \"@eolent/shell/forms\";" : "import type { FieldSpec } from \"@eolent/shell/forms\";");
        lines.Add(edit || e.Delete ? "import { useChange, useList, useResource } from \"@eolent/shell/data\";" : "import { useList, useResource } from \"@eolent/shell/data\";");
        var ui = new List<string> { "Button", "buttonVariants", "Card", "CardContent", "CardHeader", "CardTitle" };
        if (e.Create)
        {
            ui.Add("Dialog");
        }

        ui.AddRange(["EmptyState", "LoadMore", "Spinner", "Table", "TableBody", "TableCell", "TableHead", "TableHeader", "TableRow"]);
        lines.Add("import {\n" + string.Join('\n', ui.Select(static n => $"  {n},")) + "\n} from \"@eolent/ui\";");
        lines.Add("import { useAppClient } from \"../../client-context.tsx\";");
        lines.Add("import type { operations } from \"../../generated/schema.d.ts\";");
        lines.Add($"import {{ {string.Join(", ", used)} }} from \"../fields.ts\";");
        lines.AddRange(targets.Values.DistinctBy(static t => t.Entity).OrderBy(static t => t.Entity, StringComparer.Ordinal).Select(static t => $"import {{ {t.Component} }} from \"./{t.PickerFile}\";"));
        if (edit)
        {
            lines.Add("import type { Converter } from \"../fields.ts\";");
        }

        return string.Join('\n', lines);
    }

    private enum PickerMode
    {
        New,
        Form,
        View,
    }

    /// <summary>The pickers of the reference fields of an entity, for one of the three forms of its page (each is a field that <c>Fields</c> does not draw).</summary>
    private static string Pickers(Names names, IReadOnlyDictionary<string, ReferenceTarget> targets, PickerMode mode)
    {
        var key = $"{names.ModuleKey}.{names.Camel}";
        const string indent = "      ";
        var lines = new List<string>();
        foreach (var field in names.Entity.Fields.Where(f => targets.ContainsKey(f.Name)))
        {
            var target = targets[field.Name];
            var wire = field.Wire;
            var prefix = mode == PickerMode.New ? "new-" + names.Camel : names.Camel;
            lines.Add($"{indent}<{target.Component}");
            lines.Add($"{indent}  id=\"{prefix}-{wire}\"");
            lines.Add($"{indent}  label={{t(\"{key}.field.{wire}\")}}");
            lines.Add($"{indent}  searchLabel={{t(\"{key}.find.{wire}\")}}");
            lines.Add($"{indent}  moreLabel={{t(\"{key}.pickMore\")}}");
            if (!field.Required)
            {
                lines.Add($"{indent}  emptyLabel={{t(\"{key}.pickNone\")}}");
            }

            switch (mode)
            {
                case PickerMode.View:
                    lines.Add($"{indent}  value={{valuesOfRecord(props.{names.Camel}, kinds).{wire} ?? \"\"}}");
                    lines.Add($"{indent}  disabled");
                    lines.Add($"{indent}  onChange={{() => undefined}}");
                    break;
                default:
                    var set = mode == PickerMode.New ? "setValues" : "setEdits";
                    lines.Add($"{indent}  value={{values.{wire} ?? \"\"}}");
                    lines.Add($"{indent}  error={{change.fields.{wire} ?? validation.errors.{wire}}}");
                    lines.Add($"{indent}  disabled={{{(mode == PickerMode.New ? "change.pending" : "change.pending || !allowed")}}}");
                    lines.Add($"{indent}  onChange={{(id) => {{");
                    lines.Add($"{indent}    {set}((previous) => ({{ ...previous, {wire}: id }}));");
                    lines.Add($"{indent}    validation.edit(\"{wire}\", {{ ...values, {wire}: id }});");
                    lines.Add($"{indent}  }}}}");
                    break;
            }

            lines.Add($"{indent}/>");
        }

        return string.Join('\n', lines);
    }

    /// <summary>The picker of one referenced entity: a combobox that searches its list (<c>q</c>) and names the chosen record by reading it by id (<c>EntityPicker</c> of the kit, the way <c>@eolent/parties</c> wraps it).</summary>
    private static string Picker(ReferenceTarget target)
    {
        var text = $$"""
            // The picker of a {{Humanize(target.Entity).ToLowerInvariant()}} for the forms of this module that hold its id. Generated by `eolent entity add --ui`; it is ordinary code, so edit it.
            import { useCallback } from "react";
            import type { ReactNode } from "react";
            import { EntityPicker } from "@eolent/shell/forms";
            import { useAppClient } from "../../client-context.tsx";
            import { textOf } from "../fields.ts";

            /** How many matches the picker asks for: a full page says that more match, and typing more of the name narrows them. */
            const matches = 25;

            export function {{target.Component}}(props: {
              readonly id: string;
              readonly label: string;
              /** The hint inside the empty box. */
              readonly searchLabel: string;
              /** Said under the box while the matches are only the first ones. */
              readonly moreLabel: string;
              readonly value: string;
              readonly onChange: (id: string) => void;
              readonly disabled?: boolean;
              /** The text of the choice that means "none" (an empty value), or undefined when a choice is required. */
              readonly emptyLabel?: string | undefined;
              readonly error?: string | undefined;
            }): ReactNode {
              const client = useAppClient();
              const search = useCallback(
                async (query: string, signal: AbortSignal) => {
                  const page = await client.get("/api/v1/{{target.Plural}}", { query: { limit: matches, ...(query === "" ? {} : { q: query }) }, signal });
                  return {
                    options: page.items.map((record) => ({ id: record.id, name: textOf(record.{{target.Display}}) })),
                    more: page.items.length >= matches,
                  };
                },
                [client],
              );
              const read = useCallback(
                async (id: string, signal: AbortSignal) => {
                  const record = await client.get("/api/v1/{{target.Plural}}/{{{target.IdParam}}}", { path: { {{target.IdParam}}: id }, signal });
                  return { id: record.id, name: textOf(record.{{target.Display}}) };
                },
                [client],
              );
              return (
                <EntityPicker
                  id={props.id}
                  label={props.label}
                  searchLabel={props.searchLabel}
                  moreLabel={props.moreLabel}
                  value={props.value}
                  onChange={props.onChange}
                  search={search}
                  read={read}
                  disabled={props.disabled === true}
                  emptyLabel={props.emptyLabel}
                  error={props.error}
                />
              );
            }

            """;
        return text.ReplaceLineEndings("\n");
    }

    private static string Converter(EntityField field) => field.Type switch
    {
        FieldType.Int or FieldType.Long => "asInteger",
        FieldType.Decimal => "asNumber",
        FieldType.Bool => "asBoolean",
        FieldType.DateTime => "asDateTime",
        _ => "asText",
    };

    private static string Spec(EntityField field, string key)
    {
        var type = field.Type switch
        {
            FieldType.String when field.Length > 200 => "textarea",
            FieldType.String when string.Equals(field.Name, "Email", StringComparison.OrdinalIgnoreCase) => "email",
            FieldType.Int or FieldType.Long => "integer",
            FieldType.Decimal => "decimal",
            FieldType.Bool => "checkbox",
            FieldType.Date => "date",
            FieldType.DateTime => "datetime",
            _ => null,
        };
        var required = field.Required && field.Type != FieldType.Bool ? ", required: true" : string.Empty;
        // The rules of the client are the declarations the backend's validators are written from: the longest text, and the form of an identifier (the form of the other types is the field's type).
        var maxLength = field.Type == FieldType.String && field.Length > 0 ? $", maxLength: {field.Length.ToString(CultureInfo.InvariantCulture)}" : string.Empty;
        var format = field.Type == FieldType.Guid ? ", format: \"guid\"" : string.Empty;
        return $"{{ name: \"{field.Wire}\", label: t(\"{key}.field.{field.Wire}\"){(type is null ? string.Empty : $", type: \"{type}\"")}{required}{maxLength}{format} }},";
    }

    private static string Cell(Names names, EntityField field, bool isDisplay, string key)
    {
        var value = $"{names.Camel}.{field.Wire}";
        if (isDisplay)
        {
            var id = names.Camel + ".id";
            return string.Join('\n',
                "                  <TableCell>",
                "                    <RecordLink",
                $"                      base=\"/{names.Route}\"",
                $"                      id={{{id}}}",
                "                      className={buttonVariants({ variant: \"ghost\", size: \"sm\" })}",
                "                      onSelect={() => {",
                $"                        setSelected({id});",
                "                      }}",
                "                    >",
                $"                      {{textOf({value})}}",
                "                    </RecordLink>",
                "                  </TableCell>");
        }

        return field.Type == FieldType.Bool
            ? $"                  <TableCell>{{{value} === null ? \"\" : t({value} ? \"{key}.yes\" : \"{key}.no\")}}</TableCell>"
            : $"                  <TableCell>{{textOf({value})}}</TableCell>";
    }

    private static string Messages(Names names)
    {
        var e = names.Entity;
        var key = $"{names.ModuleKey}.{names.Camel}";
        var title = Humanize(e.Plural);
        var en = new List<(string Key, string Text)>
        {
            ($"{key}.title", title),
            ($"{key}.menu", title),
            ($"{key}.none", $"There are no {names.PluralWords} yet."),
        };
        if (e.Create)
        {
            en.Insert(2, ($"{key}.new", "New " + names.Words));
        }
        en.AddRange(e.Fields.Select(f => ($"{key}.field.{f.Wire}", FieldLabel(f, e.Fields))));
        var references = e.Fields.Where(static f => f.Reference is not null).ToList();
        foreach (var reference in references)
        {
            var words = Humanize(reference.Reference!).ToLowerInvariant();
            en.Add(($"{key}.find.{reference.Wire}", $"Find {("aeiou".Contains(words[0], StringComparison.Ordinal) ? "an" : "a")} {words}"));
        }

        if (references.Count > 0)
        {
            en.Add(($"{key}.pickMore", "Only the first matches are shown: type more to narrow the list."));
        }

        if (references.Any(static f => !f.Required))
        {
            en.Add(($"{key}.pickNone", "None"));
        }

        en.AddRange(
        [
            ($"{key}.cancel", "Cancel"),
            ($"{key}.close", "Close"),
            ($"{key}.more", "Load more"),
            ($"{key}.yes", "Yes"),
            ($"{key}.no", "No"),
            ($"{key}.stale.title", $"This {names.Words} changed meanwhile"),
            ($"{key}.stale.detail", "Someone saved a newer version. Load it to see what changed; what you typed stays in the form."),
            ($"{key}.stale.reload", "Load the current version"),
        ]);
        if (e.Create)
        {
            en.Insert(en.FindIndex(i => i.Key == $"{key}.cancel"), ($"{key}.create", "Create"));
        }

        if (e.Update)
        {
            en.Insert(en.FindIndex(i => i.Key == $"{key}.cancel"), ($"{key}.save", "Save"));
        }
        if (e.Delete)
        {
            en.AddRange(
            [
                ($"{key}.remove", "Remove"),
                ($"{key}.remove.title", $"Remove this {names.Words}?"),
                ($"{key}.remove.detail", "It is deleted for good and cannot be brought back."),
                ($"{key}.remove.confirm", "Remove " + names.Words),
                ($"{key}.removed", "Removed"),
            ]);
        }

        // Czech: every text that is a fixed word or a sentence without the entity's name is translated here. The words of the domain (the entity's title and menu entry, the field labels) cannot be translated by a tool,
        // so they are written out in English and marked, and the sentences that would need the entity's name in Czech grammar use "záznam" (record). A person who adds a culture or translates the names edits this block.
        var cs = new List<(string Key, string Text)>
        {
            ($"{key}.title", title),
            ($"{key}.menu", title),
        };
        cs.AddRange(e.Fields.Select(f => ($"{key}.field.{f.Wire}", FieldLabel(f, e.Fields))));
        var domainWords = cs.Count;
        cs.Add(($"{key}.none", "Zatím tu nic není."));
        cs.AddRange(references.Select(f => ($"{key}.find.{f.Wire}", "Najít záznam")));
        if (references.Count > 0)
        {
            cs.Add(($"{key}.pickMore", "Zobrazí se jen první shody: pište dál a seznam se zúží."));
        }

        if (references.Any(static f => !f.Required))
        {
            cs.Add(($"{key}.pickNone", "Žádný"));
        }

        if (e.Create)
        {
            cs.Add(($"{key}.new", "Nový záznam"));
            cs.Add(($"{key}.create", "Vytvořit"));
        }

        if (e.Update)
        {
            cs.Add(($"{key}.save", "Uložit"));
        }

        cs.AddRange(
        [
            ($"{key}.cancel", "Zrušit"),
            ($"{key}.close", "Zavřít"),
            ($"{key}.more", "Načíst další"),
            ($"{key}.yes", "Ano"),
            ($"{key}.no", "Ne"),
            ($"{key}.stale.title", "Záznam se mezitím změnil"),
            ($"{key}.stale.detail", "Někdo uložil novější verzi. Načtěte ji, abyste viděli, co se změnilo; to, co jste napsali, ve formuláři zůstane."),
            ($"{key}.stale.reload", "Načíst aktuální verzi"),
        ]);
        if (e.Delete)
        {
            cs.AddRange(
            [
                ($"{key}.remove", "Odstranit"),
                ($"{key}.remove.title", "Odstranit tento záznam?"),
                ($"{key}.remove.detail", "Odstraní se natrvalo a nelze to vrátit."),
                ($"{key}.remove.confirm", "Odstranit záznam"),
                ($"{key}.removed", "Odstraněno"),
            ]);
        }

        string Block(IEnumerable<(string Key, string Text)> items) => string.Join('\n', items.Select(i => $"    \"{i.Key}\": {JsonString(i.Text)},"));
        return $$"""
            // The texts of the {{e.Name}} screens, by culture. Every key starts with the module's name (`{{names.ModuleKey}}.`). The backend's own localization resources are applied over these; add a culture by adding a block.
            export const {{names.Camel}}Messages = {
              en: {
            {{Block(en).Replace("\n    ", "\n    ", StringComparison.Ordinal)}}
              },
              cs: {
                // The names of this entity and its fields (the first {{domainWords}} entries) are still the English words: translate them. The rest is Czech already.
            {{Block(cs)}}
              },
            } as const;

            """;
    }

    private static string JsonString(string text) => "\"" + text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    private static string Test(Names names, IReadOnlyDictionary<string, ReferenceTarget> targets)
    {
        var e = names.Entity;
        var display = e.Display;
        var record = new List<string>
        {
            "  id: \"r1\",",
        };
        record.AddRange(e.Fields.Select(f => $"  {f.Wire}: {JsonSample(f, display)},"));
        record.AddRange(["  version: \"v1\",", "  createdAt: \"2026-11-26T10:00:00Z\",", "  updatedAt: \"2026-11-26T10:00:00Z\","]);
        var number = e.Fields.FirstOrDefault(static f => f.Type is FieldType.Int or FieldType.Long);
        // The create form is filled in with a value that passes the client's rules in every required field (and the first whole number, which the test checks is sent as a number), so the first request is the one the backend refuses.
        var filled = e.Fields.Where(f => f != display && ((f.Required && f.Type != FieldType.Bool) || f == number)).ToList();
        var fill = new StringBuilder();
        foreach (var f in filled)
        {
            if (targets.TryGetValue(f.Name, out var target))
            {
                // A reference is chosen from the picker: type, then click the match the fake client answers with.
                fill.Append(CultureInfo.InvariantCulture, $"    fireEvent.change(await screen.findByLabelText(/{LabelPattern(f, e.Fields)}/), {{ target: {{ value: \"Sample\" }} }});\n");
                fill.Append(CultureInfo.InvariantCulture, $"    fireEvent.click(await screen.findByRole(\"option\", {{ name: \"{TargetName(target)}\" }}));\n");
            }
            else
            {
                fill.Append(CultureInfo.InvariantCulture, $"    fireEvent.change(await screen.findByLabelText(/{LabelPattern(f, e.Fields)}/), {{ target: {{ value: \"{TypedSample(f)}\" }} }});\n");
            }
        }

        var requiredField = e.Fields.FirstOrDefault(static f => f.Required && f.Type != FieldType.Bool);
        var clientStep = requiredField is null
            ? string.Empty
            : string.Join(
                '\n',
                "  it(\"sends nothing while a required field is empty, and says so under the field\", async () => {",
                "    const { client, calls } = fakeClient({ \"GET /api/v1/@plural@\": list([]) });",
                "    page(client, readAndCreate);",
                "    fireEvent.click((await screen.findAllByRole(\"button\", { name: \"New @entityword@\" }))[0] as HTMLElement);",
                "    fireEvent.click(screen.getByRole(\"button\", { name: \"Create\" }));",
                "    expect((await screen.findAllByText(\"This field is required.\")).length).toBeGreaterThan(0);",
                "    expect(screen.getByLabelText(/" + LabelPattern(requiredField, e.Fields) + "/).getAttribute(\"aria-invalid\")).toBe(\"true\");",
                "    expect(calls.filter((c) => c.method === \"POST\")).toHaveLength(0);",
                "  });",
                string.Empty,
                string.Empty);
        var tokens = new Dictionary<string, string>
        {
            ["@@SAMPLE_RECORD@@"] = string.Join('\n', record),
            ["@@CLIENT_STEP@@"] = clientStep,
            ["@@FILL_STEP@@"] = fill.ToString() + $"    fireEvent.change(screen.getByLabelText(/{LabelPattern(display, e.Fields)}/), {{ target: {{ value: \"First\" }} }});\n",
            ["@@NUMBER_ASSERT@@"] = (number is null ? string.Empty : $"    expect(first.body.{number.Wire}).toBe(4);\n")
                + string.Concat(filled.Where(f => targets.ContainsKey(f.Name)).Select(static f => $"    expect(first.body.{f.Wire}).toBe(\"{TargetId}\");\n")),
            ["@@FAKE_CLIENT_IMPORT@@"] = targets.Count == 0 ? "fakeClient" : "fakeClient as fakeClientOf",
            ["@@PICKER_ANSWERS@@"] = PickerAnswers(targets),
            ["@@REMOVE_TESTS@@"] = RemoveTests,
            ["@@TEST_IMPORT@@"] = e.Create || e.Update || e.Delete ? "import { cleanup, fireEvent, render, screen, waitFor } from \"@testing-library/react\";" : "import { cleanup, render, screen } from \"@testing-library/react\";",
            ["@@PERMISSIONS@@"] = "[" + string.Join(", ", new[] { "Read", e.Create ? "Create" : null, e.Update ? "Update" : null }.Where(static p => p is not null).Select(p => $"\"@Module@.@Plural@.{p}\"")) + "]",
        };
        return Fill(Resource("test.tsx"), names, tokens);
    }

    /// <summary>The id of the sample record every picker's fake answers with (the form of an identifier, which the client's rule for a guid field accepts).</summary>
    private const string TargetId = "11111111-1111-4111-8111-111111111111";

    private static string TargetName(ReferenceTarget target) => $"Sample {target.Display}";

    /// <summary>
    /// The answers of the pickers of a page's tests: the search and the read by id of every referenced entity, added to what each test says, so a test that does not look at a picker still has a client that answers it.
    /// The tests call <c>fakeClient</c> as before; the one they call here is a wrapper that adds these answers to the table.
    /// </summary>
    private static string PickerAnswers(IReadOnlyDictionary<string, ReferenceTarget> targets)
    {
        if (targets.Count == 0)
        {
            return string.Empty;
        }

        var lines = new List<string> { string.Empty, "/** The answers of the pickers of this page: what they search and read by id. */", "const pickerAnswers = {" };
        foreach (var target in targets.Values.DistinctBy(static t => t.Entity).OrderBy(static t => t.Entity, StringComparer.Ordinal))
        {
            var record = $"{{ id: \"{TargetId}\", {target.Display}: \"{TargetName(target)}\" }}";
            lines.Add($"  \"GET /api/v1/{target.Plural}\": list([{record}]),");
            lines.Add($"  \"GET /api/v1/{target.Plural}/{{{target.IdParam}}}\": () => ({record}),");
        }

        lines.Add("};");
        lines.Add("const fakeClient = (answers: Parameters<typeof fakeClientOf>[0]) => fakeClientOf({ ...pickerAnswers, ...answers });");
        return string.Join('\n', lines);
    }

    /// <summary>A value typed into the form of a field that passes the client's rules (a number is 4, which the test asserts for the first whole number field).</summary>
    private static string TypedSample(EntityField field) => field.Type switch
    {
        FieldType.Int or FieldType.Long => "4",
        FieldType.Decimal => "12.5",
        FieldType.Date => "2026-01-31",
        FieldType.DateTime => "2026-01-31T12:00",
        FieldType.Guid => "11111111-1111-4111-8111-111111111111",
        // A field called Email is an e-mail field on the screen (its rule is the e-mail form); any other text is short enough for the shortest length a field can declare.
        FieldType.String when string.Equals(field.Name, "Email", StringComparison.OrdinalIgnoreCase) => field.Length >= 18 ? "sample@example.com" : "a@b.co",
        _ => new string('x', Math.Min(6, Math.Max(1, field.Length))),
    };

    private static string JsonSample(EntityField field, EntityField display) => field.Type switch
    {
        FieldType.String => $"\"Sample {field.Wire}\"",
        FieldType.Int or FieldType.Long => "3",
        FieldType.Decimal => "12.5",
        FieldType.Bool => "false",
        FieldType.Date => "\"2026-01-31\"",
        FieldType.DateTime => "\"2026-01-31T12:00:00Z\"",
        _ => "\"11111111-1111-4111-8111-111111111111\"",
    };

    /// <summary>The tokens of the reference pickers: the only ones whose line goes away when they are empty.</summary>
    private static readonly HashSet<string> LineTokens = new(StringComparer.Ordinal)
    {
        "@@REFERENCE_FIELDS@@", "@@NEW_PICKERS@@", "@@FORM_PICKERS@@", "@@VIEW_PICKERS@@", "@@VIEW_T@@", "@@VIEW_OPEN@@", "@@VIEW_CLOSE@@", "@@PICKER_ANSWERS@@",
    };

    private static string Fill(string template, Names names, Dictionary<string, string> tokens)
    {
        var e = names.Entity;
        // A marker stands alone on a line: with the delete operation it becomes its snippet (which starts with a blank line when it is a block), without it the line is gone, so the output without it is what it was.
        var text = OperationBlock().Replace(template, block => Keeps(block.Groups[1].Value, e) ? block.Groups["body"].Value : string.Empty);
        text = RemoveMarker().Replace(text, match => e.Delete && tokens.TryGetValue("@@" + match.Groups[1].Value + "@@", out var snippet) ? snippet + "\n" : string.Empty);
        foreach (var (token, value) in tokens)
        {
            if (value.Length == 0 && LineTokens.Contains(token))
            {
                // A picker token that stands alone on its line and has nothing to say takes its line with it; the other tokens keep their line, so what an earlier CLI wrote for an entity without references is what this one writes.
                text = Regex.Replace(text, "^[ \\t]*" + Regex.Escape(token) + "\\r?\\n", string.Empty, RegexOptions.Multiline | RegexOptions.CultureInvariant);
            }

            text = text.Replace(token, value, StringComparison.Ordinal);
        }

        var display = e.Fields.Count > 0 ? e.Display : null;
        return text
            .Replace("@Entity@", e.Name, StringComparison.Ordinal)
            .Replace("@entityword@", names.Words, StringComparison.Ordinal)
            .Replace("@aentity@", (names.Words.Length > 0 && "aeiou".Contains(names.Words[0], StringComparison.Ordinal) ? "an " : "a ") + names.Words, StringComparison.Ordinal)
            .Replace("@entitykey@", names.Camel, StringComparison.Ordinal)
            .Replace("@entity@", names.Camel, StringComparison.Ordinal)
            .Replace("@DeletePermission@", e.DeletePermission, StringComparison.Ordinal)
            .Replace("@Plural@", e.Plural, StringComparison.Ordinal)
            .Replace("@pluralwords@", names.PluralWords, StringComparison.Ordinal)
            .Replace("@plural@", e.Plural.ToLowerInvariant(), StringComparison.Ordinal)
            .Replace("@route@", names.Route, StringComparison.Ordinal)
            .Replace("@modulekey@", names.ModuleKey, StringComparison.Ordinal)
            .Replace("@Module@", names.Module, StringComparison.Ordinal)
            .Replace("@idParam@", e.Name.ToLowerInvariant() + "Id", StringComparison.Ordinal)
            .Replace("@file@", names.File, StringComparison.Ordinal)
            .Replace("@DisplayPattern@", display is null ? string.Empty : LabelPattern(display, e.Fields), StringComparison.Ordinal)
            .Replace("@DisplayLabel@", display is null ? string.Empty : FieldLabel(display, e.Fields), StringComparison.Ordinal)
            .Replace("@DisplayValue@", display is null ? string.Empty : $"Sample {display.Wire}", StringComparison.Ordinal)
            .Replace("@display@", display?.Wire ?? string.Empty, StringComparison.Ordinal);
    }

    private static string Resource(string name)
    {
        using var stream = typeof(WebEntityGenerator).Assembly.GetManifestResourceStream($"WebTemplates/{name}.txt")
            ?? throw new InvalidOperationException($"the embedded template {name} is missing");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd().ReplaceLineEndings("\n");
    }
}
