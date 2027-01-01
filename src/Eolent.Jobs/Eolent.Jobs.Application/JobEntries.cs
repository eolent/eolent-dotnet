using System;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Tenants;

namespace Eolent.Jobs.Application;

/// <summary>Adds entries to queued jobs (spec/jobs.md section 9), in the current tenant and the current unit of work.</summary>
public sealed class JobEntries : IJobEntries
{
    private readonly JobCatalog _catalog;
    private readonly IJobRunWriter _writer;
    private readonly ITenantContext _tenant;
    private readonly IIdGenerator _ids;
    private readonly TimeProvider _time;
    private readonly IServiceProvider _services;

    /// <summary>Creates the service.</summary>
    public JobEntries(JobCatalog catalog, IJobRunWriter writer, ITenantContext tenant, IIdGenerator ids, TimeProvider time, IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(services);
        _catalog = catalog;
        _writer = writer;
        _tenant = tenant;
        _ids = ids;
        _time = time;
        _services = services;
    }

    /// <inheritdoc />
    public void Add(string job, string key)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(key.Length, IJobEntries.MaxKeyLength, nameof(key));
        if (_catalog.Find(job) is not { IsQueue: true } definition)
        {
            throw new ArgumentException($"No installed module declares the queued job \"{job}\".", nameof(job));
        }

        var tenant = _tenant.RequireTenantId();
        if (definition.Tenancy == JobTenancy.BoundTenant && (_services.GetService(typeof(IBoundTenantProvider)) as IBoundTenantProvider)?.BoundTenantOf(definition.Module) != tenant)
        {
            throw new InvalidOperationException($"The job \"{job}\" is of a boundTenant module; its entries are added in the bound tenant only.");
        }

        var now = _time.GetUtcNow();
        _writer.AddEntry(new JobRun
        {
            Id = _ids.NewId(),
            Job = definition.Name,
            TenantKey = tenant,
            Key = key,
            ScheduledAt = now,
            Trigger = JobTrigger.Queue,
            Status = JobRunStatus.Queued,
            MaxAttempts = definition.MaxAttempts,
            NextAttemptAt = now,
        });
    }
}
