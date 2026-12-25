using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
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
using Microsoft.Extensions.Logging;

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
        var logger = _services.GetService<ILoggerFactory>()?.CreateLogger<EfSoftDeletePurger>();
        var removed = 0;
        var failed = 0;
        foreach (var (clr, tenantScoped) in types)
        {
            var method = PurgeBatch.MakeGenericMethod(clr);
            foreach (var tenant in tenantScoped ? tenants.Cast<Guid?>() : [null])
            {
                // A record that cannot be purged stays at the front (the oldest first), so each batch skips the ones that failed in this run.
                var stuck = 0;
                BatchResult result;
                do
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    result = await ((Task<BatchResult>)method.Invoke(null, [_scopes, tenant, before, stuck, logger, cancellationToken])!).ConfigureAwait(false);
                    removed += result.Removed;
                    stuck += result.Failed;
                    failed += result.Failed;
                }
                while (result.Loaded == Batch);
            }
        }

        // The rest was purged; the run still fails, so the failure is seen and retried, and the log names each record.
        return failed == 0 ? removed : throw new InvalidOperationException($"{failed} soft-deleted record(s) could not be purged; {removed} were. See the log for each record.");
    }

    private async Task<IReadOnlyList<Guid>> TenantsAsync(CancellationToken cancellationToken)
    {
        if (_mode.Mode == TenancyMode.SingleTenant)
        {
            return _mode.BuiltInTenantId is { } builtIn ? [builtIn] : throw new InvalidOperationException("A single-tenant deployment has no built-in tenant id, so the soft delete purge cannot tell whose records to purge.");
        }

        // Failing is better than a job that succeeds and purges nothing: the scheduler refuses perTenant jobs without the list for the same reason.
        return _services.GetService<IActiveTenantList>() is { } list
            ? await list.ListActiveAsync(cancellationToken).ConfigureAwait(false)
            : throw new InvalidOperationException("The soft delete purge needs an IActiveTenantList in a multi-tenant deployment (the tenants module registers one).");
    }

    private static readonly Action<ILogger, int, string, Exception?> BatchFailed = LoggerMessage.Define<int, string>(LogLevel.Warning, new EventId(1, nameof(BatchFailed)), "A batch of {Count} soft-deleted {Type} records could not be purged; trying them one by one.");

    private static readonly Action<ILogger, string, string, Exception?> RecordFailed = LoggerMessage.Define<string, string>(LogLevel.Error, new EventId(2, nameof(RecordFailed)), "The soft-deleted {Type} record with key {Key} could not be purged.");

    // Find does not lift the query filters, so a deleted row is looked up by an expression over its key.
    private static Expression<Func<T, bool>> KeyIs<T>(EolentDbContext context, object?[] values)
        where T : class
    {
        var parameter = Expression.Parameter(typeof(T), "e");
        var key = context.Model.FindEntityType(typeof(T))!.FindPrimaryKey()!;
        Expression? body = null;
        for (var i = 0; i < key.Properties.Count; i++)
        {
            var type = key.Properties[i].ClrType;
            var property = Expression.Call(typeof(EF), nameof(EF.Property), [type], parameter, Expression.Constant(key.Properties[i].Name));
            var equal = Expression.Equal(property, Expression.Constant(values[i], type));
            body = body is null ? equal : Expression.AndAlso(body, equal);
        }

        return Expression.Lambda<Func<T, bool>>(body!, parameter);
    }

    private readonly record struct BatchResult(int Loaded, int Removed, int Failed);

    private static async Task<BatchResult> PurgeBatchAsync<T>(IServiceScopeFactory scopes, Guid? tenant, DateTimeOffset before, int skip, ILogger? logger, CancellationToken cancellationToken)
        where T : class, ISoftDeletable
    {
        using var tenantScope = tenant is { } id ? AmbientTenantContext.Use(id) : null;
        using var eventScope = AmbientEventContext.Use(new EventContext(tenant, ActorType.System, null)
        {
            ActorExtensions = new Dictionary<string, string> { ["x-component"] = SoftDeletePurgeJob.Name },
        });
        using var recordScope = AmbientRecordScope.UseSystem();
        List<object?[]> keys;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<EolentDbContext>();
            var key = context.Model.FindEntityType(typeof(T))!.FindPrimaryKey()!;
            var rows = await context.Deleted<T>().Where(e => e.DeletedAt < before).OrderBy(e => e.DeletedAt).Skip(skip).Take(Batch).ToListAsync(cancellationToken).ConfigureAwait(false);
            if (rows.Count == 0)
            {
                return new BatchResult(0, 0, 0);
            }

            keys = [.. rows.Select(row => key.Properties.Select(p => context.Entry(row).Property(p.Name).CurrentValue).ToArray())];
            try
            {
                using (context.Purging())
                {
                    context.RemoveRange(rows);
                    await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(cancellationToken).ConfigureAwait(false);
                }

                return new BatchResult(rows.Count, rows.Count, 0);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                if (logger is not null)
                {
                    BatchFailed(logger, rows.Count, typeof(T).Name, exception);
                }
            }
        }

        // The failed batch was rolled back: one record at a time, each in a scope of its own, so one that cannot be removed stops nothing else.
        var removed = 0;
        var gone = 0;
        foreach (var values in keys)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var context = scope.ServiceProvider.GetRequiredService<EolentDbContext>();
                var row = await context.Deleted<T>().Where(KeyIs<T>(context, values)).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
                if (row is null)
                {
                    // Restored or purged by someone else since the batch was read: neither removed nor failed.
                    gone++;
                    continue;
                }

                using (context.Purging())
                {
                    context.Remove(row);
                    await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(cancellationToken).ConfigureAwait(false);
                }

                removed++;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                if (logger is not null)
                {
                    RecordFailed(logger, typeof(T).Name, string.Join(',', values), exception);
                }
            }
        }

        return new BatchResult(keys.Count, removed, keys.Count - removed - gone);
    }
}
