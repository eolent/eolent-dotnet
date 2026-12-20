using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Http;
using Eolent.Mail.Application;
using Eolent.Mail.Domain;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using IMailTransport = Eolent.Mail.Application.IMailTransport;

namespace Eolent.Mail.Infrastructure;

/// <summary>
/// The only code of the module that opens an SMTP connection (ADR 0027 rule R1), with MailKit behind <see cref="IMailTransport"/>. The relay's address goes through the outgoing-address check of the
/// client <see cref="ClientName"/> (rule R3) and the connection is made to the address that passed; STARTTLS is required unless the setting says <c>none</c> (development only, checked before). No
/// protocol log is kept and no exception text leaves this class: the reason is a code.
/// </summary>
public sealed class MailKitTransport(OutgoingAddressGuard guard, MailOptions options) : IMailTransport
{
    /// <summary>The name of the outgoing client of the relay.</summary>
    public const string ClientName = "mail";

    /// <inheritdoc />
    public async Task<MailSendResult> SendAsync(OutgoingMail mail, SmtpSettings smtp, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(mail);
        ArgumentNullException.ThrowIfNull(smtp);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.SendTimeout);
        var connecting = false;
        try
        {
            var check = await guard.ForClient(ClientName).CheckAsync(new Uri($"https://{smtp.Host}:{smtp.Port}"), timeout.Token).ConfigureAwait(false);
            if (!check.Allowed)
            {
                return MailSendResult.Permanently(MailFailure.RefusedAddress);
            }

            using var message = Build(mail);
            using var client = new SmtpClient { CheckCertificateRevocation = options.CheckCertificateRevocation };
            Socket? socket = null;
            foreach (var address in check.Addresses)
            {
                var candidate = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await candidate.ConnectAsync(address, smtp.Port, timeout.Token).ConfigureAwait(false);
                    socket = candidate;
                    break;
                }
                catch (SocketException)
                {
                    candidate.Dispose();
                }
            }

            if (socket is null)
            {
                return MailSendResult.Temporary(MailFailure.RelayUnavailable);
            }

            connecting = true;
            await client.ConnectAsync(socket, smtp.Host, smtp.Port, smtp.StartTls ? SecureSocketOptions.StartTls : SecureSocketOptions.None, timeout.Token).ConfigureAwait(false);
            connecting = false;
            if (smtp.User is not null)
            {
                await client.AuthenticateAsync(smtp.User, smtp.Password ?? string.Empty, timeout.Token).ConfigureAwait(false);
            }

            await client.SendAsync(message, timeout.Token).ConfigureAwait(false);
            try
            {
                await client.DisconnectAsync(quit: true, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or SocketException or ServiceNotConnectedException or OperationCanceledException or ProtocolException)
            {
                // The relay accepted the message at DATA; a failed QUIT does not undo that, so the message is never sent again.
            }

            return MailSendResult.Ok;
        }
        catch (SslHandshakeException)
        {
            return MailSendResult.Permanently(MailFailure.TlsRequired);
        }
        catch (SmtpCommandException exception) when ((int)exception.StatusCode >= 500)
        {
            return MailSendResult.Permanently(MailFailure.Rejected);
        }
        catch (SmtpCommandException)
        {
            return MailSendResult.Temporary(MailFailure.RelayUnavailable);
        }
        catch (NotSupportedException) when (connecting)
        {
            // The relay does not offer STARTTLS: sending in clear is never the fallback.
            return MailSendResult.Permanently(MailFailure.TlsRequired);
        }
        catch (NotSupportedException)
        {
            // Another thing the relay does not offer (an authentication mechanism): retrying cannot help.
            return MailSendResult.Permanently(MailFailure.Rejected);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is IOException or SocketException or OperationCanceledException or AuthenticationException or ProtocolException or ServiceNotConnectedException or SmtpProtocolException or TimeoutException)
        {
            return MailSendResult.Temporary(MailFailure.RelayUnavailable);
        }
    }

    internal static MimeMessage Build(OutgoingMail mail)
    {
        var message = new MimeMessage { MessageId = mail.MessageId, Subject = mail.Subject };
        message.From.Add(new MailboxAddress(mail.FromName ?? string.Empty, mail.FromAddress));
        // An address that is in two lists is sent once: the first list that has it keeps it (ADR 0032).
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var to in mail.To.Where(seen.Add))
        {
            message.To.Add(MailboxAddress.Parse(to));
        }

        foreach (var cc in (mail.Cc ?? []).Where(seen.Add))
        {
            message.Cc.Add(MailboxAddress.Parse(cc));
        }

        // A blind copy is written to no header: MailKit sends the Bcc recipients in the transfer and removes the header.
        foreach (var bcc in (mail.Bcc ?? []).Where(seen.Add))
        {
            message.Bcc.Add(MailboxAddress.Parse(bcc));
        }

        if (mail.ReplyTo is not null)
        {
            message.ReplyTo.Add(MailboxAddress.Parse(mail.ReplyTo));
        }

        var body = new BodyBuilder { TextBody = mail.Text, HtmlBody = mail.Html };
        foreach (var attachment in mail.Attachments ?? [])
        {
            // A name that is not plain ASCII is written as RFC 2231 requires; base64 lines are 76 characters.
            var part = body.Attachments.Add(attachment.Name, attachment.Content, ContentType.Parse(attachment.ContentType));
            ((MimePart)part).ContentTransferEncoding = ContentEncoding.Base64;
            foreach (var parameter in part.ContentDisposition!.Parameters.Concat(part.ContentType.Parameters))
            {
                parameter.EncodingMethod = ParameterEncodingMethod.Rfc2231;
            }
        }

        message.Body = body.ToMessageBody();
        return message;
    }
}
