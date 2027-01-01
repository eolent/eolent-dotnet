using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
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

    /// <summary>
    /// A host name of its own for public pictures (<c>Eolent:Files:Public:BaseUrl</c>, an <c>https</c> address without a path); on that name the application answers public pictures and nothing else.
    /// Null: the addresses are paths on the application's own host.
    /// </summary>
    public Uri? PublicBaseUrl { get; set; }

    /// <summary>How many public pictures one client address may ask for in a minute (<c>Eolent:Files:Public:RequestsPerMinute</c>).</summary>
    public int PublicRequestsPerMinute { get; set; } = 600;

    /// <summary>The options of <paramref name="configuration"/> (<c>Eolent:Files:Folder</c>).</summary>
    public static FilesOptions From(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var bucket = configuration["Eolent:Files:S3:Bucket"];
        var baseUrl = configuration["Eolent:Files:Public:BaseUrl"];
        return new FilesOptions
        {
            PublicBaseUrl = string.IsNullOrWhiteSpace(baseUrl) ? null
                : Uri.TryCreate(baseUrl, UriKind.Absolute, out var parsed) ? parsed
                : throw new InvalidOperationException("Eolent:Files:Public:BaseUrl must be an https address without a path, such as https://images.example.com."),
            PublicRequestsPerMinute = int.TryParse(configuration["Eolent:Files:Public:RequestsPerMinute"], out var perMinute) ? perMinute : 600,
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

        if (PublicBaseUrl is { } url && (url.Scheme != Uri.UriSchemeHttps || url.AbsolutePath != "/" || url.Query.Length > 0 || url.Fragment.Length > 0 || url.UserInfo.Length > 0))
        {
            throw new InvalidOperationException("Eolent:Files:Public:BaseUrl must be an https address without a path, such as https://images.example.com.");
        }

        if (PublicRequestsPerMinute < 1)
        {
            throw new InvalidOperationException("Eolent:Files:Public:RequestsPerMinute must be at least 1.");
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

/// <summary>An entity whose records have files; a module registers it with <c>services.AddRecordFiles&lt;TEntity&gt;(...)</c>.</summary>
/// <param name="EntityType">The class of the entity.</param>
/// <param name="OwnerType">Its audit resource type (<c>Contracts.Contract</c>).</param>
/// <param name="IdOf">The id of a record.</param>
public sealed record RecordWithFiles(Type EntityType, string OwnerType, Func<object, Guid> IdOf);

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
