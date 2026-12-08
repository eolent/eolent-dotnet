using System;
using Eolent.Kernel.Data;
using Eolent.Settings.Domain;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Settings.Infrastructure;

/// <summary>
/// The tables of the settings module: <c>eolent_setting_values</c> (tenant-scoped: a tenant's values, and a user's within a tenant) and <c>eolent_host_setting_values</c> (the deployment's values).
/// The application's context applies it (<see cref="IModuleModel"/>) and the application's migrations create the tables.
/// </summary>
public sealed class SettingsModel : IModuleModel
{
    /// <summary>The longest setting name that is stored.</summary>
    public const int NameLength = 200;

    /// <inheritdoc />
    public void Configure(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.Entity<SettingValue>(entity =>
        {
            entity.ToTable("eolent_setting_values");
            entity.HasKey(static v => v.Id);
            entity.Property(static v => v.Name).HasMaxLength(NameLength).IsRequired();
            entity.Property(static v => v.Value).IsRequired();
            entity.HasIndex(static v => new { v.TenantId, v.Name, v.UserId }).IsUnique().HasDatabaseName("ux_eolent_setting_values_name");
        });
        modelBuilder.Entity<HostSettingValue>(entity =>
        {
            entity.ToTable("eolent_host_setting_values");
            entity.HasKey(static v => v.Id);
            entity.Property(static v => v.Name).HasMaxLength(NameLength).IsRequired();
            entity.Property(static v => v.Value).IsRequired();
            entity.HasIndex(static v => v.Name).IsUnique().HasDatabaseName("ux_eolent_host_setting_values_name");
        });
    }
}
