using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Files.Application;
using Microsoft.Extensions.Hosting;

namespace Eolent.Files.Infrastructure;

/// <summary>
/// Content in a folder: <c>tenant/first two characters/name</c>, all from the key, which the module makes itself. Content is written straight to its place: until the row of the file is committed nobody
/// knows the key, so a half-written one is only something for the cleanup. The backup scripts of the application template (deploy/lib.sh) know this layout and the columns Checksum and StorageKey.
/// </summary>
public sealed class FolderFileStore(FilesOptions options, IHostEnvironment environment) : IFileStore
{
    private const int BufferSize = 81920;

    /// <summary>The folder, or null when none is configured and the environment needs one.</summary>
    public string? Root { get; } = RootOf(options, environment);

    // In Development a folder of the user's own application data, outside the source tree; temporary folders are emptied by the system, and the rows would stay.
    private static string? RootOf(FilesOptions options, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(environment);
        if (!string.IsNullOrWhiteSpace(options.Folder))
        {
            return Path.GetFullPath(options.Folder, environment.ContentRootPath);
        }

        if (!environment.IsDevelopment())
        {
            return null;
        }

        var data = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(data.Length > 0 ? data : Path.GetTempPath(), "eolent", environment.ApplicationName, "files");
    }

    private string Folder => Root ?? throw new InvalidOperationException(
        "This application stores files, so it must be told where: set Eolent:Files:Folder to a folder on a volume that is backed up with the database. Without it the files would be inside the container and gone with the next one.");

    /// <inheritdoc />
    public async Task CheckAsync(CancellationToken cancellationToken)
    {
        var folder = Folder;
        try
        {
            Directory.CreateDirectory(folder);
            var probe = Path.Combine(folder, ".probe-" + Guid.NewGuid().ToString("N"));
            await File.WriteAllBytesAsync(probe, [1], cancellationToken).ConfigureAwait(false);
            File.Delete(probe);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"The folder of the files \"{folder}\" (Eolent:Files:Folder) cannot be written: {exception.Message}", exception);
        }
    }

    /// <inheritdoc />
    public async Task WriteAsync(string key, Stream content, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        var path = PathOf(key);
        var file = Guarded("stored", () =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            return new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous);
        });
        await using (file.ConfigureAwait(false))
        {
            var buffer = new byte[BufferSize];
            int read;

            // The read is outside the guard: a client that goes away is not a failure of the store.
            while ((read = await content.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                try
                {
                    await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    throw Failed("stored", exception);
                }
            }

            // On the disk before the row that names it is committed.
            Guarded("stored", () =>
            {
                file.Flush(flushToDisk: true);
                return true;
            });
        }
    }

    /// <inheritdoc />
    public Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken)
    {
        var path = PathOf(key);
        return Task.FromResult(Guarded<Stream?>("opened", () =>
        {
            try
            {
                return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                return null;
            }
        }));
    }

    /// <inheritdoc />
    public Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        var path = PathOf(key);
        Guarded("removed", () =>
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }

            return true;
        });
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<StoredContent> ListAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        var folder = Folder;
        if (!Directory.Exists(folder))
        {
            yield break;
        }

        foreach (var path in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var parts = Path.GetRelativePath(folder, path).Split(Path.DirectorySeparatorChar);

            // Only what this class wrote: anything else in the folder is somebody else's and is never listed, so never cleaned up.
            if (parts.Length == 3 && StorageKeys.Of(parts[0], parts[2]) is { } key && parts[1] == parts[2][..2])
            {
                yield return new StoredContent(key, File.GetLastWriteTimeUtc(path));
            }
        }
    }

    private string PathOf(string key)
    {
        var (tenant, name) = StorageKeys.Split(key);
        return Path.Combine(Folder, tenant, name[..2], name);
    }

    private static T Guarded<T>(string what, Func<T> work)
    {
        try
        {
            return work();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw Failed(what, exception);
        }
    }

    private static FileStoreException Failed(string what, Exception exception) => new($"Content could not be {what} in the folder of the files.", exception);
}

/// <summary>The keys of content: the tenant and a random id, both 32 hexadecimal characters, with a slash between (ADR 0006). The random part is not the id of the file, so a key says nothing about one.</summary>
internal static class StorageKeys
{
    public const int Length = 65;

    public static string New(Guid tenantId) => tenantId.ToString("N") + "/" + Guid.NewGuid().ToString("N");

    public static string? Of(string tenant, string name) => IsPart(tenant) && IsPart(name) ? tenant + "/" + name : null;

    // A key that is not of our making never becomes a path.
    public static (string Tenant, string Name) Split(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var parts = key.Split('/');
        return parts.Length == 2 && IsPart(parts[0]) && IsPart(parts[1]) ? (parts[0], parts[1]) : throw new ArgumentException("Not a storage key.", nameof(key));
    }

    private static bool IsPart(string part) => part.Length == 32 && part.All(static c => char.IsAsciiHexDigitLower(c) || char.IsAsciiDigit(c));
}
