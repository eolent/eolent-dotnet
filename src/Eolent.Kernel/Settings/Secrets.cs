using System;

namespace Eolent.Kernel.Settings;

/// <summary>
/// Encrypts and decrypts secret values before they are stored (spec/settings.md section 2, ADR 0020): the values of secret settings and the signing secrets of webhook subscriptions.
/// The host registers the implementation with <c>AddEolentDataProtection</c> (Eolent.Kernel.AspNetCore), over ASP.NET Core Data Protection and its key ring. No member puts a value,
/// plain or protected, into an exception message.
/// </summary>
public interface ISecretProtector
{
    /// <summary>The protected text of <paramref name="value"/> for <paramref name="purpose"/>, written with the current key of the key ring.</summary>
    string Protect(string purpose, string value);

    /// <summary>
    /// Decrypts <paramref name="protectedValue"/>. False when it cannot be read: its key is not in the key ring, the text is damaged, or it was protected for another purpose.
    /// <paramref name="needsReencryption"/> is true when it was written with a key that is no longer the current one, so the re-encryption job should write it again.
    /// </summary>
    bool TryUnprotect(string purpose, string protectedValue, out string value, out bool needsReencryption);
}

/// <summary>
/// Registered by a module that stores secrets of its own besides secret settings (the webhooks module keeps the signing secrets of its subscriptions): a Production host with such a module
/// refuses to start without a kept key ring, as one with a secret setting does. <paramref name="Module"/> names it in the message.
/// </summary>
/// <param name="Module">The module that stores secrets.</param>
public sealed record SecretStorage(string Module);

/// <summary>The purposes secrets are protected for: a value protected for one purpose cannot be read for another.</summary>
public static class SecretPurposes
{
    /// <summary>The purpose of a secret setting's value: the setting's name, so the value of one setting never decrypts as another's.</summary>
    public static string Setting(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return "Setting:" + name;
    }

    /// <summary>
    /// The purpose of a secret that belongs to a record (spec/settings.md section 2a, ADR 0026): it names the module, the entity, the property and the record's id, so a value written for one row
    /// does not decrypt for another row or another property.
    /// </summary>
    public static string Record(string module, string entity, string property, Guid id)
    {
        ArgumentException.ThrowIfNullOrEmpty(module);
        ArgumentException.ThrowIfNullOrEmpty(entity);
        ArgumentException.ThrowIfNullOrEmpty(property);
        return $"Record:{module}.{entity}.{property}:{id:D}";
    }

    /// <summary>
    /// The one purpose every webhook subscription secret was protected for before ADR 0026. It is only read, as a legacy purpose, until the re-encryption job has rewritten every row under
    /// <see cref="Record"/>.
    /// </summary>
    public const string WebhookSubscription = "Webhooks.Subscription";
}
