using System;
using Eolent.Audit.Application;
using Eolent.Audit.Infrastructure;
using Eolent.Kernel.Data;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Outbox;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Eolent.Audit.Api;

/// <summary>
/// The audit module (spec/audit.md): it owns the events <c>audit.entry.recorded</c> and <c>audit.host-entry.recorded</c> that the platform publishes for changes, consumes them and writes the
/// entries to the log, append-only and idempotent. Add it with <c>builder.AddModule(new AuditModule())</c> together with <c>AddEolentAudit()</c> and <c>AddEolentOutbox()</c>; the application's context
/// must be given the module's model (<c>IModuleModel</c>), which this registers. Map the read operations with <c>endpoints.MapEolentAudit()</c> and call <c>AddEolentListQueries()</c> for their cursors.
/// </summary>
public sealed class AuditModule : EolentModule
{
    /// <inheritdoc />
    public override void ConfigureServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IModuleModel, AuditModel>());
        services.TryAddScoped<IAuditStore, EfAuditStore>();
        services.TryAddScoped<IAuditLogReader, EfAuditLogReader>();
        services.TryAddScoped<Eolent.Kernel.Audit.IRecordHistoryReader, EfRecordHistoryReader>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IEventSubscriber, AuditConsumer>());
    }
}
