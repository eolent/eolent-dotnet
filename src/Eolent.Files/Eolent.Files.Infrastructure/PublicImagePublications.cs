using System;
using System.Buffers.Text;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Files.Application;
using Eolent.Files.Contracts;
using Eolent.Files.Domain;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Data;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Files.Infrastructure;

/// <summary>A published picture: what the address of a token answers with.</summary>
public sealed class PublicImage
{
    /// <summary>The random part of the address.</summary>
    public string Token { get; set; } = string.Empty;

    /// <summary>The tenant of the file.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The published file.</summary>
    public Guid FileId { get; set; }

    /// <summary>The audit resource type of the record.</summary>
    public string OwnerType { get; set; } = string.Empty;

    /// <summary>The id of the record.</summary>
    public string OwnerId { get; set; } = string.Empty;

    /// <summary>Where the copy is in the store.</summary>
    public string StorageKey { get; set; } = string.Empty;

    /// <summary>The media type of the copy.</summary>
    public string ContentType { get; set; } = string.Empty;

    /// <summary>The size of the copy in bytes.</summary>
    public long Size { get; set; }
}

// Not tenant-scoped: an anonymous request has only the token. Every other access names the tenant.
/// <summary>The table of public pictures, <c>eolent_public_images</c>; part of the model only when public pictures are on.</summary>
public sealed class PublicImagesModel : IModuleModel
{
    /// <inheritdoc />
    public void Configure(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.Entity<PublicImage>(entity =>
        {
            entity.ToTable("eolent_public_images");
            entity.HasKey(static i => i.Token);
            entity.Property(static i => i.Token).HasMaxLength(PublicImagePublications.TokenLength);
            entity.Property(static i => i.OwnerType).HasMaxLength(FileLimits.Owner).IsRequired();
            entity.Property(static i => i.OwnerId).HasMaxLength(FileLimits.Owner).IsRequired();
            entity.Property(static i => i.StorageKey).HasMaxLength(StorageKeys.Length).IsRequired();
            entity.Property(static i => i.ContentType).HasMaxLength(100).IsRequired();
            entity.HasIndex(static i => i.FileId).IsUnique().HasDatabaseName("ux_eolent_public_images_file");
        });
    }
}

