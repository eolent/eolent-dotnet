using System;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Kernel.Idempotency;

/// <summary>The stored result of a request that carried an <c>Idempotency-Key</c>: what a repeated request gets back.</summary>
/// <param name="Status">The HTTP status of the original response.</param>
/// <param name="ContentType">Its <c>Content-Type</c>, if it had a body.</param>
/// <param name="Location">Its <c>Location</c> header, if any.</param>
/// <param name="ETag">Its <c>ETag</c> header, if any.</param>
/// <param name="Body">Its body.</param>
public sealed record IdempotencyResponse(int Status, string? ContentType, string? Location, string? ETag, byte[] Body);

/// <summary>What is known about an idempotency key of the current caller in the current tenant.</summary>
/// <param name="RequestHash">The hash of the request that first used the key: method, path, query and body.</param>
/// <param name="Response">The stored response; null while the first request has not finished (or died before it stored it).</param>
public sealed record IdempotencyRecord(string RequestHash, IdempotencyResponse? Response);

/// <summary>
/// The store behind <c>Idempotency-Key</c> (spec/api-conventions.md section 7). A key belongs to a caller (the subject of the token) in a tenant. The claim on a key is saved in the same transaction as the work
/// of the request, so the work and the claim exist together or not at all; the response is stored when the request has finished.
/// </summary>
public interface IIdempotencyStore
{
    /// <summary>The record of a key that has not expired, or null.</summary>
    Task<IdempotencyRecord?> FindAsync(string subject, string key, CancellationToken cancellationToken);

    /// <summary>Claims the key for the request with <paramref name="requestHash"/>. The claim is saved by the next commit of the unit of work, with the changes of the request; nothing is saved if the request does not commit.</summary>
    void Claim(string subject, string key, string requestHash);

    /// <summary>
    /// Stores the response of the request that claimed the key, so repeated requests get it. Returns false, and stores nothing, when the key was not claimed: the handler did not save its work with the unit of work, so the key is not protected.
    /// </summary>
    Task<bool> CompleteAsync(string subject, string key, IdempotencyResponse response, CancellationToken cancellationToken);

    /// <summary>
    /// As <see cref="CompleteAsync(string, string, IdempotencyResponse, CancellationToken)"/>, keeping the response for <paramref name="keep"/> instead of the default 24 hours: incoming webhooks keep a
    /// sender's event id at least 7 days (spec/events.md section 10). A store that cannot keep a response for a given time throws, so the 7 days are never cut short silently.
    /// </summary>
    Task<bool> CompleteAsync(string subject, string key, IdempotencyResponse response, TimeSpan keep, CancellationToken cancellationToken)
        => throw new NotSupportedException("This idempotency store cannot keep a response for a given time, which incoming webhooks need (7 days).");

    /// <summary>Whether <see cref="CompleteAsync(string, string, IdempotencyResponse, TimeSpan, CancellationToken)"/> keeps a response for the time given. Incoming webhooks refuse a store that cannot, before any work is done.</summary>
    bool KeepsResponsesForAGivenTime => false;

    /// <summary>
    /// Releases a key whose claim was committed but whose request did not end in a success, so that a repeated request runs again (errors are not stored). The work that was committed is not undone. Does nothing for a key this request did not commit.
    /// </summary>
    Task ReleaseAsync(string subject, string key, CancellationToken cancellationToken);
}

/// <summary>Thrown by the unit of work when the commit of a request that claimed a key lost the race against another request with the same key: the work was not done, and the filter answers from the winner.</summary>
public sealed class IdempotencyConflictException : Exception
{
    /// <summary>Creates the exception.</summary>
    public IdempotencyConflictException()
        : base("Another request claimed the same idempotency key first.")
    {
    }

    /// <summary>Creates the exception.</summary>
    public IdempotencyConflictException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception.</summary>
    public IdempotencyConflictException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Limits of idempotency keys.</summary>
public static class IdempotencyLimits
{
    /// <summary>The longest key.</summary>
    public const int MaxKeyLength = 255;

    /// <summary>The largest response body that is stored. A larger response is not stored: the key is released and a repeated request runs again.</summary>
    public const int MaxStoredBodyBytes = 256 * 1024;

    /// <summary>How long a claim lasts while the request has not finished.</summary>
    public static readonly TimeSpan ClaimLifetime = TimeSpan.FromMinutes(5);

    /// <summary>How long a stored response is kept.</summary>
    public static readonly TimeSpan ResponseLifetime = TimeSpan.FromHours(24);
}
