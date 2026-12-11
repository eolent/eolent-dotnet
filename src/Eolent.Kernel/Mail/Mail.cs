using System;
using System.Collections.Generic;
using System.Linq;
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
public sealed record MailMessage(string Key, IReadOnlyList<string> To, string Subject, string Text, string? Html = null, string? ReplyTo = null)
{
    /// <summary>Throws <c>400 Eolent.Validation</c> (one item per violation) when the message breaks a rule of spec/mail.md section 1.</summary>
    public void Validate()
    {
        var items = new List<ValidationItem>();
        if (string.IsNullOrEmpty(Key) || Key.Length > MailLimits.MaxKeyLength || Key.Any(static c => c is < '!' or > '~'))
        {
            items.Add(ValidationItem.Invalid("/key"));
        }

        if (To is null || To.Count is < 1 or > MailLimits.MaxRecipients)
        {
            items.Add(ValidationItem.Invalid("/to"));
        }
        else
        {
            for (var i = 0; i < To.Count; i++)
            {
                if (!MailLimits.IsAddress(To[i]))
                {
                    items.Add(ValidationItem.Invalid($"/to/{i}"));
                }
            }
        }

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
}

/// <summary>The limits of a message and the address rule (spec/mail.md section 1).</summary>
public static partial class MailLimits
{
    /// <summary>The longest key.</summary>
    public const int MaxKeyLength = 255;

    /// <summary>The most recipients of one message.</summary>
    public const int MaxRecipients = 50;

    /// <summary>The longest subject.</summary>
    public const int MaxSubjectLength = 255;

    /// <summary>
    /// True for a single plain mailbox <c>local@domain</c>: ASCII letters, digits and <c>. _ % + -</c> in the local part, a dotted domain, at most 254 characters, nothing else
    /// (no display name, comment, group, quoted string or control character).
    /// </summary>
    public static bool IsAddress(string? value) => value is { Length: > 0 and <= 254 } && Address().IsMatch(value);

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
