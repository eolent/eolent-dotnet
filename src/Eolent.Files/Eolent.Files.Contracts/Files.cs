using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Files.Contracts;

/// <summary>A file of a record, as another module sees it. The storage key and the checksum are never part of it.</summary>
/// <param name="Id">The file.</param>
/// <param name="OwnerType">The audit resource type of the record.</param>
/// <param name="OwnerId">The id of the record.</param>
/// <param name="Name">The cleaned name.</param>
/// <param name="ContentType">The media type the content is served with.</param>
/// <param name="Size">The size in bytes.</param>
/// <param name="CreatedAt">When it was added.</param>
/// <param name="CreatedBy">The person who added it, or null.</param>
/// <param name="CreatedByName">That person's display name when it was added.</param>
public sealed record RecordFile(Guid Id, string OwnerType, string OwnerId, string Name, string ContentType, long Size, DateTimeOffset CreatedAt, Guid? CreatedBy, string? CreatedByName);

/// <summary>The record a file belongs to.</summary>
public sealed record FileOwner
{
    /// <summary>The longest owner type and owner id.</summary>
    public const int MaxLength = 200;

    /// <summary>Names the record.</summary>
    /// <param name="type">Its audit resource type: the module in PascalCase, a dot and the entity (<c>Contracts.Contract</c>).</param>
    /// <param name="id">Its id.</param>
    public FileOwner(string type, string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(type.Length, MaxLength, nameof(type));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(id.Length, MaxLength, nameof(id));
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
public sealed class OpenedFile(RecordFile file, Stream content) : IAsyncDisposable
{
    /// <summary>The file.</summary>
    public RecordFile File { get; } = file;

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
    Task<IReadOnlyList<RecordFile>> ListAsync(FileOwner owner, FilePage page, CancellationToken cancellationToken = default);

    /// <summary>How many files <paramref name="owner"/> has.</summary>
    Task<int> CountAsync(FileOwner owner, CancellationToken cancellationToken = default);

    /// <summary>The file <paramref name="fileId"/> of <paramref name="owner"/>, or null.</summary>
    Task<RecordFile?> FindAsync(FileOwner owner, Guid fileId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks and stores the content completely, then adds the file, its audit entry and <c>files.file.added</c> to the caller's unit of work. Content of a unit of work that never commits is cleaned up later.
    /// </summary>
    /// <remarks>Throws an <c>EolentException</c> when the name, the type, the size or the content is refused, and one with status 503 when the store or the scanner cannot answer.</remarks>
    Task<RecordFile> AddAsync(FileOwner owner, FileUpload upload, CancellationToken cancellationToken = default);

    /// <summary>Removes a file in the caller's unit of work; false when the record has no such file. The content stays for the module's retention (seven days at least).</summary>
    Task<bool> RemoveAsync(FileOwner owner, Guid fileId, CancellationToken cancellationToken = default);

    /// <summary>Removes every file of a record in the caller's unit of work and returns how many. When the row of a record is deleted through the unit of work this happens by itself; call it where rows are deleted by a query (<c>ExecuteDelete</c>), and not for a soft delete.</summary>
    Task<int> RemoveAllAsync(FileOwner owner, CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens the content of a file, or returns null when the record has no such file. The opening is in the audit log, in a transaction of its own, before this returns; when it cannot be recorded nothing
    /// is opened (503).
    /// </summary>
    Task<OpenedFile?> OpenAsync(FileOwner owner, Guid fileId, CancellationToken cancellationToken = default);
}

