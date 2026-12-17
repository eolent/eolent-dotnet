using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Files.Domain;
using Microsoft.Extensions.Configuration;

namespace Eolent.Files.Application;

/// <summary>The names of the module's settings.</summary>
public static class FileSettings
{
    /// <summary>The largest file, in bytes.</summary>
    public const string MaxBytes = "Files.Upload.MaxBytes";

    /// <summary>The allowed extensions, comma-separated.</summary>
    public const string AllowedTypes = "Files.Upload.AllowedTypes";
}

/// <summary>The configuration of the module: where the content is, which no tenant and no setting can change.</summary>
public sealed class FilesOptions
{
    /// <summary>The shortest <see cref="KeepRemoved"/> (spec/files.md section 4): a backup takes the database first and the content second, and is complete because removed content is still there.</summary>
    public static readonly TimeSpan ShortestKeepRemoved = TimeSpan.FromDays(7);

    /// <summary>The folder of the content (<c>Eolent:Files:Folder</c>), on a volume that is backed up with the database. Required outside Development.</summary>
    public string? Folder { get; set; }

    /// <summary>The S3-compatible store (<c>Eolent:Files:S3:*</c>), or null for the folder. Naming both a folder and a bucket stops the application.</summary>
    public S3Options? S3 { get; set; }

    /// <summary>How long content stays after its file was removed. Seven days, and never less.</summary>
    public TimeSpan KeepRemoved { get; set; } = ShortestKeepRemoved;

    /// <summary>How often the cleanup runs; it also runs at start.</summary>
    public TimeSpan CleanupInterval { get; set; } = TimeSpan.FromDays(1);

    /// <summary>The options of <paramref name="configuration"/> (<c>Eolent:Files:Folder</c>).</summary>
    public static FilesOptions From(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var bucket = configuration["Eolent:Files:S3:Bucket"];
        return new FilesOptions
        {
            Folder = configuration["Eolent:Files:Folder"],
            S3 = string.IsNullOrWhiteSpace(bucket)
                ? null
                : new S3Options
                {
                    Bucket = bucket,
                    Endpoint = configuration["Eolent:Files:S3:Endpoint"],
                    Region = configuration["Eolent:Files:S3:Region"],
                    Prefix = configuration["Eolent:Files:S3:Prefix"],
                    PathStyle = bool.TryParse(configuration["Eolent:Files:S3:PathStyle"], out var pathStyle) && pathStyle,
                    AccessKey = configuration["Eolent:Files:S3:AccessKey"],
                    SecretKey = configuration["Eolent:Files:S3:SecretKey"],
                },
        };
    }

    /// <summary>Throws when a value is not usable.</summary>
    public void Validate()
    {
        if (S3 is not null && !string.IsNullOrWhiteSpace(Folder))
        {
            throw new InvalidOperationException("The files are in a folder (Eolent:Files:Folder) and in a bucket (Eolent:Files:S3:Bucket) at once: name one place only.");
        }

        if (S3 is not null && (string.IsNullOrWhiteSpace(S3.Bucket) || string.IsNullOrWhiteSpace(S3.AccessKey) != string.IsNullOrWhiteSpace(S3.SecretKey)))
        {
            throw new InvalidOperationException("Eolent:Files:S3 needs a Bucket, and AccessKey and SecretKey together (or neither, to use the credentials of the machine).");
        }

        if (KeepRemoved < ShortestKeepRemoved)
        {
            throw new InvalidOperationException("FilesOptions.KeepRemoved must be at least 7 days: a backup is complete only because removed content is still in the store.");
        }

        if (CleanupInterval <= TimeSpan.Zero)
        {
            throw new InvalidOperationException("FilesOptions.CleanupInterval must be more than zero.");
        }
    }
}

/// <summary>An S3-compatible store (spec/files.md section 4). The keys never come from settings or the database.</summary>
public sealed class S3Options
{
    /// <summary>The bucket; it must exist.</summary>
    public string Bucket { get; set; } = string.Empty;

