using System.Linq;
using Eolent.Files.Api;
using Eolent.Files.PublicImages;
using Eolent.Kernel.Manifests;
using Microsoft.Extensions.Configuration;

namespace Eolent.Files.Tests;

public sealed class PublicImagesModuleTests
{
    private static string Declared(FilesModule module)
    {
        var manifest = module.LoadManifest(new ManifestOptions());
        return string.Join(' ', manifest.Settings.Select(static s => s.Name)
            .Concat(manifest.Events.Select(static e => e.Name))
            .Concat(manifest.Errors.Select(static e => e.Code))
            .Concat(manifest.Operations.Select(static o => o.OperationId)));
    }

    [Fact]
    public void Without_an_encoder_the_module_declares_nothing_about_public_pictures()
    {
        var configuration = new ConfigurationBuilder().Build();
        using var encoder = new SkiaPublicImageEncoder();
        var without = Declared(new FilesModule(configuration));
        var with = Declared(new FilesModule(configuration) { PublicImageEncoder = encoder });

        Assert.DoesNotContain("Public", without, System.StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("files.image.", without, System.StringComparison.Ordinal);
        foreach (var name in new[] { "Files.Public.MaxSide", "Files.Public.CacheSeconds", "files.image.published", "files.image.unpublished", "Files.Public.NotAnImage", "Files.Public.ImageTooLarge", "filesPublicImageGet" })
        {
            Assert.Contains(name, with, System.StringComparison.Ordinal);
        }
    }
}
