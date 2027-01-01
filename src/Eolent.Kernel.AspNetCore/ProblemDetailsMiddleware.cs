using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Eolent.Kernel.AspNetCore;

/// <summary>
/// Turns every error of the application into problem details (spec/error-format.md section 1): an <see cref="EolentException"/> is answered with its
/// code and status, a body that cannot be read is <c>400 Eolent.Validation</c> with a <c>Malformed</c> item, any other exception is
/// <c>500 Eolent.Internal</c> with nothing but the trace id (the exception is logged), and an empty error response of the framework (404, 405, 401, 403, ...)
/// gets a problem body. Place it first in the pipeline.
/// </summary>
public sealed partial class ProblemDetailsMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<ProblemDetailsMiddleware> _logger;

    /// <summary>Creates the middleware.</summary>
    public ProblemDetailsMiddleware(RequestDelegate next, ILogger<ProblemDetailsMiddleware> logger)
    {
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(logger);
        _next = next;
        _logger = logger;
    }

    /// <summary>Calls the rest of the pipeline and answers its errors as problem details.</summary>
    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        try
        {
            await _next(context).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // The client went away; there is nobody to answer.
            return;
        }
        catch (Exception exception) when (!context.Response.HasStarted)
        {
            await ProblemResponder.WriteAsync(context, Classify(exception, context)).ConfigureAwait(false);
            return;
        }

        if (!context.Response.HasStarted && context.Response.StatusCode >= 400 && context.Response.ContentLength is null or 0 && string.IsNullOrEmpty(context.Response.ContentType))
        {
            // The framework answered with a bare status (an unknown path, a wrong method, a rejected token): give it the problem body.
            await ProblemResponder.WriteAsync(context, ProblemSpec.ForStatus(context.Response.StatusCode)).ConfigureAwait(false);
        }
    }

    private ProblemSpec Classify(Exception exception, HttpContext context)
    {
        switch (exception)
        {
            case DatabaseRefusedException refused:
                // The names, never the database's message or the values (spec/error-format.md section 4b).
                LogRefused(context.Request.Method, LoggedPath(context), refused.ErrorCode, refused.ConstraintName, refused.TableName);
                return ProblemSpec.From(refused);
            case EolentException known:
                if (known.Status >= 500)
                {
                    LogUnexpected(exception, context.Request.Method, LoggedPath(context));
                }

                return ProblemSpec.From(known);
            case UniqueViolationException taken when !(taken.AcrossTenants && context.RequestServices.GetService<ITenancyMode>()?.Mode != TenancyMode.SingleTenant):
                // A unique rule that no code of the module answered (spec/error-format.md section 4a). The log has the index, and not the exception: the database's message holds the values that were sent.
                var path = LoggedPath(context);
                LogDuplicate(taken.ConstraintName, context.Request.Method, path);
                return Duplicate(taken, context);
            case BadHttpRequestException bad when bad.StatusCode == StatusCodes.Status400BadRequest:
                // A body that is not valid JSON is Malformed, and a value of it that cannot be read as its type is invalid at its own place; any other binding failure (a query
                // parameter, a header, a route value) is an invalid value.
                return new ProblemSpec("Eolent.Validation", 400, null, [bad.InnerException is JsonException json ? UnreadableBody(json) : new ValidationItem("Eolent.Validation.Invalid")]);
            case JsonException when HasBody(context.Request):
                // A JSON failure while a request body is being read is the caller's malformed body. Without a request body the server parsed JSON of its own
                // (stored or upstream data): that is a server fault and falls through to the 500 below.
                return new ProblemSpec("Eolent.Validation", 400, null, [UnreadableBody((JsonException)exception)]);
            case BadHttpRequestException bad:
                return ProblemSpec.ForStatus(bad.StatusCode);
            case IOException io when io.InnerException is BadHttpRequestException inner:
                return ProblemSpec.ForStatus(inner.StatusCode);
            default:
                // Nothing of the exception reaches the client: the trace id is the handle (spec/error-format.md section 6).
                LogUnexpected(exception, context.Request.Method, LoggedPath(context));
                return new ProblemSpec("Eolent.Internal", 500);
        }
    }

    // The names are said only when the rule's properties are all known and all properties of what the operation answers, as the API writes them: a column that the API does not show (an owner the client never
    // sees, a hash) is not named, and then none is.
    private static ProblemSpec Duplicate(UniqueViolationException taken, HttpContext context)
    {
        var shown = context.GetEndpoint()?.Metadata.GetOrderedMetadata<IProducesResponseTypeMetadata>()
            .Where(static produced => produced.StatusCode is >= 200 and < 300 && produced.Type is not null)
            .SelectMany(static produced => produced.Type!.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            .GroupBy(static property => property.Name, StringComparer.Ordinal)
            .ToDictionary(
                static group => group.Key,
                static group => group.First().GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? JsonNamingPolicy.CamelCase.ConvertName(group.Key),
                StringComparer.Ordinal);
        var names = shown is null ? [] : taken.Properties.Where(shown.ContainsKey).Select(name => shown[name]).ToArray();
        return names.Length > 0 && names.Length == taken.Properties.Count
            ? new ProblemSpec("Eolent.Duplicate", StatusCodes.Status409Conflict, new Dictionary<string, object?> { ["properties"] = names })
            : new ProblemSpec("Eolent.Duplicate", StatusCodes.Status409Conflict);
    }

    // System.Text.Json reports a value that does not convert with an inner exception of the conversion (or none) and the path to it ("$.roleIds[1]"); a syntax error carries a
    // JsonException of the reader.
    internal static ValidationItem UnreadableBody(JsonException exception)
        => exception.InnerException is FormatException or InvalidOperationException && Pointer(exception.Path) is { } pointer
            ? new ValidationItem("Eolent.Validation.Invalid", pointer)
            : new ValidationItem("Eolent.Validation.Malformed");

    // "$.lines[2].price" is "/lines/2/price" and "$[0]" is "/0"; the root, and a path with a quoted name, give no pointer.
    private static string? Pointer(string? path)
        => path is ['$', '.' or '[', _, ..] && !path.Contains('\'', StringComparison.Ordinal)
            ? path[1..].Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal).Replace('.', '/').Replace('[', '/').Replace("]", "", StringComparison.Ordinal)
            : null;

    // The route template (`/api/v1/print/{token}`), never the path of the request: a path can hold a credential (a print link) or an identifier, and the trace id is the handle for the rest.
    private static string LoggedPath(HttpContext context)
        => context.GetEndpoint() is RouteEndpoint { RoutePattern.RawText: { Length: > 0 } template } ? template : "(no route)";

    private static bool HasBody(HttpRequest request) => request.ContentLength > 0 || request.Headers.TransferEncoding.Count > 0;

    [LoggerMessage(Level = LogLevel.Error, Message = "Unhandled failure in {Method} {Path}")]
    private partial void LogUnexpected(Exception exception, string method, string path);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The existing database refused {Method} {Path}: error {Error}, constraint {Constraint}, table {Table}")]
    private partial void LogRefused(string method, string path, string error, string? constraint, string? table);

    [LoggerMessage(Level = LogLevel.Information, Message = "The unique rule {ConstraintName} refused the save of {Method} {Path}, and no code of the module answers for it")]
    private partial void LogDuplicate(string? constraintName, string method, string path);
}
