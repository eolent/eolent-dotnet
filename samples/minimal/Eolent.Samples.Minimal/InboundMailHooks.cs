using System;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Mail;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Testing;
using Eolent.Widgets.Domain;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Samples.Minimal;

/// <summary>
/// The inbound mail of the conformance suite (spec/mail.md section 7, categories <c>inboundMail</c> and <c>inboundMailBasic</c>): <c>/hooks/conformance/mail</c> verifies Standard Webhooks with the secret of the
/// incoming webhook, <c>/hooks/conformance/mail-basic</c> an HTTP Basic credential (user <c>conformance</c>, password from <c>EOLENT_INBOUND_MAIL_BASIC_SECRET</c>); both are tenant A's. A verified
/// message creates a widget named by its subject. Sample only.
/// </summary>
internal static class InboundMailHooks
{
    public const string BasicSecretSetting = "Widgets.Hooks.MailBasicSecret";

    /// <summary>Creates a widget named by the subject, so the suite can see that the message was handled.</summary>
    internal sealed class SubjectWidgetHandler(SampleContext context, IIdGenerator ids, TimeProvider time, IUnitOfWork unit) : IInboundMailHandler
    {
        public async Task HandleAsync(InboundMailMessage message, CancellationToken cancellationToken)
        {
            var now = time.GetUtcNow();
            context.Widgets.Add(new Widget { Id = ids.NewId(), Name = message.Subject.Length > 100 ? message.Subject[..100] : message.Subject, CreatedAt = now, UpdatedAt = now });
            await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        var adapter = new NeutralInboundMailAdapter();
        endpoints.MapEolentInboundMail("/hooks/conformance/mail", "conformance-mail", adapter, static o =>
        {
            o.BoundTenant = static _ => ConformanceFixture.TenantA;
            o.SecretSetting = IncomingHooks.SecretSetting;
            o.ProcessingErrorCode = "Widgets.Hooks.Processing";
        });
        endpoints.MapEolentInboundMail("/hooks/conformance/mail-basic", "conformance-mail-basic", adapter, static o =>
        {
            o.BoundTenant = static _ => ConformanceFixture.TenantA;
            o.SecretSetting = BasicSecretSetting;
            o.BasicUser = "conformance";
            o.ProcessingErrorCode = "Widgets.Hooks.Processing";
        });
    }

    /// <summary>Writes the Basic password of <c>EOLENT_INBOUND_MAIL_BASIC_SECRET</c> into tenant A's secret setting, when it is given.</summary>
    public static async Task SeedSecretAsync(IServiceProvider services, IConfiguration configuration)
    {
        if (configuration["EOLENT_INBOUND_MAIL_BASIC_SECRET"] is not { Length: > 0 } secret)
        {
            return;
        }

        using var tenant = AmbientTenantContext.Use(ConformanceFixture.TenantA);
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ISettings>().SetAsync(BasicSecretSetting, SettingLevel.Tenant, secret, new SettingContext(ConformanceFixture.TenantA));
    }
}
