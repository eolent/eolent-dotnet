using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;

namespace Eolent.Kernel.Mail;

/// <summary>A person on an inbound message.</summary>
/// <param name="Address">The address, <c>local@domain</c>.</param>
/// <param name="Name">The display name, or null.</param>
public sealed record InboundMailAddress(string Address, string? Name = null);

/// <summary>An attachment of an inbound message: its name, type and size are always known; the bytes are null when they were not kept (ADR 0035 decision 5).</summary>
/// <param name="Name">The file name.</param>
/// <param name="ContentType">The content type.</param>
/// <param name="Size">The size in bytes.</param>
/// <param name="Content">The bytes, or null when they were not kept.</param>
public sealed record InboundMailAttachment(string Name, string ContentType, long Size, byte[]? Content = null);

/// <summary>
/// The neutral inbound message (spec/mail.md section 7, ADR 0035): what every provider adapter produces and every handler receives. Nothing about it is logged.
/// </summary>
/// <param name="MessageId">The message's own id (its <c>Message-ID</c>); the incoming-webhook helper claims it as the event id.</param>
/// <param name="From">The sender.</param>
/// <param name="To">The recipients; at least one.</param>
/// <param name="Subject">The subject, possibly empty.</param>
/// <param name="ReceivedAt">When the mail system received it.</param>
/// <param name="Attachments">The attachments, possibly none.</param>
/// <param name="InReplyTo">The id of the message this one answers, or null.</param>
/// <param name="References">The ids of the thread.</param>
/// <param name="Cc">The copies.</param>
/// <param name="Text">The plain-text body, or null.</param>
/// <param name="Html">The HTML body, or null.</param>
public sealed record InboundMailMessage(
    string MessageId,
    InboundMailAddress From,
    IReadOnlyList<InboundMailAddress> To,
    string Subject,
    DateTimeOffset ReceivedAt,
    IReadOnlyList<InboundMailAttachment> Attachments,
    string? InReplyTo = null,
    IReadOnlyList<string>? References = null,
    IReadOnlyList<InboundMailAddress>? Cc = null,
    string? Text = null,
    string? Html = null)
{
    /// <summary>Throws <c>400 Eolent.Validation</c> (one item per violation) when the message is not a valid neutral inbound message.</summary>
    public void Validate()
    {
        var items = new List<ValidationItem>();
        if (string.IsNullOrWhiteSpace(MessageId))
        {
            items.Add(ValidationItem.Required("/messageId"));
        }

        if (From is null || !MailLimits.IsInboundAddress(From.Address))
        {
            items.Add(ValidationItem.Invalid("/from"));
        }

        if (To is null || To.Count < 1 || To.Any(static a => a is null || !MailLimits.IsInboundAddress(a.Address)))
        {
            items.Add(ValidationItem.Invalid("/to"));
        }

        if (Cc is not null && Cc.Any(static a => a is null || !MailLimits.IsInboundAddress(a.Address)))
        {
            items.Add(ValidationItem.Invalid("/cc"));
        }

        if (Subject is null)
        {
            items.Add(ValidationItem.Required("/subject"));
        }

        if (Attachments is null)
        {
            items.Add(ValidationItem.Required("/attachments"));
        }
        else
        {
            for (var i = 0; i < Attachments.Count; i++)
            {
                var a = Attachments[i];
                if (a is null || string.IsNullOrEmpty(a.Name) || string.IsNullOrEmpty(a.ContentType) || a.Size < 0)
                {
                    items.Add(ValidationItem.Invalid($"/attachments/{i}"));
                }
            }
        }

        if (items.Count > 0)
        {
            throw new EolentValidationException(items);
        }
    }
}

/// <summary>
/// A module's handler for the tenant's inbound mail (ADR 0035 decision 2). It runs for each verified message that is new, as the <c>system</c> actor in the endpoint's tenant, inside the incoming-webhook
/// helper's unit of work; it never sees a provider's format. Register any number as services; all are called.
/// </summary>
public interface IInboundMailHandler
{
    /// <summary>Handles <paramref name="message"/>. It only stages its work and never calls <c>CommitAsync</c>: the helper commits once, with the event id, after every handler has run, so a later handler that fails leaves nothing applied and the sender's retry runs them all again. It must not log or record the message's content outside the module that stores it.</summary>
    Task HandleAsync(InboundMailMessage message, CancellationToken cancellationToken);
}
