using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Numbering;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Kernel.Data;

/// <summary>The administration of sequences over an <see cref="EolentDbContext"/>. Scoped, with the context of the request.</summary>
/// <typeparam name="TContext">The application's context.</typeparam>
public sealed class EfSequenceAdmin<TContext> : ISequenceAdmin
    where TContext : EolentDbContext
{
    private readonly TContext _context;

    /// <summary>Creates the administration.</summary>
    public EfSequenceAdmin(TContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    /// <inheritdoc />
    public async Task EnsureAsync(string key, long first, CancellationToken cancellationToken)
    {
        ValidateKey(key);
        var exists = await _context.Set<SequenceRow>().AnyAsync(r => r.Key == key, cancellationToken).ConfigureAwait(false)
            || _context.ChangeTracker.Entries<SequenceRow>().Any(e => e.State == EntityState.Added && e.Entity.Key == key);
        if (exists)
        {
            return;
        }

        // Two requests can find the series missing at the same moment (the first confirmation of a year): a tracked insert would fail for the second with a duplicate key. On the databases that have raw SQL
        // here, the row is inserted at once and only when it is not there, so both requests go on and the one that lost the race simply finds the row. The counter is untouched by the insert.
        var tenant = _context.CurrentTenantId;
        var provider = _context.Database.ProviderName ?? string.Empty;
        var id = Guid.CreateVersion7();
        var current = first - 1;
        if (provider.Contains("Npgsql", StringComparison.Ordinal))
        {
            await _context.Database.ExecuteSqlAsync($"INSERT INTO eolent_sequences (\"Id\", \"TenantId\", \"Key\", \"Current\") VALUES ({id}, {tenant}, {key}, {current}) ON CONFLICT (\"TenantId\", \"Key\") DO NOTHING", cancellationToken).ConfigureAwait(false);
        }
        else if (provider.Contains("SqlServer", StringComparison.Ordinal))
        {
            // One MERGE with HOLDLOCK: the check and the insert are one statement, so two first confirmations at the same time cannot both insert.
            await _context.Database.ExecuteSqlAsync($"MERGE eolent_sequences WITH (HOLDLOCK) AS t USING (SELECT {tenant} AS [TenantId], {key} AS [Key]) AS s ON t.[TenantId] = s.[TenantId] AND t.[Key] = s.[Key] WHEN NOT MATCHED THEN INSERT ([Id], [TenantId], [Key], [Current]) VALUES ({id}, s.[TenantId], s.[Key], {current});", cancellationToken).ConfigureAwait(false);
        }
        else
        {
            _context.Add(new SequenceRow { Id = id, Key = key, Current = current });
        }
    }

    /// <inheritdoc />
    public async Task RaiseAsync(string key, long last, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(last);
        ArgumentOutOfRangeException.ThrowIfEqual(last, long.MaxValue);
        var provider = _context.Database.ProviderName ?? string.Empty;
        var inMemory = provider.Contains("InMemory", StringComparison.Ordinal);
        if (!inMemory && !provider.Contains("Npgsql", StringComparison.Ordinal) && !provider.Contains("SqlServer", StringComparison.Ordinal))
        {
            throw new NotSupportedException($"A series cannot be raised with the database provider {provider}.");
        }

        await EnsureAsync(key, last + 1, cancellationToken).ConfigureAwait(false);
        if (inMemory)
        {
            // The databases write at once, so this does too.
            var row = _context.ChangeTracker.Entries<SequenceRow>().Select(static e => e.Entity).FirstOrDefault(r => r.Key == key)
                ?? await _context.Set<SequenceRow>().SingleAsync(r => r.Key == key, cancellationToken).ConfigureAwait(false);
            row.Current = Math.Max(row.Current, last);
            await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        // One statement, so a number that is being taken at the same moment cannot be lost.
        await _context.Set<SequenceRow>().Where(r => r.Key == key && r.Current < last).ExecuteUpdateAsync(set => set.SetProperty(r => r.Current, last), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<long?> LastAsync(string key, CancellationToken cancellationToken)
    {
        ValidateKey(key);
        var row = await _context.Set<SequenceRow>().AsNoTracking().SingleOrDefaultAsync(r => r.Key == key, cancellationToken).ConfigureAwait(false);
        return row?.Current;
    }

    internal static void ValidateKey(string key) => SequenceLimits.ValidateKey(key);
}

/// <summary>Takes the next counter of a series with one atomic statement per provider.</summary>
internal static class SequenceCounter
{
    /// <summary>
    /// Advances the series and returns the new counter. On PostgreSQL and SQL Server this is a single UPDATE that returns the new value and keeps the row locked until the transaction that runs it ends; a series that does not exist is an error.
    /// The caller runs it inside the transaction of the save.
    /// </summary>
    public static async Task<long> NextAsync(EolentDbContext context, Guid tenantId, string key, CancellationToken cancellationToken)
    {
        // A series created in this very unit of work is not in the database yet: its counter lives in the tracked row that is inserted with the save, so the next number is taken from it.
        var created = context.ChangeTracker.Entries<SequenceRow>().FirstOrDefault(e => e.State == EntityState.Added && e.Entity.Key == key);
        if (created is not null)
        {
            created.Entity.Current++;
            return created.Entity.Current;
        }

        var provider = context.Database.ProviderName ?? string.Empty;
        List<long> values;
        if (provider.Contains("Npgsql", StringComparison.Ordinal))
        {
            values = await context.Database.SqlQuery<long>($"UPDATE eolent_sequences SET \"Current\" = \"Current\" + 1 WHERE \"TenantId\" = {tenantId} AND \"Key\" = {key} RETURNING \"Current\" AS \"Value\"").ToListAsync(cancellationToken).ConfigureAwait(false);
        }
        else if (provider.Contains("SqlServer", StringComparison.Ordinal))
        {
            values = await context.Database.SqlQuery<long>($"UPDATE eolent_sequences SET [Current] = [Current] + 1 OUTPUT inserted.[Current] AS [Value] WHERE [TenantId] = {tenantId} AND [Key] = {key}").ToListAsync(cancellationToken).ConfigureAwait(false);
        }
        else if (provider.Contains("InMemory", StringComparison.Ordinal))
        {
            // The in-memory provider of the tests has no transactions or raw SQL: a tracked change that is saved with the entity, atomic with it. No lock, so only for tests.
            var row = await context.Set<SequenceRow>().SingleOrDefaultAsync(r => r.Key == key, cancellationToken).ConfigureAwait(false);
            if (row is null)
            {
                throw Missing(key);
            }

            row.Current++;
            return row.Current;
        }
        else
        {
            throw new NotSupportedException($"Gap-free sequences need a counter statement for the provider '{provider}'; PostgreSQL and SQL Server are supported.");
        }

        return values.Count == 1 ? values[0] : throw Missing(key);
    }

    private static InvalidOperationException Missing(string key)
        => new($"The sequence '{key}' does not exist for the current tenant. Create it with ISequenceAdmin.EnsureAsync, in the same unit of work that creates what owns it, before an entity asks for a number from it.");
}
