using System;
using Microsoft.AspNetCore.Builder;

namespace Eolent.Kernel.AspNetCore;

/// <summary>Adds tenant resolution to the pipeline.</summary>
public static class TenancyApplicationBuilderExtensions
{
    /// <summary>
    /// Adds <see cref="TenantResolutionMiddleware"/>. Call it after <c>UseRouting</c> and <c>UseAuthentication</c> and before
    /// <c>UseAuthorization</c>. The services come from <c>AddEolentTenancy</c> and an <c>ITenantDirectory</c> the host registers.
    /// </summary>
    public static IApplicationBuilder UseEolentTenancy(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.UseMiddleware<TenantResolutionMiddleware>();
    }
}
