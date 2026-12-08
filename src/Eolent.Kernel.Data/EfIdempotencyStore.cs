using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Idempotency;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Kernel.Data;

/// <summary>
/// The idempotency store over an <see cref="EolentDbContext"/>. A claim is held in memory until the unit of work commits, which saves it in the same transaction as the work of the request
/// (so a request that did not commit leaves no claim); <see cref="CompleteAsync(string, string, IdempotencyResponse, CancellationToken)"/> then stores the response in a transaction of its own. Scoped: one per request, with the context of the request.
/// </summary>
/// <typeparam name="TContext">The application's context.</typeparam>
public sealed class EfIdempotencyStore<TContext> : IIdempotencyStore
    where TContext : EolentDbContext
{
    private readonly TContext _context;
    private readonly TimeProvider _time;
    private readonly List<IdempotencyRow> _claims = [];
    private readonly List<IdempotencyRow> _taken = [];
    private readonly HashSet<(string Subject, string Key)> _committed = [];

    /// <summary>Creates the store.</summary>
    public EfIdempotencyStore(TContext context, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(time);
        _context = context;
        _time = time;
    }

    /// <inheritdoc />
    public async Task<IdempotencyRecord?> FindAsync(string subject, string key, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var row = await _context.Set<IdempotencyRow>().AsNoTracking()
            .Where(r => r.Subject == subject && r.Key == key && r.ExpiresAt > now)
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        return new IdempotencyRecord(
            row.RequestHash,
            row.Completed ? new IdempotencyResponse(row.Status, row.ContentType, row.Location, row.ETag, row.Body ?? []) : null);
    }

    /// <inheritdoc />
    public void Claim(string subject, string key, string requestHash)
    {
        var now = _time.GetUtcNow();
        _claims.Add(new IdempotencyRow
        {
            Id = Guid.CreateVersion7(),
            Subject = subject,
            Key = key,
            RequestHash = requestHash,
            CreatedAt = now,
            ExpiresAt = now + IdempotencyLimits.ClaimLifetime,
        });
    }

    /// <inheritdoc />
    public bool KeepsResponsesForAGivenTime => true;

    /// <inheritdoc />
    public Task<bool> CompleteAsync(string subject, string key, IdempotencyResponse response, CancellationToken cancellationToken)
        => CompleteAsync(subject, key, response, IdempotencyLimits.ResponseLifetime, cancellationToken);

    /// <inheritdoc />
    public async Task<bool> CompleteAsync(string subject, string key, IdempotencyResponse response, TimeSpan keep, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (!_committed.Contains((subject, key)))
        {
            return false;
        }

        var row = await _context.Set<IdempotencyRow>().SingleOrDefaultAsync(r => r.Subject == subject && r.Key == key, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return false;
        }

        if (response.Body.Length > IdempotencyLimits.MaxStoredBodyBytes)
        {
            // Too large to keep: the key is released, and a repeated request runs again.
            _context.Remove(row);
        }
        else
        {
            row.Completed = true;
            row.Status = response.Status;
            row.ContentType = response.ContentType;
            row.Location = response.Location;
            row.ETag = response.ETag;
            row.Body = response.Body;
            row.ExpiresAt = _time.GetUtcNow() + keep;
        }

        await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public async Task ReleaseAsync(string subject, string key, CancellationToken cancellationToken)
    {
        if (!_committed.Remove((subject, key)))
        {
            return;
        }

        var row = await _context.Set<IdempotencyRow>().SingleOrDefaultAsync(r => r.Subject == subject && r.Key == key && !r.Completed, cancellationToken).ConfigureAwait(false);
        if (row is not null)
        {
            _context.Remove(row);
            await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Records that the claims were saved with the work: only a request that committed its claim may complete or release the key.</summary>
    internal void MarkCommitted(IReadOnlyList<IdempotencyRow> claims)
    {
        foreach (var claim in claims)
        {
            _committed.Add((claim.Subject, claim.Key));
        }
    }

    /// <summary>Puts back the claims that a failed commit took and rolled back, for a repeated attempt of a serialisable use case: the attempt that succeeds must save them.</summary>
    internal void RestoreTakenClaims()
    {
        foreach (var claim in _taken)
        {
            // A claim saved by an earlier commit of the same attempt was rolled back with the transaction: it is not committed any more.
            _committed.Remove((claim.Subject, claim.Key));
        }

        _claims.AddRange(_taken);
        _taken.Clear();
    }

    /// <summary>The serialisable use case committed: the claims it took are final and a later repeat must not put them back.</summary>
    internal void ForgetTakenClaims() => _taken.Clear();

    /// <summary>
    /// The claims to save with the next commit; the unit of work adds them to the context and calls this once per commit. A row of the same key that has expired is removed in the same save,
    /// so that an old key can be used again and the unique index does not refuse the new claim.
    /// </summary>
    internal async Task<IReadOnlyList<IdempotencyRow>> TakeClaimsAsync(CancellationToken cancellationToken)
    {
        var claims = _claims.ToList();
        _claims.Clear();
        _taken.AddRange(claims);
        var now = _time.GetUtcNow();
        foreach (var claim in claims)
        {
            var expired = await _context.Set<IdempotencyRow>().Where(r => r.Subject == claim.Subject && r.Key == claim.Key && r.ExpiresAt <= now).ToListAsync(cancellationToken).ConfigureAwait(false);
            _context.RemoveRange(expired);
        }

        return claims;
    }

    /// <summary>Whether a live row for the key exists now (after a commit failed): another request won the race for it. An expired row is not a winner: the failed save may have rolled back its removal.</summary>
    internal async Task<bool> ExistsAsync(IdempotencyRow claim, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claim);
        var now = _time.GetUtcNow();
        return await _context.Set<IdempotencyRow>().AsNoTracking().AnyAsync(r => r.Subject == claim.Subject && r.Key == claim.Key && r.Id != claim.Id && r.ExpiresAt > now, cancellationToken).ConfigureAwait(false);
    }
}
