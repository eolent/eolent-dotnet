using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Settings;
using Eolent.Mail.Domain;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Eolent.Mail.Application;

/// <summary>The settings of the Mail module's delivery (configuration section <c>Mail</c>, through <c>services.Configure</c> of the host or the module's constructor).</summary>
public sealed class MailOptions
{
    /// <summary>How long the dispatcher waits between rounds.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>The limit of one delivery attempt (connect, STARTTLS, login, send).</summary>
    public TimeSpan SendTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The wait after the first failed attempt; it doubles.</summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The longest wait between attempts.</summary>
    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromHours(1);

    /// <summary>A message whose attempts failed this many times ends as failed.</summary>
    public int MaxAttempts { get; set; } = 10;

    /// <summary>How many messages are sent at once.</summary>
    public int MaxConcurrentSends { get; set; } = 4;

    /// <summary>How long a message row (and so its key) is kept after it ended; at least 7 days, the time a key is kept (spec/mail.md section 3).</summary>
    public TimeSpan Retention { get; set; } = TimeSpan.FromDays(30);

    /// <summary>
    /// Whether the relay's certificate is checked for revocation (MailKit's default, on). Turn it off only for a relay on a private network whose certificate comes from an authority of its own, which publishes no
    /// revocation list: the chain, the name and the authority are still checked, and the transport is still required to be STARTTLS.
    /// </summary>
    public bool CheckCertificateRevocation { get; set; } = true;

    /// <summary>Throws when a value is not allowed.</summary>
    public void Validate()
    {
        if (Retention < TimeSpan.FromDays(7))
        {
            throw new InvalidOperationException("Mail:Retention must be at least 7 days: a key is kept at least that long.");
        }

        if (PollInterval <= TimeSpan.Zero || SendTimeout <= TimeSpan.Zero || RetryDelay <= TimeSpan.Zero || MaxRetryDelay < RetryDelay || MaxAttempts < 1 || MaxConcurrentSends < 1)
        {
            throw new InvalidOperationException("The Mail settings need positive intervals, a maximum retry delay at least the first, at least one attempt and at least one send at once.");
        }
    }
}

/// <summary>The names of the module's settings (spec/mail.md section 2).</summary>
public static class MailSettings
{
    /// <summary>The relay's host; empty means mail is off.</summary>
    public const string Host = "Mail.Smtp.Host";

    /// <summary>The relay's port.</summary>
    public const string Port = "Mail.Smtp.Port";

    /// <summary><c>starttls</c> or <c>none</c>.</summary>
    public const string Security = "Mail.Smtp.Security";

    /// <summary>The login.</summary>
    public const string User = "Mail.Smtp.User";

    /// <summary>The secret setting that holds the password.</summary>
    public const string Password = "Mail.Smtp.Password";

    /// <summary>The <c>From</c> address.</summary>
    public const string SenderAddress = "Mail.Sender.Address";

    /// <summary>The display name of <c>From</c>.</summary>
    public const string SenderName = "Mail.Sender.Name";

    /// <summary>The domains in which a tenant may set its own sender address.</summary>
    public const string TenantDomains = "Mail.Sender.TenantDomains";
}

/// <summary>How the relay is reached.</summary>
/// <param name="Host">The relay's host.</param>
/// <param name="Port">The port.</param>
/// <param name="StartTls">True for STARTTLS; false for an unencrypted connection (development only).</param>
/// <param name="User">The login, or null.</param>
/// <param name="Password">The password, or null.</param>
public sealed record SmtpSettings(string Host, int Port, bool StartTls, string? User, string? Password)
{
    /// <inheritdoc />
    public override string ToString() => $"{Host}:{Port.ToString(CultureInfo.InvariantCulture)}";
}

/// <summary>A message ready for the transport.</summary>
/// <param name="MessageId">The <c>Message-Id</c> without angle brackets.</param>
/// <param name="FromAddress">The sender address.</param>
/// <param name="FromName">The sender's display name, or null.</param>
/// <param name="To">The recipients.</param>
/// <param name="Subject">The subject.</param>
/// <param name="Text">The plain-text body.</param>
/// <param name="Html">The HTML body, or null.</param>
/// <param name="ReplyTo">The reply-to address, or null.</param>
/// <param name="Cc">The copies, shown in the <c>Cc</c> header.</param>
/// <param name="Bcc">The blind copies: recipients of the transfer, written to no header.</param>
/// <param name="Attachments">The attachments.</param>
public sealed record OutgoingMail(string MessageId, string FromAddress, string? FromName, IReadOnlyList<string> To, string Subject, string Text, string? Html, string? ReplyTo, IReadOnlyList<string>? Cc = null, IReadOnlyList<string>? Bcc = null, IReadOnlyList<Eolent.Kernel.Mail.MailAttachment>? Attachments = null);