    /// <summary>The address of a store that is not AWS; null for AWS.</summary>
    public string? Endpoint { get; set; }

    /// <summary>The region; for AWS the client finds it when it is null.</summary>
    public string? Region { get; set; }

    /// <summary>A prefix in front of every key, for a bucket that is shared.</summary>
    public string? Prefix { get; set; }

    /// <summary>Address the bucket in the path (many stores need it), not in the host name.</summary>
    public bool PathStyle { get; set; }

    /// <summary>The access key; with <see cref="SecretKey"/>. Both null: the credentials of the machine.</summary>
    public string? AccessKey { get; set; }

    /// <summary>The secret key.</summary>
    public string? SecretKey { get; set; }
}

/// <summary>The record a file belongs to.</summary>
public sealed record FileOwner
{
    /// <summary>Names the record.</summary>
    /// <param name="type">Its audit resource type: the module in PascalCase, a dot and the entity (<c>Contracts.Contract</c>).</param>
    /// <param name="id">Its id.</param>
    public FileOwner(string type, string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(type.Length, FileLimits.Owner, nameof(type));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(id.Length, FileLimits.Owner, nameof(id));
        Type = type;
        Id = id;
    }

    /// <summary>Names a record whose id is a UUID.</summary>
    public FileOwner(string type, Guid id)
        : this(type, id.ToString("D"))
    {
    }

    /// <summary>The audit resource type of the record.</summary>
    public string Type { get; }

    /// <summary>The id of the record.</summary>
    public string Id { get; }
}

/// <summary>An entity whose records have files; a module registers it with <c>services.AddRecordFiles&lt;TEntity&gt;(...)</c>.</summary>
/// <param name="EntityType">The class of the entity.</param>
/// <param name="OwnerType">Its audit resource type (<c>Contracts.Contract</c>).</param>
/// <param name="IdOf">The id of a record.</param>
public sealed record RecordWithFiles(Type EntityType, string OwnerType, Func<object, Guid> IdOf);

/// <summary>A file to add.</summary>
/// <param name="Name">The name the client gave; it is cleaned and checked.</param>
/// <param name="Content">The content, read once from where it stands, never further than the limit.</param>
/// <param name="AddedByName">The display name of the person who adds it, when there is one.</param>
public sealed record FileUpload(string? Name, Stream Content, string? AddedByName = null);

/// <summary>The order of a list of files.</summary>
public enum FileSort
{
    /// <summary>By the time they were added.</summary>
    CreatedAt,

    /// <summary>By name.</summary>
    Name,

    /// <summary>By size.</summary>
    Size,
}

/// <summary>A page of the files of a record.</summary>
/// <param name="Sort">The order; the id decides between equal values.</param>
/// <param name="Descending">Whether the order is reversed.</param>
/// <param name="Limit">The most files of the page.</param>
/// <param name="After">The last file of the page before, or null for the first page.</param>
public sealed record FilePage(FileSort Sort = FileSort.CreatedAt, bool Descending = true, int Limit = 50, FilePosition? After = null);

/// <summary>A place in an order of files.</summary>
/// <param name="Id">The file.</param>
/// <param name="CreatedAt">When it was added.</param>
/// <param name="Name">Its name.</param>
/// <param name="Size">Its size.</param>
public sealed record FilePosition(Guid Id, DateTimeOffset CreatedAt = default, string Name = "", long Size = 0);

/// <summary>An opened file. Dispose it: it holds the content open.</summary>
public sealed class OpenedFile(StoredFile file, Stream content) : IAsyncDisposable
{
    /// <summary>The file.</summary>
    public StoredFile File { get; } = file;

    /// <summary>Its content.</summary>
    public Stream Content { get; } = content;

    /// <inheritdoc />
    public ValueTask DisposeAsync() => Content.DisposeAsync();
}

