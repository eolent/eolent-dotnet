using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Eolent.Kernel.Data;

/// <summary>What a pass over a secret column found.</summary>
/// <param name="Rewritten">Values written again under the record purpose with the current key.</param>
/// <param name="Unreadable">Values that no purpose can read; they are left as they are.</param>
public sealed record SecretColumnResult(int Rewritten, int Unreadable);

/// <summary>The values of a secret column that are not yet on the record purpose, over all tenants.</summary>
/// <param name="Legacy">Values only a legacy purpose can read.</param>
/// <param name="Unreadable">Values no purpose can read.</param>
public sealed record SecretColumnCount(int Legacy, int Unreadable);

/// <summary>
/// Reads and rewrites the rows of registered <see cref="SecretColumn"/>s (spec/settings.md section 2a). Rows are paged by their id, at most the batch size at a time, so memory stays small however many
/// there are, and a run that stops can be repeated: a rewritten row is left alone next time. A value is written only if it is still the one that was read, so a rotation made meanwhile wins, and the
/// row's version does not change, since its value did not.
/// </summary>
public sealed partial class SecretColumnRows
{
    private readonly EolentDbContext _context;
    private readonly RecordSecret _secrets;
    private readonly ILogger<SecretColumnRows> _logger;

    /// <summary>Creates the service.</summary>
    public SecretColumnRows(EolentDbContext context, RecordSecret secrets, ILogger<SecretColumnRows> logger)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(logger);
        _context = context;
        _secrets = secrets;
        _logger = logger;
    }

    /// <summary>
    /// Rewrites every value of <paramref name="column"/> that is on a legacy purpose or an old key. For a tenant-scoped column it works on the current tenant's rows only.
    /// </summary>
    public Task<SecretColumnResult> ReencryptAsync(SecretColumn column, int batchSize, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(column);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        return (Task<SecretColumnResult>)Invoke(nameof(ReencryptRowsAsync), column, batchSize, cancellationToken);
    }

    /// <summary>Counts the values of <paramref name="column"/> of every tenant that are not on the record purpose. It changes nothing.</summary>
    public Task<SecretColumnCount> CountLegacyAsync(SecretColumn column, int batchSize, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(column);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        return (Task<SecretColumnCount>)Invoke(nameof(CountRowsAsync), column, batchSize, cancellationToken);
    }

    private object Invoke(string method, SecretColumn column, int batchSize, CancellationToken cancellationToken)
    {
        var (type, id) = Map(column);
        return typeof(SecretColumnRows).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!
            .MakeGenericMethod(type)
            .Invoke(this, BindingFlags.DoNotWrapExceptions, null, [column, id, batchSize, cancellationToken], null)!;
    }

    // The mapped class of the column's table and its id property. A registration that disagrees with the model is a programming error and says so.
    private (Type Type, string IdProperty) Map(SecretColumn column)
    {
        var entity = _context.Model.GetEntityTypes().FirstOrDefault(t => string.Equals(t.GetTableName(), column.Table, StringComparison.Ordinal))
            ?? throw Wrong(column, "no entity is mapped to its table");
        var table = StoreObjectIdentifier.Table(column.Table, entity.GetSchema());
        var id = entity.GetProperties().FirstOrDefault(p => string.Equals(p.GetColumnName(table), column.IdColumn, StringComparison.Ordinal));
        if (id?.ClrType != typeof(Guid))
        {
            throw Wrong(column, "its id column is not a Guid property of the entity");
        }

        if (entity.FindProperty(column.Property)?.ClrType != typeof(string))
        {
            throw Wrong(column, "its property is not a mapped string property of the entity");
        }

        return typeof(ITenantScoped).IsAssignableFrom(entity.ClrType) == column.TenantScoped
            ? (entity.ClrType, id.Name)
            : throw Wrong(column, "it disagrees with the entity about being tenant-scoped");
    }

    private static InvalidOperationException Wrong(SecretColumn column, string why)
        => new($"The secret column {column.Module}.{column.Entity}.{column.Property} ({column.Table}) cannot be used: {why}.");

    private async Task<SecretColumnResult> ReencryptRowsAsync<TEntity>(SecretColumn column, string idProperty, int batchSize, CancellationToken cancellationToken)
        where TEntity : class
    {
        var rewritten = 0;
        var unreadable = 0;
        await foreach (var (id, text) in PagesAsync<TEntity>(_context.Set<TEntity>(), column, idProperty, batchSize, cancellationToken).ConfigureAwait(false))
        {
            var reading = _secrets.Read(column, id, text);
            if (reading is null)
            {
                unreadable++;
                LogUnreadable(column.Module, column.Entity, column.Property, id);
            }
            else if (reading.NeedsReencryption
                && await ReplaceAsync<TEntity>(column.Property, idProperty, id, text, _secrets.Protect(column, id, reading.Value), cancellationToken).ConfigureAwait(false))
            {
                rewritten++;
            }
        }

        return new SecretColumnResult(rewritten, unreadable);
    }

    private async Task<SecretColumnCount> CountRowsAsync<TEntity>(SecretColumn column, string idProperty, int batchSize, CancellationToken cancellationToken)
        where TEntity : class
    {
        var legacy = 0;
        var unreadable = 0;
        // Every tenant, suspended ones too: the count is the evidence for removing a legacy purpose, so it must not miss a row. Only ids and protected texts are read, and only numbers leave.
        var all = _context.Set<TEntity>().IgnoreQueryFilters();
        await foreach (var (id, text) in PagesAsync(all, column, idProperty, batchSize, cancellationToken).ConfigureAwait(false))
        {
            var reading = _secrets.Read(column, id, text);
            legacy += reading is { Legacy: true } ? 1 : 0;
            unreadable += reading is null ? 1 : 0;
        }

        return new SecretColumnCount(legacy, unreadable);
    }

    // Keyset paging on the id: each page starts after the last id seen, in the database's order.
    private static async IAsyncEnumerable<(Guid Id, string Text)> PagesAsync<TEntity>(IQueryable<TEntity> rows, SecretColumn column, string idProperty, int batchSize, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        where TEntity : class
    {
        var property = column.Property;
        var filled = rows.AsNoTracking().Where(e => EF.Property<string?>(e, property) != null && EF.Property<string?>(e, property) != string.Empty);
        Guid? last = null;
        while (true)
        {
            var query = filled;
            if (last is { } after)
            {
                query = query.Where(e => EF.Property<Guid>(e, idProperty).CompareTo(after) > 0);
            }

            var page = await query.OrderBy(e => EF.Property<Guid>(e, idProperty))
                .Take(batchSize)
                .Select(e => new { Id = EF.Property<Guid>(e, idProperty), Text = EF.Property<string>(e, property) })
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var row in page)
            {
                yield return (row.Id, row.Text);
            }

            if (page.Count < batchSize)
            {
                yield break;
            }

            last = page[^1].Id;
        }
    }

    private async Task<bool> ReplaceAsync<TEntity>(string property, string idProperty, Guid id, string old, string replacement, CancellationToken cancellationToken)
        where TEntity : class
    {
        var row = _context.Set<TEntity>().Where(e => EF.Property<Guid>(e, idProperty) == id && EF.Property<string>(e, property) == old);
        if (_context.Database.IsRelational())
        {
            return await row.ExecuteUpdateAsync(s => s.SetProperty(e => EF.Property<string>(e, property), replacement), cancellationToken).ConfigureAwait(false) > 0;
        }

        // The in-memory provider of tests has no set-based update.
        var tracked = await row.FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (tracked is null)
        {
            return false;
        }

        // SaveChanges writes everything the context tracks. The caller is a job with a scope of its own, which tracks nothing else.
        var entry = _context.Entry(tracked);
        entry.Property(property).CurrentValue = replacement;
        await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        entry.State = EntityState.Detached;
        return true;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The secret {Module}.{Entity}.{Property} of record {RecordId} cannot be decrypted; it is left as it is")]
    private partial void LogUnreadable(string module, string entity, string property, Guid recordId);
}

