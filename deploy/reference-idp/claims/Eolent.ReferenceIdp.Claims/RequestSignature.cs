using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Eolent.ReferenceIdp.Claims;

/// <summary>
/// The signature ZITADEL puts on a call to an action target: the header <c>Zitadel-Signature: t=&lt;unix seconds&gt;,v1=&lt;hex&gt;</c>, an HMAC-SHA256 with the target's signing key over <c>"&lt;t&gt;." + body</c>.
/// An unsigned, wrongly signed or stale call is refused, because an open endpoint would let anyone mint a tenant id.
/// </summary>
internal static class RequestSignature
{
    /// <summary>How far the time of the signature may be from now (both directions).</summary>
    public static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(5);

    /// <summary>Computes the <c>v1</c> value for a time and a body.</summary>
    public static string Sign(string key, long unixSeconds, ReadOnlySpan<byte> body)
    {
        var prefix = Encoding.UTF8.GetBytes(unixSeconds.ToString(CultureInfo.InvariantCulture) + ".");
        var message = new byte[prefix.Length + body.Length];
        prefix.CopyTo(message, 0);
        body.CopyTo(message.AsSpan(prefix.Length));
        return Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), message));
    }

    /// <summary>True when the header is well formed, fresh and carries the signature of this body made with this key.</summary>
    public static bool IsValid(string key, string? header, ReadOnlySpan<byte> body, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(header))
        {
            return false;
        }

        long? time = null;
        string? signature = null;
        foreach (var part in header.Split(','))
        {
            var pair = part.Split('=', 2);
            if (pair.Length != 2)
            {
                return false;
            }

            var name = pair[0].Trim();
            var value = pair[1].Trim();
            if (name == "t" && long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
            {
                time = seconds;
            }
            else if (name == "v1")
            {
                signature = value;
            }
        }

        if (time is null || signature is null)
        {
            return false;
        }

        var age = now - DateTimeOffset.FromUnixTimeSeconds(time.Value);
        if (age.Duration() > Tolerance)
        {
            return false;
        }

        var expected = Encoding.ASCII.GetBytes(Sign(key, time.Value, body));
        var given = Encoding.ASCII.GetBytes(signature.ToLowerInvariant());
        return CryptographicOperations.FixedTimeEquals(expected, given);
    }
}