/// <summary>
/// The files of records, in the current tenant (spec/files.md). It checks the tenant and that a file belongs to the record, and <b>not a permission</b>: code that acts for a signed-in person first reads
/// the record with that person's permissions. A file is never found by its id alone. Adding and removing join the caller's unit of work: nothing is there until the caller commits.
/// </summary>
public interface IRecordFiles
{
    /// <summary>A page of the files of <paramref name="owner"/>.</summary>
    Task<IReadOnlyList<StoredFile>> ListAsync(FileOwner owner, FilePage page, CancellationToken cancellationToken = default);

    /// <summary>How many files <paramref name="owner"/> has.</summary>
    Task<int> CountAsync(FileOwner owner, CancellationToken cancellationToken = default);

    /// <summary>The file <paramref name="fileId"/> of <paramref name="owner"/>, or null.</summary>
    Task<StoredFile?> FindAsync(FileOwner owner, Guid fileId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks and stores the content completely, then adds the file, its audit entry and <c>files.file.added</c> to the caller's unit of work. Content of a unit of work that never commits is cleaned up later.
    /// </summary>
    /// <exception cref="Kernel.Errors.EolentException">The name, the type, the size or the content is refused, or the store or the scanner cannot answer (503).</exception>
    Task<StoredFile> AddAsync(FileOwner owner, FileUpload upload, CancellationToken cancellationToken = default);

    /// <summary>Removes a file in the caller's unit of work; false when the record has no such file. The content stays for <see cref="FilesOptions.KeepRemoved"/>.</summary>
    Task<bool> RemoveAsync(FileOwner owner, Guid fileId, CancellationToken cancellationToken = default);

    /// <summary>Removes every file of a record in the caller's unit of work and returns how many. When the row of a record is deleted through the unit of work this happens by itself; call it where rows are deleted by a query (<c>ExecuteDelete</c>), and not for a soft delete.</summary>
    Task<int> RemoveAllAsync(FileOwner owner, CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens the content of a file, or returns null when the record has no such file. The opening is in the audit log, in a transaction of its own, before this returns; when it cannot be recorded nothing
    /// is opened (503).
    /// </summary>
    Task<OpenedFile?> OpenAsync(FileOwner owner, Guid fileId, CancellationToken cancellationToken = default);
}

/// <summary>Content in a store.</summary>
/// <param name="Key">Its key.</param>
/// <param name="StoredAt">When it was stored.</param>
public sealed record StoredContent(string Key, DateTimeOffset StoredAt);

/// <summary>Where content is. A failure of the store is <see cref="FileStoreException"/>; a failure to read the given content passes through.</summary>
public interface IFileStore
{
    /// <summary>Throws with a message for the operator when the store cannot be used. Called once at start.</summary>
    Task CheckAsync(CancellationToken cancellationToken);

    /// <summary>Stores <paramref name="content"/> under a new key, completely and durably before it returns.</summary>
    Task WriteAsync(string key, Stream content, CancellationToken cancellationToken);

    /// <summary>Opens the content of <paramref name="key"/>, or returns null when there is none.</summary>
    Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken);

    /// <summary>Removes the content of <paramref name="key"/>; nothing happens when there is none.</summary>
    Task DeleteAsync(string key, CancellationToken cancellationToken);

    /// <summary>All content of the store.</summary>
    IAsyncEnumerable<StoredContent> ListAsync(CancellationToken cancellationToken);
}

/// <summary>The store failed. The message is for the log and never for a client.</summary>
public sealed class FileStoreException : Exception
{
    /// <summary>Creates the exception.</summary>
    public FileStoreException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Creates the exception.</summary>
    public FileStoreException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception.</summary>
    public FileStoreException()
    {
    }
}

/// <summary>
/// A scanner of the deployment (an antivirus). Register one and every upload passes it after the content is stored and before the file exists; more than one may be registered, and each must accept.
/// </summary>
public interface IFileScanner
{
    /// <summary>Whether the content is acceptable. An exception means the scanner cannot answer: the upload then fails with 503 and is not added.</summary>
    Task<bool> AcceptsAsync(string name, Stream content, CancellationToken cancellationToken);
}