/// <summary>The outcome of one delivery attempt.</summary>
/// <param name="Sent">True when the relay accepted the message.</param>
/// <param name="Permanent">True when trying again cannot help.</param>
/// <param name="Reason">A code of <see cref="MailFailure"/> when it was not sent.</param>
public sealed record MailSendResult(bool Sent, bool Permanent, string? Reason)
{
    /// <summary>The relay accepted the message.</summary>
    public static MailSendResult Ok { get; } = new(true, false, null);

    /// <summary>A failure that may pass.</summary>
    public static MailSendResult Temporary(string reason) => new(false, false, reason);

    /// <summary>A failure that will not pass.</summary>
    public static MailSendResult Permanently(string reason) => new(false, true, reason);
}

/// <summary>Sends one message to the relay: the only code of the module that opens an SMTP connection (ADR 0027 rule R1).</summary>
public interface IMailTransport
{
    /// <summary>Delivers <paramref name="mail"/> through <paramref name="smtp"/>. It never throws for a delivery failure and never puts an address, subject or body into an exception message or a log.</summary>
    Task<MailSendResult> SendAsync(OutgoingMail mail, SmtpSettings smtp, CancellationToken cancellationToken);
}

/// <summary>The settings that apply to one message: the relay and the sender.</summary>
/// <param name="Smtp">The relay.</param>
/// <param name="FromAddress">The sender address.</param>
/// <param name="FromName">The sender name, or null.</param>
public sealed record ResolvedMail(SmtpSettings Smtp, string FromAddress, string? FromName);

/// <summary>
/// A development relay that stands in for the operator's settings while <c>Mail.Smtp.Host</c> is empty (configuration section <c>Mail:DevRelay</c>, honoured only in the Development environment): a mail catcher
/// on a host and port, no encryption, and a sender address that applies when no valid <c>Mail.Sender.Address</c> is set. An operator's own <c>Mail.Smtp.Host</c> always wins, and in any other environment it is ignored.
/// </summary>
/// <param name="Host">The catcher's host; empty means no development relay.</param>
/// <param name="Port">The catcher's SMTP port.</param>
/// <param name="SenderAddress">The <c>From</c> address used while no sender setting is set.</param>
public sealed record MailDevelopmentRelay(string Host, int Port, string SenderAddress)
{
    /// <summary>The sender used when the configuration names none; <c>.test</c> is never deliverable.</summary>
    public const string DefaultSenderAddress = "noreply@example.test";

    /// <summary>No development relay.</summary>
    public static MailDevelopmentRelay Off { get; } = new(string.Empty, 0, DefaultSenderAddress);

    /// <summary>Whether a catcher is configured.</summary>
    public bool IsOn => Host.Length > 0 && Port is > 0 and <= 65535;
}

/// <summary>Reads the module's settings for a tenant (or for the host) and applies the rules of spec/mail.md section 2.</summary>
public sealed partial class MailSettingsResolver(ISettings settings, IHostEnvironment environment, ILogger<MailSettingsResolver> logger, MailDevelopmentRelay? developmentRelay = null)
{
    /// <summary>The settings for <paramref name="tenantId"/>, or the failure reason when mail cannot be sent.</summary>
    public async Task<(ResolvedMail? Mail, string? Failure)> ResolveAsync(Guid? tenantId, CancellationToken cancellationToken)
    {
        var global = SettingContext.Global;
        var host = (await settings.GetAsync<string>(MailSettings.Host, global, cancellationToken).ConfigureAwait(false)).Trim();
        if (host.Length == 0)
        {
            return developmentRelay is { IsOn: true } relay && environment.IsDevelopment()
                ? await ResolveDevelopmentAsync(relay, tenantId, cancellationToken).ConfigureAwait(false)
                : (null, MailFailure.NotConfigured);
        }

        var security = (await settings.GetAsync<string>(MailSettings.Security, global, cancellationToken).ConfigureAwait(false)).Trim().ToLowerInvariant();
        if (security is not ("starttls" or "none") || (security == "none" && !environment.IsDevelopment()))
        {
            return (null, MailFailure.TlsRequired);
        }

        var port = await settings.GetAsync<int>(MailSettings.Port, global, cancellationToken).ConfigureAwait(false);
        var user = (await settings.GetAsync<string>(MailSettings.User, global, cancellationToken).ConfigureAwait(false)).Trim();
        var password = user.Length == 0 ? null : await settings.GetAsync<string>(MailSettings.Password, global, cancellationToken).ConfigureAwait(false);

        var (address, name) = await SelectSenderAsync(tenantId, global, cancellationToken).ConfigureAwait(false);

        if (!Eolent.Kernel.Mail.MailLimits.IsAddress(address))
        {
            return (null, MailFailure.NotConfigured);
        }

        return (new ResolvedMail(new SmtpSettings(host, port, security == "starttls", user.Length == 0 ? null : user, password), address, name.Length == 0 ? null : name), null);
    }

