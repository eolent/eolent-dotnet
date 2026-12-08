using System;
using Eolent.Kernel.Data;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Settings;
using Eolent.Settings.Application;
using Eolent.Settings.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Eolent.Settings.Api;

/// <summary>
/// The settings module (spec/settings.md): it stores the values of the settings that installed modules declare, per tenant, per user and for the deployment, and serves the operations of section 3.
/// Add it with <c>builder.AddModule(new SettingsModule())</c>, then call <c>AddEolentSettings()</c> (it finds this module's store) and <c>AddEolentDataProtection(configuration)</c> (for secret
/// settings), with <c>AddEolentData</c> and <c>AddEolentAudit()</c>; the application's context is given the module's model, which this registers, and its migrations create the tables. Map the
/// operations with <c>endpoints.MapEolentSettings()</c>. The re-encryption jobs run where the host runs the scheduler (<c>AddEolentJobs()</c> and the jobs module).
/// </summary>
public sealed class SettingsModule : EolentModule
{
    /// <inheritdoc />
    public override void ConfigureServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IModuleModel, SettingsModel>());

        // The module's store replaces any other (the in-memory one of development).
        services.Replace(ServiceDescriptor.Scoped<ISettingStore, EfSettingStore>());
        services.TryAddScoped<SettingsAdministration>();
        services.TryAddScoped<ISecretReencryption, EfSecretReencryption>();
        services.AddEolentJob<ReencryptSecretsJob>(ReencryptSecretsJob.TenantJob);
        services.AddEolentJob<ReencryptSecretsJob>(ReencryptSecretsJob.HostJob);
    }
}
