using System;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;

namespace Eolent.Cli.Tests;

/// <summary>The paths that the other modules of an application serve, from their manifests in the sources and in the installed packages.</summary>
public sealed class ServedPathsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "eolent-paths-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static string ManifestOf(string module, params string[] paths)
        => "{\"name\":\"" + module + "\",\"operations\":[" + string.Join(',', Array.ConvertAll(paths, static p => "{\"path\":\"" + p + "\"}")) + "]}";

    private string Write(string relative, string text)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    [Theory]
    [InlineData("units", "/api/v1/units", true)]
    [InlineData("units", "/api/v1/units/{unitId}", true)]
    [InlineData("units", "/api/v1/units/{unitId}/deactivate", false)]
    [InlineData("units", "/api/v1/sellers/{sellerId}/units", false)]
    [InlineData("units", "/api/v1/unit-groups", false)]
    public void A_list_or_a_record_of_another_module_of_the_sources_takes_the_path(string segment, string path, bool taken)
    {
        Write("src/Acme.Stock/Acme.Stock.Api/module.json", ManifestOf("stock", path));
        var problem = ServedPaths.Problem(_root, null, Path.Combine(_root, "src", "Acme.Billing"), segment);
        Assert.Equal(taken, problem is not null);
        if (taken)
        {
            Assert.Contains("the module stock (src/Acme.Stock/Acme.Stock.Api/module.json)", problem, StringComparison.Ordinal);
            Assert.Contains("--plural MyUnits", problem, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void The_manifest_of_the_module_itself_does_not_count_but_its_endpoints_do()
    {
        Write("src/Acme.Billing/Acme.Billing.Api/module.json", ManifestOf("billing", "/api/v1/units"));
        var billing = Path.Combine(_root, "src", "Acme.Billing");
        Assert.Null(ServedPaths.Problem(_root, null, billing, "units"));

        Write("src/Acme.Billing/Acme.Billing.Api/UnitEndpoints.cs", "app.MapGet(\"/api/v1/units/{unitId}\", Get); app.MapPost(\"/api/v1/orders/{orderId}/lines\", Add);");
        Assert.Contains("already served by this module (UnitEndpoints.cs)", ServedPaths.Problem(_root, null, billing, "units"), StringComparison.Ordinal);
        Assert.Null(ServedPaths.Problem(_root, null, billing, "lines"));
        Assert.Null(ServedPaths.Problem(_root, null, billing, "orders"));
    }

    [Fact]
    public void An_installed_package_takes_the_paths_of_the_manifest_it_embeds()
    {
        var host = Write("src/Acme.Host/Acme.Host.csproj", "<Project />");
        var packages = Path.Combine(_root, "packages");
        var folder = Path.Combine(packages, "eolent.invoicing.api", "1.0.0", "lib", "net10.0");
        Directory.CreateDirectory(folder);
        WriteAssembly(Path.Combine(folder, "Eolent.Invoicing.Api.dll"), "Eolent.Invoicing.Api.module.json", ManifestOf("invoicing", "/api/v1/units", "/api/v1/products/{productId}"));
        Write("src/Acme.Host/obj/project.assets.json", $$"""
            {
              "targets": { "net10.0": { "Eolent.Invoicing.Api/1.0.0": { "type": "package", "runtime": { "lib/net10.0/Eolent.Invoicing.Api.dll": {} } } } },
              "libraries": { "Eolent.Invoicing.Api/1.0.0": { "type": "package", "path": "eolent.invoicing.api/1.0.0" } },
              "packageFolders": { "{{packages.Replace("\\", "\\\\", StringComparison.Ordinal)}}": {} }
            }
            """);
        var billing = Path.Combine(_root, "src", "Acme.Billing");

        Assert.Contains("/api/v1/units is already served by the module invoicing (package Eolent.Invoicing.Api)", ServedPaths.Problem(_root, host, billing, "units"), StringComparison.Ordinal);
        Assert.NotNull(ServedPaths.Problem(_root, host, billing, "products"));
        Assert.Null(ServedPaths.Problem(_root, host, billing, "payment-terms"));
    }

    [Theory]
    [InlineData("{ \"targets\": { \"net10.0\": { \"Eolent.Invoicing.Api/1.0.0\": ")]
    [InlineData("{ \"targets\": [], \"libraries\": {} }")]
    [InlineData("[]")]
    [InlineData("")]
    public void A_restore_output_that_cannot_be_read_is_a_problem_and_no_crash(string assets)
    {
        var host = Write("src/Acme.Host/Acme.Host.csproj", "<Project />");
        Write("src/Acme.Host/obj/project.assets.json", assets);

        var problem = ServedPaths.Problem(_root, host, Path.Combine(_root, "src", "Acme.Billing"), "units");

        Assert.Contains("delete the folder obj of the host Acme.Host.csproj", problem, StringComparison.Ordinal);
    }

    [Fact]
    public void A_manifest_that_cannot_be_opened_is_a_problem_and_no_crash()
    {
        var manifest = Write("src/Acme.Stock/Acme.Stock.Api/module.json", ManifestOf("stock", "/api/v1/units"));
        using var held = new FileStream(manifest, FileMode.Open, FileAccess.Read, FileShare.None);

        var problem = ServedPaths.Problem(_root, null, Path.Combine(_root, "src", "Acme.Billing"), "units");

        Assert.Contains("the manifests of the modules cannot be read", problem, StringComparison.Ordinal);
    }

    // An assembly that has nothing but one embedded resource.
    private static void WriteAssembly(string file, string resource, string content)
    {
        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString("m.dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
        metadata.AddAssembly(metadata.GetOrAddString("m"), new Version(1, 0), default, default, default, AssemblyHashAlgorithm.None);
        var bytes = Encoding.UTF8.GetBytes(content);
        var resources = new BlobBuilder();
        resources.WriteInt32(bytes.Length);
        resources.WriteBytes(bytes);
        metadata.AddManifestResource(ManifestResourceAttributes.Public, metadata.GetOrAddString(resource), default, 0);
        var portable = new ManagedPEBuilder(PEHeaderBuilder.CreateLibraryHeader(), new MetadataRootBuilder(metadata), new BlobBuilder(), managedResources: resources);
        var image = new BlobBuilder();
        portable.Serialize(image);
        File.WriteAllBytes(file, image.ToArray());
    }
}
