using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Eolent.Kernel.Load;

/// <summary>
/// The key of a migration (spec/load.md section 8.2): the ids of loaded records are derived with it, so the same old record gets the same id in every load, and nobody can work an id out from an old number.
/// It is kept by the owner and never stored: the database holds its fingerprint only. The key is not readable from this object, and its text form says nothing.
/// </summary>
public sealed class LoadKey
{
    /// <summary>The environment variable that holds the key, base64 of at least 32 random bytes.</summary>
    public const string EnvironmentVariable = "EOLENT_LOAD_KEY";

    private const int MinimumBytes = 32;

    private readonly byte[] _key;

    private LoadKey(byte[] key) => _key = key;

    /// <summary>The fingerprint of the key, which the load map stores.</summary>
    public string Fingerprint => Convert.ToHexStringLower(Hmac("eolent-load-key"));

    /// <summary>The key from its base64 text.</summary>
    /// <exception cref="LoadRefusedException">The text is not base64 of at least 32 bytes. The message does not repeat it.</exception>
    public static LoadKey FromBase64(string? text)
    {
        var bytes = new byte[(text?.Length ?? 0) * 3 / 4 + 3];
        return text is not null && Convert.TryFromBase64String(text.Trim(), bytes, out var length) && length >= MinimumBytes
            ? new LoadKey(bytes[..length])
            : throw new LoadRefusedException($"The load key in {EnvironmentVariable} is not base64 of at least {MinimumBytes} bytes.");
    }

    /// <summary>The key of <see cref="EnvironmentVariable"/>.</summary>
    public static LoadKey FromEnvironment() => FromBase64(Environment.GetEnvironmentVariable(EnvironmentVariable));

    /// <summary>
    /// The id of the record of <paramref name="entity"/> with the legacy identifier <paramref name="legacyId"/> in the tenant: a UUID of version 8. With <paramref name="further"/> above 0, the id of a further
    /// row that the create of that record makes, such as a line it adds by itself.
    /// </summary>
    public Guid IdOf(Guid tenantId, string entity, string legacyId, int further = 0)
    {
        var text = tenantId.ToString("D") + "\n" + entity + "\n" + legacyId;
        var hash = Hmac(further == 0 ? text : text + "\n" + further.ToString(CultureInfo.InvariantCulture));
        hash[6] = (byte)((hash[6] & 0x0f) | 0x80);
        hash[8] = (byte)((hash[8] & 0x3f) | 0x80);
        return new Guid(hash.AsSpan(0, 16), bigEndian: true);
    }

    /// <inheritdoc />
    public override string ToString() => nameof(LoadKey);

    private byte[] Hmac(string text) => HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(text));
}
