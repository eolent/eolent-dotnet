using System.Linq;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Mail;

namespace Eolent.Kernel.Tests.Mail;

public sealed class MailMessageTests
{
    private static MailMessage Valid() => new("approvals:submitted:1", ["person@example.test"], "Subject", "Body");

    [Fact]
    public void A_valid_message_passes() => Valid().Validate();

    [Theory]
    [InlineData("")]
    [InlineData("has space")]
    [InlineData("café")]
    public void A_key_outside_visible_ascii_is_refused(string key) => Refused(Valid() with { Key = key }, "/key");

    [Fact]
    public void A_key_longer_than_255_characters_is_refused() => Refused(Valid() with { Key = new string('k', 256) }, "/key");

    [Fact]
    public void No_recipient_and_more_than_50_are_refused()
    {
        Refused(Valid() with { To = [] }, "/to");
        Refused(Valid() with { To = [.. Enumerable.Range(0, 51).Select(i => $"p{i}@example.test")] }, "/to");
    }

    [Theory]
    [InlineData("not an address")]
    [InlineData("Name <person@example.test>")]
    [InlineData("person@example")]
    [InlineData("person@example.test\r\nBcc: other@example.test")]
    [InlineData("a@b.test, c@d.test")]
    public void An_address_that_is_not_a_plain_mailbox_is_refused(string address) => Refused(Valid() with { To = ["ok@example.test", address] }, "/to/1");

    [Theory]
    [InlineData("Hello\r\nBcc: victim@example.test")]
    [InlineData("Hello\nthere")]
    [InlineData("")]
    public void A_subject_with_a_line_break_or_empty_is_refused(string subject) => Refused(Valid() with { Subject = subject }, "/subject");

    [Fact]
    public void An_empty_body_and_a_bad_reply_to_are_refused()
    {
        Refused(Valid() with { Text = " " }, "/text");
        Refused(Valid() with { ReplyTo = "nope" }, "/replyTo");
    }

    [Fact]
    public async Task Without_the_mail_module_a_valid_message_queues_nothing_and_an_invalid_one_is_still_refused()
    {
        var sender = new UnavailableMailSender();
        Assert.Equal(MailQueueResult.NotAvailable, await sender.QueueAsync(Valid(), default));
        await Assert.ThrowsAsync<EolentValidationException>(() => sender.QueueAsync(Valid() with { Subject = "a\nb" }, default));
    }

    private static MailAttachment File(string name = "report.txt", string type = "text/plain", int size = 3) => new(name, type, new byte[size]);

    [Fact]
    public void A_message_with_copies_and_attachments_passes() => (Valid() with { Cc = ["cc@example.test"], Bcc = ["bcc@example.test"], Attachments = [File(), File("zpráva.txt")] }).Validate();

    [Fact]
    public void To_cc_and_bcc_hold_at_most_50_addresses_in_all()
    {
        string[] some(string tag, int n) => [.. Enumerable.Range(0, n).Select(i => $"{tag}{i}@example.test")];
        (Valid() with { To = some("t", 20), Cc = some("c", 20), Bcc = some("b", 10) }).Validate();
        Refused(Valid() with { To = some("t", 20), Cc = some("c", 20), Bcc = some("b", 11) }, "/to");
    }

    [Fact]
    public void An_invalid_copy_address_is_refused() => Refused(Valid() with { Cc = ["fine@example.test", "no"], Bcc = ["x@example.test\r\nBcc: v@example.test"] }, "/cc/1");

    [Fact]
    public void An_invalid_blind_copy_address_is_refused() => Refused(Valid() with { Bcc = ["x@example.test\r\nBcc: v@example.test"] }, "/bcc/0");

    [Theory]
    [InlineData("../etc/passwd")]
    [InlineData("a\\b.txt")]
    [InlineData("quote \"final\".txt")]
    [InlineData("a\r\nb.txt")]
    [InlineData("tab\there.txt")]
    [InlineData("next\u0085line.txt")]
    [InlineData("")]
    public void An_attachment_name_with_a_path_quote_control_character_or_nothing_is_refused(string name) => Refused(Valid() with { Attachments = [File(name)] }, "/attachments/0");

    [Fact]
    public void An_attachment_name_is_1_to_255_characters_counted_as_characters()
    {
        (Valid() with { Attachments = [File(new string('n', 255))] }).Validate();
        (Valid() with { Attachments = [File(string.Concat(Enumerable.Repeat("😀", 255)))] }).Validate();
        Refused(Valid() with { Attachments = [File(new string('n', 256))] }, "/attachments/0");
    }

    [Fact]
    public void A_content_type_must_be_type_slash_subtype() => Refused(Valid() with { Attachments = [File(type: "text")] }, "/attachments/0");

    [Fact]
    public void More_than_five_attachments_and_more_than_10_MiB_together_are_refused()
    {
        Refused(Valid() with { Attachments = [.. Enumerable.Range(0, 6).Select(i => File($"f{i}.txt"))] }, "/attachments");
        (Valid() with { Attachments = [File(size: MailLimits.MaxAttachmentBytes)] }).Validate();
        Refused(Valid() with { Attachments = [File(size: MailLimits.MaxAttachmentBytes), File("b.txt", size: 1)] }, "/attachments");
    }

    private static void Refused(MailMessage message, string pointer)
    {
        var error = Assert.Throws<EolentValidationException>(message.Validate);
        Assert.Contains(error.Items, i => i.BodyPath == pointer);
    }
}
