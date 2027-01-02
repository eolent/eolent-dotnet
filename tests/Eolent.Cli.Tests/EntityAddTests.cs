using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Eolent.Cli.Tests;

/// <summary><c>eolent entity add</c>: a module made from the template (its Api files, taken from the template of the repository) gets a second entity.</summary>
public sealed class EntityAddTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "eolent-entity-" + Guid.NewGuid().ToString("N"));
    private readonly Recorder _runner = new();
    private readonly StringWriter _output = new();

    public EntityAddTests()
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

    private static string Template(string file)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "templates", "eolent-module", "content", "src", "AppPrefix.ModuleName", "AppPrefix.ModuleName.Api", file);
            if (File.Exists(path))
            {
                return File.ReadAllText(path)
                    .Replace("AppPrefix", "Acme", StringComparison.Ordinal).Replace("ModuleName", "Billing", StringComparison.Ordinal)
                    .Replace("EntityName", "Invoice", StringComparison.Ordinal).Replace("EntityPlural", "Invoices", StringComparison.Ordinal)
                    .Replace("entityname", "invoice", StringComparison.Ordinal).Replace("entityplural", "invoices", StringComparison.Ordinal)
                    .Replace("modulekey", "billing", StringComparison.Ordinal);
            }
        }

        throw new FileNotFoundException(file);
    }

    private Task<int> RunAsync(params string[] words) => new CliApp(_runner, _output).RunAsync(words, _root);

    private string Api(string file) => Path.Combine(_root, "src", "Acme.Billing", "Acme.Billing.Api", file);

    [Fact]
    public async Task A_numbered_entity_takes_its_number_from_a_series_and_no_request_holds_it()
    {
        Assert.Equal(0, await RunAsync("entity", "add", "Order", "--module", "Billing", "--field", "note:string", "--number", "Number"));
        string Read(string path) => File.ReadAllText(Path.Combine(_root, "src", "Acme.Billing", path));

        var domain = Read("Acme.Billing.Domain/Order.cs");
        Assert.Contains("ITenantScoped, IVersioned, IRequiresNumber", domain, StringComparison.Ordinal);
        Assert.Contains("NumberSeries = \"billing.order\"", domain, StringComparison.Ordinal);
        Assert.Contains("_sequences.EnsureAsync(Order.NumberSeries, 1, cancellationToken)", Read("Acme.Billing.Application/OrderService.cs"), StringComparison.Ordinal);
        Assert.Contains("e.Number }).IsUnique()", Read("Acme.Billing.Infrastructure/OrderStore.cs"), StringComparison.Ordinal);
        Assert.DoesNotContain("string Number", Read("Acme.Billing.Application/OrderRules.cs"), StringComparison.Ordinal);
        Assert.Contains("A_new_order_takes_the_next_number_of_its_tenant", File.ReadAllText(Path.Combine(_root, "tests", "Acme.Billing.Tests", "OrderApiTests.cs")), StringComparison.Ordinal);
        using var definition = JsonDocument.Parse(Read("entities/Order.json"));
        Assert.Equal("number", definition.RootElement.GetProperty("display").GetString());
        var number = definition.RootElement.GetProperty("fields")[0];
        Assert.Equal("number", number.GetProperty("name").GetString());
        Assert.True(number.GetProperty("readOnly").GetBoolean());
    }

    [Fact]
    public async Task The_tests_of_an_entity_that_refers_to_a_numbered_one_give_its_rows_a_number_of_their_own()
    {
        Assert.Equal(0, await RunAsync("entity", "add", "Order", "--module", "Billing", "--field", "note:string", "--number", "Number"));
        Assert.Equal(0, await RunAsync("entity", "add", "Line", "--module", "Billing", "--field", "name:string", "--field", "orderId:guid:ref=Order"));

        var tests = File.ReadAllText(Path.Combine(_root, "tests", "Acme.Billing.Tests", "LineApiTests.cs"));
        Assert.Contains("new Order { Id = id, Number = Guid.CreateVersion7().ToString(\"N\"), CreatedAt", tests, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--number", "Note", "remove the --field Note")]
    [InlineData("--number", "Id", "Id")]
    [InlineData("--no-create", "--number", "--number with --no-create")]
    public async Task A_number_that_cannot_be_given_is_refused(string first, string second, string said)
    {
        Assert.Equal(2, await RunAsync("entity", "add", "Order", "--module", "Billing", "--field", "note:string", first, second));
        Assert.Contains(said, _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_delete_the_entity_also_gets_the_delete_operation_its_permission_and_its_tests()
    {
        var code = await RunAsync("entity", "add", "Customer", "--module", "Billing", "--delete");
        Assert.Equal(0, code);
        var module = Path.Combine(_root, "src", "Acme.Billing");
        string Read(string path) => File.ReadAllText(Path.Combine(module, path));

        Assert.Contains("void Remove(Customer entity);", Read("Acme.Billing.Application/CustomerStore.cs"), StringComparison.Ordinal);
        Assert.Contains("_context.Set<Customer>().Remove(entity);", Read("Acme.Billing.Infrastructure/CustomerStore.cs"), StringComparison.Ordinal);
        Assert.Contains("public async Task DeleteAsync(Customer entity, CancellationToken cancellationToken)", Read("Acme.Billing.Application/CustomerService.cs"), StringComparison.Ordinal);
        var endpoints = Read("Acme.Billing.Api/CustomerEndpoints.cs");
        Assert.Contains("endpoints.MapDelete(\"/api/v1/customers/{customerId}\"", endpoints, StringComparison.Ordinal);
        Assert.Contains(".RequirePermission(\"Billing.Customers.Delete\")", endpoints, StringComparison.Ordinal);
        Assert.Contains("\"billingCustomersDelete\"", endpoints, StringComparison.Ordinal);
        Assert.Contains("return Results.NoContent();", endpoints, StringComparison.Ordinal);
        Assert.Contains("A_deleted_customer_is_removed_and_committed", Read("../../tests/Acme.Billing.Tests/CustomerServiceTests.cs"), StringComparison.Ordinal);
        Assert.Contains("A_removed_row_is_gone_after_the_save", Read("../../tests/Acme.Billing.Tests/CustomerStoreTests.cs"), StringComparison.Ordinal);
        // The entity is the application's own: its screens say nothing of another application.
        using var definition = JsonDocument.Parse(Read("entities/Customer.json"));
        Assert.False(definition.RootElement.TryGetProperty("externalChanges", out _));
        using var manifest = JsonDocument.Parse(File.ReadAllText(Api("module.json")));
        Assert.Contains(manifest.RootElement.GetProperty("permissions").EnumerateArray(), static p => p.GetProperty("name").GetString() == "Billing.Customers.Delete" && p.GetProperty("parent").GetString() == "Billing.Customers");
    }

    [Fact]
    public async Task Soft_delete_converts_a_hard_entity_to_what_a_new_soft_entity_gets_and_a_repeat_changes_nothing()
    {
        // A long text too: the converted lists keep their item without it, with the deleted values.
        string[] fields = ["--field", "name:string:required", "--field", "rank:int", "--field", "notes:text"];
        Assert.Equal(0, await RunAsync(["entity", "add", "Customer", "--module", "Billing", "--delete", "--hard-delete", .. fields]));

        Assert.Equal(0, await RunAsync("entity", "soft-delete", "Billing", "Customer"));
        Assert.Contains(CliApp.SoftDeleteSentence, _output.ToString(), StringComparison.Ordinal);
        Assert.Contains("eolent migrations add SoftDeleteCustomer", _output.ToString(), StringComparison.Ordinal);

        // Every file is what the generator writes for a new entity with a soft delete.
        var (parsed, problem) = EntityDefinition.ParseFields(["name:string:required", "rank:int", "notes:text"]);
        Assert.Null(problem);
        var expected = EntityGenerator.Files("Acme", "Billing", new EntityDefinition("Customer", "Customers", parsed, Delete: true, SoftDelete: true));
        var module = Path.Combine(_root, "src", "Acme.Billing");
        foreach (var (path, text) in expected.Where(static f => !f.Path.EndsWith("Rules.cs", StringComparison.Ordinal) && !f.Path.EndsWith("Lookup.cs", StringComparison.Ordinal) && !f.Path.EndsWith("ServiceTests.cs", StringComparison.Ordinal)))
        {
            Assert.Equal(CSharpUsings.Sort(text), CSharpUsings.Sort(File.ReadAllText(Path.Combine(module, path))));
        }

        using var manifest = JsonDocument.Parse(File.ReadAllText(Api("module.json")));
        Assert.Contains(manifest.RootElement.GetProperty("permissions").EnumerateArray(), static p => p.GetProperty("name").GetString() == "Billing.Customers.Restore");
        Assert.Contains(manifest.RootElement.GetProperty("permissions").EnumerateArray(), static p => p.GetProperty("name").GetString() == "Billing.Customers.Purge");
        Assert.Contains(manifest.RootElement.GetProperty("entities").EnumerateArray(), static e => e.GetProperty("name").GetString() == "Customer" && e.TryGetProperty("softDelete", out var flag) && flag.GetBoolean());

        var before = Directory.GetFiles(_root, "*", SearchOption.AllDirectories).ToDictionary(static p => p, File.ReadAllText);
        Assert.Equal(0, await RunAsync("entity", "soft-delete", "Billing", "Customer"));
        Assert.Equal(before, Directory.GetFiles(_root, "*", SearchOption.AllDirectories).ToDictionary(static p => p, File.ReadAllText));

        // The migration is named again by a repeat: a first run whose tests failed would have hidden it.
        Assert.Equal(2, _output.ToString().Split("eolent migrations add SoftDeleteCustomer").Length - 1);
    }

    [Fact]
    public void A_list_of_an_entity_with_long_text_answers_items_without_it_and_the_read_answers_it()
    {
        var (parsed, problem) = EntityDefinition.ParseFields(["name:string:required", "notes:text"]);
        Assert.Null(problem);
        var endpoints = EntityGenerator.Files("Acme", "Billing", new EntityDefinition("Customer", "Customers", parsed)).Single(static f => f.Path.EndsWith("CustomerEndpoints.cs", StringComparison.Ordinal)).Text;

        Assert.Contains("public sealed record CustomerListItem(Guid Id, string Name, string Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);", endpoints, StringComparison.Ordinal);
        Assert.Contains("public sealed record CustomerListResponse(IReadOnlyList<CustomerListItem> Items", endpoints, StringComparison.Ordinal);
        Assert.Contains("[.. page.Items.Select(Item)]", endpoints, StringComparison.Ordinal);
        Assert.Contains("string? Notes", endpoints.Split("record CustomerResponse(")[1].Split(';')[0], StringComparison.Ordinal);
    }

    [Fact]
    public void An_entity_whose_only_text_is_long_is_named_as_one_without_a_text_field()
    {
        var (parsed, problem) = EntityDefinition.ParseFields(["body:text:required"]);
        Assert.Null(problem);
        var written = WebDefinition.Text("Billing", new EntityDefinition("Memo", "Memos", parsed), new Dictionary<string, ReferenceTarget>(StringComparer.Ordinal));

        // @eolent/web refuses a long text as the name of a row, and needs this to name one without.
        Assert.Contains("\"display\": \"id\"", written, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Soft_delete_converts_a_lookup_to_what_a_new_soft_lookup_gets()
    {
        Assert.Equal(0, await RunAsync("entity", "add", "Priority", "--module", "Billing", "--plural", "Priorities", "--lookup", "--delete", "--hard-delete"));
        var converted = await RunAsync("entity", "soft-delete", "Billing", "Priority");
        Assert.True(converted == 0, string.Join("\n", _output.ToString().Split('\n').Where(static l => !l.StartsWith("[done]", StringComparison.Ordinal))));

        var (parsed, problem) = EntityDefinition.ParseFields(["name:string:required", "code:string:required", "sortOrder:int:required"]);
        Assert.Null(problem);
        var definition = new EntityDefinition("Priority", "Priorities", parsed, Delete: true, SoftDelete: true, Lookup: true);
        var module = Path.Combine(_root, "src", "Acme.Billing");
        foreach (var (path, text) in EntityGenerator.Files("Acme", "Billing", definition).Where(static f => f.Path.EndsWith("Endpoints.cs", StringComparison.Ordinal) || f.Path.EndsWith("Service.cs", StringComparison.Ordinal) && !f.Path.Contains("Tests", StringComparison.Ordinal)))
        {
            Assert.Equal(CSharpUsings.Sort(text), CSharpUsings.Sort(File.ReadAllText(Path.Combine(module, path))));
        }
    }

    [Fact]
    public async Task Soft_delete_refuses_an_entity_without_a_delete_and_one_that_changed_by_hand_names_the_line_and_writes_nothing()
    {
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing"));
        Assert.Equal(2, await RunAsync("entity", "soft-delete", "Billing", "Customer"));
        Assert.Contains("no delete operation", _output.ToString(), StringComparison.Ordinal);

        Assert.Equal(0, await RunAsync("entity", "add", "Order", "--module", "Billing", "--delete", "--hard-delete"));
        var store = Path.Combine(_root, "src", "Acme.Billing", "Acme.Billing.Infrastructure", "OrderStore.cs");
        File.WriteAllText(store, File.ReadAllText(store).Replace("_context.Set<Order>().Remove(entity);", "_context.Remove(entity);", StringComparison.Ordinal));
        var before = Directory.GetFiles(_root, "*", SearchOption.AllDirectories).ToDictionary(static p => p, File.ReadAllText);
        Assert.Equal(1, await RunAsync("entity", "soft-delete", "Billing", "Order"));
        Assert.Contains("Remove(entity);", _output.ToString(), StringComparison.Ordinal);
        Assert.Equal(before, Directory.GetFiles(_root, "*", SearchOption.AllDirectories).ToDictionary(static p => p, File.ReadAllText));
    }

    [Fact]
    public async Task With_delete_the_row_is_kept_by_default_and_the_entity_gets_restore_purge_and_the_deleted_list()
    {
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--delete"));
        var module = Path.Combine(_root, "src", "Acme.Billing");
        string Read(string path) => File.ReadAllText(Path.Combine(module, path));

        Assert.Contains("ISoftDeletable", Read("Acme.Billing.Domain/Customer.cs"), StringComparison.Ordinal);
        Assert.Contains("Deleted<Customer>()", Read("Acme.Billing.Infrastructure/CustomerStore.cs"), StringComparison.Ordinal);
        Assert.Contains("e.TenantId, e.IsDeleted", Read("Acme.Billing.Infrastructure/CustomerStore.cs"), StringComparison.Ordinal);
        var endpoints = Read("Acme.Billing.Api/CustomerEndpoints.cs");
        Assert.Contains("MapSoftDeleteActions(new SoftDeleteActions<CustomerResponse>", endpoints, StringComparison.Ordinal);
        Assert.Contains("SoftDeleteOperations<EolentDbContext>", endpoints, StringComparison.Ordinal);
        Assert.Contains("SoftDeleteEndpoints.DeletedFilter", endpoints, StringComparison.Ordinal);
        Assert.Contains("RequestsDeletedAsync(context, request, \"Billing.Customers.Restore\", \"Billing.Customers.Purge\")", endpoints, StringComparison.Ordinal);
        Assert.Contains("DeletedAt, Guid? DeletedBy", endpoints, StringComparison.Ordinal);
        Assert.Contains("A_deleted_customer_is_hidden_listed_as_deleted_restored_and_purged", Read("../../tests/Acme.Billing.Tests/CustomerApiTests.cs"), StringComparison.Ordinal);
        Assert.Contains("A_deleted_row_is_hidden_from_the_list_and_listed_as_deleted", Read("../../tests/Acme.Billing.Tests/CustomerStoreTests.cs"), StringComparison.Ordinal);
        using var manifest = JsonDocument.Parse(File.ReadAllText(Api("module.json")));
        var permissions = manifest.RootElement.GetProperty("permissions").EnumerateArray().Select(static p => p.GetProperty("name").GetString()).ToList();
        Assert.Contains("Billing.Customers.Delete", permissions);
        Assert.Contains("Billing.Customers.Restore", permissions);
        Assert.Contains("Billing.Customers.Purge", permissions);
        Assert.Contains(manifest.RootElement.GetProperty("entities").EnumerateArray(), static e => e.GetProperty("name").GetString() == "Customer" && e.TryGetProperty("softDelete", out var soft) && soft.GetBoolean());
        using var definition = JsonDocument.Parse(File.ReadAllText(Path.Combine(module, "entities", "Customer.json")));
        Assert.True(definition.RootElement.GetProperty("softDelete").GetBoolean());
    }

    [Fact]
    public async Task With_hard_delete_the_row_is_removed_for_good_and_nothing_of_soft_delete_is_written()
    {
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--delete", "--hard-delete"));
        var module = Path.Combine(_root, "src", "Acme.Billing");
        foreach (var file in Directory.GetFiles(module, "Customer*.cs", SearchOption.AllDirectories).Concat(Directory.GetFiles(Path.Combine(_root, "tests"), "Customer*.cs", SearchOption.AllDirectories)))
        {
            var text = File.ReadAllText(file);
            Assert.DoesNotContain("ISoftDeletable", text, StringComparison.Ordinal);
            Assert.DoesNotContain("SoftDelete", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Restore", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Deleted", text.Replace("A_deleted_customer_is_removed_and_committed", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
        }

        var manifest = File.ReadAllText(Api("module.json"));
        Assert.Contains("Billing.Customers.Delete", manifest, StringComparison.Ordinal);
        Assert.DoesNotContain("Restore", manifest, StringComparison.Ordinal);
        Assert.DoesNotContain("Purge", manifest, StringComparison.Ordinal);
        Assert.DoesNotContain("softDelete", manifest, StringComparison.Ordinal);
        Assert.DoesNotContain("softDelete", File.ReadAllText(Path.Combine(module, "entities", "Customer.json")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Hard_delete_without_delete_is_refused_and_nothing_is_written()
    {
        Assert.Equal(2, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--hard-delete"));
        Assert.Contains("--hard-delete", _output.ToString(), StringComparison.Ordinal);
        Assert.Contains("give --delete too", _output.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_root, "src", "Acme.Billing", "Acme.Billing.Domain", "Customer.cs")));
    }

    [Fact]
    public async Task Without_delete_nothing_of_soft_delete_is_written_either()
    {
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing"));
        Assert.DoesNotContain("softDelete", File.ReadAllText(Api("module.json")), StringComparison.Ordinal);
        Assert.DoesNotContain("ISoftDeletable", File.ReadAllText(Path.Combine(_root, "src", "Acme.Billing", "Acme.Billing.Domain", "Customer.cs")), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("len=100000")]
    [InlineData("4001")]
    [InlineData("0")]
    public async Task A_length_outside_the_range_says_the_range_and_the_type_for_longer_text(string option)
    {
        var code = await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "body:string:" + option);
        Assert.Equal(2, code);
        var text = _output.ToString();
        Assert.Contains("from 1 to 4000", text, StringComparison.Ordinal);
        Assert.Contains("Body:text", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("person", "ownerUserId:guid")]
    [InlineData("department", "DEPARTMENTID:guid")]
    public async Task An_owned_entity_refuses_a_field_that_has_the_name_of_its_owner_column(string rule, string field)
    {
        var code = await RunAsync("entity", "add", "Customer", "--module", "Billing", "--owned", rule, "--field", "name:string:required", "--field", field);

        Assert.Equal(2, code);
        Assert.Contains("adds the field", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_owned_department_entity_refuses_its_department_as_a_server_field()
    {
        var code = await RunAsync("entity", "add", "Customer", "--module", "Billing", "--owned", "department", "--field", "name:string:required", "--server", "departmentId");

        Assert.Equal(2, code);
        Assert.Contains("cannot be a --server field", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_reload_of_a_department_entity_also_takes_the_department_away()
    {
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--owned", "department", "--field", "name:string:required"));

        var service = await File.ReadAllTextAsync(Directory.GetFiles(_root, "CustomerService.cs", SearchOption.AllDirectories).Single());
        Assert.Contains("if (request.DepartmentId != entity.DepartmentId)", service, StringComparison.Ordinal);
    }

    [Fact]
    public void A_required_server_field_without_a_default_is_refused_only_when_the_entity_has_the_native_create()
    {
        var (fields, _) = EntityDefinition.ParseFields(["code:string:required", "lastError:string:required:server", "status:string:required:server:values=Pending|Done:default=Pending"]);

        var problem = EntityDefinition.CheckServerDefaults(fields, create: true);

        Assert.NotNull(problem);
        Assert.Contains("LastError", problem, StringComparison.Ordinal);
        Assert.Contains("--no-create", problem, StringComparison.Ordinal);
        Assert.Null(EntityDefinition.CheckServerDefaults(fields, create: false));
        Assert.Null(EntityDefinition.CheckServerDefaults([.. fields.Where(static f => f.Name != "LastError")], create: true));
    }

    [Fact]
    public void Values_and_a_default_are_read_from_the_field_text()
    {
        var (fields, problem) = EntityDefinition.ParseFields(["title:string:required", "status:string:values=Open|InProgress|Closed:default=Open"]);
        Assert.Null(problem);
        Assert.Equal(["Open", "InProgress", "Closed"], fields[1].Values);
        Assert.Equal("Open", fields[1].Default);
        Assert.Equal("\"Open\"", fields[1].Sample);
        Assert.Equal("\"Closed\"", fields[1].OtherSample);

        // The display skips a field of fixed values while there is a free text field, as @eolent/web does.
        var (first, _) = EntityDefinition.ParseFields(["status:string:required:values=Open|Closed", "title:string"]);
        Assert.Equal("Title", EntityDefinition.DisplayOf(first)!.Name);
    }

    [Fact]
    public async Task A_list_is_sorted_and_filtered_by_the_fields_asked_for()
    {
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required", "--field", "limit:decimal:required", "--field", "since:date:filterable", "--field", "code:string", "--field", "due:date", "--sortable", "limit", "--sortable", "due", "--filterable", "code"));
        var module = Path.Combine(_root, "src", "Acme.Billing");
        var endpoints = File.ReadAllText(Path.Combine(module, "Acme.Billing.Api", "CustomerEndpoints.cs"));
        Assert.Contains("Sortable = [\"createdAt\", \"name\", \"limit\", \"due\"],", endpoints, StringComparison.Ordinal);
        var order = File.ReadAllText(Path.Combine(module, "Acme.Billing.Application", "CustomerStore.cs"));
        Assert.Contains(".By(\"limit\", static e => e.Limit)", order, StringComparison.Ordinal);
        Assert.Contains(".ByOptional(\"due\", static e => e.Due)", order, StringComparison.Ordinal);
        Assert.Contains("new ListFilterSpec(\"since\", ListFilterType.Date, Range: true), new ListFilterSpec(\"code\", ListFilterType.Text)]", endpoints, StringComparison.Ordinal);
        Assert.Contains("request.ValuesOf<DateOnly>(\"since\"), request.TextsOf(\"code\"), request.Search, sort.Property, !sort.Descending);", endpoints, StringComparison.Ordinal);
        var store = File.ReadAllText(Path.Combine(module, "Acme.Billing.Infrastructure", "CustomerStore.cs"));
        Assert.Contains("entity.HasIndex(static e => new { e.TenantId, e.Limit, e.Id });", store, StringComparison.Ordinal);
        Assert.Contains("entity.HasIndex(static e => new { e.TenantId, e.Since });", store, StringComparison.Ordinal);
        Assert.Contains("items = items.WhereValue(static e => e.Since, filter.Since);", store, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--sortable", "note", "cannot be sortable: a list is not sorted by a secret, a JSON field or long text")]
    [InlineData("--sortable", "apiToken", "cannot be sortable: a list is not sorted by a secret, a JSON field or long text")]
    [InlineData("--sortable", "done", "cannot be sortable: a yes-or-no or an id gives no order")]
    [InlineData("--filterable", "note", "cannot be filterable")]
    [InlineData("--sortable", "terms", "a list is not sorted by a secret, a JSON field or long text")]
    [InlineData("--filterable", "terms", "a list is not filtered by a secret, a JSON field or long text")]
    [InlineData("--filterable", "nothing", "names no field of the entity")]
    [InlineData("--filterable", "story", "does not fit into an index")]
    public async Task A_sort_or_filter_that_cannot_work_is_refused(string option, string field, string reason)
    {
        Assert.Equal(2, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required", "--field", "note:text", "--field", "apiToken:secret", "--field", "done:bool:required", "--field", "due:date", "--field", "story:string:600", "--field", "terms:json:required", option, field));
        Assert.Contains(reason, _output.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("status:int:values=Open|Closed", "values=A|B|C is for a string field")]
    [InlineData("status:string:values=open|Closed", "values=A|B|C is for a string field")]
    [InlineData("status:string:values=Open||Closed", "values=A|B|C is for a string field")]
    [InlineData("status:string:values=Open|Open", "is given twice")]
    [InlineData("status:string:default=Open", "is not one of its values")]
    [InlineData("status:string:values=Open|Closed:default=Pending", "is not one of its values")]
    [InlineData("status:string:5:values=Open|InProgress", "is longer than the field")]
    [InlineData("status:string:values=Open:values=Closed", "is not required, server, sortable, filterable, a length")]
    public void Values_that_cannot_work_are_refused_with_the_reason(string text, string reason)
    {
        var (_, problem) = EntityDefinition.ParseFields(["title:string:required", text]);
        Assert.Contains(reason, problem, StringComparison.Ordinal);
    }

    [Fact]
    public void Long_text_is_a_string_with_limits_of_its_own_that_names_no_row()
    {
        var (fields, problem) = EntityDefinition.ParseFields(["body:text:required", "summary:text:500", "title:string"]);

        Assert.Null(problem);
        Assert.Equal((FieldType.String, true, 20_000), (fields[0].Type, fields[0].Long, fields[0].Length));
        Assert.Equal(500, fields[1].Length);
        Assert.Equal("Title", EntityDefinition.DisplayOf(fields)!.Name);
        Assert.Null(EntityDefinition.DisplayOf([fields[0]]));
    }

    [Theory]
    [InlineData("body:text:40001", "from 1 to 40000")]
    [InlineData("body:text:values=Open|Closed", "values=A|B|C is for a string field")]
    [InlineData("body:text:ref=Customer", "ref=Entity is for a guid field")]
    public void Long_text_that_cannot_work_is_refused_with_the_reason(string text, string reason)
    {
        var (_, problem) = EntityDefinition.ParseFields(["title:string:required", text]);
        Assert.Contains(reason, problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Long_text_has_a_column_of_its_length_a_validator_that_enforces_it_and_is_no_key()
    {
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required", "--field", "notes:text"));

        var all = string.Concat(Directory.EnumerateFiles(Path.Combine(_root, "src", "Acme.Billing"), "*.cs", SearchOption.AllDirectories).Select(File.ReadAllText));
        Assert.Contains("public const int NotesLength = 20000;", all, StringComparison.Ordinal);
        Assert.Contains("RuleFor(static e => e.Notes).MaximumLength(NotesLength);", all, StringComparison.Ordinal);
        Assert.Contains(".HasMaxLength(CreateCustomerValidator.NotesLength)", all, StringComparison.Ordinal);
        Assert.Equal(2, await RunAsync("entity", "add", "Contact", "--module", "Billing", "--field", "body:text:required", "--key", "body"));
    }

    [Theory]
    [InlineData("apiKeyValue:secret", "must have a name that ends in")]
    [InlineData("apiPassword:secret:100", "takes no option but required")]
    [InlineData("apiPassword:secret:default=x", "takes no option but required")]
    [InlineData("accessToken:secret:ref=Customer", "takes no option but required")]
    public void A_secret_that_cannot_work_is_refused_with_the_reason(string text, string reason)
    {
        var (_, problem) = EntityDefinition.ParseFields(["title:string:required", text]);
        Assert.Contains(reason, problem, StringComparison.Ordinal);
    }

    [Fact]
    public void A_secret_is_not_the_display_field_and_no_other_field_may_be_called_like_its_IsSet()
    {
        var (fields, problem) = EntityDefinition.ParseFields(["password:secret:required", "title:string"]);
        Assert.Null(problem);
        Assert.Equal("Title", EntityDefinition.DisplayOf(fields)!.Name);
        var (_, clash) = EntityDefinition.ParseFields(["title:string", "token:secret", "tokenIsSet:bool"]);
        Assert.Contains("TokenIsSet, which is also a field", clash, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_secret_field_gets_a_protected_column_and_is_never_returned()
    {
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required", "--field", "apiPassword:secret:required"));
        var module = Path.Combine(_root, "src", "Acme.Billing");
        var columns = File.ReadAllText(Path.Combine(module, "Acme.Billing.Application", "CustomerSecrets.cs"));
        Assert.Contains("new(\"billing\", \"Customer\", \"ApiPassword\", \"billing_customers\", \"Id\", true)", columns, StringComparison.Ordinal);
        var endpoints = File.ReadAllText(Path.Combine(module, "Acme.Billing.Api", "CustomerEndpoints.cs"));
        Assert.Contains("bool ApiPasswordIsSet", endpoints, StringComparison.Ordinal);
        Assert.DoesNotContain("string ApiPassword,", endpoints, StringComparison.Ordinal);
        Assert.Contains("_secrets.Protect(CustomerSecrets.ApiPassword, id, request.ApiPassword)", File.ReadAllText(Path.Combine(module, "Acme.Billing.Application", "CustomerService.cs")), StringComparison.Ordinal);
        Assert.Contains("services.AddEolentSecretColumn(CustomerSecrets.ApiPassword);", File.ReadAllText(Path.Combine(module, "Acme.Billing.Api", "BillingModule.cs")), StringComparison.Ordinal);
        Assert.Contains("\"sensitiveProperties\"", File.ReadAllText(Path.Combine(module, "Acme.Billing.Api", "module.json")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_screens_of_an_entity_with_a_secret_are_refused()
    {
        Assert.Equal(2, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required", "--field", "apiPassword:secret", "--ui"));
        Assert.Contains("no write-only input", _output.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("data:json:40001", "from 1 to 40000")]
    [InlineData("data:json:default=x", "default")]
    [InlineData("data:json:values=A|B", "values=A|B|C is for a string field")]
    [InlineData("data:json:ref=Customer", "is for a guid field")]
    public void A_json_field_that_cannot_work_is_refused_with_the_reason(string text, string reason)
    {
        var (_, problem) = EntityDefinition.ParseFields(["title:string:required", text]);
        Assert.Contains(reason, problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_json_field_is_read_of_one_record_and_left_out_of_a_list()
    {
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required", "--field", "data:json:required", "--field", "extra:json:500"));
        var module = Path.Combine(_root, "src", "Acme.Billing");
        var entity = File.ReadAllText(Path.Combine(module, "Acme.Billing.Domain", "Customer.cs"));
        Assert.Contains("public JsonField Data { get; set; } = JsonField.Parse(\"{}\");", entity, StringComparison.Ordinal);
        Assert.Contains("public JsonField? Extra { get; set; }", entity, StringComparison.Ordinal);
        var rules = File.ReadAllText(Path.Combine(module, "Acme.Billing.Application", "CustomerRules.cs"));
        Assert.Contains("public const int DataLength = 20000;", rules, StringComparison.Ordinal);
        Assert.Contains("public const int ExtraLength = 500;", rules, StringComparison.Ordinal);
        var endpoints = File.ReadAllText(Path.Combine(module, "Acme.Billing.Api", "CustomerEndpoints.cs"));
        Assert.Contains("record CustomerListItem(Guid Id, string Name, string Version,", endpoints, StringComparison.Ordinal);
        Assert.Contains("Extra = ReadObject(patch, \"extra\", cleared)", endpoints, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_screens_of_a_json_field_need_a_web_version_that_knows_it()
    {
        File.WriteAllText(Path.Combine(_root, "Directory.Packages.props"), "<Project><PropertyGroup><EolentVersion>0.2.0-alpha.20</EolentVersion></PropertyGroup></Project>");
        Directory.CreateDirectory(Path.Combine(_root, "web", "src", "modules"));
        File.WriteAllText(Path.Combine(_root, "web", "package.json"), "{}");
        File.WriteAllText(Path.Combine(_root, "web", "src", "modules", "index.ts"), string.Empty);

        Assert.Equal(2, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required", "--field", "data:json", "--ui"));
        Assert.Contains("they need 0.2.0-alpha.21 or later", _output.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_root, "src", "Acme.Billing", "Acme.Billing.Domain", "Customer.cs")));

        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required", "--field", "data:json"));
        Assert.Contains("writes no screens of Customer", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_field_of_fixed_values_gets_its_codes_its_check_and_its_default_on_create()
    {
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required", "--field", "state:string:required:20:values=Active|Closed:default=Active", "--field", "kind:string:values=Person|Company"));
        var module = Path.Combine(_root, "src", "Acme.Billing");
        var rules = File.ReadAllText(Path.Combine(module, "Acme.Billing.Application", "CustomerRules.cs"));
        Assert.Contains("public static readonly IReadOnlyList<string> StateValues = [\"Active\", \"Closed\"];", rules, StringComparison.Ordinal);
        Assert.Contains("public const string StateDefault = \"Active\";", rules, StringComparison.Ordinal);
        Assert.Contains("string? State", rules, StringComparison.Ordinal);
        Assert.Contains("Must(static v => v is null || KindValues.Contains(v))", rules, StringComparison.Ordinal);
        Assert.Contains("State = request.State ?? CreateCustomerValidator.StateDefault", File.ReadAllText(Path.Combine(module, "Acme.Billing.Application", "CustomerService.cs")), StringComparison.Ordinal);
        var tests = File.ReadAllText(Path.Combine(_root, "tests", "Acme.Billing.Tests", "CustomerServiceTests.cs"));
        Assert.Contains("A_state_that_is_not_one_of_its_values_is_refused_at_its_pointer", tests, StringComparison.Ordinal);
        Assert.Contains("A_new_customer_without_a_state_takes_the_default", tests, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_short_string_field_gets_a_sample_that_fits_its_length()
    {
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required", "--field", "country:string:2:required"));
        var tests = Path.Combine(_root, "tests", "Acme.Billing.Tests");
        var text = string.Concat(Directory.GetFiles(tests, "*.cs", SearchOption.AllDirectories).Select(File.ReadAllText));
        Assert.Contains("[\"country\"] = \"Sa\"", text, StringComparison.Ordinal);
        Assert.DoesNotContain("[\"country\"] = \"Sample\"", text, StringComparison.Ordinal);
        Assert.Contains("[\"name\"] = \"Sample\"", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_seed_row_of_an_entity_without_create_uses_a_sample_that_fits_its_display_field()
    {
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "code:string:2:required", "--no-create"));
        var api = File.ReadAllText(Path.Combine(_root, "tests", "Acme.Billing.Tests", "CustomerApiTests.cs"));
        Assert.Contains("Code = \"Sa\"", api, StringComparison.Ordinal);
        Assert.DoesNotContain("Code = \"Sample\"", api, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_reference_field_is_a_list_filter_and_a_referred_row_must_exist_in_the_tenant()
    {
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required"));
        Assert.Equal(0, await RunAsync("entity", "add", "Order", "--module", "Billing", "--field", "number:string:required", "--field", "customerId:guid:required:ref=Customer", "--field", "payerId:guid:ref=Customer"));
        var module = Path.Combine(_root, "src", "Acme.Billing");
        var endpoints = File.ReadAllText(Path.Combine(module, "Acme.Billing.Api", "OrderEndpoints.cs"));
        Assert.Contains("Filterable = [new ListFilterSpec(\"id\", ListFilterType.Uuid), new ListFilterSpec(\"customerId\", ListFilterType.Uuid), new ListFilterSpec(\"payerId\", ListFilterType.Uuid)],", endpoints, StringComparison.Ordinal);
        Assert.Contains("var filter = new OrderFilter(Ids(request, \"id\"), Ids(request, \"customerId\"), Ids(request, \"payerId\"), request.Search, sort.Property, !sort.Descending);", endpoints, StringComparison.Ordinal);
        var service = File.ReadAllText(Path.Combine(module, "Acme.Billing.Application", "OrderService.cs"));
        Assert.Contains("ICustomerLookup customerLookup)", service, StringComparison.Ordinal);
        Assert.Contains("if (request.CustomerId is { } customerId && await _customerLookup.GetAsync(customerId, cancellationToken).ConfigureAwait(false) is null)", service, StringComparison.Ordinal);
        Assert.Contains("if (change.PayerId is { } payerId && await _customerLookup.GetAsync(payerId, cancellationToken).ConfigureAwait(false) is null)", service, StringComparison.Ordinal);
        Assert.Contains("entity.HasIndex(static e => new { e.TenantId, e.CustomerId });", File.ReadAllText(Path.Combine(module, "Acme.Billing.Infrastructure", "OrderStore.cs")), StringComparison.Ordinal);
        Assert.Contains("A_customerId_the_tenant_does_not_have_is_refused_at_its_pointer", File.ReadAllText(Path.Combine(_root, "tests", "Acme.Billing.Tests", "OrderServiceTests.cs")), StringComparison.Ordinal);
        Assert.Contains("A_filter_of_customerId_keeps_the_rows_that_hold_one_of_its_ids", File.ReadAllText(Path.Combine(_root, "tests", "Acme.Billing.Tests", "OrderStoreTests.cs")), StringComparison.Ordinal);

        // An entity that refers to nothing is filtered only by its own id, which is how the names of many rows are read at once.
        var customer = File.ReadAllText(Path.Combine(module, "Acme.Billing.Api", "CustomerEndpoints.cs"));
        Assert.Contains("Filterable = [new ListFilterSpec(\"id\", ListFilterType.Uuid)],", customer, StringComparison.Ordinal);
        Assert.DoesNotContain("\n\n\n", customer, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Every_entity_gets_api_tests_of_isolation_and_permission_and_the_module_its_test_host_once()
    {
        var project = Path.Combine(_root, "tests", "Acme.Billing.Tests", "Acme.Billing.Tests.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(project)!);
        File.WriteAllText(project, "<Project>\n  <ItemGroup>\n    <PackageReference Include=\"Microsoft.EntityFrameworkCore.InMemory\" />\n  </ItemGroup>\n</Project>\n");
        File.WriteAllText(Path.Combine(_root, "Directory.Packages.props"), "<Project>\n  <ItemGroup>\n    <PackageVersion Include=\"Eolent.Kernel.AspNetCore\" Version=\"$(EolentVersion)\" />\n    <PackageVersion Include=\"Microsoft.EntityFrameworkCore.InMemory\" Version=\"10.0.99\" />\n  </ItemGroup>\n</Project>\n");
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required"));
        var tests = Path.Combine(_root, "tests", "Acme.Billing.Tests");
        var host = Path.Combine(tests, "BillingApiHost.cs");
        Assert.Contains("grants.Set(AdminB, TenantB, true);", File.ReadAllText(host), StringComparison.Ordinal);
        Assert.Contains("_app.MapEolentBilling();", File.ReadAllText(host), StringComparison.Ordinal);
        var api = File.ReadAllText(Path.Combine(tests, "CustomerApiTests.cs"));
        Assert.Contains("Tenant_B_can_neither_read_list_nor_change_a_customer_of_tenant_A", api, StringComparison.Ordinal);
        Assert.Contains("A_person_without_the_permission_is_refused", api, StringComparison.Ordinal);
        Assert.Contains("<PackageReference Include=\"Eolent.Kernel.Testing\" />", File.ReadAllText(project), StringComparison.Ordinal);
        Assert.Contains("<PackageReference Include=\"Microsoft.AspNetCore.TestHost\" />", File.ReadAllText(project), StringComparison.Ordinal);
        var props = File.ReadAllText(Path.Combine(_root, "Directory.Packages.props"));
        Assert.Contains("<PackageVersion Include=\"Eolent.Kernel.Testing\" Version=\"$(EolentVersion)\" />", props, StringComparison.Ordinal);
        Assert.Contains("<PackageVersion Include=\"Microsoft.AspNetCore.TestHost\" Version=\"10.0.99\" />", props, StringComparison.Ordinal);

        // The host is the module's: a changed one is kept, and the next entity refers to the rows it needs.
        File.AppendAllText(host, "// changed by hand\n");
        Assert.Equal(0, await RunAsync("entity", "add", "Order", "--module", "Billing", "--field", "number:string:required", "--field", "customerId:guid:required:ref=Customer"));
        Assert.EndsWith("// changed by hand\n", File.ReadAllText(host), StringComparison.Ordinal);
        var order = File.ReadAllText(Path.Combine(tests, "OrderApiTests.cs"));
        Assert.Contains("var referredCustomerId = await AddCustomerAsync(host, tenant);", order, StringComparison.Ordinal);
        Assert.Contains("A_customerId_of_another_tenant_is_refused_at_its_pointer", order, StringComparison.Ordinal);
        Assert.Equal(1, File.ReadAllText(project).Split("Eolent.Kernel.Testing").Length - 1);

        // An entity of two words: every call of its tests, the search too, goes to the path its endpoints serve.
        Assert.Equal(0, await RunAsync("entity", "add", "PaymentTerm", "--module", "Billing", "--field", "name:string:required"));
        var term = File.ReadAllText(Path.Combine(tests, "PaymentTermApiTests.cs"));
        Assert.Contains("MapGet(\"/api/v1/payment-terms\"", File.ReadAllText(Api("PaymentTermEndpoints.cs")), StringComparison.Ordinal);
        Assert.Contains("var search = \"/api/v1/payment-terms?limit=2", term, StringComparison.Ordinal);
        Assert.DoesNotContain("paymentterms", term, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_lookup_has_name_code_and_sort_order_a_list_in_that_order_and_starting_rows_for_every_tenant()
    {
        Assert.Equal(0, await RunAsync("entity", "add", "Priority", "--module", "Billing", "--plural", "Priorities", "--lookup", "--row", "Low", "--row", "Urgent=Very \"urgent\"\\\nnow"));
        var module = Path.Combine(_root, "src", "Acme.Billing");
        var seed = File.ReadAllText(Path.Combine(module, "Acme.Billing.Application", "PrioritySeed.cs"));
        Assert.Contains("public static readonly IReadOnlyList<PriorityStartingRow> Rows = [new(\"Low\", \"Low\"), new(\"Urgent\", \"Very \\\"urgent\\\"\\\\\\u000anow\")];", seed, StringComparison.Ordinal);
        Assert.Contains("services.AddEolentTenantSeed<PrioritySeed>();", File.ReadAllText(Api("BillingModule.cs")), StringComparison.Ordinal);
        Assert.Contains("using Eolent.Kernel.Tenants;", File.ReadAllText(Api("BillingModule.cs")), StringComparison.Ordinal);
        var endpoints = File.ReadAllText(Api("PriorityEndpoints.cs"));
        Assert.Contains("Sortable = [\"createdAt\", \"name\", \"sortOrder\"],", endpoints, StringComparison.Ordinal);
        Assert.Contains(".By(\"sortOrder\", static e => e.SortOrder);", File.ReadAllText(Path.Combine(module, "Acme.Billing.Application", "PriorityStore.cs")), StringComparison.Ordinal);
        Assert.Contains("entity.HasIndex(static e => new { e.TenantId, e.Code }).IsUnique();", File.ReadAllText(Path.Combine(module, "Acme.Billing.Infrastructure", "PriorityStore.cs")), StringComparison.Ordinal);
        var serviceTests = File.ReadAllText(Path.Combine(_root, "tests", "Acme.Billing.Tests", "PriorityServiceTests.cs"));
        Assert.Contains("The_starting_rows_are_added_once_in_their_order", serviceTests, StringComparison.Ordinal);
        Assert.Contains("A_code_another_row_has_is_refused_at_its_field", serviceTests, StringComparison.Ordinal);
        Assert.Contains("throw new EolentValidationException([ValidationItem.Invalid(\"/code\")]);", File.ReadAllText(Path.Combine(module, "Acme.Billing.Application", "PriorityService.cs")), StringComparison.Ordinal);
        Assert.Contains("catch (UniqueViolationException)", seed, StringComparison.Ordinal);
        using var definition = JsonDocument.Parse(File.ReadAllText(Path.Combine(module, "entities", "Priority.json")));
        Assert.Equal(["name", "code", "sortOrder"], definition.RootElement.GetProperty("fields").EnumerateArray().Select(static f => f.GetProperty("name").GetString()));

        // An ordinary entity has none of it.
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required"));
        Assert.DoesNotContain("sortOrder", File.ReadAllText(Api("CustomerEndpoints.cs")), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(module, "Acme.Billing.Application", "CustomerSeed.cs")));
    }

    [Fact]
    public void A_row_without_a_name_is_named_after_the_words_of_its_code()
    {
        var (rows, problem) = EntityDefinition.ParseRows(["Low", "VeryUrgent", "InProgress=Being worked on"]);
        Assert.Null(problem);
        Assert.Equal(["Low", "Very urgent", "Being worked on"], rows.Select(static r => r.Name));
    }

    [Theory]
    [InlineData("--lookup --field name:string", "leave out --field")]
    [InlineData("--row Low", "give --lookup too")]
    [InlineData("--lookup --row low", "is not Code or Code=Name")]
    [InlineData("--lookup --row Low --row Low", "is given twice")]
    public async Task A_lookup_that_cannot_work_is_refused(string options, string reason)
    {
        Assert.Equal(2, await RunAsync(["entity", "add", "Priority", "--module", "Billing", "--plural", "Priorities", .. options.Split(' ')]));
        Assert.Contains(reason, _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_number_on_a_field_that_is_not_text_is_still_told_it_is_not_a_length_there()
    {
        Assert.Equal(2, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required", "--field", "qty:int:20"));
        Assert.Contains("a length is for a string field", _output.ToString(), StringComparison.Ordinal);
        Assert.Equal(2, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required", "--field", "qty:int:4001"));
        Assert.DoesNotContain("unbounded", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_delete_nothing_of_the_delete_operation_is_written()
    {
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing"));
        var module = Path.Combine(_root, "src", "Acme.Billing");
        foreach (var file in Directory.GetFiles(module, "Customer*.cs", SearchOption.AllDirectories).Concat(Directory.GetFiles(Path.Combine(_root, "tests"), "Customer*.cs", SearchOption.AllDirectories)))
        {
            var text = File.ReadAllText(file);
            Assert.DoesNotContain("Remove(", text, StringComparison.Ordinal);
            Assert.DoesNotContain("MapDelete", text, StringComparison.Ordinal);
            Assert.DoesNotContain("DeleteAsync", text, StringComparison.Ordinal);
        }

        Assert.DoesNotContain(".Delete\"", File.ReadAllText(Api("module.json")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_create_the_endpoint_its_permission_and_its_manifest_row_are_left_out_and_the_service_keeps_its_method()
    {
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required", "--no-create"));
        var module = Path.Combine(_root, "src", "Acme.Billing");
        var endpoints = File.ReadAllText(Path.Combine(module, "Acme.Billing.Api", "CustomerEndpoints.cs"));
        Assert.DoesNotContain("MapPost", endpoints, StringComparison.Ordinal);
        Assert.DoesNotContain("CreateAsync", endpoints, StringComparison.Ordinal);
        Assert.DoesNotContain("Customers.Create", endpoints, StringComparison.Ordinal);
        Assert.Contains("MapPatch", endpoints, StringComparison.Ordinal);
        Assert.Contains("using System.Text.Json;", endpoints, StringComparison.Ordinal);
        Assert.Contains("public Task<Customer> CreateAsync(", File.ReadAllText(Path.Combine(module, "Acme.Billing.Application", "CustomerService.cs")), StringComparison.Ordinal);
        var manifest = File.ReadAllText(Path.Combine(module, "Acme.Billing.Api", "module.json"));
        Assert.DoesNotContain("Billing.Customers.Create", manifest, StringComparison.Ordinal);
        Assert.Contains("Billing.Customers.Update", manifest, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_an_update_the_endpoint_the_patch_helpers_the_using_and_the_manifest_row_are_left_out_and_the_service_keeps_its_method()
    {
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required", "--no-update"));
        var module = Path.Combine(_root, "src", "Acme.Billing");
        var endpoints = File.ReadAllText(Path.Combine(module, "Acme.Billing.Api", "CustomerEndpoints.cs"));
        foreach (var gone in new[] { "MapPatch", "UpdateAsync", "ReadText", "ReadValue", "using System.Text.Json;", "Customers.Update" })
        {
            Assert.DoesNotContain(gone, endpoints, StringComparison.Ordinal);
        }

        Assert.Contains("using System.Text.Json.Serialization;", endpoints, StringComparison.Ordinal);
        Assert.Contains("MapPost", endpoints, StringComparison.Ordinal);
        Assert.Contains("public async Task UpdateAsync(", File.ReadAllText(Path.Combine(module, "Acme.Billing.Application", "CustomerService.cs")), StringComparison.Ordinal);
        var manifest = File.ReadAllText(Path.Combine(module, "Acme.Billing.Api", "module.json"));
        Assert.DoesNotContain("Billing.Customers.Update", manifest, StringComparison.Ordinal);
        Assert.Contains("Billing.Customers.Create", manifest, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Leaving_an_operation_out_adds_no_blank_line_defect_that_the_complete_output_does_not_have()
    {
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required", "--no-create", "--no-update"));
        Assert.Equal(0, await RunAsync("entity", "add", "Supplier", "--module", "Billing", "--field", "name:string:required"));
        foreach (var file in Directory.GetFiles(Path.Combine(_root, "src", "Acme.Billing"), "Customer*.cs", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            Assert.DoesNotContain("@CreateBegin@", text, StringComparison.Ordinal);
            Assert.DoesNotContain("@UpdateBegin@", text, StringComparison.Ordinal);
            var plain = file.Replace("Customer", "Supplier", StringComparison.Ordinal);
            Assert.True(BlankLineDefects(text) <= BlankLineDefects(File.ReadAllText(plain)), $"{Path.GetFileName(file)} has more blank-line defects than {Path.GetFileName(plain)}");
        }
    }

    [Fact]
    public async Task The_delete_snippets_add_no_blank_line_defect_that_the_plain_output_does_not_have()
    {
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required", "--delete"));
        Assert.Equal(0, await RunAsync("entity", "add", "Supplier", "--module", "Billing", "--field", "name:string:required"));
        foreach (var file in Directory.GetFiles(Path.Combine(_root, "src", "Acme.Billing"), "Customer*.cs", SearchOption.AllDirectories).Concat(Directory.GetFiles(Path.Combine(_root, "tests"), "Customer*.cs", SearchOption.AllDirectories)))
        {
            var text = File.ReadAllText(file);
            Assert.DoesNotContain("@Delete", text, StringComparison.Ordinal);
            var plain = file.Replace("Customer", "Supplier", StringComparison.Ordinal);
            Assert.True(File.Exists(plain), plain);
            Assert.True(BlankLineDefects(text) <= BlankLineDefects(File.ReadAllText(plain)), $"{Path.GetFileName(file)} has more blank-line defects than {Path.GetFileName(plain)}");
        }
    }

    // A snippet that leaves a stray blank line shows as two blank lines in a row, or a blank line right after an opening brace or before a closing one.
    private static int BlankLineDefects(string text)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Select(static l => l.Trim()).ToArray();
        var defects = 0;
        for (var i = 1; i < lines.Length - 1; i++)
        {
            if (lines[i].Length == 0 && (lines[i - 1].Length == 0 || lines[i - 1].EndsWith('{')))
            {
                defects++;
            }
            else if (lines[i] == "}" && lines[i - 1].Length == 0)
            {
                defects++;
            }
        }

        return defects;
    }

    [Fact]
    public async Task An_entity_gets_its_files_its_registration_its_mapping_and_its_manifest_entries()
    {
        var code = await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required", "--field", "limit:decimal:precision=18,2", "--field", "active:bool");
        Assert.Equal(0, code);
        var module = Path.Combine(_root, "src", "Acme.Billing");
        foreach (var file in new[] { "Acme.Billing.Domain/Customer.cs", "Acme.Billing.Application/CustomerRules.cs", "Acme.Billing.Application/CustomerStore.cs", "Acme.Billing.Application/CustomerService.cs", "Acme.Billing.Contracts/CustomerLookup.cs", "Acme.Billing.Infrastructure/CustomerStore.cs", "Acme.Billing.Api/CustomerEndpoints.cs" })
        {
            Assert.True(File.Exists(Path.Combine(module, file)), file);
        }

        Assert.Contains("public decimal? Limit { get; set; }", File.ReadAllText(Path.Combine(module, "Acme.Billing.Domain", "Customer.cs")), StringComparison.Ordinal);
        Assert.Contains("HasPrecision(18, 2)", File.ReadAllText(Path.Combine(module, "Acme.Billing.Infrastructure", "CustomerStore.cs")), StringComparison.Ordinal);
        var rules = File.ReadAllText(Path.Combine(module, "Acme.Billing.Application", "CustomerRules.cs"));
        // Create and update both refuse more decimals than the column keeps, which would otherwise be rounded without a word.
        Assert.Equal(2, Regex.Count(rules, @"decimal\.Round\(v\.Value, 2\) == v\.Value"));
        Assert.Contains("RequirePermission(\"Billing.Customers.Create\")", File.ReadAllText(Path.Combine(module, "Acme.Billing.Api", "CustomerEndpoints.cs")), StringComparison.Ordinal);
        Assert.Contains("IModuleModel, CustomerModel>", File.ReadAllText(Api("BillingModule.cs")), StringComparison.Ordinal);
        Assert.Contains("endpoints.MapCustomerOperations();", File.ReadAllText(Api("BillingEndpoints.cs")), StringComparison.Ordinal);
        var manifest = JsonElement.Parse(File.ReadAllText(Api("module.json")));
        Assert.Contains(manifest.GetProperty("permissions").EnumerateArray(), static p => p.GetProperty("name").GetString() == "Billing.Customers.Update");
        Assert.Contains(manifest.GetProperty("entities").EnumerateArray(), static e => e.GetProperty("name").GetString() == "Customer");
        Assert.Contains("Next: eolent migrations add AddCustomer", _output.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(3, 3, "0.5m", "0.4m")]
    [InlineData(10, 0, "1m", "2m")]
    [InlineData(1, 0, "1m", "2m")]
    [InlineData(3, 2, "1.5m", "2.5m")]
    [InlineData(2, 1, "1.5m", "2.5m")]
    [InlineData(18, 4, "1.5m", "2.5m")]
    public void The_generated_tests_send_a_decimal_that_fits_the_precision_and_scale(int precision, int scale, string sample, string other)
    {
        var field = new EntityField("Rate", FieldType.Decimal, true, 100, precision, scale);
        Assert.Equal(sample, field.Sample);
        Assert.Equal(other, field.OtherSample);
        foreach (var literal in new[] { field.Sample, field.OtherSample })
        {
            var value = decimal.Parse(literal.TrimEnd('m'), CultureInfo.InvariantCulture);
            Assert.True(Math.Abs(value) < (decimal)Math.Pow(10, precision - scale), literal);
            Assert.Equal(value, Math.Round(value, scale));
        }
    }

    [Theory]
    [InlineData("title:string:required", false)]
    [InlineData("title:string:required,qty:int,done:bool", false)]
    [InlineData("title:string:required,price:decimal:precision=18,2", true)]
    [InlineData("title:string:required,ticketId:guid:required", true)]
    [InlineData("title:string:required,due:date", true)]
    [InlineData("title:string:required,at:datetime", true)]
    public async Task The_rules_file_imports_System_only_when_a_field_needs_it(string fields, bool needsSystem)
    {
        // The analyzers refuse an unused directive (IDE0005), so a text-only entity must not carry it.
        var arguments = new List<string> { "entity", "add", "Ticket", "--module", "Billing" };
        foreach (var field in SplitFields(fields))
        {
            arguments.Add("--field");
            arguments.Add(field);
        }

        Assert.Equal(0, await RunAsync([.. arguments]));
        var rules = File.ReadAllText(Path.Combine(_root, "src", "Acme.Billing", "Acme.Billing.Application", "TicketRules.cs"));
        Assert.Equal(needsSystem, rules.Contains("using System;", StringComparison.Ordinal));
        Assert.StartsWith(needsSystem ? "using System;\nusing FluentValidation;" : "using FluentValidation;", rules, StringComparison.Ordinal);
    }

    // "a,b:decimal:precision=18,2" has a comma inside a field: split on a comma that is followed by a name and a colon.
    private static string[] SplitFields(string fields) => System.Text.RegularExpressions.Regex.Split(fields, ",(?=[a-zA-Z]+:)");

    [Fact]
    public async Task Running_it_again_changes_nothing_and_reports_every_step_as_skipped()
    {
        await RunAsync("entity", "add", "Customer", "--module", "Billing");
        var before = Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).ToDictionary(static f => f, File.ReadAllText);
        _output.GetStringBuilder().Clear();
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--json"));
        var report = JsonElement.Parse(_output.ToString());
        Assert.True(report.GetProperty("ok").GetBoolean());
        Assert.All(report.GetProperty("steps").EnumerateArray(), static s => Assert.Equal("skipped", s.GetProperty("status").GetString()));
        Assert.Equal(before, Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).ToDictionary(static f => f, File.ReadAllText));
    }

    [Fact]
    public async Task A_dry_run_writes_nothing_and_lists_the_steps()
    {
        var before = Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Count();
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--dry-run", "--json"));
        Assert.Equal(before, Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Count());
        var report = JsonElement.Parse(_output.ToString());
        Assert.True(report.GetProperty("dryRun").GetBoolean());
        Assert.Contains(report.GetProperty("steps").EnumerateArray(), static s => s.GetProperty("status").GetString() == "planned");
        Assert.Empty(_runner.Commands);
    }

    [Fact]
    public async Task A_half_done_run_is_completed_and_a_file_with_another_text_is_refused_before_anything_is_written()
    {
        await RunAsync("entity", "add", "Customer", "--module", "Billing");
        var module = Path.Combine(_root, "src", "Acme.Billing");
        File.Delete(Path.Combine(module, "Acme.Billing.Api", "CustomerEndpoints.cs"));
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing"));
        Assert.True(File.Exists(Path.Combine(module, "Acme.Billing.Api", "CustomerEndpoints.cs")));

        File.AppendAllText(Path.Combine(module, "Acme.Billing.Domain", "Customer.cs"), "// changed by hand\n");
        File.Delete(Path.Combine(module, "Acme.Billing.Api", "CustomerEndpoints.cs"));
        _output.GetStringBuilder().Clear();
        Assert.Equal(1, await RunAsync("entity", "add", "Customer", "--module", "Billing"));
        Assert.Contains("another definition", _output.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(module, "Acme.Billing.Api", "CustomerEndpoints.cs")));
    }

    [Theory]
    [InlineData("name")]
    [InlineData("name:blob")]
    [InlineData("id:string")]
    [InlineData("count:int:200")]
    [InlineData("a:string:required:required")]
    [InlineData("amount:decimal:precision=40,2")]
    [InlineData("name:string:0")]
    public async Task A_field_that_is_wrong_is_a_command_line_error(string field)
    {
        Assert.Equal(2, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", field));
        Assert.Empty(_runner.Commands);
    }

    [Fact]
    public async Task Duplicate_fields_an_entity_no_client_writes_and_an_unknown_module_are_command_line_errors()
    {
        Assert.Equal(2, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "a:string", "--field", "A:int"));
        Assert.Equal(2, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "count:int:server"));
        Assert.Equal(2, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "customer:string"));
        Assert.Equal(2, await RunAsync("entity", "add", "Customer", "--module", "Nope"));
        Assert.Equal(2, await RunAsync("entity", "add", "customer", "--module", "Billing"));
        Assert.Equal(2, await RunAsync("entity", "add", "Customer"));
    }

    [Fact]
    public async Task The_manifest_is_rewritten_by_the_tests_then_built_and_checked_and_the_expected_failure_of_the_first_run_is_not_an_error()
    {
        var tests = Path.Combine(_root, "tests", "Acme.Billing.Tests");
        Directory.CreateDirectory(tests);
        File.WriteAllText(Path.Combine(tests, "Acme.Billing.Tests.csproj"), "<Project />");
        _runner.Results.Enqueue((1, "Assert.Fail: module.json was rewritten from the code. Build and run the tests again to check it."));
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing"));
        Assert.Equal(3, _runner.Commands.Count);
        Assert.StartsWith("EOLENT_UPDATE_MANIFESTS=1 dotnet test ", _runner.Commands[0], StringComparison.Ordinal);
        Assert.StartsWith("dotnet build ", _runner.Commands[1], StringComparison.Ordinal);
        Assert.EndsWith("--no-build", _runner.Commands[2], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failure_of_the_first_run_that_is_not_the_rewrite_and_a_failure_of_the_last_run_fail_the_command()
    {
        var tests = Path.Combine(_root, "tests", "Acme.Billing.Tests");
        Directory.CreateDirectory(tests);
        File.WriteAllText(Path.Combine(tests, "Acme.Billing.Tests.csproj"), "<Project />");
        _runner.Results.Enqueue((1, "error CS1002: ; expected"));
        Assert.Equal(1, await RunAsync("entity", "add", "Customer", "--module", "Billing"));
        Assert.Single(_runner.Commands);

        _runner.Commands.Clear();
        _runner.Results.Enqueue((0, string.Empty));
        _runner.Results.Enqueue((0, string.Empty));
        _runner.Results.Enqueue((1, "Failed: 1 test"));
        _output.GetStringBuilder().Clear();
        Assert.Equal(1, await RunAsync("entity", "add", "Customer", "--module", "Billing"));
        Assert.Equal(3, _runner.Commands.Count);
        Assert.DoesNotContain("Next:", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_manifest_edit_keeps_the_text_and_adds_nothing_the_second_time()
    {
        var once = ModuleWiring.AddToManifest(Template("module.json"), "Billing", "Customer", "Customers");
        Assert.Equal(once, ModuleWiring.AddToManifest(once, "Billing", "Customer", "Customers"));
        Assert.EndsWith("\n", once, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => ModuleWiring.AddToManifest("[]", "Billing", "Customer", "Customers"));
    }

    [Fact]
    public void A_first_entity_without_create_and_update_loses_their_permissions_operations_and_pins()
    {
        var manifest = Template("module.json");
        var both = ModuleWiring.RemoveNativeOperations(manifest, "Billing", "Invoices", create: false, update: false);
        Assert.DoesNotContain("Billing.Invoices.Create", both, StringComparison.Ordinal);
        Assert.DoesNotContain("Billing.Invoices.Update", both, StringComparison.Ordinal);
        Assert.Contains("Billing.Invoices.Read", both, StringComparison.Ordinal);
        Assert.Contains("Billing.Invoices.Update", ModuleWiring.RemoveNativeOperations(manifest, "Billing", "Invoices", create: false, update: true), StringComparison.Ordinal);

        const string Pins = "var pinned = new[] { \"mirrorItemsCreate\", \"mirrorItemsGet\", \"mirrorItemsList\", \"mirrorItemsUpdate\" };";
        Assert.Equal("var pinned = new[] { \"mirrorItemsGet\", \"mirrorItemsList\" };", ModuleWiring.UnpinNativeOperations(Pins, "Mirror", "Items", create: false, update: false));
        Assert.Equal(Pins, ModuleWiring.UnpinNativeOperations(Pins, "Mirror", "Items", create: true, update: true));
    }

    [Fact]
    public void A_module_class_or_endpoints_file_that_is_not_the_templates_is_refused_with_what_to_add_by_hand()
    {
        Assert.Throws<InvalidOperationException>(() => ModuleWiring.AddRegistration("class X { }", "Customer"));
        Assert.Throws<InvalidOperationException>(() => ModuleWiring.AddEndpointMapping("class X { }", "Customer", "Billing"));
    }

    [Fact]
    public async Task An_entity_whose_path_another_module_serves_is_refused_and_nothing_is_written()
    {
        var other = Path.Combine(_root, "src", "Acme.Stock", "Acme.Stock.Api");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "module.json"), "{\"name\":\"stock\",\"operations\":[{\"path\":\"/api/v1/units\"}]}");

        Assert.Equal(2, await RunAsync("entity", "add", "Unit", "--module", "Billing", "--field", "name:string:required"));
        Assert.Contains("/api/v1/units is already served by the module stock", _output.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(Api("UnitEndpoints.cs")));
        Assert.False(File.Exists(Path.Combine(_root, "src", "Acme.Billing", "Acme.Billing.Domain", "Unit.cs")));
        Assert.Equal(2, await RunAsync("module", "add", "Warehouse", "--entity", "Unit"));
        Assert.False(Directory.Exists(Path.Combine(_root, "src", "Acme.Warehouse")));

        Assert.Equal(0, await RunAsync("entity", "add", "Unit", "--plural", "BillingUnits", "--module", "Billing", "--field", "name:string:required"));
    }

    [Fact]
    public async Task An_entity_with_the_plural_of_another_entity_of_the_same_module_is_refused()
    {
        Assert.Equal(0, await RunAsync("entity", "add", "Unit", "--module", "Billing", "--field", "name:string:required"));
        Assert.Equal(2, await RunAsync("entity", "add", "Gadget", "--plural", "Units", "--module", "Billing", "--field", "name:string:required"));
        Assert.Contains("/api/v1/units is already served by this module (UnitEndpoints.cs)", _output.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(Api("GadgetEndpoints.cs")));
        // The entity itself is run again as before.
        Assert.Equal(0, await RunAsync("entity", "add", "Unit", "--module", "Billing", "--field", "name:string:required"));
    }

    [Fact]
    public async Task A_dry_run_on_a_host_never_restored_runs_nothing_and_says_that_packages_were_not_checked()
    {
        var host = Path.Combine(_root, "src", "Acme.Host");
        Directory.CreateDirectory(host);
        File.WriteAllText(Path.Combine(host, "Acme.Host.csproj"), "<Project><ItemGroup><PackageReference Include=\"Eolent.Kernel\" /></ItemGroup></Project>");

        Assert.Equal(0, await RunAsync("entity", "add", "Unit", "--module", "Billing", "--field", "name:string:required", "--dry-run"));

        Assert.Contains("a dry run restores nothing", _output.ToString(), StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(host, "obj")));
    }

    private sealed class Recorder : IProcessRunner
    {
        public List<string> Commands { get; } = [];

        public Queue<(int, string)> Results { get; } = new();

        private (int, string) Next() => Results.Count > 0 ? Results.Dequeue() : (0, string.Empty);

        public Task<(int ExitCode, string Output)> RunAsync(string file, IReadOnlyList<string> arguments, string workingDirectory)
        {
            Commands.Add(file + " " + string.Join(' ', arguments));
            return Task.FromResult(Next());
        }

        public Task<(int ExitCode, string Output)> RunAsync(string file, IReadOnlyList<string> arguments, string workingDirectory, IReadOnlyDictionary<string, string> environment)
        {
            Commands.Add(string.Join(' ', environment.Select(static e => e.Key + "=" + e.Value)) + " " + file + " " + string.Join(' ', arguments));
            return Task.FromResult(Next());
        }
    }
}