/// <summary>
/// Warns at start-up while any registered secret column still holds values on a legacy purpose: a release that removes the legacy fallback must not be installed while it does. It never stops the
/// host; a database that cannot be read yet is logged and skipped. It runs in the background and decrypts every row of each column that has a legacy purpose, because only decrypting tells which purpose a
/// value is on; the cost ends when the column's legacy purposes are removed.
/// </summary>
public sealed partial class LegacySecretCheck(IServiceScopeFactory scopes, IEnumerable<SecretColumn> columns, ILogger<LegacySecretCheck> logger) : BackgroundService
{
    private const int Batch = 200;

    /// <summary>Runs the check once.</summary>
    public async Task CheckAsync(CancellationToken cancellationToken)
    {
        foreach (var column in columns.Where(static c => c.LegacyPurposes is { Count: > 0 }))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var services = scope.ServiceProvider;
                if (services.GetService<ISecretProtector>() is null)
                {
                    return;
                }

                var count = await ActivatorUtilities.CreateInstance<SecretColumnRows>(services).CountLegacyAsync(column, Batch, cancellationToken).ConfigureAwait(false);
                if (count.Legacy > 0)
                {
                    LogLegacy(count.Legacy, column.Module, column.Entity, column.Property);
                }

                if (count.Unreadable > 0)
                {
                    LogUnreadable(count.Unreadable, column.Module, column.Entity, column.Property);
                }
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                LogFailed(exception, column.Module, column.Entity, column.Property);
            }
        }
    }

    /// <inheritdoc />
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => CheckAsync(stoppingToken);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Count} values of the secret {Module}.{Entity}.{Property} are still on a legacy purpose; the re-encryption jobs of the settings module rewrite them. Do not upgrade past the release that removes the legacy purpose until this is zero")]
    private partial void LogLegacy(int count, string module, string entity, string property);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Count} values of the secret {Module}.{Entity}.{Property} cannot be decrypted")]
    private partial void LogUnreadable(int count, string module, string entity, string property);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The legacy-purpose values of the secret {Module}.{Entity}.{Property} could not be counted")]
    private partial void LogFailed(Exception exception, string module, string entity, string property);
}
