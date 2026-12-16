using System;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Tenants;

namespace Eolent.Files.Domain;

/// <summary>A file that belongs to a record of another module (spec/files.md). It never changes: it is added and removed. The module records its audit entries itself, because a removal names what was removed.</summary>
public sealed class StoredFile : ITenantScoped, IAuditedByModule
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant the row belongs to; the data layer stamps it.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The audit resource type of the record, for example <c>Contracts.Contract</c>.</summary>
    public string OwnerType { get; set; } = string.Empty;

    /// <summary>The id of the record.</summary>
    public string OwnerId { get; set; } = string.Empty;

    /// <summary>The name given at upload, cleaned by <see cref="FileNames.Clean"/>. Data, never a path.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The media type the content is served with, chosen from the extension.</summary>
    public string ContentType { get; set; } = string.Empty;

    /// <summary>The size in bytes.</summary>
    public long Size { get; set; }

    /// <summary>The SHA-256 of the content, in lower-case hexadecimal. Never shown.</summary>
    public string Checksum { get; set; } = string.Empty;

    /// <summary>Where the content is in the store. Never shown.</summary>
    public string StorageKey { get; set; } = string.Empty;

    /// <summary>When the file was added.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>The person who added it; null when no person did.</summary>
    public Guid? CreatedBy { get; set; }

    /// <summary>The display name of that person when the file was added.</summary>
    public string? CreatedByName { get; set; }
}

/// <summary>The longest values of a stored file.</summary>
public static class FileLimits
{
    /// <summary>The longest file name.</summary>
    public const int Name = 255;

    /// <summary>The longest display name of the person who added the file; a longer one is cut.</summary>
    public const int CreatedByName = 200;

    /// <summary>The longest owner type and owner id.</summary>
    public const int Owner = 200;
}
