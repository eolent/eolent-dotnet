using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Eolent.Kernel.Mail;
using Eolent.Mail.Application;
using Eolent.Mail.Infrastructure;
using MimeKit;

namespace Eolent.Mail.Tests;

public sealed class MailTransportTests
{
    private static OutgoingMail Mail(IReadOnlyList<string>? cc = null, IReadOnlyList<string>? bcc = null, IReadOnlyList<MailAttachment>? attachments = null)
        => new("id@example.test", "noreply@example.test", null, ["to@example.test"], "Subject", "Body", null, null, cc, bcc, attachments);

    [Fact]
    public void A_copy_is_shown_in_the_Cc_header_and_a_blind_copy_is_a_recipient_of_the_transfer_only()
    {
        var message = MailKitTransport.Build(Mail(["cc@example.test"], ["bcc@example.test"]));
        Assert.Equal(["cc@example.test"], message.Cc.Mailboxes.Select(static m => m.Address));
        Assert.Equal(["bcc@example.test"], message.Bcc.Mailboxes.Select(static m => m.Address));

        // Written the way the SMTP send path writes it: the Bcc header is hidden, the recipients stay on the message for the transfer.
        var options = FormatOptions.Default.Clone();
        options.HiddenHeaders.Add(HeaderId.Bcc);
        var written = new MemoryStream();
        message.WriteTo(options, written);
        Assert.Equal(["bcc@example.test"], message.Bcc.Mailboxes.Select(static m => m.Address));
        Assert.DoesNotContain("bcc@example.test", Encoding.UTF8.GetString(written.ToArray()), StringComparison.Ordinal);
    }

    [Fact]
    public void An_address_in_two_lists_is_in_the_first_one_only()
    {
        var message = MailKitTransport.Build(Mail(["to@example.test", "cc@example.test"], ["CC@example.test", "to@example.test"]));
        Assert.Single(message.To);
        Assert.Equal(["cc@example.test"], message.Cc.Mailboxes.Select(static m => m.Address));
        Assert.Empty(message.Bcc);
    }

    [Fact]
    public void An_attachment_keeps_its_name_and_content_and_a_name_that_is_not_ascii_is_RFC_2231_encoded()
    {
        var message = MailKitTransport.Build(Mail(attachments: [new("report.txt", "text/plain", Encoding.UTF8.GetBytes("hello")), new("zpráva.txt", "text/plain", [1, 2, 3])]));
        var parts = message.Attachments.OfType<MimePart>().ToList();
        Assert.Equal(["report.txt", "zpráva.txt"], parts.Select(static p => p.FileName));
        var raw = message.ToString();
        Assert.Matches("(?i)filename=\"?report\\.txt", raw);
        Assert.Matches("(?i)filename\\*=(utf-8|iso-8859-1)''zpr(%C3%A1|%E1)va\\.txt", raw);
        Assert.Contains("Content-Transfer-Encoding: base64", raw, StringComparison.Ordinal);
        Assert.All(raw.Split('\n'), static line => Assert.True(line.TrimEnd('\r').Length <= 998));
    }

    [Fact]
    public void The_relay_certificate_is_checked_for_revocation_unless_the_host_turns_it_off()
    {
        Assert.True(new MailOptions().CheckCertificateRevocation);
        var options = new MailOptions { CheckCertificateRevocation = false };
        options.Validate();
        Assert.False(options.CheckCertificateRevocation);
    }
}
