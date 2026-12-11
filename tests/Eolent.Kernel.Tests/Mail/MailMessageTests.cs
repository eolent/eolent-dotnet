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

    private static void Refused(MailMessage message, string pointer)
    {
        var error = Assert.Throws<EolentValidationException>(message.Validate);
        Assert.Contains(error.Items, i => i.BodyPath == pointer);
    }
}
