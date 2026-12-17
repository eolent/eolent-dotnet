using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;

namespace Eolent.Kernel.Mail;

/// <summary>An e-mail that a module queues (spec/mail.md section 1).</summary>
/// <param name="Key">1 to 255 visible ASCII characters, chosen by the caller; a second message with a key already used in the tenant queues nothing. It must not contain personal data.</param>
/// <param name="To">One to 50 plain <c>local@domain</c> addresses.</param>
/// <param name="Subject">Non-empty, at most 255 characters, no line break.</param>
/// <param name="Text">The plain-text body.</param>
/// <param name="Html">An optional HTML body.</param>
/// <param name="ReplyTo">An optional address.</param>
/// <param name="Cc">Optional addresses shown in the <c>Cc</c> header (ADR 0032). <c>To</c>, <c>Cc</c> and <c>Bcc</c> hold at most 50 addresses in all.</param>
/// <param name="Bcc">Optional blind-copy addresses: recipients of the transfer only, written to no header (ADR 0032).</param>
/// <param name="Attachments">Optional attachments: at most 5, together at most 10 MiB (ADR 0032). Held with the message and erased when it ends; never logged.</param>
public sealed record MailMessage(string Key, IReadOnlyList<string> To, string Subject, string Text, string? Html = null, string? ReplyTo = null, IReadOnlyList<string>? Cc = null, IReadOnlyList<string>? Bcc = null, IReadOnlyList<MailAttachment>? Attachments = null)
{
    /// <summary>Throws <c>400 Eolent.Validation</c> (one item per violation) when the message breaks a rule of spec/mail.md section 1.</summary>
    public void Validate()
    {
        var items = new List<ValidationItem>();
        if (string.IsNullOrEmpty(Key) || Key.Length > MailLimits.MaxKeyLength || Key.Any(static c => c is < '!' or > '~'))
        {
            items.Add(ValidationItem.Invalid("/key"));
        }

        var total = (To?.Count ?? 0) + (Cc?.Count ?? 0) + (Bcc?.Count ?? 0);
        if (To is null || To.Count < 1 || total > MailLimits.MaxRecipients)
        {
            items.Add(ValidationItem.Invalid("/to"));
        }
        else
        {
            ValidateAddresses(To, "/to", items);
        }

        if (Cc is not null && total <= MailLimits.MaxRecipients)
        {
            ValidateAddresses(Cc, "/cc", items);
        }

        if (Bcc is not null && total <= MailLimits.MaxRecipients)
        {
            ValidateAddresses(Bcc, "/bcc", items);
        }

        ValidateAttachments(items);

        if (string.IsNullOrWhiteSpace(Subject) || Subject.Length > MailLimits.MaxSubjectLength || Subject.AsSpan().ContainsAny('\r', '\n', '\0'))
        {
            items.Add(ValidationItem.Invalid("/subject"));
        }

        if (string.IsNullOrWhiteSpace(Text))
        {
            items.Add(ValidationItem.Required("/text"));
        }

        if (ReplyTo is not null && !MailLimits.IsAddress(ReplyTo))
        {
            items.Add(ValidationItem.Invalid("/replyTo"));
        }

        if (items.Count > 0)
        {
            throw new EolentValidationException(items);
        }
    }

    private static void ValidateAddresses(IReadOnlyList<string> addresses, string pointer, List<ValidationItem> items)
    {
        for (var i = 0; i < addresses.Count; i++)
        {
            if (!MailLimits.IsAddress(addresses[i]))
            {
                items.Add(ValidationItem.Invalid($"{pointer}/{i}"));
            }
        }
    }

    private void ValidateAttachments(List<ValidationItem> items)
    {
        if (Attachments is null)
        {
            return;
        }

        if (Attachments.Count > MailLimits.MaxAttachments)
        {
            items.Add(ValidationItem.Invalid("/attachments"));
            return;
        }

        long size = 0;
        for (var i = 0; i < Attachments.Count; i++)
        {
            var attachment = Attachments[i];
            if (attachment is null || !MailLimits.IsAttachmentName(attachment.Name) || !MailLimits.IsContentType(attachment.ContentType) || attachment.Content is null)
            {
                items.Add(ValidationItem.Invalid($"/attachments/{i}"));
                continue;
            }

            size += attachment.Content.Length;
        }

        if (size > MailLimits.MaxAttachmentBytes)
        {
            items.Add(ValidationItem.Invalid("/attachments"));
        }
    }
}

