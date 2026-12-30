using System;
using Eolent.Kernel.Loading;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.AspNetCore;

/// <summary>Adds tenant resolution to the pipeline.</summary>
public static class TenancyApplicationBuilderExtensions
{
    internal const string RoutingMarker = "__EndpointRouteBuilder";

    /// <summary>
    /// Adds <see cref="TenantResolutionMiddleware"/>. Call it after <c>UseRouting</c> and <c>UseAuthentication</c> and before
    /// <c>UseAuthorization</c>. The services come from <c>AddEolentTenancy</c> and an <c>ITenantDirectory</c> the host registers.
    /// </summary>
    public static IApplicationBuilder UseEolentTenancy(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        RefuseLoadProgram(app);

        // UseRouting stores its route builder under RoutingMarker, an ASP.NET Core detail (a renamed key makes this check reject a correct
        // pipeline: fail safe). Before routing has run no endpoint is selected, so resolution would be skipped; refuse that order.
        // A WebApplication adds routing itself.
        if (app is not IEndpointRouteBuilder && !app.Properties.ContainsKey(RoutingMarker))
        {
            throw new InvalidOperationException("UseEolentTenancy must be called after UseRouting (and UseAuthentication), so that the endpoint is known when the tenant is resolved.");
        }

        // Tenant resolution needs the directory and the options; a host that forgot to register them fails at startup, not on the first request.
        if (app.ApplicationServices.GetService(typeof(Eolent.Kernel.Tenants.ITenantDirectory)) is null || app.ApplicationServices.GetService(typeof(Eolent.Kernel.Tenants.TenancyOptions)) is null)
        {
            throw new InvalidOperationException("UseEolentTenancy needs services.AddEolentTenancy() and an ITenantDirectory registration.");
        }

        // A single deployment has one built-in tenant and no tenant management: the tenants module, whose operations are all for host principals, does not belong in it (spec/tenancy.md section 2a).
        if (app.ApplicationServices.GetService(typeof(Eolent.Kernel.Tenants.TenancyOptions)) is Eolent.Kernel.Tenants.TenancyOptions { Mode: Eolent.Kernel.Tenants.TenancyMode.SingleTenant }
            && app.ApplicationServices.GetService(typeof(Eolent.Kernel.Modules.IModuleCatalog)) is Eolent.Kernel.Modules.IModuleCatalog modules
            && modules.Find("tenants") is not null)
        {
            throw new InvalidOperationException("A single deployment (Eolent:Tenancy:Mode Single) has one built-in tenant: remove the tenants module, or set the mode to Multi.");
        }

        // Its errors are answered as localized problem details, which need the messages that AddEolent registers.
        if (app.ApplicationServices.GetService(typeof(Eolent.Kernel.Localization.IMessageLocalizer)) is null)
        {
            throw new InvalidOperationException("UseEolentTenancy needs services.AddEolent(...), which registers the messages of its error responses.");
        }

        // A host principal that may switch tenants must be audited (spec/audit.md section 1: operator access to a tenant is never allowed to go unrecorded), so switching without the audit
        // services is refused at startup instead of being served unrecorded.
        if (app.ApplicationServices.GetService(typeof(Microsoft.Extensions.DependencyInjection.IServiceProviderIsService)) is Microsoft.Extensions.DependencyInjection.IServiceProviderIsService known
            && known.IsService(typeof(Eolent.Kernel.AspNetCore.ITenantSwitchPolicy))
            && !(known.IsService(typeof(Eolent.Kernel.Audit.ITenantSwitchAuditor)) && known.IsService(typeof(Eolent.Kernel.Audit.IOutboxWriter))))
        {
            throw new InvalidOperationException("Host principals may switch tenants (an ITenantSwitchPolicy is registered) but nothing audits it: call services.AddEolentAudit() together with AddEolentData (the outbox writer) and the audit module or do not register a tenant switch policy.");
        }

        return app.UseMiddleware<TenantResolutionMiddleware>();
    }

    /// <summary>
    /// Adds <see cref="ProblemDetailsMiddleware"/>. Call it first, so that the errors of every later middleware and endpoint are answered as
    /// problem details. Needs <c>AddEolent</c> (the messages of the platform and the modules).
    /// </summary>
    public static IApplicationBuilder UseEolentProblemDetails(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (app.ApplicationServices.GetService(typeof(Eolent.Kernel.Localization.IMessageLocalizer)) is null)
        {
            throw new InvalidOperationException("UseEolentProblemDetails needs services.AddEolent(...), which registers the messages.");
        }

        return app.UseMiddleware<ProblemDetailsMiddleware>();
    }

    // A load writes records under relaxed rules, so no HTTP route may reach it (spec/load.md section 2).
    internal static void RefuseLoadProgram(IApplicationBuilder app)
    {
        if (app.ApplicationServices.GetService<LoadProgramMarker>() is not null)
        {
            throw new InvalidOperationException("This application is a load program (AddEolentLoad): it must not serve HTTP requests. Remove AddEolentLoad from the web host.");
        }
    }
}
