using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Localization;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using HttpJsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;

namespace Eolent.Kernel.AspNetCore;

/// <summary>Maps the import operation of an entity (spec/import.md).</summary>
public static class ImportEndpoints
{
    /// <summary>The setting of the operator that limits the rows of one request (<c>Eolent__Import__MaxRows</c>).</summary>
    public const string MaxRowsKey = "Eolent:Import:MaxRows";

    /// <summary>The limit of rows when the operator sets none.</summary>
    public const int DefaultMaxRows = 5000;

    private static readonly object BodyItem = new();

    /// <summary>
    /// Maps <c>POST {collection}/actions/import</c> with <c>x-eolent-permission</c> the import permission; the caller needs the create permission too. An <c>Idempotency-Key</c> is accepted, and ignored for a check.
    /// The manifest entity must declare <c>import</c>.
    /// </summary>
    public static IEndpointRouteBuilder MapImport<TRequest>(this IEndpointRouteBuilder endpoints, ImportAction<TRequest> import)
        where TRequest : class
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(import);
        CheckManifest(endpoints.ServiceProvider.GetRequiredService<IModuleCatalog>(), import);
        var route = endpoints.MapPost(import.CollectionPath + "/actions/import", (Func<HttpContext, Task<IResult>>)(http => ImportAsync(http, import)));
        route.RequirePermission(import.ImportPermission);
        route.WithMetadata(new AlsoRequiresPermissionAttribute(import.CreatePermission));
        route.EolentOperation(
            import.Module,
            import.OperationPrefix + "Import",
            Tenancy.TenantScoped,
            import.Entity,
            "Check (dryRun) or create many records from rows, all of them or none. A row has the properties of the create request; a reference xId may be given as the text x. A wrong row is reported in errors, with 200.");
        route.Accepts<ImportRequest>("application/json");
        route.Produces<ImportResponse>(StatusCodes.Status200OK);
        route.ProducesProblem(StatusCodes.Status413PayloadTooLarge);
        route.WithResponseDescription(StatusCodes.Status413PayloadTooLarge, "The body is larger than the web server accepts (more rows than the limit is a 400).");
        route.IdempotentWhen(static async http => !await IsCheckAsync(http).ConfigureAwait(false));
        return endpoints;
    }

    private static void CheckManifest<TRequest>(IModuleCatalog catalog, ImportAction<TRequest> import)
        where TRequest : class
    {
        // An application with no module at all only reads the endpoints: a module's manifest test maps them like this to write its operations, which must work before the manifest says anything of the import.
        if (catalog.Manifests.Count == 0)
        {
            return;
        }

        var manifest = catalog.Find(import.Module) ?? throw new InvalidOperationException($"The module \"{import.Module}\" of the import is not installed.");
        if (!manifest.Entities.Any(e => e.Name == import.Entity && e.Import))
        {
            throw new InvalidOperationException($"The entity \"{import.Entity}\" of the module \"{import.Module}\" does not declare import in the manifest.");
        }

        if (!manifest.Permissions.Any(p => p.Name == import.ImportPermission && p.Scope == PermissionScope.Tenant))
        {
            throw new InvalidOperationException($"The module \"{import.Module}\" declares no tenant permission \"{import.ImportPermission}\".");
        }
    }

    // The body is read once: the idempotency filter asks whether it is a check before the handler runs.
    private static async Task<JsonElement> BodyAsync(HttpContext http)
    {
        if (http.Items.TryGetValue(BodyItem, out var read))
        {
            return (JsonElement)read!;
        }

        http.Request.EnableBuffering();
        var body = await http.Request.ReadJsonBodyAsync<JsonElement>(http.RequestAborted).ConfigureAwait(false);
        http.Request.Body.Position = 0;
        http.Items[BodyItem] = body;
        return body;
    }

    private static async Task<bool> IsCheckAsync(HttpContext http)
    {
        var body = await BodyAsync(http).ConfigureAwait(false);
        return body.ValueKind == JsonValueKind.Object && Property(body, "dryRun") is { ValueKind: JsonValueKind.True };
    }

    private static JsonElement? Property(JsonElement body, string name)
        => body.EnumerateObject().Where(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).Select(static p => (JsonElement?)p.Value).LastOrDefault();

    private static async Task<IResult> ImportAsync<TRequest>(HttpContext http, ImportAction<TRequest> import)
        where TRequest : class
    {
        var services = http.RequestServices;
        var (dryRun, rows) = Read(await BodyAsync(http).ConfigureAwait(false), services.GetService<IConfiguration>()?.GetValue<int?>(MaxRowsKey) ?? DefaultMaxRows);
        var json = services.GetService<IOptions<HttpJsonOptions>>()?.Value.SerializerOptions ?? JsonSerializerOptions.Web;
        var response = await ImportRunner.RunAsync(import, rows, dryRun, services, json, http.RequestAborted).ConfigureAwait(false);
        return Results.Ok(response.Errors.Count == 0 ? response : response with { Errors = await LocalizeAsync(http, response.Errors).ConfigureAwait(false) });
    }

    // What is wrong with the request as a whole (spec/import.md section 2); what is wrong inside a row is in the answer.
    private static (bool DryRun, IReadOnlyList<JsonElement> Rows) Read(JsonElement body, int maxRows)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        }

        var problems = new List<ValidationItem>();
        var dryRun = Property(body, "dryRun");
        if (dryRun is null or { ValueKind: JsonValueKind.Null })
        {
            problems.Add(ValidationItem.Required("/dryRun"));
        }
        else if (dryRun.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            problems.Add(ValidationItem.Invalid("/dryRun"));
        }

        var rows = new List<JsonElement>();
        var source = Property(body, "rows");
        if (source is null or { ValueKind: JsonValueKind.Null })
        {
            problems.Add(ValidationItem.Required("/rows"));
        }
        else if (source.Value.ValueKind != JsonValueKind.Array)
        {
            problems.Add(ValidationItem.Invalid("/rows"));
        }
        else if (source.Value.GetArrayLength() is var count && (count == 0 || count > maxRows))
        {
            problems.Add(count == 0 ? ValidationItem.Required("/rows") : new ValidationItem("Eolent.Validation.OutOfRange", "/rows"));
        }
        else
        {
            rows.AddRange(source.Value.EnumerateArray());
            problems.AddRange(rows.Select(static (row, i) => (row, i)).Where(static r => r.row.ValueKind != JsonValueKind.Object).Select(static r => ValidationItem.Invalid("/rows/" + r.i)));
        }

        return problems.Count > 0 ? throw new EolentValidationException(problems) : (dryRun!.Value.GetBoolean(), rows);
    }

    private static async Task<IReadOnlyList<ImportRowError>> LocalizeAsync(HttpContext http, IReadOnlyList<ImportRowError> errors)
    {
        if (http.RequestServices.GetService<IMessageLocalizer>() is not { } localizer || http.RequestServices.GetService<LocalizationContextFactory>() is not { } factory)
        {
            return errors;
        }

        var context = await factory.CreateAsync(http.Request.Headers.AcceptLanguage.ToString(), http.RequestAborted).ConfigureAwait(false);
        return [.. errors.Select(e => e with { Detail = localizer.Localize(e.Code + ".Detail", context, e.Arguments ?? new Dictionary<string, object?>())?.Text })];
    }
}
