using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Audit.Api;
using Eolent.Files.Api;
using Eolent.Files.Application;
using Eolent.Files.Domain;
using Eolent.Files.Infrastructure;
using Eolent.Kernel.Data;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Modules;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eolent.Files.Tests;

public sealed class FileRulesTests
{
    private sealed class Host(string environment) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environment;

        public string ApplicationName { get; set; } = "files-tests";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class Folder : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "eolent-files-" + Guid.NewGuid().ToString("N"));

        public FolderFileStore Store() => new(new FilesOptions { Folder = Path }, new Host("Production"));

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }

    private static string Key() => Guid.NewGuid().ToString("N") + "/" + Guid.NewGuid().ToString("N");

    private static async Task<List<StoredContent>> ListAsync(FolderFileStore store)
    {
        var all = new List<StoredContent>();
        await foreach (var content in store.ListAsync(CancellationToken.None))
        {
            all.Add(content);
        }

        return all;
    }

    [Theory]
    [InlineData("contract.pdf", "contract.pdf")]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData("C:\\Users\\Jana\\offer.docx", "offer.docx")]
    [InlineData("a/b\\c.pdf", "c.pdf")]
    [InlineData("in\r\nvoice\0.pdf", "invoice.pdf")]
    [InlineData("in\u202Efdp.exe", "infdp.exe")]
    [InlineData("  Nabídka č. 5.pdf  ", "Nabídka č. 5.pdf")]
    [InlineData("folder/", "")]
    [InlineData("\u0001\u0002", "")]
    [InlineData(null, "")]
    public void A_name_is_its_last_segment_without_control_characters(string? given, string expected) => Assert.Equal(expected, FileNames.Clean(given));

    [Fact]
    public void Half_a_surrogate_pair_is_replaced() => Assert.Equal("a\uFFFD.pdf", FileNames.Clean("a\uD83D.pdf"));

    [Theory]
    [InlineData("a.PDF", "pdf")]
    [InlineData("a.tar.gz", "gz")]
    [InlineData("a", "")]
    [InlineData("a.", "")]
    public void The_extension_is_what_follows_the_last_dot(string name, string expected) => Assert.Equal(expected, FileNames.Extension(name));

    [Fact]
    public void Allowed_types_are_read_without_case_dots_and_spaces() => Assert.Equal(["pdf", "png", "dwg"], FileTypes.Parse(" PDF, .png ,, dwg,pdf"));

    [Fact]
    public void A_type_this_list_does_not_know_is_served_as_bytes() => Assert.Equal("application/octet-stream", FileTypes.MediaType("dwg"));

    [Theory]
    [InlineData("pdf", "%PDF-1.7 ", true)]
    [InlineData("pdf", "<html>", false)]
    [InlineData("pdf", "%PD", false)]
    [InlineData("gif", "GIF89a......", true)]
    [InlineData("webp", "RIFF1234WEBP", true)]
    [InlineData("webp", "RIFF1234WAVE", false)]
    [InlineData("png", "not a png", false)]
    [InlineData("jpeg", "not a jpeg", false)]
    [InlineData("txt", "anything", true)]
    public void The_first_bytes_fit_the_type(string extension, string header, bool expected) => Assert.Equal(expected, FileTypes.Matches(extension, Encoding.Latin1.GetBytes(header)));

    [Fact]
    public async Task An_upload_is_counted_hashed_and_stopped_at_the_limit()
    {
        var bytes = Encoding.UTF8.GetBytes("0123456789abcdefghij");
        await using var exact = await UploadStream.StartAsync(new MemoryStream(bytes), 20, 12, CancellationToken.None);
        using var copy = new MemoryStream();
        await exact.CopyToAsync(copy);
        Assert.Equal(bytes, copy.ToArray());
        Assert.Equal(20, exact.Count);
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)), exact.Checksum());

        await using var over = await UploadStream.StartAsync(new MemoryStream(bytes), 19, 12, CancellationToken.None);
        var refused = await Assert.ThrowsAsync<EolentException>(() => over.CopyToAsync(Stream.Null));
        Assert.Equal(("Eolent.PayloadTooLarge", 413), (refused.Code, refused.Status));
    }

    [Fact]
    public async Task Content_comes_back_and_can_be_removed_twice()
    {
        using var folder = new Folder();
        var store = folder.Store();
        await store.CheckAsync(CancellationToken.None);
        var key = Key();
        await store.WriteAsync(key, new MemoryStream([1, 2, 3]), CancellationToken.None);

        Assert.Equal(key, Assert.Single(await ListAsync(store)).Key);
        await using (var content = await store.OpenReadAsync(key, CancellationToken.None))
        {
            using var copy = new MemoryStream();
            await content!.CopyToAsync(copy);
            Assert.Equal([1, 2, 3], copy.ToArray());
        }

        await store.DeleteAsync(key, CancellationToken.None);
        await store.DeleteAsync(key, CancellationToken.None);
        Assert.Null(await store.OpenReadAsync(key, CancellationToken.None));
        Assert.Empty(await ListAsync(store));
    }

    [Fact]
    public async Task A_file_of_somebody_else_in_the_folder_is_never_listed()
    {
        using var folder = new Folder();
        Directory.CreateDirectory(Path.Combine(folder.Path, "notes", "ab"));
        await File.WriteAllTextAsync(Path.Combine(folder.Path, "readme.txt"), "x");
        await File.WriteAllTextAsync(Path.Combine(folder.Path, "notes", "ab", "abc"), "x");

        Assert.Empty(await ListAsync(folder.Store()));
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa/../../../../../../../../etc/pass")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public async Task A_key_that_the_module_did_not_make_never_becomes_a_path(string key)
    {
        using var folder = new Folder();
        await Assert.ThrowsAsync<ArgumentException>(() => folder.Store().OpenReadAsync(key, CancellationToken.None));
    }

    [Fact]
    public async Task Outside_development_a_folder_must_be_named()
    {
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => new FolderFileStore(new FilesOptions(), new Host("Production")).CheckAsync(CancellationToken.None));

        Assert.Contains("Eolent:Files:Folder", refused.Message, StringComparison.Ordinal);
        Assert.NotNull(new FolderFileStore(new FilesOptions(), new Host("Development")).Root);
    }

    [Fact]
    public async Task A_folder_that_cannot_be_written_stops_the_start()
    {
        using var folder = new Folder();
        Directory.CreateDirectory(folder.Path);
        var file = Path.Combine(folder.Path, "a-file");
        await File.WriteAllTextAsync(file, "x");

        await Assert.ThrowsAsync<InvalidOperationException>(() => new FolderFileStore(new FilesOptions { Folder = file }, new Host("Production")).CheckAsync(CancellationToken.None));
    }

    [Fact]
    public void Removed_content_is_kept_for_at_least_seven_days()
        => Assert.Throws<InvalidOperationException>(() => new FilesModule(new FilesOptions { Folder = "x", KeepRemoved = TimeSpan.FromDays(6) }));

    [Theory]
    [InlineData(true, true, null)]
    [InlineData(true, false, "Eolent:Files:Folder")]
    [InlineData(false, true, "AddEolentAudit")]
    public async Task A_host_that_cannot_keep_files_or_audit_their_openings_does_not_start(bool audit, bool named, string? problem)
    {
        using var folder = new Folder();
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<IHostEnvironment>(new Host("Production"));
        services.AddEolent(modules =>
        {
            modules.AddModule(new FilesModule(new FilesOptions { Folder = named ? folder.Path : null }));
            if (audit)
            {
                modules.AddModule(new AuditModule());
            }
        });
        if (audit)
        {
            services.AddEolentAudit();
        }

        await using var provider = services.BuildServiceProvider();
        var check = provider.GetServices<IHostedService>().Single(static s => s.GetType().Name == "FilesStartupCheck");
        if (problem is null)
        {
            await check.StartAsync(CancellationToken.None);
            return;
        }

        Assert.Contains(problem, (await Assert.ThrowsAsync<InvalidOperationException>(() => check.StartAsync(CancellationToken.None))).Message, StringComparison.Ordinal);
    }
}
