using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Eolent.Cli.Tests;

/// <summary><c>eolent entity add --ui</c> and <c>module add --ui</c>: the screens of an entity in the web project (docs/plans/entity-add-ui.md). CI also type-checks, tests and builds what they write (build/check-web-template.sh).</summary>
public sealed class WebEntityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "eolent-web-" + Guid.NewGuid().ToString("N"));
    private readonly Recorder _runner = new();
    private readonly StringWriter _output = new();

    public WebEntityTests()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "Acme.slnx"), "<Solution />");
        var module = Path.Combine(_root, "src", "Acme.Billing");
        Directory.CreateDirectory(Path.Combine(module, "Acme.Billing.Domain"));
        var api = Path.Combine(module, "Acme.Billing.Api");
        Directory.CreateDirectory(api);
        foreach (var (from, to) in new[] { ("ModuleNameModule.cs", "BillingModule.cs"), ("ModuleNameEndpoints.cs", "BillingEndpoints.cs"), ("module.json", "module.json") })
        {
            File.WriteAllText(Path.Combine(api, to), Template(from));
        }
    }

    public void Dispose() => Directory.Delete(_root, true);

    private static string Root(params string[] path)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var found = Path.Combine([directory.FullName, .. path]);
            if (File.Exists(found))
            {
                return File.ReadAllText(found);
            }
        }

        throw new FileNotFoundException(Path.Combine(path));
    }

    private static string Template(string file)
        => Root("templates", "eolent-module", "content", "src", "AppPrefix.ModuleName", "AppPrefix.ModuleName.Api", file)
            .Replace("AppPrefix", "Acme", StringComparison.Ordinal).Replace("ModuleName", "Billing", StringComparison.Ordinal)
            .Replace("EntityName", "Invoice", StringComparison.Ordinal).Replace("EntityPlural", "Invoices", StringComparison.Ordinal)
            .Replace("entityname", "invoice", StringComparison.Ordinal).Replace("entityplural", "invoices", StringComparison.Ordinal)
            .Replace("modulekey", "billing", StringComparison.Ordinal);

    private void MakeWebProject()
    {
        var modules = Path.Combine(_root, "web", "src", "modules");
        Directory.CreateDirectory(modules);
        File.WriteAllText(Path.Combine(_root, "web", "package.json"), "{}");
        File.WriteAllText(Path.Combine(modules, "index.ts"), Root("templates", "eolent-web", "content", "src", "modules", "index.ts"));
    }

    private Task<int> RunAsync(params string[] words) => new CliApp(_runner, _output).RunAsync(words, _root);

    private string Web(params string[] path) => Path.Combine([_root, "web", "src", "modules", .. path]);

    [Theory]
    [InlineData("OrderLine", "order-line")]
    [InlineData("Ticket", "ticket")]
    [InlineData("BillingAdmin", "billing-admin")]
    [InlineData("ISOCode", "iso-code")]
    public void Names_are_hyphenated_in_files_and_paths(string name, string expected) => Assert.Equal(expected, WebEntityGenerator.Kebab(name));

    [Theory]
    [InlineData("DueDate", "Due date")]
    [InlineData("qty", "Qty")]
    [InlineData("OrderLines", "Order lines")]
    public void Names_are_words_in_labels(string name, string expected) => Assert.Equal(expected, WebEntityGenerator.Humanize(name));

    [Fact]
    public async Task Ui_without_a_web_project_is_refused_before_anything_runs_with_the_one_line_fix()
    {
        Assert.Equal(2, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--ui"));
        Assert.Contains("eolent web add", _output.ToString(), StringComparison.Ordinal);
        Assert.Empty(_runner.Commands);
        Assert.False(Directory.Exists(Path.Combine(_root, "src", "Acme.Billing", "Acme.Billing.Domain", "Customer.cs")));
    }

    [Fact]
    public async Task An_entity_gets_its_page_its_texts_its_tests_and_its_registration()
    {
        MakeWebProject();
        Assert.Equal(0, await RunAsync("entity", "add", "OrderLine", "--module", "Billing", "--field", "title:string:required", "--field", "qty:int", "--field", "price:decimal:precision=18,2", "--field", "paid:bool", "--field", "at:datetime", "--ui"));
        var page = File.ReadAllText(Web("billing", "order-line.tsx"));
        Assert.Contains("export function OrderLinePage()", page, StringComparison.Ordinal);
        Assert.Contains("\"/api/v1/orderlines/{orderlineId}\"", page, StringComparison.Ordinal);
        Assert.Contains("operations[\"billingOrderLinesGet\"]", page, StringComparison.Ordinal);
        Assert.Contains("qty: asInteger,", page, StringComparison.Ordinal);
        Assert.Contains("price: asNumber,", page, StringComparison.Ordinal);
        Assert.Contains("paid: asBoolean,", page, StringComparison.Ordinal);
        Assert.Contains("at: asDateTime,", page, StringComparison.Ordinal);
        Assert.Contains("at: \"datetime\"", page, StringComparison.Ordinal);
        Assert.Contains("{ name: \"paid\", label: t(\"billing.orderLine.field.paid\"), type: \"checkbox\" }", page, StringComparison.Ordinal);
        Assert.Contains("useState<Values>({ paid: \"false\" })", page, StringComparison.Ordinal);
        Assert.Contains("\"Idempotency-Key\"", page, StringComparison.Ordinal);
        Assert.Contains("\"If-Match\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("@", page.Replace("@eolent/", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);

        var messages = File.ReadAllText(Web("billing", "order-line.messages.ts"));
        Assert.Contains("\"billing.orderLine.new\": \"New order line\"", messages, StringComparison.Ordinal);
        Assert.Contains("\"billing.orderLine.field.qty\": \"Qty\"", messages, StringComparison.Ordinal);
        Assert.Contains("\"billing.orderLine.save\": \"Uložit\"", messages, StringComparison.Ordinal);
        // Czech has an entry for every key that English has: the generated screens are not a mix of two languages (the entity's own words are English until translated, and the file says so).
        var english = messages[messages.IndexOf("en: {", StringComparison.Ordinal)..messages.IndexOf("cs: {", StringComparison.Ordinal)];
        var czech = messages[messages.IndexOf("cs: {", StringComparison.Ordinal)..];
        foreach (var line in english.Split('\n').Where(static l => l.Contains("\"billing.orderLine.", StringComparison.Ordinal)))
        {
            var key = line.Trim().Split('"')[1];
            Assert.Contains($"\"{key}\":", czech, StringComparison.Ordinal);
        }

        Assert.Contains("\"billing.orderLine.none\": \"Zatím tu nic není.\"", czech, StringComparison.Ordinal);
        Assert.Contains("translate them", czech, StringComparison.Ordinal);
        Assert.Contains("\"billing.orderLine.stale.detail\": \"Někdo uložil novější verzi.", messages, StringComparison.Ordinal);

        var test = File.ReadAllText(Web("billing", "order-line.test.tsx"));
        Assert.Contains("expect(first.body.qty).toBe(4);", test, StringComparison.Ordinal);
        Assert.Contains("Billing.OrderLines.Create", test, StringComparison.Ordinal);

        var index = File.ReadAllText(Web("billing", "index.ts"));
        Assert.Contains("import { OrderLinePage } from \"./order-line.tsx\";", index, StringComparison.Ordinal);
        Assert.Contains("path: \"/order-lines\"", index, StringComparison.Ordinal);
        Assert.Contains("path: \"/order-lines/:id\"", index, StringComparison.Ordinal);
        Assert.Contains("permission: \"Billing.OrderLines.Create\"", index, StringComparison.Ordinal);
        Assert.Contains("...orderLineMessages.en,", index, StringComparison.Ordinal);

        var registry = File.ReadAllText(Web("index.ts"));
        Assert.Contains("import { billingMessages, billingModule } from \"./billing/index.ts\";", registry, StringComparison.Ordinal);
        Assert.Contains("registry.register(billingModule());", registry, StringComparison.Ordinal);
        Assert.Contains("catalog.register(\"billing\", billingMessages);", registry, StringComparison.Ordinal);
        Assert.Contains("eolent web sync", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_delete_the_detail_gets_a_remove_button_gated_by_the_permission_of_the_operation_with_its_texts_and_tests()
    {
        MakeWebProject();
        Assert.Equal(0, await RunAsync("entity", "add", "OrderLine", "--module", "Billing", "--field", "title:string:required", "--ui", "--delete"));
        var page = File.ReadAllText(Web("billing", "order-line.tsx"));
        Assert.Contains("useAsk, useCreateRequest", page, StringComparison.Ordinal);
        Assert.Contains("const removePermission = \"Billing.OrderLines.Delete\";", page, StringComparison.Ordinal);
        Assert.Contains("<Allowed permission={removePermission}>", page, StringComparison.Ordinal);
        Assert.Contains("function OrderLineRemove(", page, StringComparison.Ordinal);
        Assert.Contains(".delete(\"/api/v1/orderlines/{orderlineId}\"", page, StringComparison.Ordinal);
        Assert.Contains("\"If-Match\": ifMatch(props.orderLine)", page, StringComparison.Ordinal);
        Assert.Contains("destructive: true", page, StringComparison.Ordinal);
        Assert.DoesNotContain("@@", page, StringComparison.Ordinal);
        var messages = File.ReadAllText(Web("billing", "order-line.messages.ts"));
        Assert.Contains("\"billing.orderLine.remove\": \"Remove\"", messages, StringComparison.Ordinal);
        Assert.Contains("\"billing.orderLine.remove.confirm\": \"Remove order line\"", messages, StringComparison.Ordinal);
        Assert.Contains("\"billing.orderLine.remove\": \"Odstranit\"", messages, StringComparison.Ordinal);
        Assert.Contains("\"billing.orderLine.remove.detail\": \"Odstraní se natrvalo", messages, StringComparison.Ordinal);
        var test = File.ReadAllText(Web("billing", "order-line.test.tsx"));
        Assert.Contains("\"DELETE /api/v1/orderlines/{orderlineId}\"", test, StringComparison.Ordinal);
        Assert.Contains("[\"Billing.OrderLines.Read\", \"Billing.OrderLines.Delete\"]", test, StringComparison.Ordinal);
        Assert.Contains("shows no Remove button to a person without the permission", test, StringComparison.Ordinal);
        Assert.DoesNotContain("@@", test, StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_a_delete_permission_the_operation_the_manifest_and_the_button_agree()
    {
        MakeWebProject();
        Assert.Equal(0, await RunAsync("entity", "add", "OrderLine", "--module", "Billing", "--field", "title:string:required", "--ui", "--delete", "--delete-permission", "Moderate"));
        Assert.Contains("const removePermission = \"Billing.OrderLines.Moderate\";", File.ReadAllText(Web("billing", "order-line.tsx")), StringComparison.Ordinal);
        Assert.Contains("\"Billing.OrderLines.Moderate\"", File.ReadAllText(Web("billing", "order-line.test.tsx")), StringComparison.Ordinal);
        var api = Path.Combine(_root, "src", "Acme.Billing", "Acme.Billing.Api");
        Assert.Contains(".RequirePermission(\"Billing.OrderLines.Moderate\")", File.ReadAllText(Path.Combine(api, "OrderLineEndpoints.cs")), StringComparison.Ordinal);
        var manifest = File.ReadAllText(Path.Combine(api, "module.json"));
        Assert.Contains("\"name\": \"Billing.OrderLines.Moderate\"", manifest, StringComparison.Ordinal);
        Assert.Contains("\"displayName\": \"Moderate OrderLines\"", manifest, StringComparison.Ordinal);
        Assert.DoesNotContain("OrderLines.Delete", manifest, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_delete_the_screens_have_nothing_of_the_remove_action()
    {
        MakeWebProject();
        Assert.Equal(0, await RunAsync("entity", "add", "OrderLine", "--module", "Billing", "--field", "title:string:required", "--ui"));
        foreach (var file in new[] { "order-line.tsx", "order-line.messages.ts", "order-line.test.tsx" })
        {
            var text = File.ReadAllText(Web("billing", file));
            Assert.DoesNotContain("@@", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Remove", text, StringComparison.Ordinal);
            Assert.DoesNotContain("removePermission", text, StringComparison.Ordinal);
            Assert.DoesNotContain("useAsk", text, StringComparison.Ordinal);
            Assert.DoesNotContain("DELETE", text, StringComparison.Ordinal);
        }

        Assert.Contains("import { ProblemAlert, RecordLink, useCreateRequest, useSelectedRecord, useT, useUnsavedChanges } from \"@eolent/shell\";", File.ReadAllText(Web("billing", "order-line.tsx")), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(new[] { "--delete-permission", "Moderate" }, "give --delete too")]
    [InlineData(new[] { "--delete", "--delete-permission", "Read" }, "not Read, Create or Update")]
    [InlineData(new[] { "--delete", "--delete-permission", "mod erate" }, "one word")]
    public async Task A_delete_permission_needs_delete_and_must_be_one_new_word(string[] extra, string problem)
    {
        MakeWebProject();
        Assert.Equal(2, await RunAsync(["entity", "add", "OrderLine", "--module", "Billing", "--ui", .. extra]));
        Assert.Contains(problem, _output.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(Web("billing", "order-line.tsx")));
    }

    [Fact]
    public async Task Without_a_create_the_screens_have_no_form_dialog_button_menu_entry_or_text_for_it()
    {
        MakeWebProject();
        Assert.Equal(0, await RunAsync("entity", "add", "OrderLine", "--module", "Billing", "--field", "title:string:required", "--field", "qty:int", "--ui", "--no-create"));
        var page = File.ReadAllText(Web("billing", "order-line.tsx"));
        foreach (var gone in new[] { "CreateBody", "createBodyOf", "useCreateRequest", "creating", "NewOrderLine", "Dialog", "FormActions", ".Create\"", "\"Idempotency-Key\"", "a form to create one", ".new\"" })
        {
            Assert.DoesNotContain(gone, page, StringComparison.Ordinal);
        }

        Assert.Contains("function OrderLineForm(", page, StringComparison.Ordinal);
        Assert.Contains("patchBodyOf", page, StringComparison.Ordinal);
        Assert.Contains("import { useState } from \"react\";", page, StringComparison.Ordinal);
        var messages = File.ReadAllText(Web("billing", "order-line.messages.ts"));
        Assert.DoesNotContain("orderLine.new", messages, StringComparison.Ordinal);
        Assert.DoesNotContain("orderLine.create", messages, StringComparison.Ordinal);
        Assert.Contains("orderLine.save", messages, StringComparison.Ordinal);
        var test = File.ReadAllText(Web("billing", "order-line.test.tsx"));
        Assert.DoesNotContain("ApiError", test, StringComparison.Ordinal);
        Assert.DoesNotContain("Billing.OrderLines.Create", test, StringComparison.Ordinal);
        Assert.DoesNotContain("creates", test, StringComparison.Ordinal);
        Assert.Contains("changes an order line with If-Match", test, StringComparison.Ordinal);
        Assert.DoesNotContain("orderLine.create", File.ReadAllText(Web("billing", "index.ts")), StringComparison.Ordinal);
        Assert.DoesNotContain("@", string.Concat(page, messages, test).Replace("@eolent/", string.Empty, StringComparison.Ordinal).Replace("@testing-library", string.Empty, StringComparison.Ordinal).Replace("@vitest-environment", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_an_update_the_detail_is_a_read_only_view_with_no_save_and_no_unsaved_changes_guard()
    {
        MakeWebProject();
        Assert.Equal(0, await RunAsync("entity", "add", "OrderLine", "--module", "Billing", "--field", "title:string:required", "--ui", "--no-update"));
        var page = File.ReadAllText(Web("billing", "order-line.tsx"));
        foreach (var gone in new[] { "PatchBody", "patchBodyOf", "useUnsavedChanges", "usePermission", "OrderLineForm", "ifMatch", "StaleNotice", "OrderLines.Update", ".save\"" })
        {
            Assert.DoesNotContain(gone, page, StringComparison.Ordinal);
        }

        Assert.Contains("function OrderLineView(", page, StringComparison.Ordinal);
        Assert.Contains("<OrderLineView orderLine={orderLine} />", page, StringComparison.Ordinal);
        Assert.Contains("createBodyOf", page, StringComparison.Ordinal);
        Assert.DoesNotContain("orderLine.save", File.ReadAllText(Web("billing", "order-line.messages.ts")), StringComparison.Ordinal);
        var test = File.ReadAllText(Web("billing", "order-line.test.tsx"));
        Assert.DoesNotContain("PATCH", test, StringComparison.Ordinal);
        Assert.DoesNotContain("OrderLines.Update", test, StringComparison.Ordinal);
        Assert.Contains("creates an order line", test, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_entity_that_is_only_listed_and_read_uses_nothing_it_does_not_import_and_imports_nothing_it_does_not_use()
    {
        MakeWebProject();
        Assert.Equal(0, await RunAsync("entity", "add", "OrderLine", "--module", "Billing", "--field", "title:string:required", "--ui", "--no-create", "--no-update"));
        var page = File.ReadAllText(Web("billing", "order-line.tsx"));
        foreach (var gone in new[] { "useState", "Allowed", "usePermission", "useChange", "useValidation", "Values", "Converter", "converters", "ifMatch", "FormActions", "StaleNotice", "useUnsavedChanges", "Dialog", "createBodyOf", "patchBodyOf", "asText" })
        {
            Assert.DoesNotContain(gone, page, StringComparison.Ordinal);
        }

        Assert.Contains("import { Fields } from \"@eolent/shell/forms\";", page, StringComparison.Ordinal);
        Assert.Contains("import { useList, useResource } from \"@eolent/shell/data\";", page, StringComparison.Ordinal);
        var test = File.ReadAllText(Web("billing", "order-line.test.tsx"));
        Assert.Contains("import { cleanup, render, screen } from \"@testing-library/react\";", test, StringComparison.Ordinal);
        Assert.Contains("const readAndCreate = [\"Billing.OrderLines.Read\"];", test, StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_delete_but_no_create_and_no_update_the_detail_is_a_view_with_a_remove_button()
    {
        MakeWebProject();
        Assert.Equal(0, await RunAsync("entity", "add", "OrderLine", "--module", "Billing", "--field", "title:string:required", "--ui", "--no-create", "--no-update", "--delete"));
        var page = File.ReadAllText(Web("billing", "order-line.tsx"));
        Assert.Contains("import { Allowed } from \"@eolent/core/react\";", page, StringComparison.Ordinal);
        Assert.Contains("import { ifMatch } from \"@eolent/api-client\";", page, StringComparison.Ordinal);
        Assert.Contains("import { useChange, useList, useResource } from \"@eolent/shell/data\";", page, StringComparison.Ordinal);
        Assert.Contains("import { Fields, StaleNotice } from \"@eolent/shell/forms\";", page, StringComparison.Ordinal);
        Assert.Contains("function OrderLineView(", page, StringComparison.Ordinal);
        Assert.Contains("function OrderLineRemove(", page, StringComparison.Ordinal);
        Assert.DoesNotContain("useState", page, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task Every_combination_of_the_operations_writes_pages_with_balanced_brackets_and_no_leftover_marker(bool noCreate, bool noUpdate, bool delete)
    {
        MakeWebProject();
        var words = new List<string> { "entity", "add", "OrderLine", "--module", "Billing", "--field", "title:string:required", "--field", "paid:bool", "--ui" };
        if (noCreate)
        {
            words.Add("--no-create");
        }

        if (noUpdate)
        {
            words.Add("--no-update");
        }

        if (delete)
        {
            words.Add("--delete");
        }

        Assert.Equal(0, await RunAsync([.. words]));
        foreach (var file in new[] { "order-line.tsx", "order-line.test.tsx", "order-line.messages.ts" })
        {
            var text = File.ReadAllText(Web("billing", file));
            foreach (var (open, close) in new[] { ('{', '}'), ('(', ')'), ('[', ']') })
            {
                Assert.True(text.Count(c => c == open) == text.Count(c => c == close), $"{file}: {open}{close} are not balanced");
            }

            Assert.DoesNotContain("@@", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Begin@", text, StringComparison.Ordinal);
            Assert.DoesNotContain("End@", text, StringComparison.Ordinal);
            Assert.DoesNotContain("\n\n\n", text.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task The_field_that_names_a_row_is_the_first_column_and_the_link_wherever_it_is_declared()
    {
        MakeWebProject();
        Assert.Equal(0, await RunAsync("entity", "add", "Item", "--module", "Billing", "--field", "qty:int", "--field", "code:string", "--field", "title:string:required", "--ui"));
        var page = File.ReadAllText(Web("billing", "item.tsx"));
        Assert.Equal(1, page.Split("<RecordLink").Length - 1);
        Assert.True(page.IndexOf("field.title\")}</TableHead>", StringComparison.Ordinal) < page.IndexOf("field.qty\")}</TableHead>", StringComparison.Ordinal), "the display field is the first column");
        Assert.Contains("{textOf(item.title)}\n                    </RecordLink>", page.Replace("\r", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_rules_of_the_client_are_written_from_the_declarations_the_backend_validators_come_from()
    {
        MakeWebProject();
        Assert.Equal(0, await RunAsync("entity", "add", "Item", "--module", "Billing", "--field", "title:string:required:len=80", "--field", "note:string", "--field", "ticket:guid:required", "--field", "qty:int", "--ui"));
        var page = File.ReadAllText(Web("billing", "item.tsx"));
        Assert.Contains("name: \"title\", label: t(\"billing.item.field.title\"), required: true, maxLength: 80 }", page, StringComparison.Ordinal);
        Assert.Contains("name: \"note\", label: t(\"billing.item.field.note\"), maxLength: 100 }", page, StringComparison.Ordinal);
        Assert.Contains("required: true, format: \"guid\" }", page, StringComparison.Ordinal);
        Assert.DoesNotContain("maxLength", page[page.IndexOf("name: \"qty\"", StringComparison.Ordinal)..][..120], StringComparison.Ordinal);
        // A create is checked as a whole; a change is checked only for the fields it sends.
        Assert.Contains("validation.check(values)", page, StringComparison.Ordinal);
        Assert.Contains("validation.check(values, Object.keys(body))", page, StringComparison.Ordinal);
        var test = File.ReadAllText(Web("billing", "item.test.tsx"));
        Assert.Contains("sends nothing while a required field is empty", test, StringComparison.Ordinal);
        // Every required field of the create form is filled with a value that passes the rules before the backend's refusal is tested.
        Assert.Contains("11111111-1111-4111-8111-111111111111", test[test.IndexOf("creates a", StringComparison.Ordinal)..], StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_create_test_fills_an_email_field_with_an_address_and_a_short_field_with_a_value_that_fits()
    {
        MakeWebProject();
        Assert.Equal(0, await RunAsync("entity", "add", "Item", "--module", "Billing", "--field", "title:string:required", "--field", "email:string:required", "--field", "code:string:required:len=3", "--field", "mail:string:required", "--ui"));
        Assert.Equal(0, await RunAsync("entity", "add", "Contact", "--module", "Billing", "--field", "name:string:required", "--field", "email:string:required:len=10", "--ui"));
        Assert.Contains("value: \"a@b.co\"", File.ReadAllText(Web("billing", "contact.test.tsx")), StringComparison.Ordinal);
        var test = File.ReadAllText(Web("billing", "item.test.tsx"));
        Assert.Contains("value: \"sample@example.com\"", test, StringComparison.Ordinal);
        Assert.Contains("value: \"xxx\"", test, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_entity_without_a_required_field_gets_no_empty_form_test()
    {
        MakeWebProject();
        Assert.Equal(0, await RunAsync("entity", "add", "Item", "--module", "Billing", "--field", "title:string", "--ui"));
        Assert.DoesNotContain("sends nothing while a required field is empty", File.ReadAllText(Web("billing", "item.test.tsx")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_second_run_changes_nothing_and_a_second_entity_extends_the_module_index()
    {
        MakeWebProject();
        string[] first = ["entity", "add", "Customer", "--module", "Billing", "--ui"];
        Assert.Equal(0, await RunAsync(first));
        var before = Directory.EnumerateFiles(Path.Combine(_root, "web"), "*", SearchOption.AllDirectories).OrderBy(static f => f, StringComparer.Ordinal).ToDictionary(static f => f, File.ReadAllText);
        Assert.Equal(0, await RunAsync(first));
        var after = Directory.EnumerateFiles(Path.Combine(_root, "web"), "*", SearchOption.AllDirectories).OrderBy(static f => f, StringComparer.Ordinal).ToDictionary(static f => f, File.ReadAllText);
        Assert.Equal(before, after);

        Assert.Equal(0, await RunAsync("entity", "add", "Invoice", "--module", "Billing", "--ui"));
        var index = File.ReadAllText(Web("billing", "index.ts"));
        Assert.Contains("CustomerPage", index, StringComparison.Ordinal);
        Assert.Contains("InvoicePage", index, StringComparison.Ordinal);
        Assert.Equal(1, File.ReadAllText(Web("index.ts")).Split("registry.register(billingModule());").Length - 1);
    }

    [Fact]
    public async Task A_screen_that_exists_with_another_text_is_refused_and_nothing_else_is_written()
    {
        MakeWebProject();
        Directory.CreateDirectory(Web("billing"));
        File.WriteAllText(Web("billing", "customer.tsx"), "// mine");
        Assert.Equal(1, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--ui"));
        Assert.Contains("another definition", _output.ToString(), StringComparison.Ordinal);
        Assert.Equal("// mine", File.ReadAllText(Web("billing", "customer.tsx")));
        Assert.False(File.Exists(Web("billing", "index.ts")));
    }

    [Fact]
    public async Task A_registry_without_its_markers_is_reported_and_left_as_it_was()
    {
        MakeWebProject();
        File.WriteAllText(Web("index.ts"), "export const registry = {};\n");
        Assert.Equal(1, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--ui"));
        Assert.Contains("marker", _output.ToString(), StringComparison.Ordinal);
        Assert.Equal("export const registry = {};\n", File.ReadAllText(Web("index.ts")));
    }

    [Fact]
    public async Task Module_add_with_ui_writes_the_screens_of_its_first_entity()
    {
        // module add creates the module with the template; here the web side is what is checked, so the module folder is made up.
        MakeWebProject();
        Directory.CreateDirectory(Path.Combine(_root, "src", "Acme.Host"));
        File.WriteAllText(Path.Combine(_root, "src", "Acme.Host", "Acme.Host.csproj"), Root("templates", "eolent-saas", "content", "src", "AppPrefix.Host", "AppPrefix.Host.csproj").Replace("AppPrefix", "Acme", StringComparison.Ordinal));
        File.WriteAllText(Path.Combine(_root, "src", "Acme.Host", "Program.cs"), Root("templates", "eolent-saas", "content", "src", "AppPrefix.Host", "Program.cs").Replace("AppPrefix", "Acme", StringComparison.Ordinal));
        Assert.Equal(0, await RunAsync("module", "add", "Tracker", "--entity", "Ticket", "--ui"));
        Assert.True(File.Exists(Web("tracker", "ticket.tsx")));
        Assert.Contains("TicketPage", File.ReadAllText(Web("tracker", "index.ts")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Module_add_with_ui_and_fields_writes_screens_for_those_fields_and_without_them_refuses_a_module_whose_first_entity_has_others()
    {
        MakeWebProject();
        Directory.CreateDirectory(Path.Combine(_root, "src", "Acme.Host"));
        File.WriteAllText(Path.Combine(_root, "src", "Acme.Host", "Acme.Host.csproj"), Root("templates", "eolent-saas", "content", "src", "AppPrefix.Host", "AppPrefix.Host.csproj").Replace("AppPrefix", "Acme", StringComparison.Ordinal));
        File.WriteAllText(Path.Combine(_root, "src", "Acme.Host", "Program.cs"), Root("templates", "eolent-saas", "content", "src", "AppPrefix.Host", "Program.cs").Replace("AppPrefix", "Acme", StringComparison.Ordinal));
        Assert.Equal(0, await RunAsync("module", "add", "Tracker", "--entity", "Ticket", "--field", "title:string:required", "--field", "points:int", "--ui"));
        Assert.Contains("points", File.ReadAllText(Web("tracker", "ticket.tsx")), StringComparison.Ordinal);

        // The module now exists with those fields: --ui without them would write the screens of the default entity.
        _output.GetStringBuilder().Clear();
        Assert.Equal(1, await RunAsync("module", "add", "Tracker", "--entity", "Ticket", "--ui", "--json"));
        using var report = System.Text.Json.JsonDocument.Parse(_output.ToString());
        Assert.Contains("has fields of its own (Title, Points)", report.RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.False(report.RootElement.TryGetProperty("next", out var next) && next.ValueKind == System.Text.Json.JsonValueKind.Array);
    }

    private async Task AddCustomerAsync(bool ui = true)
    {
        var words = new List<string> { "entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required" };
        if (ui)
        {
            words.Add("--ui");
        }

        Assert.Equal(0, await RunAsync([.. words]));
    }

    [Theory]
    [InlineData("ticketId", null, "Ticket id")]
    [InlineData("ticketId", "Ticket", "Ticket")]
    [InlineData("assignedToId", "Person", "Assigned to")]
    [InlineData("ticket", "Ticket", "Ticket")]
    [InlineData("id", "Ticket", "Id")]
    public void A_reference_is_labelled_without_the_id_it_stores(string name, string? reference, string expected)
    {
        var field = new EntityField(name, FieldType.Guid, false, 0, 0, 0, reference);
        Assert.Equal(expected, WebEntityGenerator.FieldLabel(field, [field]));
    }

    [Fact]
    public void A_reference_keeps_its_id_when_another_field_has_the_shorter_label()
    {
        var reference = new EntityField("ticketId", FieldType.Guid, false, 0, 0, 0, "Ticket");
        var plain = new EntityField("ticket", FieldType.String, false, 200, 0, 0);
        Assert.Equal("Ticket id", WebEntityGenerator.FieldLabel(reference, [reference, plain]));
        Assert.Equal("Ticket", WebEntityGenerator.FieldLabel(plain, [reference, plain]));
    }

    [Fact]
    public async Task A_reference_beside_a_field_with_the_same_words_is_told_apart_in_screens_and_tests()
    {
        MakeWebProject();
        await AddCustomerAsync();
        Assert.Equal(0, await RunAsync("entity", "add", "Order", "--module", "Billing", "--field", "customer:string:required", "--field", "customerId:guid:required:ref=Customer", "--field", "customerNote:string", "--ui", "--delete"));
        var messages = File.ReadAllText(Web("billing", "order.messages.ts"));
        Assert.Contains("\"billing.order.field.customer\": \"Customer\"", messages, StringComparison.Ordinal);
        Assert.Contains("\"billing.order.field.customerId\": \"Customer id\"", messages, StringComparison.Ordinal);
        var test = File.ReadAllText(Web("billing", "order.test.tsx"));
        // The plain "Customer" would also be the start of "Customer id" and "Customer note": it is anchored, as is the reference.
        Assert.Contains("LabelText(/^Customer$/)", test, StringComparison.Ordinal);
        Assert.Contains("findByLabelText(/^Customer\\ id$/)", test, StringComparison.Ordinal);
        Assert.DoesNotContain("@DisplayPattern@", test, StringComparison.Ordinal);
        // Neither the fill step nor the remove test (--delete) looks the plain "Customer" up as a bare prefix.
        Assert.DoesNotContain("LabelText(/^Customer/)", test, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_reference_field_gets_a_picker_of_the_entity_it_points_at_with_its_texts_and_test()
    {
        MakeWebProject();
        await AddCustomerAsync();
        Assert.Equal(0, await RunAsync("entity", "add", "Order", "--module", "Billing", "--field", "number:string:required", "--field", "customerId:guid:required:ref=Customer", "--field", "agentId:guid:ref=Customer", "--ui"));

        // The backend keeps a guid; the picker file is made from the target's own page (its plural, its id parameter, the field that names a row).
        Assert.Contains("public Guid CustomerId { get; set; }", File.ReadAllText(Path.Combine(_root, "src", "Acme.Billing", "Acme.Billing.Domain", "Order.cs")), StringComparison.Ordinal);
        var picker = File.ReadAllText(Web("billing", "customer-picker.tsx"));
        Assert.Contains("export function CustomerPicker(", picker, StringComparison.Ordinal);
        Assert.Contains("client.get(\"/api/v1/customers\", { query: { limit: matches, ...(query === \"\" ? {} : { q: query }) }, signal })", picker, StringComparison.Ordinal);
        Assert.Contains("client.get(\"/api/v1/customers/{customerId}\", { path: { customerId: id }, signal })", picker, StringComparison.Ordinal);
        Assert.Contains("name: textOf(record.name)", picker, StringComparison.Ordinal);

        var page = File.ReadAllText(Web("billing", "order.tsx"));
        Assert.Contains("import { CustomerPicker } from \"./customer-picker.tsx\";", page, StringComparison.Ordinal);
        Assert.Contains("const referenceFields: ReadonlySet<string> = new Set([\"customerId\", \"agentId\"]);", page, StringComparison.Ordinal);
        // The create form and the change form draw the other fields with Fields; the references are drawn by their pickers.
        Assert.Equal(2, page.Split("specs={specs.filter((spec) => !referenceFields.has(spec.name))}").Length - 1);
        Assert.Contains("id=\"new-order-customerId\"", page, StringComparison.Ordinal);
        Assert.Contains("id=\"order-customerId\"", page, StringComparison.Ordinal);
        Assert.Contains("searchLabel={t(\"billing.order.find.customerId\")}", page, StringComparison.Ordinal);
        // A required reference has no "none" choice; an optional one has.
        Assert.Equal(2, page.Split("emptyLabel={t(\"billing.order.pickNone\")}").Length - 1);
        Assert.Contains("const [edits", page, StringComparison.Ordinal);
        Assert.DoesNotContain("@@", page, StringComparison.Ordinal);

        var messages = File.ReadAllText(Web("billing", "order.messages.ts"));
        Assert.Contains("\"billing.order.find.customerId\": \"Find a customer\"", messages, StringComparison.Ordinal);
        Assert.Contains("\"billing.order.find.customerId\": \"Najít záznam\"", messages, StringComparison.Ordinal);
        Assert.Contains("\"billing.order.pickNone\": \"None\"", messages, StringComparison.Ordinal);
        // The picker shows a name, so its label is the entity's word, not "Customer id" (in both cultures).
        Assert.Equal(2, messages.Split("\"billing.order.field.customerId\": \"Customer\"").Length - 1);
        Assert.Equal(2, messages.Split("\"billing.order.field.agentId\": \"Agent\"").Length - 1);
        Assert.Contains("\"billing.order.pickMore\": \"Zobrazí se jen první shody", messages, StringComparison.Ordinal);

        var test = File.ReadAllText(Web("billing", "order.test.tsx"));
        Assert.Contains("fakeClient as fakeClientOf", test, StringComparison.Ordinal);
        Assert.Contains("\"GET /api/v1/customers\": list([{ id: \"11111111-1111-4111-8111-111111111111\", name: \"Sample name\" }]),", test, StringComparison.Ordinal);
        Assert.Contains("fireEvent.click(await screen.findByRole(\"option\", { name: \"Sample name\" }));", test, StringComparison.Ordinal);
        // A reference's label is the entity's word alone, so the lookup is anchored: "Customer" must not also find a sibling "Customer note". The other lookups are what they were.
        Assert.Contains("findByLabelText(/^Customer$/)", test, StringComparison.Ordinal);
        Assert.Contains("findByLabelText(/^Number/)", test, StringComparison.Ordinal);
        Assert.Contains("expect(first.body.customerId).toBe(\"11111111-1111-4111-8111-111111111111\");", test, StringComparison.Ordinal);
        Assert.DoesNotContain("@@", test, StringComparison.Ordinal);

        // A second entity that points at the same one finds the picker as it should be; running the first command again changes nothing.
        Assert.Equal(0, await RunAsync("entity", "add", "Invoice2", "--module", "Billing", "--field", "number:string:required", "--field", "customerId:guid:required:ref=Customer", "--ui"));
        Assert.Equal(0, await RunAsync("entity", "add", "Order", "--module", "Billing", "--field", "number:string:required", "--field", "customerId:guid:required:ref=Customer", "--field", "agentId:guid:ref=Customer", "--ui"));
    }

    [Fact]
    public async Task A_reference_in_an_entity_without_update_shows_the_chosen_record_in_a_read_only_view()
    {
        MakeWebProject();
        await AddCustomerAsync();
        Assert.Equal(0, await RunAsync("entity", "add", "Order", "--module", "Billing", "--field", "number:string:required", "--field", "customerId:guid:required:ref=Customer", "--ui", "--no-update"));
        var page = File.ReadAllText(Web("billing", "order.tsx"));
        Assert.Contains("function OrderView(", page, StringComparison.Ordinal);
        Assert.Contains("value={valuesOfRecord(props.order, kinds).customerId ?? \"\"}", page, StringComparison.Ordinal);
        foreach (var file in new[] { "order.tsx", "order.test.tsx", "order.messages.ts", "customer-picker.tsx" })
        {
            var text = File.ReadAllText(Web("billing", file));
            foreach (var (open, close) in new[] { ('{', '}'), ('(', ')'), ('[', ']') })
            {
                Assert.True(text.Count(c => c == open) == text.Count(c => c == close), $"{file}: {open}{close} are not balanced");
            }

            Assert.DoesNotContain("@@", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_reference_without_ui_needs_the_entity_in_the_module_and_writes_no_screens()
    {
        MakeWebProject();
        Assert.Equal(2, await RunAsync("entity", "add", "Order", "--module", "Billing", "--field", "number:string:required", "--field", "customerId:guid:ref=Customer"));
        Assert.Contains("the module Billing has no entity Customer", _output.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_root, "src", "Acme.Billing", "Acme.Billing.Domain", "Order.cs")));
        await AddCustomerAsync(ui: false);
        _output.GetStringBuilder().Clear();
        Assert.Equal(0, await RunAsync("entity", "add", "Order", "--module", "Billing", "--field", "number:string:required", "--field", "customerId:guid:ref=Customer"));
        Assert.False(File.Exists(Web("billing", "order.tsx")));
    }

    [Fact]
    public async Task A_reference_that_cannot_be_a_picker_is_refused_with_the_fix_and_nothing_is_written()
    {
        MakeWebProject();
        var order = Path.Combine(_root, "src", "Acme.Billing", "Acme.Billing.Domain", "Order.cs");
        string[] order2 = ["entity", "add", "Order", "--module", "Billing", "--field", "number:string:required", "--field", "customerId:guid:required:ref=Customer", "--ui"];

        // The target does not exist; then it exists without screens; then it has them but its list does not search.
        Assert.Equal(2, await RunAsync(order2));
        Assert.Contains("the module Billing has no entity Customer", _output.ToString(), StringComparison.Ordinal);
        await AddCustomerAsync(ui: false);
        _output.GetStringBuilder().Clear();
        Assert.Equal(2, await RunAsync(order2));
        Assert.Contains("the screens of Customer are not in the web project", _output.ToString(), StringComparison.Ordinal);
        Assert.Contains("eolent entity add Customer --module Billing --ui", _output.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(order));

        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required", "--ui"));
        var endpoints = Path.Combine(_root, "src", "Acme.Billing", "Acme.Billing.Api", "CustomerEndpoints.cs");
        File.WriteAllText(endpoints, File.ReadAllText(endpoints).Replace("Searchable = true", "Searchable = false", StringComparison.Ordinal));
        _output.GetStringBuilder().Clear();
        Assert.Equal(2, await RunAsync(order2));
        Assert.Contains("the list of Customer does not search", _output.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(order));
        Assert.False(File.Exists(Web("billing", "order.tsx")));
    }

    [Theory]
    [InlineData("count:int:ref=Customer", "ref=Entity is for a guid field")]
    [InlineData("customerId:guid:ref=customer", "ref=Entity is for a guid field")]
    [InlineData("customerId:guid:ref=", "ref=Entity is for a guid field")]
    public async Task A_reference_option_that_does_not_fit_is_refused(string field, string problem)
    {
        MakeWebProject();
        Assert.Equal(2, await RunAsync("entity", "add", "Order", "--module", "Billing", "--field", "number:string:required", "--field", field, "--ui"));
        Assert.Contains(problem, _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_entity_cannot_reference_itself_and_the_first_entity_of_a_module_has_nothing_to_reference()
    {
        MakeWebProject();
        await AddCustomerAsync();
        Assert.Equal(2, await RunAsync("entity", "add", "Category", "--module", "Billing", "--field", "name:string:required", "--field", "parentId:guid:ref=Category", "--ui"));
        Assert.Contains("an entity cannot pick from its own list yet", _output.ToString(), StringComparison.Ordinal);
        _output.GetStringBuilder().Clear();
        // Without --ui as well, and the same on a re-run once the entity's endpoints exist.
        Assert.Equal(0, await RunAsync("entity", "add", "Category", "--module", "Billing", "--field", "name:string:required"));
        _output.GetStringBuilder().Clear();
        Assert.Equal(2, await RunAsync("entity", "add", "Category", "--module", "Billing", "--field", "name:string:required", "--field", "parentId:guid:ref=Category"));
        Assert.Contains("an entity cannot pick from its own list yet", _output.ToString(), StringComparison.Ordinal);
        _output.GetStringBuilder().Clear();
        Assert.Equal(2, await RunAsync("module", "add", "Tracker", "--entity", "Comment", "--field", "name:string:required", "--field", "ticketId:guid:ref=Ticket"));
        Assert.Contains("the first entity of a module has no other entity of the module to pick from", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Dry_run_writes_nothing_in_the_web_project()
    {
        MakeWebProject();
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--ui", "--dry-run"));
        Assert.False(Directory.Exists(Web("billing")));
        Assert.DoesNotContain("billingModule", File.ReadAllText(Web("index.ts")), StringComparison.Ordinal);
    }

    private sealed class Recorder : IProcessRunner
    {
        public System.Collections.Generic.List<string> Commands { get; } = [];

        public Task<(int ExitCode, string Output)> RunAsync(string file, System.Collections.Generic.IReadOnlyList<string> arguments, string workingDirectory)
        {
            Commands.Add(file + " " + string.Join(' ', arguments));
            return Task.FromResult((0, string.Empty));
        }

        public Task<(int ExitCode, string Output)> RunAsync(string file, System.Collections.Generic.IReadOnlyList<string> arguments, string workingDirectory, System.Collections.Generic.IReadOnlyDictionary<string, string> environment)
            => RunAsync(file, arguments, workingDirectory);
    }
}