/// <summary>An attachment of a message (ADR 0032): a name, a content type and its bytes.</summary>
/// <param name="Name">1 to 255 characters; no path separator, no double quote, no control character or line break. A name that is not plain ASCII is encoded by the transport as RFC 2231 requires.</param>
/// <param name="ContentType">A <c>type/subtype</c>.</param>
/// <param name="Content">The bytes.</param>
public sealed record MailAttachment(string Name, string ContentType, byte[] Content);

/// <summary>The limits of a message and the address rule (spec/mail.md section 1).</summary>
public static partial class MailLimits
{
    /// <summary>The longest key.</summary>
    public const int MaxKeyLength = 255;

    /// <summary>The most recipients of one message.</summary>
    public const int MaxRecipients = 50;

    /// <summary>The most attachments of one message.</summary>
    public const int MaxAttachments = 5;

    /// <summary>The most bytes of all attachments of one message together, before encoding (10 MiB).</summary>
    public const int MaxAttachmentBytes = 10 * 1024 * 1024;

    /// <summary>The longest subject.</summary>
    public const int MaxSubjectLength = 255;

    /// <summary>
    /// True for a single plain mailbox <c>local@domain</c>: ASCII letters, digits and <c>. _ % + -</c> in the local part, a dotted domain, at most 254 characters, nothing else
    /// (no display name, comment, group, quoted string or control character).
    /// </summary>
    public static bool IsAddress(string? value) => value is { Length: > 0 and <= 254 } && Address().IsMatch(value);

    /// <summary>True for an attachment name the contract allows (ADR 0032): 1 to 255 characters, no <c>/</c>, <c>\</c>, <c>"</c>, control character or DEL.</summary>
    public static bool IsAttachmentName(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        var characters = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            characters++;
            if (rune.Value is '/' or '\\' or '"' || Rune.IsControl(rune))
            {
                return false;
            }
        }

        return characters <= 255;
    }

    /// <summary>True for an address on an inbound message: a plain <c>local@domain</c> without a space, at most 254 characters. Inbound addresses are other people's, so the rule is looser than <see cref="IsAddress"/>.</summary>
    public static bool IsInboundAddress(string? value) => value is { Length: > 0 and <= 254 } && InboundAddress().IsMatch(value);

    [GeneratedRegex(@"^[^\s@<>,;]+@[^\s@<>,;]+$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex InboundAddress();

    /// <summary>True for a <c>type/subtype</c> content type.</summary>
    public static bool IsContentType(string? value) => value is { Length: > 0 and <= 255 } && ContentType().IsMatch(value);

    [GeneratedRegex(@"^[a-z]+/[a-z0-9.+\-]+$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 250)]
    private static partial Regex ContentType();

    [GeneratedRegex(@"^[A-Za-z0-9._%+\-]{1,64}@[A-Za-z0-9](?:[A-Za-z0-9\-]{0,61}[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9\-]{0,61}[A-Za-z0-9])?)+$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex Address();
}

/// <summary>What queuing a message did.</summary>
public enum MailQueueResult
{
    /// <summary>The message is queued in the unit of work and is sent once it commits.</summary>
    Queued,

    /// <summary>The key was already used in this tenant: nothing was queued, the first message stays.</summary>
    AlreadyQueued,

    /// <summary>The mail module is not installed: nothing was queued.</summary>
    NotAvailable,
}

/// <summary>
/// The one way a module sends e-mail (ADR 0027, spec/mail.md). The message is written in the caller's unit of work, in the same transaction as the caller's change, and delivered after the
/// commit; a rolled-back unit of work sends nothing. The kernel registers a sender that queues nothing (<see cref="MailQueueResult.NotAvailable"/>); the mail module replaces it.
/// </summary>
public interface IMailSender
{
    /// <summary>Queues <paramref name="message"/> in the current unit of work. Throws <c>400 Eolent.Validation</c> for a message that breaks the rules of <see cref="MailMessage"/>.</summary>
    Task<MailQueueResult> QueueAsync(MailMessage message, CancellationToken cancellationToken);
}

/// <summary>The sender of an application without the mail module: it validates the message and queues nothing.</summary>
public sealed class UnavailableMailSender : IMailSender
{
    /// <inheritdoc />
    public Task<MailQueueResult> QueueAsync(MailMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        message.Validate();
        return Task.FromResult(MailQueueResult.NotAvailable);
    }
}
