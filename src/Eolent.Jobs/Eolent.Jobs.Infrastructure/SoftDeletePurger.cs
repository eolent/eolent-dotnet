using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Jobs.Application;
using Eolent.Kernel.Data;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Events;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.RecordAccess;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Jobs.Infrastructure;

/// <summary>The retention period from the setting <c>Jobs.SoftDelete.RetentionDays</c> (30 when the settings are not installed or the value is not valid).</summary>
public sealed class SettingsSoftDeleteRetention : ISoftDeleteRetention
{
    /// <summary>The setting's name.</summary>
    public const string SettingName = "Jobs.SoftDelete.RetentionDays";

    /// <summary>The period when nothing says otherwise.</summary>
    public const int DefaultDays = 30;

    private readonly IServiceProvider _services;

    /// <summary>Creates the reader.</summary>
    public SettingsSoftDeleteRetention(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        _services = services;
    }

    /// <inheritdoc />
    public async Task<int> GetDaysAsync(CancellationToken cancellationToken)
    {
        // Not in the constructor: the settings store saves through the unit of work, which asks for this reader.
        if (_services.GetService<ISettings>() is not { } settings)
        {
            return DefaultDays;
        }

        var days = await settings.GetAsync<int>(SettingName, null, cancellationToken).ConfigureAwait(false);
        return days < 0 ? DefaultDays : days;
    }
}

/// <summary>
/// The purge of expired soft-deleted records (spec/soft-delete.md section 5): every soft-deletable entity of the application's model, per tenant (the tenant context is set for each batch, as the tenant
/// filter and the save need one), 500 rows a batch, through the ordinary tracked delete in a purge scope, so the deletion handlers run and the audit entry is a <c>delete</c> with the action <c>purge</c>, by the system.
/// </summary>
public sealed class EfSoftDeletePurger : ISoftDeletePurger
{
    private const int Batch = 500;

    private static readonly MethodInfo PurgeBatch = typeof(EfSoftDeletePurger).GetMethod(nameof(PurgeBatchAsync), BindingFlags.NonPublic | BindingFlags.Static)!;

    private readonly IServiceScopeFactory _scopes;
    private readonly ISoftDeleteRetention _retention;
    private readonly TimeProvider _time;
    private readonly ITenancyMode _mode;
    private readonly IServiceProvider _services;

    /// <summary>Creates the purger.</summary>
    public EfSoftDeletePurger(IServiceScopeFactory scopes, ISoftDeleteRetention retention, TimeProvider time, ITenancyMode mode, IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(retention);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(mode);
        ArgumentNullException.ThrowIfNull(services);
        _scopes = scopes;
        _retention = retention;
        _time = time;
        _mode = mode;
        _services = services;
    }

    /// <inheritdoc />
    public async Task<int> PurgeExpiredAsync(CancellationToken cancellationToken)
    {
        var days = await _retention.GetDaysAsync(cancellationToken).ConfigureAwait(false);
        var before = _time.GetUtcNow() - TimeSpan.FromDays(days);

        List<(Type Clr, bool TenantScoped)> types;
        await using (var scope = _scopes.CreateAsyncScope())
        {
            var model = scope.ServiceProvider.GetRequiredService<EolentDbContext>().Model;
            types = [.. model.GetEntityTypes()
                .Where(static e => e.BaseType is null && typeof(ISoftDeletable).IsAssignableFrom(e.ClrType))
                .Select(static e => (e.ClrType, typeof(ITenantScoped).IsAssignableFrom(e.ClrType)))];
        }

        if (types.Count == 0)
        {
            return 0;
        }

        var tenants = await TenantsAsync(cancellationToken).ConfigureAwait(false);
        var removed = 0;
        foreach (var (clr, tenantScoped) in types)
        {
            var method = PurgeBatch.MakeGenericMethod(clr);
            foreach (var tenant in tenantScoped ? tenants.Cast<Guid?>() : [null])
            {
                int count;
                do
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    count = await ((Task<int>)method.Invoke(null, [_scopes, tenant, before, cancellationToken])!).ConfigureAwait(false);
                    removed += count;
                }
                while (count == Batch);
            }
        }

        return removed;
    }

    private async Task<IReadOnlyList<Guid>> TenantsAsync(CancellationToken cancellationToken)
    {
        if (_mode.Mode == TenancyMode.SingleTenant)
        {
            return _mode.BuiltInTenantId is { } builtIn ? [builtIn] : [];
        }

        // Failing is better than a job that succeeds and purges nothing: the scheduler refuses perTenant jobs without the list for the same reason.
        return _services.GetService<IActiveTenantList>() is { } list
            ? await list.ListActiveAsync(cancellationToken).ConfigureAwait(false)
            : throw new InvalidOperationException("The soft delete purge needs an IActiveTenantList in a multi-tenant deployment (the tenants module registers one).");
    }

    private static async Task<int> PurgeBatchAsync<T>(IServiceScopeFactory scopes, Guid? tenant, DateTimeOffset before, CancellationToken cancellationToken)
        where T : class, ISoftDeletable
    {
        using var tenantScope = tenant is { } id ? AmbientTenantContext.Use(id) : null;
        using var eventScope = AmbientEventContext.Use(new EventContext(tenant, ActorType.System, null)
        {
            ActorExtensions = new Dictionary<string, string> { ["x-component"] = SoftDeletePurgeJob.Name },
        });
        using var recordScope = AmbientRecordScope.UseSystem();
        await using var scope = scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<EolentDbContext>();
        var rows = await context.Deleted<T>().Where(e => e.DeletedAt < before).OrderBy(e => e.DeletedAt).Take(Batch).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return 0;
        }

        using (context.Purging())
        {
            context.RemoveRange(rows);
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return rows.Count;
    }
}
