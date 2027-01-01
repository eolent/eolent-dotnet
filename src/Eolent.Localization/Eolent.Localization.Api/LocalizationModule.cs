using System;
using System.Linq;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Translations;
using Eolent.Localization.Application;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;

namespace Eolent.Localization.Api;

/// <summary>
/// The platform module <c>localization</c> (spec/localization.md): it declares the setting <c>Localization.DefaultCulture</c> the setting <c>Localization.ContentLanguages</c>, the public operation
/// <c>localizationResourcesGet</c> and <c>localizationContentLanguagesGet</c>. Add it with <c>builder.AddModule(new LocalizationModule())</c>, and map the operation with <see cref="LocalizationEndpoints.MapEolentLocalization"/>.
/// Where the setting's values are stored is up to the settings module or the host (<c>AddEolentSettings</c>).
/// </summary>
public sealed class LocalizationModule : EolentModule
{
    /// <inheritdoc />
    public override void ConfigureServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddLocalizationApplication();
    }
}

/// <summary>Maps the operation of the localization module.</summary>
public static class LocalizationEndpoints
{
    /// <summary>The <c>Cache-Control</c> of the resources response (spec/localization.md section 6).</summary>
    public const string CacheControl = "public, max-age=300";

    /// <summary>
    /// Maps <c>GET /api/v1/localization/resources/{culture}</c> (<c>localizationResourcesGet</c>): tenancy <c>none</c>, no permission, public. The culture comes from the path only;
    /// <c>Accept-Language</c> and the tenant are ignored. The response has <c>Content-Language</c>, an <c>ETag</c> and <c>Cache-Control: public, max-age=300</c>, and a matching
    /// <c>If-None-Match</c> gets <c>304</c>.
    /// </summary>
    public static IEndpointConventionBuilder MapEolentLocalization(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapGet("/api/v1/localization/content-languages", async (HttpContext context) =>
        {
            var settings = context.RequestServices.GetService<ISettings>();
            var languages = settings is null ? [] : await ContentLanguages.GetAsync(settings, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(new Eolent.Localization.Contracts.ContentLanguagesResponse(languages));
        }).RequireAuthenticatedCaller().EolentOperation("localization", "localizationContentLanguagesGet", Tenancy.TenantScoped, summary: "The languages in which the tenant keeps texts. Any signed-in user.")
            .Produces<Eolent.Localization.Contracts.ContentLanguagesResponse>(StatusCodes.Status200OK);
        return endpoints.MapGet("/api/v1/localization/resources/{culture}", async (string culture, HttpContext context) =>
        {
            var result = await context.RequestServices.GetRequiredService<ILocalizationResourcesService>().GetAsync(culture, context.RequestAborted).ConfigureAwait(false);
            var etag = "\"" + result.ContentHash + "\"";
            context.Response.Headers.CacheControl = CacheControl;
            context.Response.Headers.ETag = etag;
            context.Response.Headers.ContentLanguage = result.Resources.Culture;
            if (Matches(context.Request.Headers.IfNoneMatch, etag))
            {
                return Results.StatusCode(StatusCodes.Status304NotModified);
            }

            return Results.Json(result.Resources);
        }).EolentOperation("localization", "localizationResourcesGet", Tenancy.None, summary: "The messages of every installed module for a culture, with the culture fallback already applied. Public.")
            .Produces<Eolent.Localization.Contracts.LocalizationResources>(StatusCodes.Status200OK);
    }

    // If-None-Match is a list of entity tags, or *. A weak tag matches too: for a GET the comparison is weak (RFC 9110 section 13.1.2).
    private static bool Matches(StringValues header, string etag)
    {
        foreach (var value in header)
        {
            if (value is null)
            {
                continue;
            }

            if (value.Trim() == "*" || value.Split(',').Select(static part => part.Trim()).Any(part => part == etag || part == "W/" + etag))
            {
                return true;
            }
        }

        return false;
    }
}
