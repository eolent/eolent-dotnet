using System;
using Eolent.Files.Domain;
using Eolent.Kernel.Data;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Files.Infrastructure;

// One row per stored content, across tenants, for the cleanup: it knows which content is in use and since when the other is removed (spec/files.md section 4) without reading any tenant's files. It is
// written in the unit of work that adds or removes the file, and goes when the content is gone. It holds no name and no owner.
internal sealed class FileContentRow
{
    public string StorageKey { get; set; } = string.Empty;

    public DateTimeOffset? RemovedAt { get; set; }
}

/// <summary>The tables of the files module: <c>eolent_files</c> and <c>eolent_file_contents</c>.</summary>
public sealed class FilesModel : IModuleModel
{
    /// <inheritdoc />
    public void Configure(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.Entity<StoredFile>(entity =>
        {
            entity.ToTable("eolent_files");
            entity.HasKey(static f => f.Id);
            entity.Property(static f => f.Id).ValueGeneratedNever();
            entity.Property(static f => f.OwnerType).HasMaxLength(FileLimits.Owner).IsRequired();
            entity.Property(static f => f.OwnerId).HasMaxLength(FileLimits.Owner).IsRequired();
            entity.Property(static f => f.Name).HasMaxLength(FileLimits.Name).IsRequired();
            entity.Property(static f => f.ContentType).HasMaxLength(100).IsRequired();
            entity.Property(static f => f.Checksum).HasMaxLength(64).IsRequired();
            entity.Property(static f => f.StorageKey).HasMaxLength(StorageKeys.Length).IsRequired();
            entity.Property(static f => f.CreatedByName).HasMaxLength(FileLimits.CreatedByName);
            entity.HasIndex(static f => new { f.TenantId, f.OwnerType, f.OwnerId, f.CreatedAt }).HasDatabaseName("ix_eolent_files_owner");
        });
        modelBuilder.Entity<FileContentRow>(entity =>
        {
            entity.ToTable("eolent_file_contents");
            entity.HasKey(static c => c.StorageKey);
            entity.Property(static c => c.StorageKey).HasMaxLength(StorageKeys.Length);
            entity.HasIndex(static c => c.RemovedAt).HasDatabaseName("ix_eolent_file_contents_removed");
        });
    }
}
