using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Mail;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.AspNetCore;

/// <summary>Maps one provider's inbound payload to the neutral inbound message (ADR 0035 decision 2). An adapter never logs the payload.</summary>
public interface IInboundMailAdapter
{
    /// <summary>The dot path in the body of the sender's event id, for a sender that signs nothing (Basic credentials); null when the event id is a header (Standard Webhooks' <c>webhook-id</c>).</summary>
    string? EventIdJsonPath { get; }

    /// <summary>Reads <paramref name="body"/>. Throws <c>400 Eolent.Validation</c> when it is not that provider's payload.</summary>
    InboundMailMessage Parse(JsonElement body);
}

/// <summary>The neutral message itself, as the <c>data</c> of <c>{"type": "mail.received", "data": ...}</c> (spec/mail.md section 7): for a relay that is not a mail provider and for the conformance suite.</summary>
public sealed class NeutralInboundMailAdapter : IInboundMailAdapter
{
    /// <inheritdoc />
    public string? EventIdJsonPath => "data.messageId";

    /// <inheritdoc />
    public InboundMailMessage Parse(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object || Text(body, "type") != "mail.received" || !body.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
        {
            throw Invalid("/type");
        }

        var received = Text(data, "receivedAt");
        var attachments = new List<InboundMailAttachment>();
        if (data.TryGetProperty("attachments", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in list.EnumerateArray())
            {
                var content = Text(a, "contentBase64");
                attachments.Add(new InboundMailAttachment(Text(a, "name") ?? string.Empty, Text(a, "contentType") ?? string.Empty, a.TryGetProperty("size", out var size) && size.TryGetInt64(out var n) ? n : -1, content is null ? null : Base64(content)));
            }
        }
        else
        {
            throw Invalid("/attachments");
        }

        var message = new InboundMailMessage(
            Text(data, "messageId") ?? string.Empty,
            Address(data, "from") ?? new InboundMailAddress(string.Empty),
            Addresses(data, "to"),
            Text(data, "subject") ?? string.Empty,
            DateTimeOffset.TryParse(received, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : default,
            attachments,
            Text(data, "inReplyTo"),
            References(data),
            Addresses(data, "cc"),
            Text(data, "text"),
            Text(data, "html"));
        if (default == message.ReceivedAt)
        {
            throw Invalid("/receivedAt");
        }

        return message;
    }

    private static string? Text(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // A thread id that is not a string is a malformed message (400), not an unhandled error.
    private static List<string>? References(JsonElement data)
    {
        if (!data.TryGetProperty("references", out var refs) || refs.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var ids = new List<string>();
        var index = 0;
        foreach (var r in refs.EnumerateArray())
        {
            ids.Add(r.ValueKind == JsonValueKind.String ? r.GetString() ?? string.Empty : throw Invalid($"/references/{index}"));
            index++;
        }

        return ids;
    }

    private static InboundMailAddress? Address(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object && Text(v, "address") is { } address ? new InboundMailAddress(address, Text(v, "name")) : null;

    private static List<InboundMailAddress> Addresses(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? [.. v.EnumerateArray().Select(static a => new InboundMailAddress(Text(a, "address") ?? string.Empty, Text(a, "name")))] : [];

    private static byte[] Base64(string text)
        => Convert.TryFromBase64String(text, new byte[(text.Length * 3 / 4) + 3], out _) ? Convert.FromBase64String(text) : throw Invalid("/attachments");

    private static EolentValidationException Invalid(string pointer) => new([ValidationItem.Invalid(pointer)]);
}

/// <summary>
/// Postmark's inbound webhook (<c>MessageID</c>, <c>FromFull</c>, <c>ToFull</c>, <c>CcFull</c>, <c>Subject</c>, <c>Date</c>, <c>TextBody</c>, <c>HtmlBody</c>, <c>Headers</c>, <c>Attachments</c>). Postmark cannot sign a request: the endpoint
/// uses Basic credentials, and its own <c>MessageID</c> is the event id. At most <see cref="MailLimits.MaxAttachments"/> attachments and <see cref="MailLimits.MaxAttachmentBytes"/> together keep their content;
/// every other attachment is kept as its name, type and size (ADR 0035 decision 5).
/// </summary>
public sealed class PostmarkInboundMailAdapter : IInboundMailAdapter
{
    /// <inheritdoc />
    public string? EventIdJsonPath => "MessageID";

    /// <inheritdoc />
    public InboundMailMessage Parse(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            throw Invalid();
        }

        var headers = body.TryGetProperty("Headers", out var h) && h.ValueKind == JsonValueKind.Array
            ? h.EnumerateArray().Where(static e => Text(e, "Name") is not null).GroupBy(static e => Text(e, "Name")!, StringComparer.OrdinalIgnoreCase).ToDictionary(static g => g.Key, static g => Text(g.First(), "Value") ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>();
        var id = headers.TryGetValue("Message-ID", out var header) ? header.Trim().Trim('<', '>') : Text(body, "MessageID") ?? string.Empty;
        var from = body.TryGetProperty("FromFull", out var f) && f.ValueKind == JsonValueKind.Object ? new InboundMailAddress(Text(f, "Email") ?? string.Empty, NullIfEmpty(Text(f, "Name"))) : new InboundMailAddress(Text(body, "From") ?? string.Empty);
        var attachments = new List<InboundMailAttachment>();
        long kept = 0;
        if (body.TryGetProperty("Attachments", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in list.EnumerateArray())
            {
                var size = a.TryGetProperty("ContentLength", out var l) && l.TryGetInt64(out var n) ? n : -1;
                var content = Text(a, "Content");
                byte[]? bytes = null;
                if (content is not null && attachments.Count < MailLimits.MaxAttachments && Convert.TryFromBase64String(content, new byte[(content.Length * 3 / 4) + 3], out _))
                {
                    // The cap is checked against the bytes actually kept, never against the size the sender declares.
                    var decoded = Convert.FromBase64String(content);
                    if (kept + decoded.Length <= MailLimits.MaxAttachmentBytes)
                    {
                        bytes = decoded;
                        kept += decoded.Length;
                        size = decoded.Length;
                    }
                }

                attachments.Add(new InboundMailAttachment(Text(a, "Name") ?? string.Empty, Text(a, "ContentType") ?? string.Empty, size, bytes));
            }
        }

        return new InboundMailMessage(
            id,
            from,
            People(body, "ToFull"),
            Text(body, "Subject") ?? string.Empty,
            DateTimeOffset.TryParse(Text(body, "Date"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : throw Invalid(),
            attachments,
            headers.TryGetValue("In-Reply-To", out var reply) ? reply.Trim().Trim('<', '>') : null,
            headers.TryGetValue("References", out var refs) ? [.. refs.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(static r => r.Trim('<', '>'))] : null,
            People(body, "CcFull"),
            NullIfEmpty(Text(body, "TextBody")),
            NullIfEmpty(Text(body, "HtmlBody")));
    }

    private static string? Text(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private static List<InboundMailAddress> People(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? [.. v.EnumerateArray().Select(static a => new InboundMailAddress(Text(a, "Email") ?? string.Empty, NullIfEmpty(Text(a, "Name"))))] : [];

    private static EolentValidationException Invalid() => new([ValidationItem.Invalid("/")]);
}

/// <summary>Maps an incoming-webhook endpoint that receives mail (spec/mail.md section 7, ADR 0035).</summary>
public static class EolentInboundMail
{
    /// <summary>
    /// Maps <c>POST</c> <paramref name="pattern"/> as the incoming-webhook endpoint <paramref name="name"/> with the helper's checks, reads the payload with <paramref name="adapter"/>, validates the neutral
    /// message and calls every registered <see cref="IInboundMailHandler"/>. <paramref name="configure"/> sets the secret and the tenant as for any incoming webhook (a Basic user for a provider that cannot sign);
    /// the event id path of the adapter is used unless Standard Webhooks (no Basic user) verifies the request, which takes it from the <c>webhook-id</c> header; the body limit defaults to 40 MiB for mail.
    /// </summary>
    public static IEndpointConventionBuilder MapEolentInboundMail(this IEndpointRouteBuilder endpoints, string pattern, string name, IInboundMailAdapter adapter, Action<IncomingWebhookOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(adapter);
        ArgumentNullException.ThrowIfNull(configure);
        return endpoints.MapEolentIncomingWebhook(pattern, name, o =>
        {
            o.MaxBodyBytes = 40 * 1024 * 1024;
            configure(o);
            if (o.BasicUser is not null && o.Hmac is null)
            {
                o.EventIdJsonPath ??= adapter.EventIdJsonPath;
            }
        }, (hook, services, ct) => HandleAsync(hook, services, adapter, ct));
    }

    private static async Task<IResult> HandleAsync(IncomingWebhook hook, IServiceProvider services, IInboundMailAdapter adapter, CancellationToken cancellationToken)
    {
        InboundMailMessage message;
        try
        {
            using var json = hook.ReadJson();
            message = adapter.Parse(json.RootElement);
        }
        catch (JsonException)
        {
            throw new EolentValidationException([ValidationItem.Invalid("/")]);
        }

        message.Validate();
        foreach (var handler in services.GetServices<IInboundMailHandler>())
        {
            await handler.HandleAsync(message, cancellationToken).ConfigureAwait(false);
        }

        return Results.Ok(new { received = hook.EventId });
    }
}
