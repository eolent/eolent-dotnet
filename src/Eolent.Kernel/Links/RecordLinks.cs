using System;

namespace Eolent.Kernel.Links;

/// <summary>What <see cref="IRecordLinkSigner.Verify"/> found.</summary>
public enum RecordLinkStatus
{
    /// <summary>Genuine, for this purpose, and not yet expired.</summary>
    Valid,

    /// <summary>Genuine and for this purpose, but past its expiry: the caller may offer a fresh link to the address the record already holds.</summary>
    Expired,

    /// <summary>Not readable: damaged, made with a key that is gone, made for another purpose, or not a link at all. Nothing in it can be trusted, so no ids are returned.</summary>
    Invalid,
}

/// <summary>The result of checking a link token. <see cref="TenantId"/>, <see cref="RecordId"/> and <see cref="ExpiresAt"/> are set only when <see cref="Status"/> is <see cref="RecordLinkStatus.Valid"/> or <see cref="RecordLinkStatus.Expired"/>.</summary>
/// <param name="Status">The outcome.</param>
/// <param name="TenantId">The tenant the link names.</param>
/// <param name="RecordId">The one record the link opens.</param>
/// <param name="ExpiresAt">When the link stops opening the record.</param>
public sealed record RecordLink(RecordLinkStatus Status, Guid TenantId, Guid RecordId, DateTimeOffset ExpiresAt)
{
    /// <summary>The result for a token that cannot be read.</summary>
    public static RecordLink Invalid { get; } = new(RecordLinkStatus.Invalid, Guid.Empty, Guid.Empty, DateTimeOffset.MinValue);
}

/// <summary>
/// Signs and checks a link that opens <b>one record of one tenant</b> for a limited time, without a password or an account (the portal link of a helpdesk ticket, a shared file, a one-time
/// confirmation). The token names the tenant, the record and the expiry and nothing else: no name, no address, no other personal data, so it is safe to put in an address. It is signed and
/// encrypted with the host's key ring (<c>AddEolentDataProtection</c> in Eolent.Kernel.AspNetCore), so it cannot be changed or made up, and it is valid for one <b>purpose</b> only: a token made
/// for <c>helpdesk.ticket</c> never opens anything for another purpose. A token is not an authorisation by itself: the caller still decides what the holder may do with the record
/// (read it, answer it) and must give back nothing else of the tenant. A module that issues links should register a <c>SecretStorage</c> so a Production host refuses to start without a kept
/// key ring: links made before a restart would not open after it. No member puts a token into an exception message.
/// </summary>
public interface IRecordLinkSigner
{
    /// <summary>The longest lifetime a link may have, 366 days.</summary>
    public static readonly TimeSpan MaximumLifetime = TimeSpan.FromDays(366);

    /// <summary>A signed token that opens <paramref name="recordId"/> of <paramref name="tenantId"/> for <paramref name="lifetime"/>.</summary>
    /// <param name="purpose">What the link is for, such as <c>helpdesk.ticket</c>: the module and the kind of record. Required.</param>
    /// <param name="tenantId">The tenant of the record.</param>
    /// <param name="recordId">The record the link opens.</param>
    /// <param name="lifetime">How long the link works: more than zero and at most <see cref="MaximumLifetime"/>.</param>
    /// <returns>A URL-safe text.</returns>
    string Sign(string purpose, Guid tenantId, Guid recordId, TimeSpan lifetime);

    /// <summary>Checks <paramref name="token"/> for <paramref name="purpose"/>. It never throws for a bad token: a token that cannot be read is <see cref="RecordLinkStatus.Invalid"/>.</summary>
    /// <param name="purpose">The purpose the token must have been made for.</param>
    /// <param name="token">The text a caller received in an address.</param>
    /// <returns>The status and, for a genuine token, the tenant, the record and the expiry.</returns>
    RecordLink Verify(string purpose, string token);
}