    // The sender of a message: the tenant's own address when it is in a domain of Mail.Sender.TenantDomains, else the global one. Both the operator's relay and the development relay use it.
    private async Task<(string Address, string Name)> SelectSenderAsync(Guid? tenantId, SettingContext global, CancellationToken cancellationToken)
    {
        var tenant = tenantId is { } id ? new SettingContext(id) : global;
        var address = (await settings.GetAsync<string>(MailSettings.SenderAddress, tenant, cancellationToken).ConfigureAwait(false)).Trim();
        var name = (await settings.GetAsync<string>(MailSettings.SenderName, tenant, cancellationToken).ConfigureAwait(false)).Trim();
        if (tenantId is { } tenantGuid && !await TenantMayUseAsync(address, global, cancellationToken).ConfigureAwait(false) && address.Length > 0)
        {
            // The tenant's own address is outside the operator's list, or the list is empty: the global value applies.
            var fromGlobal = (await settings.GetStringAtLevelAsync(MailSettings.SenderAddress, SettingLevel.Global, global, cancellationToken).ConfigureAwait(false) ?? string.Empty).Trim();
            if (fromGlobal != address)
            {
                LogTenantSenderIgnored(tenantGuid);
                address = fromGlobal;
                name = (await settings.GetStringAtLevelAsync(MailSettings.SenderName, SettingLevel.Global, global, cancellationToken).ConfigureAwait(false) ?? string.Empty).Trim();
            }
        }

        return (address, name);
    }

    // Mail.Smtp.Host is empty in a Development host that names a catcher (Mail:DevRelay): deliver to it, from the settings' sender when there is a valid one, else from the relay's sender address.
    private async Task<(ResolvedMail? Mail, string? Failure)> ResolveDevelopmentAsync(MailDevelopmentRelay relay, Guid? tenantId, CancellationToken cancellationToken)
    {
        var (address, name) = await SelectSenderAsync(tenantId, SettingContext.Global, cancellationToken).ConfigureAwait(false);
        if (!Eolent.Kernel.Mail.MailLimits.IsAddress(address))
        {
            address = relay.SenderAddress;
        }

        return Eolent.Kernel.Mail.MailLimits.IsAddress(address)
            ? (new ResolvedMail(new SmtpSettings(relay.Host, relay.Port, false, null, null), address, name.Length == 0 ? null : name), null)
            : (null, MailFailure.NotConfigured);
    }

    private async Task<bool> TenantMayUseAsync(string address, SettingContext global, CancellationToken cancellationToken)
    {
        var at = address.LastIndexOf('@');
        if (at < 0)
        {
            return false;
        }

        var domain = address[(at + 1)..];
        var allowed = await settings.GetAsync<string>(MailSettings.TenantDomains, global, cancellationToken).ConfigureAwait(false);
        return allowed.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Any(d => string.Equals(d, domain, StringComparison.OrdinalIgnoreCase));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The sender address that tenant {TenantId} set (Mail.Sender.Address) is not in a domain of Mail.Sender.TenantDomains and is ignored")]
    private partial void LogTenantSenderIgnored(Guid tenantId);
}

/// <summary>The <c>Message-Id</c> of a queued message: a one-way hash of the tenant and the key, so the key never reaches a header and a repeat is the same message.</summary>
public static class MessageIds
{
    /// <summary>The id, without angle brackets, for a message queued under <paramref name="key"/> in <paramref name="tenantKey"/> (the nil UUID for the host) and sent from <paramref name="fromAddress"/>.</summary>
    public static string For(Guid tenantKey, string key, string fromAddress)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(fromAddress);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(tenantKey.ToString("N", CultureInfo.InvariantCulture) + "|" + key));
        var domain = fromAddress[(fromAddress.LastIndexOf('@') + 1)..];
        return Convert.ToHexStringLower(hash.AsSpan(0, 16)) + "@" + domain;
    }
}

/// <summary>Removes finished messages for <see cref="PruneMessagesJob"/>.</summary>
public interface IMailPruner
{
    /// <summary>Deletes at most <paramref name="batchSize"/> messages that ended before <paramref name="before"/>; returns how many.</summary>
    Task<int> PruneAsync(DateTimeOffset before, int batchSize, CancellationToken cancellationToken);
}

/// <summary><c>Mail.Messages.Prune</c> (host, daily): removes messages that ended longer ago than <see cref="MailOptions.Retention"/>, in batches. Safe to repeat.</summary>
public sealed class PruneMessagesJob(IMailPruner pruner, MailOptions options, TimeProvider time) : IJob
{
    /// <summary>The job's manifest name.</summary>
    public const string Name = "Mail.Messages.Prune";

    private const int Batch = 1000;

    /// <inheritdoc />
    public async Task RunAsync(JobContext context, CancellationToken cancellationToken)
    {
        var before = time.GetUtcNow() - options.Retention;
        while (await pruner.PruneAsync(before, Batch, cancellationToken).ConfigureAwait(false) == Batch)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
    }
}
