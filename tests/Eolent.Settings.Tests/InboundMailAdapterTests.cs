using System;
using System.Linq;
using System.Text;
using System.Text.Json;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Mail;

namespace Eolent.Settings.Tests;

/// <summary>The neutral inbound message and the provider adapters (spec/mail.md section 7, ADR 0035).</summary>
public sealed class InboundMailAdapterTests
{
    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement;

    private static string Neutral(string data) => "{\"type\":\"mail.received\",\"data\":" + data + "}";

    private const string Valid = "{\"messageId\":\"<a@b.test>\",\"from\":{\"address\":\"s@x.test\",\"name\":\"S\"},\"to\":[{\"address\":\"r@y.test\"}],\"subject\":\"Hi\",\"text\":\"t\",\"receivedAt\":\"2026-12-17T10:00:00Z\",\"attachments\":[{\"name\":\"a.txt\",\"contentType\":\"text/plain\",\"size\":3,\"contentBase64\":\"YWJj\"},{\"name\":\"big.pdf\",\"contentType\":\"application/pdf\",\"size\":31457280}]}";

    [Fact]
    public void A_neutral_message_is_read_with_its_attachments_and_one_without_content_keeps_name_and_size()
    {
        var message = new NeutralInboundMailAdapter().Parse(Json(Neutral(Valid)));
        message.Validate();
        Assert.Equal("<a@b.test>", message.MessageId);
        Assert.Equal("S", message.From.Name);
        Assert.Equal(new byte[] { (byte)'a', (byte)'b', (byte)'c' }, message.Attachments[0].Content);
        Assert.Null(message.Attachments[1].Content);
        Assert.Equal(31457280, message.Attachments[1].Size);
    }

    [Theory]
    [InlineData("\"messageId\":\"<a@b.test>\"", "\"messageId\":\"\"")]
    [InlineData("\"from\":{\"address\":\"s@x.test\",\"name\":\"S\"}", "\"from\":{\"name\":\"S\"}")]
    [InlineData("\"to\":[{\"address\":\"r@y.test\"}]", "\"to\":[]")]
    [InlineData("\"receivedAt\":\"2026-12-17T10:00:00Z\"", "\"receivedAt\":\"yesterday\"")]
    [InlineData("\"size\":3,", "")]
    public void A_message_that_is_not_a_neutral_inbound_message_is_refused(string find, string replace)
    {
        var data = Valid.Replace(find, replace, StringComparison.Ordinal);
        Assert.Throws<EolentValidationException>(() => new NeutralInboundMailAdapter().Parse(Json(Neutral(data))).Validate());
    }

    [Theory]
    [InlineData("[1]")]
    [InlineData("[null]")]
    [InlineData("[{}]")]
    public void A_thread_id_that_is_not_a_string_is_refused_not_an_error(string references)
        => Assert.Throws<EolentValidationException>(() => new NeutralInboundMailAdapter().Parse(Json(Neutral(Valid.Replace("\"subject\":\"Hi\",", "\"subject\":\"Hi\",\"references\":" + references + ",", StringComparison.Ordinal)))));

    [Fact]
    public void A_notification_of_another_type_is_refused() => Assert.Throws<EolentValidationException>(() => new NeutralInboundMailAdapter().Parse(Json("{\"type\":\"other\",\"data\":{}}")));

    [Fact]
    public void A_Postmark_payload_is_mapped_to_the_neutral_message_and_attachments_over_the_limits_keep_only_their_names()
    {
        var content = Convert.ToBase64String(Encoding.UTF8.GetBytes("hello"));
        var attachments = string.Join(",", Enumerable.Range(0, 7).Select(i => $"{{\"Name\":\"f{i}.txt\",\"Content\":\"{content}\",\"ContentType\":\"text/plain\",\"ContentLength\":5}}"));
        var payload = "{\"MessageID\":\"pm-1\",\"FromFull\":{\"Email\":\"s@x.test\",\"Name\":\"S\"},\"ToFull\":[{\"Email\":\"r@y.test\",\"Name\":\"\"}],\"CcFull\":[{\"Email\":\"c@y.test\",\"Name\":\"C\"}],\"Subject\":\"Hi\",\"Date\":\"Thu, 17 Dec 2026 10:00:00 +0000\",\"TextBody\":\"t\",\"HtmlBody\":\"\",\"Headers\":[{\"Name\":\"Message-ID\",\"Value\":\"<real@x.test>\"},{\"Name\":\"In-Reply-To\",\"Value\":\"<prev@y.test>\"},{\"Name\":\"References\",\"Value\":\"<one@y.test> <prev@y.test>\"}],\"Attachments\":[" + attachments + "]}";

        var adapter = new PostmarkInboundMailAdapter();
        var message = adapter.Parse(Json(payload));
        message.Validate();

        Assert.Equal("MessageID", adapter.EventIdJsonPath);
        Assert.Equal("real@x.test", message.MessageId);
        Assert.Equal("prev@y.test", message.InReplyTo);
        Assert.Equal(["one@y.test", "prev@y.test"], message.References);
        Assert.Equal("C", message.Cc![0].Name);
        Assert.Null(message.Html);
        Assert.Equal(7, message.Attachments.Count);
        Assert.Equal(5, message.Attachments.Count(static a => a.Content is not null));
        Assert.All(message.Attachments, static a => Assert.Equal(5, a.Size));
    }

    [Fact]
    public void A_Postmark_attachment_that_declares_a_small_size_but_carries_more_bytes_than_the_cap_keeps_only_its_name()
    {
        var big = Convert.ToBase64String(new byte[(MailLimits.MaxAttachmentBytes / 2) + 1]);
        var attachments = string.Join(",", Enumerable.Range(0, 3).Select(i => $"{{\"Name\":\"f{i}.bin\",\"Content\":\"{big}\",\"ContentType\":\"application/octet-stream\",\"ContentLength\":0}}"));
        var payload = "{\"MessageID\":\"pm-2\",\"FromFull\":{\"Email\":\"s@x.test\"},\"ToFull\":[{\"Email\":\"r@y.test\"}],\"Subject\":\"Hi\",\"Date\":\"Thu, 17 Dec 2026 10:00:00 +0000\",\"Attachments\":[" + attachments + "]}";

        var message = new PostmarkInboundMailAdapter().Parse(Json(payload));

        Assert.Single(message.Attachments, static a => a.Content is not null);
        Assert.All(message.Attachments.Where(static a => a.Content is null), static a => Assert.Equal(0, a.Size));
        Assert.True(message.Attachments.Where(static a => a.Content is not null).Sum(static a => a.Content!.Length) <= MailLimits.MaxAttachmentBytes);
    }

    [Fact]
    public void A_Postmark_payload_without_a_date_is_refused() => Assert.Throws<EolentValidationException>(() => new PostmarkInboundMailAdapter().Parse(Json("{\"MessageID\":\"x\"}")));
}