/// <summary>Publishing and taking back the pictures of records (spec/files.md section 8), in the caller's unit of work.</summary>
public sealed class PublicImagePublications(
    EolentDbContext context,
    IFileStore store,
    IPublicImageEncoder encoder,
    ISettings settings,
    ITenantContext tenants,
    IOutbox outbox,
    AuditEntryFactory audit)
{
    // 128 bits in base64url without padding.
    internal const int TokenLength = 22;

    private const string ResourceType = "Files.StoredFile";

    /// <summary>The token of each published file among <paramref name="fileIds"/>, in the current tenant.</summary>
    public async Task<IReadOnlyDictionary<Guid, string>> TokensAsync(IReadOnlyCollection<Guid> fileIds, CancellationToken cancellationToken)
    {
        var tenantId = tenants.RequireTenantId();
        return await context.Set<PublicImage>().AsNoTracking().Where(i => i.TenantId == tenantId && fileIds.Contains(i.FileId))
            .ToDictionaryAsync(static i => i.FileId, static i => i.Token, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The publication of <paramref name="token"/>, of whatever tenant, or null. For the request that has no caller.</summary>
    public async Task<PublicImage?> FindAsync(string token, CancellationToken cancellationToken)
    {
        var found = await context.Set<PublicImage>().AsNoTracking().FirstOrDefaultAsync(i => i.Token == token, cancellationToken).ConfigureAwait(false);

        // A database may compare text without case.
        return found is not null && string.Equals(found.Token, token, StringComparison.Ordinal) ? found : null;
    }

    /// <summary>Publishes <paramref name="file"/> and returns its token; the one it has when it is published.</summary>
    public async Task<string> PublishAsync(RecordFile file, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(file);
        var tenantId = tenants.RequireTenantId();
        if ((await TokensAsync([file.Id], cancellationToken).ConfigureAwait(false)).TryGetValue(file.Id, out var published))
        {
            return published;
        }

        var stored = await context.Set<StoredFile>().AsNoTracking().FirstOrDefaultAsync(f => f.Id == file.Id, cancellationToken).ConfigureAwait(false)
            ?? throw EolentException.NotFound();
        var maxSide = (int)Math.Clamp(await settings.GetAsync<long>(PublicImages.MaxSide, null, cancellationToken).ConfigureAwait(false), 1, 16384);
        var copy = await EncodeAsync(stored, maxSide, cancellationToken).ConfigureAwait(false);
        if (copy.Refusal is { } refusal)
        {
            var code = refusal == PublicImageRefusal.TooLarge ? "Files.Public.ImageTooLarge" : "Files.Public.NotAnImage";
            throw new EolentValidationException([new ValidationItem(code, null, null, null)]);
        }

        var key = StorageKeys.New(tenantId);
        try
        {
            var content = new MemoryStream(copy.Content.ToArray(), writable: false);
            await using (content.ConfigureAwait(false))
            {
                await store.WriteAsync(key, content, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (FileStoreException exception)
        {
            throw new EolentUnavailableException("The copy of a picture could not be stored.", exception);
        }

        var image = new PublicImage
        {
            Token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16)),
            TenantId = tenantId,
            FileId = file.Id,
            OwnerType = file.OwnerType,
            OwnerId = file.OwnerId,
            StorageKey = key,
            ContentType = copy.ContentType,
            Size = copy.Content.Length,
        };
        context.Add(image);
        context.Add(new FileContentRow { StorageKey = key });
        Record(image, published: true);
        return image.Token;
    }

    private async Task<PublicImageCopy> EncodeAsync(StoredFile file, int maxSide, CancellationToken cancellationToken)
    {
        try
        {
            var content = await store.OpenReadAsync(file.StorageKey, cancellationToken).ConfigureAwait(false)
                ?? throw new EolentUnavailableException("The content of a file is not in the store.");
            await using (content.ConfigureAwait(false))
            {
                return await encoder.EncodeAsync(content, maxSide, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (FileStoreException exception)
        {
            throw new EolentUnavailableException("The content of a file could not be read.", exception);
        }
    }

    /// <summary>Ends the publications of <paramref name="fileIds"/> in the current tenant; returns how many there were.</summary>
    public async Task<int> EndAsync(IReadOnlyCollection<Guid> fileIds, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var tenantId = tenants.RequireTenantId();
        var images = await context.Set<PublicImage>().Where(i => i.TenantId == tenantId && fileIds.Contains(i.FileId)).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var image in images.Where(i => context.Entry(i).State != EntityState.Deleted))
        {
            var content = await context.Set<FileContentRow>().FirstOrDefaultAsync(c => c.StorageKey == image.StorageKey, cancellationToken).ConfigureAwait(false);
            if (content is null)
            {
                context.Add(new FileContentRow { StorageKey = image.StorageKey, RemovedAt = now });
            }
            else
            {
                content.RemovedAt = now;
            }

            context.Remove(image);
            Record(image, published: false);
        }

        return images.Count;
    }

    // Neither the token nor the address is in the audit log (spec/files.md section 8.7).
    private void Record(PublicImage image, bool published)
    {
        outbox.Add(audit.CreateChange(AuditKind.Update, ResourceType, image.FileId.ToString("D"), image.TenantId,
        [
            AuditChange.Changed("/public", JsonValue.Create(!published), JsonValue.Create(published)),
        ]));
        if (published)
        {
            outbox.Publish("files.image.published", new { fileId = image.FileId, ownerType = image.OwnerType, ownerId = image.OwnerId, publicUrl = PublicImages.Path + image.Token }, image.FileId.ToString("D"));
        }
        else
        {
            outbox.Publish("files.image.unpublished", new { fileId = image.FileId, ownerType = image.OwnerType, ownerId = image.OwnerId }, image.FileId.ToString("D"));
        }
    }
}
