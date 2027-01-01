using System;
using Eolent.Jobs.Domain;
using Eolent.Kernel.Data;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Loading;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Jobs.Infrastructure;

// The rows of the scheduler. They hold the runs, locks and schedule states of every tenant and of the host (tenant key = the nil UUID), because the unique key of a run must be the same for both and
// the scheduler reads across tenants; so they are not ITenantScoped, and they are internal: only the store and JobRunQueries of this assembly read them, and the API's reads filter by the tenant key.
internal sealed class JobRunRow : IOutboundRow
{
    public Guid Id { get; set; }

    public string Job { get; set; } = string.Empty;

    public Guid TenantKey { get; set; }

    public DateTimeOffset ScheduledAt { get; set; }

    // The run's own id for an entry of a queued job and the nil UUID otherwise: it keeps two entries added at one instant apart in the unique index of occurrences.
    public Guid EntryId { get; set; }

    public string? Key { get; set; }

    public JobTrigger Trigger { get; set; }

    public string? StartedByType { get; set; }

    public Guid? StartedById { get; set; }

    public JobRunStatus Status { get; set; }

    public int Attempt { get; set; }

    public int MaxAttempts { get; set; }

    public DateTimeOffset? StartedAt { get; set; }

    public DateTimeOffset? FinishedAt { get; set; }

    public DateTimeOffset? NextAttemptAt { get; set; }

    public DateTimeOffset? HeartbeatAt { get; set; }

    public string? Owner { get; set; }

    public string? Error { get; set; }

    public string? Traceparent { get; set; }

    public string? IdempotencyKey { get; set; }
}

// The overlap lock: a row exists while a run of the job under the tenant key is queued, running or waiting for a retry (spec/jobs.md section 4, "No overlap").
internal sealed class JobActiveRow : IOutboundRow
{
    public string Job { get; set; } = string.Empty;

    public Guid TenantKey { get; set; }

    public Guid RunId { get; set; }
}

// The schedule state of a job under a tenant key: since when it is known, the last occurrence decided, and whether it is paused.
internal sealed class JobScheduleRow
{
    public string Job { get; set; } = string.Empty;

    public Guid TenantKey { get; set; }

    public DateTimeOffset KnownSince { get; set; }

    public DateTimeOffset? Cursor { get; set; }

    public bool Paused { get; set; }
}

/// <summary>The tables of the module. The application's migrations create them from the combined model (modules ship no migrations).</summary>
public sealed class JobsModel : IModuleModel
{
    /// <summary>The longest job name the tables hold.</summary>
    public const int NameLength = 200;

    /// <summary>The longest error summary of a run.</summary>
    public const int ErrorLength = 1000;

    /// <inheritdoc />
    public void Configure(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.Entity<JobRunRow>(entity =>
        {
            entity.ToTable("eolent_job_runs");
            entity.HasKey(static e => e.Id);
            entity.Property(static e => e.Id).ValueGeneratedNever();
            entity.Property(static e => e.Job).HasMaxLength(NameLength).IsRequired();
            entity.Property(static e => e.Key).HasMaxLength(IJobEntries.MaxKeyLength);
            entity.Property(static e => e.Trigger).HasConversion<string>().HasMaxLength(16).IsRequired();
            entity.Property(static e => e.StartedByType).HasMaxLength(16);

            // Every change of an attempt is conditional on the status and attempt that were read (spec/jobs.md section 4): two instances never take the same attempt.
            entity.Property(static e => e.Status).HasConversion<string>().HasMaxLength(16).IsRequired().IsConcurrencyToken();
            entity.Property(static e => e.Attempt).IsConcurrencyToken();
            entity.Property(static e => e.HeartbeatAt).IsConcurrencyToken();
            entity.Property(static e => e.Owner).HasMaxLength(200);
            entity.Property(static e => e.Error).HasMaxLength(ErrorLength);
            entity.Property(static e => e.Traceparent).HasMaxLength(64);
            entity.Property(static e => e.IdempotencyKey).HasMaxLength(255);

            // The claim: one run per occurrence, however many instances race for it. Entries of queued jobs are never joined by it (EntryId).
            entity.HasIndex(static e => new { e.Job, e.TenantKey, e.ScheduledAt, e.EntryId }).IsUnique().HasDatabaseName("ux_eolent_job_runs_occurrence");
            entity.HasIndex(static e => new { e.Status, e.NextAttemptAt });
            entity.HasIndex(static e => new { e.TenantKey, e.Status, e.NextAttemptAt });
            entity.HasIndex(static e => new { e.TenantKey, e.ScheduledAt });
            entity.HasIndex(static e => e.FinishedAt);
        });
        modelBuilder.Entity<JobActiveRow>(entity =>
        {
            entity.ToTable("eolent_job_active");
            entity.HasKey(static e => new { e.Job, e.TenantKey }).HasName("pk_eolent_job_active");
            entity.Property(static e => e.Job).HasMaxLength(NameLength);
        });
        modelBuilder.Entity<JobScheduleRow>(entity =>
        {
            entity.ToTable("eolent_job_schedules");
            entity.HasKey(static e => new { e.Job, e.TenantKey }).HasName("pk_eolent_job_schedules");
            entity.Property(static e => e.Job).HasMaxLength(NameLength);
        });
        modelBuilder.Entity<Holiday>(entity =>
        {
            entity.ToTable("eolent_job_holidays");
            entity.HasKey(static e => e.Id);
            entity.Property(static e => e.Id).ValueGeneratedNever();
            entity.Property(static e => e.Calendar).HasMaxLength(NameLength).IsRequired();
            entity.Property(static e => e.Kind).HasConversion<string>().HasMaxLength(16).IsRequired();
            entity.HasIndex(static e => new { e.TenantId, e.Calendar, e.Date });
        });
    }
}
