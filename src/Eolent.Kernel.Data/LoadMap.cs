using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Loading;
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

    /// <summary>The id of the new record; in a row of an old file (state <c>file</c>), of the record the file is on.</summary>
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

/// <summary>
/// A mark on a record (spec/load.md section 5.2): a load wrote it although it breaks a rule that the module lets a load pass, or with a value it had to put in. A load rewrites the marks of each record it writes;
/// otherwise they only go with a purge or an erasure of the record.
/// </summary>
public sealed class LoadMarkRow : ITenantScoped
{
    /// <summary>The tenant of the record.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The entity, <c>Module.Entity</c>.</summary>
    public string Entity { get; set; } = string.Empty;

    /// <summary>The record.</summary>
    public Guid RecordId { get; set; }

    /// <summary>The code of the rule, as a create would report it, or <c>defaulted</c>, <c>no-owner</c> or <c>unresolved</c>.</summary>
    public string Code { get; set; } = string.Empty;

    /// <summary>The field of the record; empty when the mark is of the whole record.</summary>
    public string Field { get; set; } = string.Empty;
}

/// <summary>An old record whose new record was erased: a load never writes it again (spec/load.md section 9.3).</summary>
public sealed class LoadTombstoneRow : ITenantScoped
{
    /// <summary>The tenant of the record.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The entity, <c>Module.Entity</c>.</summary>
    public string Entity { get; set; } = string.Empty;

    /// <summary>The SHA-256 of the legacy identifier, as in the load map. The identifier itself is not kept.</summary>
    public string LegacyKey { get; set; } = string.Empty;

    /// <summary>The record the erasure left behind, so that an issued document of an erased party can still be loaded (spec/load.md section 9.3).</summary>
    public Guid? RecordId { get; set; }
}

internal sealed class LoadErasure(EolentDbContext context) : ILoadErasure
{
    public async Task ForgetAsync(string entity, Guid recordId, CancellationToken cancellationToken)
    {
        var rows = await context.Set<LoadMapRow>().Where(r => r.Entity == entity && r.NewId == recordId).ToListAsync(cancellationToken).ConfigureAwait(false);
        var keys = rows.Select(static r => r.LegacyKey).ToList();
        context.RemoveRange(await context.Set<LoadMapRow>().Where(r => r.Entity == "file:" + entity && r.NewId == recordId).ToListAsync(cancellationToken).ConfigureAwait(false));
        var known = await context.Set<LoadTombstoneRow>().Where(t => t.Entity == entity && keys.Contains(t.LegacyKey)).Select(static t => t.LegacyKey).ToListAsync(cancellationToken).ConfigureAwait(false);
        context.AddRange(keys.Except(known, StringComparer.Ordinal).Select(key => new LoadTombstoneRow { Entity = entity, LegacyKey = key, RecordId = recordId }));
        context.RemoveRange(rows);
        // A passed check no longer holds: the new side has a record less than it saw, and close reads its verdict.
        if (rows.Count > 0)
        {
            foreach (var state in await context.Set<LoadStateRow>().Where(static s => s.Passed).ToListAsync(cancellationToken).ConfigureAwait(false))
            {
                state.Passed = false;
            }
        }

        context.RemoveRange(await context.Set<LoadLineRow>().Where(l => l.Entity == entity && keys.Contains(l.LegacyKey)).ToListAsync(cancellationToken).ConfigureAwait(false));
        context.RemoveRange(await context.Set<LoadMarkRow>().Where(m => m.Entity == entity && m.RecordId == recordId).ToListAsync(cancellationToken).ConfigureAwait(false));
    }
}

// The marks of a record that is purged go with it (spec/load.md section 5.2), and so do the load map's rows of its old files, whose NewId is the record; the files themselves are removed by the files module.
internal sealed class LoadRecordPurge(EolentDbContext context) : IDeletionHandler
{
    public async Task DeletingAsync(IReadOnlyList<object> deleted, CancellationToken cancellationToken)
    {
        var ids = new List<Guid>();
        foreach (var row in deleted.Where(static r => r is not (LoadMarkRow or LoadMapRow)))
        {
            var entry = context.Entry(row);
            if (entry.Metadata.FindPrimaryKey() is { Properties: [var key] } && entry.Property(key.Name).CurrentValue is Guid id)
            {
                ids.Add(id);
            }
        }

        if (ids.Count > 0)
        {
            context.RemoveRange(await context.Set<LoadMarkRow>().Where(m => ids.Contains(m.RecordId)).ToListAsync(cancellationToken).ConfigureAwait(false));
            context.RemoveRange(await context.Set<LoadMapRow>().Where(r => ids.Contains(r.NewId) && r.State == "file").ToListAsync(cancellationToken).ConfigureAwait(false));
        }
    }
}

/// <summary>The tables of the load: <c>eolent_load_map</c>, <c>eolent_load_key</c>, <c>eolent_load_mark</c>, <c>eolent_load_tombstone</c>, <c>eolent_load_state</c> and <c>eolent_load_line</c>.</summary>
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
            entity.HasIndex(static r => new { r.TenantId, r.NewId }).HasDatabaseName("ix_eolent_load_map_record");
            entity.HasIndex(static r => new { r.TenantId, r.Entity, r.Counted }).HasDatabaseName("ix_eolent_load_map_counted");
        });
        modelBuilder.Entity<LoadMarkRow>(entity =>
        {
            entity.ToTable("eolent_load_mark");
            entity.HasKey(static r => new { r.TenantId, r.Entity, r.RecordId, r.Code, r.Field });
            entity.Property(static r => r.Entity).HasMaxLength(200);
            entity.Property(static r => r.Code).HasMaxLength(200);
            entity.Property(static r => r.Field).HasMaxLength(100);
            entity.HasIndex(static r => new { r.TenantId, r.RecordId }).HasDatabaseName("ix_eolent_load_mark_record");
        });
        modelBuilder.Entity<LoadTombstoneRow>(entity =>
        {
            entity.ToTable("eolent_load_tombstone");
            entity.HasKey(static r => new { r.TenantId, r.Entity, r.LegacyKey });
            entity.Property(static r => r.Entity).HasMaxLength(200);
            entity.Property(static r => r.LegacyKey).HasMaxLength(64);
        });
        LoadStateModel.Configure(modelBuilder);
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
        services.TryAddScoped<ILoadErasure>(static provider => new LoadErasure(provider.GetRequiredService<EolentDbContext>()));
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IDeletionHandler, LoadRecordPurge>(static provider => new LoadRecordPurge(provider.GetRequiredService<EolentDbContext>())));
        return services;
    }
}
