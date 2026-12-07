using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Text.Json;

namespace Eolent.Identity.Api;

/// <summary>
/// The groups claim of a validated token and its <c>iat</c> (hub <c>spec/tokens.md</c>), as assignments from groups need them. The claim must be an array of strings: the claims of a
/// <see cref="ClaimsPrincipal"/> cannot tell a lone string from an array of one, so the payload of the bearer token (already validated) is read when it is at hand, and the claims otherwise.
/// </summary>
/// <param name="Names">The groups, or null when the token has no groups claim (which changes nothing).</param>
/// <param name="IssuedAt">The <c>iat</c> of a token with groups, in seconds.</param>
/// <param name="Refused">Whether the token is refused: groups that are not an array of strings, or groups without an <c>iat</c> or in a token that lives too long.</param>
public sealed record TokenGroups(IReadOnlyList<string>? Names, long? IssuedAt, bool Refused)
{
    /// <summary>A token without the groups claim.</summary>
    public static TokenGroups Absent { get; } = new(null, null, false);

    private static TokenGroups Refuse { get; } = new(null, null, true);

    /// <summary>Reads the groups claim <paramref name="claim"/> of <paramref name="principal"/>, whose bearer token is <paramref name="authorization"/> (the header value, or null).</summary>
    public static TokenGroups Read(ClaimsPrincipal principal, string? authorization, string claim, TimeSpan maxLifetime)
    {
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentNullException.ThrowIfNull(claim);
        if (Payload(authorization) is { } payload)
        {
            using (payload)
            {
                var root = payload.RootElement;
                if (!root.TryGetProperty(claim, out var value))
                {
                    return Absent;
                }

                if (value.ValueKind != JsonValueKind.Array || value.EnumerateArray().Any(static item => item.ValueKind != JsonValueKind.String))
                {
                    return Refuse;
                }

                return Timed([.. value.EnumerateArray().Select(static item => item.GetString()!)], Seconds(root, "iat"), Seconds(root, "exp"), maxLifetime);
            }
        }

        var claims = principal.FindAll(claim).ToList();
        if (claims.Count == 0)
        {
            return Absent;
        }

        if (claims.Any(static c => c.ValueType != ClaimValueTypes.String))
        {
            return Refuse;
        }

        return Timed([.. claims.Select(static c => c.Value)], Seconds(principal.FindFirst("iat")?.Value), Seconds(principal.FindFirst("exp")?.Value), maxLifetime);
    }

    // A token that carries groups needs its iat and a short life: a removal from a group must reach the application within the token's lifetime.
    private static TokenGroups Timed(IReadOnlyList<string> names, long? issuedAt, long? expires, TimeSpan maxLifetime)
        => issuedAt is { } iat && expires is { } exp && exp - iat <= (long)maxLifetime.TotalSeconds ? new TokenGroups(names, iat, false) : Refuse;

    private static long? Seconds(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var seconds) ? seconds : null;

    private static long? Seconds(string? text) => long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) ? seconds : null;

    // The payload of a signed JWT (three parts); null for anything else, such as an encrypted token, whose claims are used instead.
    private static JsonDocument? Payload(string? authorization)
    {
        const string Bearer = "Bearer ";
        if (authorization is null || !authorization.StartsWith(Bearer, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var parts = authorization[Bearer.Length..].Trim().Split('.');
        if (parts.Length != 3)
        {
            return null;
        }

        try
        {
            var text = parts[1].Replace('-', '+').Replace('_', '/');
            text = text.PadRight(text.Length + ((4 - (text.Length % 4)) % 4), '=');
            return JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(text)));
        }
        catch (Exception failure) when (failure is FormatException or JsonException)
        {
            return null;
        }
    }
}
