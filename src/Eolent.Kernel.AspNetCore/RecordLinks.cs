using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Eolent.Kernel.Links;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;

namespace Eolent.Kernel.AspNetCore;

/// <summary>The <see cref="IRecordLinkSigner"/> over ASP.NET Core Data Protection, one protector per purpose under <c>Eolent.RecordLinks.v1</c>, apart from the secrets' protectors.</summary>
internal sealed class DataProtectionRecordLinkSigner : IRecordLinkSigner
{
    private const string Root = "Eolent.RecordLinks.v1";
    private readonly IDataProtectionProvider _provider;
    private readonly TimeProvider _time;

    public DataProtectionRecordLinkSigner(IDataProtectionProvider provider, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        _provider = provider;
        _time = time ?? TimeProvider.System;
    }

    public string Sign(string purpose, Guid tenantId, Guid recordId, TimeSpan lifetime)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        if (tenantId == Guid.Empty || recordId == Guid.Empty)
        {
            throw new ArgumentException("A link names a tenant and a record.");
        }

        if (lifetime <= TimeSpan.Zero || lifetime > IRecordLinkSigner.MaximumLifetime)
        {
            throw new ArgumentOutOfRangeException(nameof(lifetime), "A link lives for more than zero and at most 366 days.");
        }

        var expires = _time.GetUtcNow().Add(lifetime).ToUnixTimeSeconds();
        var payload = string.Create(CultureInfo.InvariantCulture, $"{tenantId:N}.{recordId:N}.{expires}");
        return WebEncoders.Base64UrlEncode(_provider.CreateProtector(Root, purpose).Protect(Encoding.UTF8.GetBytes(payload)));
    }

    public RecordLink Verify(string purpose, string token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        if (string.IsNullOrEmpty(token))
        {
            return RecordLink.Invalid;
        }

        try
        {
            var plain = Encoding.UTF8.GetString(_provider.CreateProtector(Root, purpose).Unprotect(WebEncoders.Base64UrlDecode(token)));
            var parts = plain.Split('.');
            if (parts.Length != 3
                || !Guid.TryParseExact(parts[0], "N", out var tenant)
                || !Guid.TryParseExact(parts[1], "N", out var record)
                || !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
            {
                return RecordLink.Invalid;
            }

            var expires = DateTimeOffset.FromUnixTimeSeconds(seconds);
            var status = _time.GetUtcNow() < expires ? RecordLinkStatus.Valid : RecordLinkStatus.Expired;
            return new RecordLink(status, tenant, record, expires);
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or ArgumentException)
        {
            // The message of the exception is not passed on: nothing about the token leaves this method.
            return RecordLink.Invalid;
        }
    }
}
