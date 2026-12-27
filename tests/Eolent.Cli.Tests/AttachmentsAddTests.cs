using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace Eolent.Cli.Tests;

/// <summary><c>eolent attachments add</c> and <c>entity add --attachments</c>: what they write, wire and refuse. That the result builds and its tests pass is checked by <c>build/check-generator-output.sh</c>.</summary>
public sealed class AttachmentsAddTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "eolent-attachments-" + Guid.NewGuid().ToString("N"));
    private readonly StringWriter _output = new();

    public AttachmentsAddTests()
    {
        Directory.CreateDirectory(_root);
        var app = Path.Combine(GeneratorOutputTests.Templates(), "eolent-app", "content");
        File.WriteAllText(Path.Combine(_root, "Octo.slnx"), "<Solution />");
        foreach (var (from, to) in new[]
        {
            ("Directory.Packages.props", "Directory.Packages.props"), ("THIRD-PARTY.md", "THIRD-PARTY.md"),
            ("src/AppPrefix.Host/AppPrefix.Host.csproj", "src/Octo.Host/Octo.Host.csproj"), ("src/AppPrefix.Host/Program.cs", "src/Octo.Host/Program.cs"), ("deploy/compose.yaml", "deploy/compose.yaml"),
        })
        {
            var target = Path.Combine(_root, to);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target, File.ReadAllText(Path.Combine(app, from)).Replace("AppPrefix", "Octo", StringComparison.Ordinal));
        }
    }

    public void Dispose() => Directory.Delete(_root, true);

    private async Task<int> RunAsync(params string[] words)
    {
        _output.GetStringBuilder().Clear();
        return await new CliApp(new GeneratorOutputTests.TemplateRunner(_root), _output).RunAsync(words, _root);
    }

    private string Text(string path) => File.ReadAllText(Path.Combine(_root, path));

    private const string Api = "src/Octo.Supply/Octo.Supply.Api/";
    private const string Tests = "tests/Octo.Supply.Tests/";

    private Task<int> ModuleAsync() => RunAsync("module", "add", "Supply", "--entity", "Supplier", "--plural", "Suppliers");

    [Fact]
    public async Task The_web_definition_of_the_entity_says_attachments_and_a_repeat_leaves_it_alone()
    {
        Assert.Equal(0, await RunAsync("module", "add", "Supply", "--entity", "Supplier", "--plural", "Suppliers", "--field", "name:string:required"));
        var definition = "src/Octo.Supply/entities/Supplier.json";
        Assert.False(File.Exists(Path.Combine(_root, definition)) && Text(definition).Contains("attachments", StringComparison.Ordinal));
        // The entity has no definition yet when it was made without --ui: write the one the tool writes with --ui, then add the files.
        Directory.CreateDirectory(Path.Combine(_root, "src/Octo.Supply/entities"));
        File.WriteAllText(Path.Combine(_root, definition), "{\n  \"definitionVersion\": 2,\n  \"module\": \"Supply\"\n}\n");

        Assert.Equal(0, await RunAsync("attachments", "add", "Supply", "Supplier"));

        using var document = JsonDocument.Parse(Text(definition));
        Assert.True(document.RootElement.GetProperty("attachments").GetBoolean());
        Assert.True(WebDefinition.HasAttachments(Path.Combine(_root, definition)));
        // A second run finds it and leaves the file alone.
        var before = Text(definition);
        Assert.Equal(0, await RunAsync("attachments", "add", "Supply", "Supplier"));
        Assert.Equal(before, Text(definition));
    }

    [Fact]
    public async Task A_definition_that_is_not_json_is_left_with_a_note_and_the_answer_still_names_the_migration()
    {
        Assert.Equal(0, await ModuleAsync());
        Directory.CreateDirectory(Path.Combine(_root, "src/Octo.Supply/entities"));
        var definition = "src/Octo.Supply/entities/Supplier.json";
        File.WriteAllText(Path.Combine(_root, definition), "{ half written");

        Assert.Equal(0, await RunAsync("attachments", "add", "Supply", "Supplier"));

        Assert.Equal("{ half written", Text(definition));
        Assert.Contains("not valid JSON", _output.ToString(), StringComparison.Ordinal);
        Assert.Contains("eolent migrations add AddFiles", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_definition_writer_says_attachments_only_when_asked_and_only_from_version_two()
    {
        var entity = new EntityDefinition("Supplier", "Suppliers", []);
        var targets = new System.Collections.Generic.Dictionary<string, ReferenceTarget>();

        Assert.DoesNotContain("attachments", WebDefinition.Text("Supply", entity, targets, 2), StringComparison.Ordinal);
        Assert.Contains("\"attachments\": true", WebDefinition.Text("Supply", entity, targets, 2, attachments: true), StringComparison.Ordinal);
        Assert.DoesNotContain("attachments", WebDefinition.Text("Supply", entity, targets, 1, attachments: true), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_definition_whose_version_is_not_a_number_is_left_as_it_is_with_a_note()
    {
        Assert.Equal(0, await ModuleAsync());
        Directory.CreateDirectory(Path.Combine(_root, "src/Octo.Supply/entities"));
        var definition = "src/Octo.Supply/entities/Supplier.json";
        File.WriteAllText(Path.Combine(_root, definition), "{ \"definitionVersion\": \"2\" }");

        Assert.Equal(0, await RunAsync("attachments", "add", "Supply", "Supplier"));

        Assert.DoesNotContain("attachments", Text(definition), StringComparison.Ordinal);
        Assert.Contains("eolent migrations add AddFiles", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_definition_of_version_one_is_left_as_it_is_with_a_note()
    {
        Assert.Equal(0, await ModuleAsync());
        Directory.CreateDirectory(Path.Combine(_root, "src/Octo.Supply/entities"));
        var definition = "src/Octo.Supply/entities/Supplier.json";
        File.WriteAllText(Path.Combine(_root, definition), "{\n  \"definitionVersion\": 1\n}\n");

        Assert.Equal(0, await RunAsync("attachments", "add", "Supply", "Supplier"));

        Assert.DoesNotContain("attachments", Text(definition), StringComparison.Ordinal);
        Assert.Contains("version 1", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_existing_entity_gets_the_operations_the_registration_the_dependency_and_the_tests()
    {
        Assert.Equal(0, await ModuleAsync());
        Assert.Equal(0, await RunAsync("attachments", "add", "Supply", "Supplier"));

        var endpoints = Text(Api + "SupplierFilesEndpoints.cs");
        Assert.Contains("RecordPath = \"/api/v1/suppliers/{supplierId}\"", endpoints, StringComparison.Ordinal);
        Assert.Contains("OperationPrefix = \"supplySupplierFiles\"", endpoints, StringComparison.Ordinal);
        Assert.Contains("ReadPermission = \"Supply.Suppliers.Read\"", endpoints, StringComparison.Ordinal);
        Assert.Contains("UpdatePermission = \"Supply.Suppliers.Update\"", endpoints, StringComparison.Ordinal);
        Assert.Contains("endpoints.MapSupplierFiles();", Text(Api + "SupplyEndpoints.cs"), StringComparison.Ordinal);
        Assert.Contains("services.AddRecordFiles<Supplier>(SupplyEndpoints.Module, static record => record.Id);", Text(Api + "SupplyModule.cs"), StringComparison.Ordinal);

        using var manifest = JsonDocument.Parse(Text(Api + "module.json"));
        Assert.Equal("files", Assert.Single(manifest.RootElement.GetProperty("dependencies").EnumerateArray()).GetProperty("name").GetString());
        var names = manifest.RootElement.EnumerateObject().Select(static p => p.Name).ToList();
        Assert.Equal(names.IndexOf("permissions") - 1, names.IndexOf("dependencies"));

        // The module's tests load the files module; an entity without a delete operation has no test of it.
        Assert.Contains("AddModule(new AuditModule()).AddModule(new FilesModule(new FilesOptions { Folder = _files })).AddModule(new SupplyModule())", Text(Tests + "SupplyApiHost.cs"), StringComparison.Ordinal);
        Assert.Contains("b.AddModule(new FilesModule(new FilesOptions())).AddModule(new SupplyModule())", Text(Tests + "ManifestOperationsTests.cs"), StringComparison.Ordinal);
        Assert.DoesNotContain("The_files_go_with_the", Text(Tests + "SupplierFilesTests.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_first_entity_with_files_wires_the_host_and_the_second_does_not()
    {
        Assert.Equal(0, await ModuleAsync());
        Assert.Equal(0, await RunAsync("attachments", "add", "Supply", "Supplier"));

        Assert.Contains("modules.AddModule(new FilesModule(builder.Configuration));", Text("src/Octo.Host/Program.cs"), StringComparison.Ordinal);
        Assert.Contains("using Eolent.Files.Api;", Text("src/Octo.Host/Program.cs"), StringComparison.Ordinal);
        Assert.Contains("<PackageReference Include=\"Eolent.Files\" />", Text("src/Octo.Host/Octo.Host.csproj"), StringComparison.Ordinal);
        Assert.Contains("<PackageVersion Include=\"Eolent.Files\" Version=\"$(EolentVersion)\" />", Text("Directory.Packages.props"), StringComparison.Ordinal);
        Assert.Contains("| Eolent.Files | Apache-2.0 |", Text("THIRD-PARTY.md"), StringComparison.Ordinal);
        Assert.Contains("eolent migrations add AddFiles", _output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("made before files existed", _output.ToString(), StringComparison.Ordinal);

        Assert.Equal(0, await RunAsync("entity", "add", "Contract", "--module", "Supply", "--delete", "--attachments"));
        Assert.DoesNotContain("AddFiles", _output.ToString(), StringComparison.Ordinal);
        Assert.Equal(2, Text("src/Octo.Host/Program.cs").Split("new FilesModule(").Length);
        // The delete keeps the row, so its files stay (hidden) until a purge.
        Assert.Contains("The_files_are_hidden_with_a_deleted_contract_come_back_with_a_restore_and_go_with_a_purge", Text(Tests + "ContractFilesTests.cs"), StringComparison.Ordinal);
        Assert.DoesNotContain("The_files_go_with_the_contract", Text(Tests + "ContractFilesTests.cs"), StringComparison.Ordinal);

        // With --hard-delete the files go with the row at once.
        Assert.Equal(0, await RunAsync("entity", "add", "Receipt", "--module", "Supply", "--delete", "--hard-delete", "--attachments"));
        Assert.Contains("The_files_go_with_the_receipt", Text(Tests + "ReceiptFilesTests.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_repeat_changes_nothing_and_keeps_what_the_author_wrote()
    {
        Assert.Equal(0, await ModuleAsync());
        Assert.Equal(0, await RunAsync("attachments", "add", "Supply", "Supplier"));
        var path = Path.Combine(_root, Api + "SupplierFilesEndpoints.cs");
        File.AppendAllText(path, "// mine\n");
        var before = Directory.GetFiles(_root, "*", SearchOption.AllDirectories).ToDictionary(static p => p, File.ReadAllText);

        Assert.Equal(0, await RunAsync("attachments", "add", "Supply", "Supplier"));

        Assert.Equal(before, Directory.GetFiles(_root, "*", SearchOption.AllDirectories).ToDictionary(static p => p, File.ReadAllText));
    }

    [Fact]
    public async Task A_failed_edit_after_the_host_was_wired_still_names_the_migration()
    {
        Assert.Equal(0, await ModuleAsync());
        File.WriteAllText(Path.Combine(_root, "THIRD-PARTY.md"), "no table here\n");

        Assert.Equal(1, await RunAsync("attachments", "add", "Supply", "Supplier"));

        Assert.Contains("new FilesModule(", Text("src/Octo.Host/Program.cs"), StringComparison.Ordinal);
        Assert.Contains("eolent migrations add AddFiles", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_dry_run_writes_nothing()
    {
        Assert.Equal(0, await ModuleAsync());
        var before = Directory.GetFiles(_root, "*", SearchOption.AllDirectories).ToDictionary(static p => p, File.ReadAllText);

        Assert.Equal(0, await RunAsync("attachments", "add", "Supply", "Supplier", "--dry-run"));
        Assert.Equal(0, await RunAsync("entity", "add", "Contract", "--module", "Supply", "--attachments", "--dry-run"));

        Assert.Equal(before, Directory.GetFiles(_root, "*", SearchOption.AllDirectories).ToDictionary(static p => p, File.ReadAllText));
    }

    [Fact]
    public async Task An_application_whose_deployment_has_no_place_for_files_is_told_what_to_take_over()
    {
        Assert.Equal(0, await ModuleAsync());
        var compose = Path.Combine(_root, "deploy", "compose.yaml");
        File.WriteAllText(compose, File.ReadAllText(compose).Replace("Eolent__Files__Folder", "Other", StringComparison.Ordinal));

        Assert.Equal(0, await RunAsync("attachments", "add", "Supply", "Supplier"));

        Assert.Contains("does not start in Production without a folder", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task What_cannot_work_is_refused_with_the_reason_and_writes_nothing()
    {
        Assert.Equal(0, await ModuleAsync());
        Assert.Equal(0, await RunAsync("entity", "add", "Note", "--module", "Supply", "--no-update"));

        Assert.Equal(2, await RunAsync("attachments", "add", "Supply", "Note"));
        Assert.Contains("files need the entity's update operation", _output.ToString(), StringComparison.Ordinal);
        Assert.Equal(2, await RunAsync("entity", "add", "Memo", "--module", "Supply", "--no-update", "--attachments"));
        Assert.Contains("files need the entity's update operation", _output.ToString(), StringComparison.Ordinal);
        Assert.Equal(2, await RunAsync("attachments", "add", "Supply", "Nobody"));
        Assert.Contains("has no entity Nobody", _output.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_root, Api + "NoteFilesEndpoints.cs")));
        Assert.False(File.Exists(Path.Combine(_root, Api + "MemoEndpoints.cs")));

        // A name that is taken by an entity called SupplierFiles.
        File.WriteAllText(Path.Combine(_root, Api + "SupplierFilesEndpoints.cs"), "// another entity\n");
        Assert.Equal(1, await RunAsync("attachments", "add", "Supply", "Supplier"));
        Assert.Contains("is something else", _output.ToString(), StringComparison.Ordinal);
    }
}
