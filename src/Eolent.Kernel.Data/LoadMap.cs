using System;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Eolent.Kernel.Data;

/// <summary>
/// One old row in the load map (spec/load.md section 9.1): which record of which entity it became. It is kept after the load, so erasure can find every old key of a record. It is written by the load library only.
/// </summary>
public sealed class LoadMapRow : ITenantScoped
{
    /// <summary>The tenant the record was loaded into.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The entity, <c>Module.Entity</c>.</summary>
    public string Entity { get; set; } = string.Empty;

    /// <summary>
    /// The lower-case hexadecimal SHA-256 of <see cref="LegacyId"/>, which is what the map is keyed by: two old keys that differ only in case or in spaces at the end are two records on every database.
    /// </summary>
    public string LegacyKey { get; set; } = string.Empty;

    /// <summary>The legacy identifier (spec/load.md section 8.1).</summary>
    public string LegacyId { get; set; } = string.Empty;

    /// <summary>The full escaped key, when <see cref="LegacyId"/> holds its hash because it would be too long; otherwise null.</summary>
    public string? FullKey { get; set; }

    /// <summary>The id of the new record.</summary>
    public Guid NewId { get; set; }

    /// <summary>The hash of the mapped values.</summary>
    public string Hash { get; set; } = string.Empty;

    /// <summary>The version of the record after the last write of a load; null for an entity without versions.</summary>
    public string? Version { get; set; }

    /// <summary>What happened to the old row: <c>created</c>.</summary>
    public string State { get; set; } = string.Empty;

    /// <summary>Whether a <c>load</c> entry of the audit log has counted the record.</summary>
    public bool Counted { get; set; }
}

/// <summary>The fingerprint of the load key that the records of this database were loaded with (spec/load.md section 8.2). There is one row.</summary>
public sealed class LoadKeyRow
{
    /// <summary>Always 1.</summary>
    public int Id { get; set; }

    /// <summary>The fingerprint of the key.</summary>
    public string Fingerprint { get; set; } = string.Empty;
}

/// <summary>The tables of the load: <c>eolent_load_map</c> and <c>eolent_load_key</c>.</summary>
public sealed class LoadMapModel : IModuleModel
{
    /// <inheritdoc />
    public void Configure(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.Entity<LoadMapRow>(entity =>
        {
            entity.ToTable("eolent_load_map");
            entity.HasKey(static r => new { r.TenantId, r.Entity, r.LegacyKey });
            entity.Property(static r => r.Entity).HasMaxLength(200);
            entity.Property(static r => r.LegacyKey).HasMaxLength(64);
            entity.Property(static r => r.LegacyId).HasMaxLength(100);
            entity.Property(static r => r.Hash).HasMaxLength(64);
            entity.Property(static r => r.Version).HasMaxLength(64);
            entity.Property(static r => r.State).HasMaxLength(20);
            entity.HasIndex(static r => new { r.TenantId, r.Entity, r.NewId }).HasDatabaseName("ix_eolent_load_map_record");
            entity.HasIndex(static r => new { r.TenantId, r.Entity, r.Counted }).HasDatabaseName("ix_eolent_load_map_counted");
        });
        modelBuilder.Entity<LoadKeyRow>(entity =>
        {
            entity.ToTable("eolent_load_key");
            entity.HasKey(static r => r.Id);
            entity.Property(static r => r.Id).ValueGeneratedNever();
            entity.Property(static r => r.Fingerprint).HasMaxLength(64);
        });
    }
}

/// <summary>Registers the tables of the load.</summary>
public static class LoadMapServiceCollectionExtensions
{
    /// <summary>
    /// Adds the load map to the application's model. The application and its load program both call it, because the application owns the migrations and a load writes into its tables.
    /// </summary>
    public static IServiceCollection AddEolentLoadMap(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IModuleModel, LoadMapModel>());
        return services;
    }
}
