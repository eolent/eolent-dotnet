using System;
using Eolent.Kernel.Data;
using Eolent.Kernel.Http;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Mail;
using Eolent.Kernel.Modules;
using Eolent.Mail.Application;
using Eolent.Mail.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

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
        services.TryAddScoped<MailSettingsResolver>();
        services.TryAddScoped<IMailPruner, EfMailPruner>();
        services.AddEolentOutgoingClient(MailKitTransport.ClientName);
        services.TryAddSingleton<IMailTransport, MailKitTransport>();
        services.TryAddSingleton<MailDispatcher>();
        services.AddHostedService<MailDispatcherService>();
        services.AddEolentJob<PruneMessagesJob>(PruneMessagesJob.Name);
    }
}
