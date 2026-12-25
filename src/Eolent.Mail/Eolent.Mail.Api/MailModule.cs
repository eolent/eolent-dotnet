using System;
using System.Globalization;
using System.Linq;
using Eolent.Kernel.Data;
using Eolent.Kernel.Http;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Mail;
using Eolent.Kernel.Modules;
using Eolent.Mail.Application;
using Eolent.Mail.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Eolent.Mail.Api;

/// <summary>
/// The mail module (ADR 0027, spec/mail.md): it replaces the kernel's <see cref="IMailSender"/> with one that queues messages in the caller's unit of work, and delivers them after the commit through
/// the operator's SMTP relay with STARTTLS. Add it with <c>builder.AddModule(new MailModule())</c> together with <c>AddEolentData</c>, <c>AddEolentSettings()</c>, <c>AddEolentDataProtection(configuration)</c>
/// (the password is a secret setting), <c>AddEolentOutgoingAddresses(configuration)</c> and the jobs; the application's context applies the module's model and its migrations create the table. The module has no
/// endpoints. The relay is the outgoing client <c>mail</c>: a relay on a private network needs <c>Eolent:OutgoingAddresses:Clients:mail:AllowedNetworks</c>. Delivery settings are in <see cref="MailOptions"/>.
/// </summary>
public sealed class MailModule : EolentModule
{
    private readonly MailOptions _options;

    /// <summary>Creates the module with the default settings.</summary>
    public MailModule()
        : this(new MailOptions())
    {
    }

    /// <summary>Creates the module with <paramref name="options"/>.</summary>
    public MailModule(MailOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _options = options;
    }

    /// <inheritdoc />
    public override void ConfigureServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(_options);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IModuleModel, MailModel>());

        // The kernel registers an IMailSender that refuses; this module is the one that queues.
        services.Replace(ServiceDescriptor.Scoped<IMailSender, EfMailSender>());
        services.TryAddSingleton(static provider => DevelopmentRelay(provider.GetService<IConfiguration>(), provider.GetRequiredService<IHostEnvironment>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IConfigureOptions<OutgoingAddressOptions>, DevelopmentRelayExemption>());
        services.TryAddScoped<MailSettingsResolver>();
        services.TryAddScoped<IMailPruner, EfMailPruner>();
        services.AddEolentOutgoingClient(MailKitTransport.ClientName);
        services.TryAddSingleton<IMailTransport, MailKitTransport>();
        services.TryAddSingleton<MailDispatcher>();
        services.AddHostedService<MailDispatcherService>();
        services.AddEolentJob<PruneMessagesJob>(PruneMessagesJob.Name);
    }

    // Mail:DevRelay:Host and :Port (and optionally :SenderAddress), read in the Development environment only.
    private static MailDevelopmentRelay DevelopmentRelay(IConfiguration? configuration, IHostEnvironment environment)
    {
        if (!environment.IsDevelopment() || configuration?.GetSection("Mail:DevRelay") is not { } section)
        {
            return MailDevelopmentRelay.Off;
        }

        var host = (section["Host"] ?? string.Empty).Trim();
        var port = int.TryParse(section["Port"], NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 0;
        var sender = (section["SenderAddress"] ?? string.Empty).Trim();
        var relay = new MailDevelopmentRelay(host, port, sender.Length == 0 ? MailDevelopmentRelay.DefaultSenderAddress : sender);
        return relay.IsOn ? relay : MailDevelopmentRelay.Off;
    }

    // The catcher is on this machine, so the check of outgoing addresses would refuse it: exempt exactly that host and port, in Development only (a Production host never reads the section, and refuses any exemption).
    private sealed class DevelopmentRelayExemption(MailDevelopmentRelay relay) : IConfigureOptions<OutgoingAddressOptions>
    {
        public void Configure(OutgoingAddressOptions options)
        {
            var entry = $"{relay.Host}:{relay.Port.ToString(CultureInfo.InvariantCulture)}";
            if (relay.IsOn && !options.Exempt.Contains(entry, StringComparer.OrdinalIgnoreCase))
            {
                options.Exempt.Add(entry);
            }
        }
    }
}
