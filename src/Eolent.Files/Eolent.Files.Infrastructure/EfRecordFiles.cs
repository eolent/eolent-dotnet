using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Files.Application;
using Eolent.Files.Contracts;
using Eolent.Files.Domain;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Data;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Eolent.Files.Infrastructure;

/// <summary>The <see cref="IRecordFiles"/> over the application's context and the store.</summary>
public sealed partial class EfRecordFiles(
    EolentDbContext context,
    IFileStore store,
    IEnumerable<IFileScanner> scanners,
    ISettings settings,
    ITenantContext tenants,
    IOutbox outbox,
    IOutboxWriter writer,
    AuditEntryFactory audit,
    IIdGenerator ids,
    TimeProvider time,
    ILogger<EfRecordFiles> logger,
    ICallerAccessor? callers = null,
    PublicImagePublications? publications = null) : IRecordFiles
{
    private const string ResourceType = "Files.StoredFile";
    private const string Pointer = "/file";

    /// <inheritdoc />
    public async Task<IReadOnlyList<RecordFile>> ListAsync(FileOwner owner, FilePage page, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentOutOfRangeException.ThrowIfLessThan(page.Limit, 1, nameof(page));
        var files = Of(owner);
        var down = page.Descending;
        if (page.After is { } after)
        {
            var id = after.Id;
            files = page.Sort switch
            {
                FileSort.Name => down
                    ? files.Where(f => f.Name.CompareTo(after.Name) < 0 || (f.Name == after.Name && f.Id.CompareTo(id) < 0))
                    : files.Where(f => f.Name.CompareTo(after.Name) > 0 || (f.Name == after.Name && f.Id.CompareTo(id) > 0)),
                FileSort.Size => down
                    ? files.Where(f => f.Size < after.Size || (f.Size == after.Size && f.Id.CompareTo(id) < 0))
                    : files.Where(f => f.Size > after.Size || (f.Size == after.Size && f.Id.CompareTo(id) > 0)),
                _ => down
                    ? files.Where(f => f.CreatedAt < after.CreatedAt || (f.CreatedAt == after.CreatedAt && f.Id.CompareTo(id) < 0))
                    : files.Where(f => f.CreatedAt > after.CreatedAt || (f.CreatedAt == after.CreatedAt && f.Id.CompareTo(id) > 0)),
            };
        }

        var ordered = page.Sort switch
        {
            FileSort.Name => down ? files.OrderByDescending(static f => f.Name) : files.OrderBy(static f => f.Name),
            FileSort.Size => down ? files.OrderByDescending(static f => f.Size) : files.OrderBy(static f => f.Size),
            _ => down ? files.OrderByDescending(static f => f.CreatedAt) : files.OrderBy(static f => f.CreatedAt),
        };
        var found = await (down ? ordered.ThenByDescending(static f => f.Id) : ordered.ThenBy(static f => f.Id)).Take(page.Limit).ToListAsync(cancellationToken).ConfigureAwait(false);
        return found.ConvertAll(Show);
    }

    /// <inheritdoc />
    public Task<int> CountAsync(FileOwner owner, CancellationToken cancellationToken = default) => Of(owner).CountAsync(cancellationToken);

    private IQueryable<StoredFile> Of(FileOwner owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        return context.Set<StoredFile>().AsNoTracking().Where(f => f.OwnerType == owner.Type && f.OwnerId == owner.Id);
    }

    /// <inheritdoc />
    public async Task<RecordFile?> FindAsync(FileOwner owner, Guid fileId, CancellationToken cancellationToken = default)
    {
        var file = await FindStoredAsync(owner, fileId, cancellationToken).ConfigureAwait(false);
        return file is null ? null : Show(file);
    }

    private Task<StoredFile?> FindStoredAsync(FileOwner owner, Guid fileId, CancellationToken cancellationToken)
        => FindAsync(context.Set<StoredFile>().AsNoTracking(), owner, fileId, cancellationToken);

    private static RecordFile Show(StoredFile file)
        => new(file.Id, file.OwnerType, file.OwnerId, file.Name, file.ContentType, file.Size, file.CreatedAt, file.CreatedBy, file.CreatedByName);

    private static async Task<StoredFile?> FindAsync(IQueryable<StoredFile> files, FileOwner owner, Guid fileId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var file = await files.FirstOrDefaultAsync(f => f.Id == fileId && f.OwnerType == owner.Type && f.OwnerId == owner.Id, cancellationToken).ConfigureAwait(false);

        // A database may compare text without case; the record must be exactly the one asked for.
        return file is not null && Belongs(file, owner) ? file : null;
    }

    private static bool Belongs(StoredFile file, FileOwner owner) => file.OwnerType == owner.Type && file.OwnerId == owner.Id;

    /// <inheritdoc />
    public async Task<RecordFile> AddAsync(FileOwner owner, FileUpload upload, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(upload);
        var tenantId = tenants.RequireTenantId();
        var name = FileNames.Clean(upload.Name);
        if (name.Length == 0)
        {
            throw Refused("Eolent.Validation.Required");
        }

        if (name.Length > FileLimits.Name)
        {
            throw Refused("Eolent.Validation.TooLong");
        }

        var extension = FileNames.Extension(name);
        var allowed = FileTypes.Parse(await settings.GetAsync<string>(FileSettings.AllowedTypes, null, cancellationToken).ConfigureAwait(false));
        if (!allowed.Contains(extension))
        {
            throw Refused("Files.Upload.TypeNotAllowed", new Dictionary<string, object?> { ["types"] = string.Join(", ", allowed) });
        }

        var limit = await settings.GetAsync<long>(FileSettings.MaxBytes, null, cancellationToken).ConfigureAwait(false);
        var content = await UploadStream.StartAsync(upload.Content, limit, FileTypes.HeaderLength, cancellationToken).ConfigureAwait(false);
        await using (content.ConfigureAwait(false))
        {
            if (content.Header.IsEmpty)
            {
                throw Refused("Files.Upload.Empty");
            }

            if (!FileTypes.Matches(extension, content.Header.Span))
            {
                throw Refused("Files.Upload.ContentMismatch");
            }

            var key = StorageKeys.New(tenantId);
            await StoreAsync(key, name, content, cancellationToken).ConfigureAwait(false);
            // A batch that is rolled back (the check of an import) takes the content with it.
            context.OnBatchRollback(() => DiscardAsync(key));

            // A host operator in a tenant is a person too; an agent is not, and the audit entry names it.
            var person = callers?.Current is { Kind: not PrincipalKind.Agent } caller ? caller.Id : (Guid?)null;
            var file = new StoredFile
            {
                Id = ids.NewId(),
                TenantId = tenantId,
                OwnerType = owner.Type,
                OwnerId = owner.Id,
                Name = name,
                ContentType = FileTypes.MediaType(extension),
                Size = content.Count,
                Checksum = content.Checksum(),
                StorageKey = key,
                CreatedAt = time.GetUtcNow(),
                CreatedBy = person,
                CreatedByName = person is null ? null : Cut(upload.AddedByName),
            };
            context.Add(file);
            context.Add(new FileContentRow { StorageKey = key });
            Record(file, AuditKind.Create, static (path, value) => AuditChange.Created(path, value), "files.file.added");
            return Show(file);
        }
    }

    private async Task StoreAsync(string key, string name, UploadStream content, CancellationToken cancellationToken)
    {
        try
        {
            await store.WriteAsync(key, content, cancellationToken).ConfigureAwait(false);
            foreach (var scanner in scanners)
            {
                if (!await ScanAsync(scanner, key, name, cancellationToken).ConfigureAwait(false))
                {
                    throw EolentException.Of("Files.Upload.Rejected", 422);
                }
            }
        }
        catch (Exception exception)
        {
            await DiscardAsync(key).ConfigureAwait(false);
            if (exception is FileStoreException)
            {
                throw new EolentUnavailableException("The content of an upload could not be stored.", exception);
            }

            throw;
        }
    }

    private async Task<bool> ScanAsync(IFileScanner scanner, string key, string name, CancellationToken cancellationToken)
    {
        var stored = await store.OpenReadAsync(key, cancellationToken).ConfigureAwait(false) ?? throw new FileStoreException("Content that was just stored is not in the store.");
        await using (stored.ConfigureAwait(false))
        {
            try
            {
                return await scanner.AcceptsAsync(name, stored, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                throw new EolentUnavailableException("The scanner of uploads could not answer.", exception);
            }
        }
    }

    // Best effort: what stays is content without a row, which the cleanup removes.
    private async Task DiscardAsync(string key)
    {
        try
        {
            await store.DeleteAsync(key, CancellationToken.None).ConfigureAwait(false);
        }
        catch (FileStoreException exception)
        {
            LogNotDiscarded(exception);
        }
    }

    /// <inheritdoc />
    public async Task<bool> RemoveAsync(FileOwner owner, Guid fileId, CancellationToken cancellationToken = default)
    {
        var file = await FindAsync(context.Set<StoredFile>(), owner, fileId, cancellationToken).ConfigureAwait(false);
        if (file is null)
        {
            return false;
        }

        await RemoveAsync([file], cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public async Task<int> RemoveAllAsync(FileOwner owner, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var found = await context.Set<StoredFile>().Where(f => f.OwnerType == owner.Type && f.OwnerId == owner.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

        // One that this unit of work already removes is recorded once.
        var files = found.Where(f => Belongs(f, owner) && context.Entry(f).State != EntityState.Deleted).ToList();
        await RemoveAsync(files, cancellationToken).ConfigureAwait(false);
        return files.Count;
    }

    private async Task RemoveAsync(List<StoredFile> files, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        foreach (var batch in files.Chunk(500))
        {
            var keys = batch.Select(static f => f.StorageKey).ToList();
            // The public address of a file ends with it, in the same unit of work (spec/files.md section 8.6).
            if (publications is not null)
            {
                await publications.EndAsync([.. batch.Select(static f => f.Id)], now, cancellationToken).ConfigureAwait(false);
            }

            var contents = await context.Set<FileContentRow>().Where(c => keys.Contains(c.StorageKey)).ToDictionaryAsync(static c => c.StorageKey, cancellationToken).ConfigureAwait(false);
            foreach (var file in batch)
            {
                if (contents.TryGetValue(file.StorageKey, out var content))
                {
                    content.RemovedAt = now;
                }
                else
                {
                    // Only after a repair of the database by hand. The removal is recorded all the same, so the content waits its days and then goes.
                    context.Add(new FileContentRow { StorageKey = file.StorageKey, RemovedAt = now });
                }

                context.Remove(file);
                Record(file, AuditKind.Delete, static (path, value) => AuditChange.Removed(path, value), "files.file.removed");
            }
        }
    }

    /// <inheritdoc />
    public async Task<OpenedFile?> OpenAsync(FileOwner owner, Guid fileId, CancellationToken cancellationToken = default)
    {
        var file = await FindStoredAsync(owner, fileId, cancellationToken).ConfigureAwait(false);
        if (file is null)
        {
            return null;
        }

        Stream? content;
        try
        {
            content = await store.OpenReadAsync(file.StorageKey, cancellationToken).ConfigureAwait(false);
        }
        catch (FileStoreException exception)
        {
            throw new EolentUnavailableException("The content of a file could not be opened.", exception);
        }

        if (content is null)
        {
            LogContentMissing(file.Id);
            throw new EolentUnavailableException("The content of a file is not in the store.");
        }

        try
        {
            // Durable before the first byte leaves, and apart from the caller's unit of work: an opening happened whether or not that commits.
            var entry = audit.CreateChange(AuditKind.Read, ResourceType, file.Id.ToString("D"), file.TenantId, []);
            await writer.WriteAsync([entry], cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            await content.DisposeAsync().ConfigureAwait(false);
            if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            throw new EolentUnavailableException("The opening of a file could not be recorded in the audit log, so the file was not opened.", exception);
        }

        return new OpenedFile(Show(file), content);
    }

    private void Record(StoredFile file, AuditKind kind, Func<string, JsonNode?, AuditChange> change, string eventType)
    {
        outbox.Add(audit.CreateChange(kind, ResourceType, file.Id.ToString("D"), file.TenantId,
        [
            change("/name", file.Name),
            change("/contentType", file.ContentType),
            change("/size", file.Size),
            change("/ownerType", file.OwnerType),
            change("/ownerId", file.OwnerId),
        ]));
        outbox.Publish(
            eventType,
            new { fileId = file.Id, ownerType = file.OwnerType, ownerId = file.OwnerId, name = file.Name, contentType = file.ContentType, size = file.Size },
            file.Id.ToString("D"));
    }

    private static string? Cut(string? name) => string.IsNullOrWhiteSpace(name) ? null : name.Length <= FileLimits.CreatedByName ? name : name[..FileLimits.CreatedByName];

    private static EolentValidationException Refused(string code, IReadOnlyDictionary<string, object?>? arguments = null) => new([new ValidationItem(code, Pointer, null, arguments)]);

    [LoggerMessage(Level = LogLevel.Error, Message = "The content of file {FileId} is not in the store although its row is there: restore the store from the backup that belongs to the database")]
    private partial void LogContentMissing(Guid fileId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The content of a refused or failed upload could not be removed; the cleanup removes it later")]
    private partial void LogNotDiscarded(Exception exception);
}
