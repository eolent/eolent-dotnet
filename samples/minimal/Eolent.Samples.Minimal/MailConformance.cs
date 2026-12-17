using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Mail;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Eolent.Samples.Minimal;

/// <summary>
/// What the "mail" category of the conformance suite needs (spec/mail.md): the mail relay settings, which point at the suite's mail catcher when <c>EOLENT_MAIL_SMTP_PORT</c> is set, and a test-only operation
/// that queues a message the way a module does inside its unit of work, or abandons the unit of work. The operation is outside <c>/api/</c>, needs a tenant principal, and is refused in Production.
/// </summary>
internal static class MailConformance
{
    public const string Path = "/conformance/mail";

    /// <summary>The body of the test-only operation.</summary>
    internal sealed record QueueRequest(string[]? To, string? Subject, string? Text, string? Key, bool Rollback, string[]? Cc = null, string[]? Bcc = null, AttachmentRequest[]? Attachments = null);

    /// <summary>An attachment of the test-only operation: the content is Base64.</summary>
    internal sealed record AttachmentRequest(string? Name, string? ContentType, string? ContentBase64);

    public static void Map(IEndpointRouteBuilder endpoints, IHostEnvironment environment)
    {
        if (environment.IsProduction())
        {
            return;
        }

        endpoints.MapPost(Path, async (HttpContext context, IMailSender sender, IUnitOfWork unit) =>
        {
            var body = await context.Request.ReadFromJsonAsync<QueueRequest>(context.RequestAborted) ?? throw new BadHttpRequestException("A body is needed.");
            await sender.QueueAsync(new MailMessage(body.Key ?? string.Empty, body.To ?? [], body.Subject ?? string.Empty, body.Text ?? string.Empty, Cc: body.Cc, Bcc: body.Bcc, Attachments: Attachments(body.Attachments)), context.RequestAborted);
            if (!body.Rollback)
            {
                await unit.CommitAsync(context.RequestAborted);
            }

            return Results.Accepted();
        }).RequireAuthenticatedCaller();
    }

    // A Base64 text that cannot be decoded is a refused attachment, as a bad attachment is (400).
    private static List<MailAttachment>? Attachments(AttachmentRequest[]? requested)
        => requested?.Select(static a => a ?? throw new BadHttpRequestException("An attachment is needed.")).Select(static a => new MailAttachment(a.Name ?? string.Empty, a.ContentType ?? string.Empty, Decode(a.ContentBase64))).ToList();

    private static byte[] Decode(string? text)
        => text is not null && Convert.TryFromBase64String(text, new byte[(text.Length * 3 / 4) + 3], out _) ? Convert.FromBase64String(text) : throw new BadHttpRequestException("An attachment's content is not Base64.");

    /// <summary>Points the mail relay at the catcher (port from <c>EOLENT_MAIL_SMTP_PORT</c>) and gives tenant A its sender. Nothing happens without the variable.</summary>
    public static async Task SeedAsync(IServiceProvider services, IConfiguration configuration)
    {
        if (!int.TryParse(configuration["EOLENT_MAIL_SMTP_PORT"], System.Globalization.CultureInfo.InvariantCulture, out var port))
        {
            return;
        }

        foreach (var tenant in new[] { ConformanceFixture.TenantA, ConformanceFixture.TenantB })
        {
            using var ambient = AmbientTenantContext.Use(tenant);
            await using var scope = services.CreateAsyncScope();
            var settings = scope.ServiceProvider.GetRequiredService<ISettings>();
            await settings.SetAsync("Mail.Smtp.Host", SettingLevel.Global, "127.0.0.1");
            await settings.SetAsync("Mail.Smtp.Port", SettingLevel.Global, port);
            await settings.SetAsync("Mail.Smtp.Security", SettingLevel.Global, "none");
            await settings.SetAsync("Mail.Sender.TenantDomains", SettingLevel.Global, "example.test");
            await settings.SetAsync("Mail.Sender.Address", SettingLevel.Tenant, "noreply@example.test", new SettingContext(tenant));
        }
    }
}
