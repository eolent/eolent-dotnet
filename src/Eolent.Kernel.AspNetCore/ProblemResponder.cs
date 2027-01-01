using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Localization;
using Eolent.Kernel.Tenants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace Eolent.Kernel.AspNetCore;

/// <summary>What a problem details response says before it is localized.</summary>
/// <param name="Code">The stable error code.</param>
/// <param name="Status">The HTTP status.</param>
/// <param name="Arguments">Named arguments of the code's messages; also written as extension properties.</param>
/// <param name="Items">The violations of an <c>Eolent.Validation</c> error.</param>
public sealed record ProblemSpec(string Code, int Status, IReadOnlyDictionary<string, object?>? Arguments = null, IReadOnlyList<ValidationItem>? Items = null)
{
    /// <summary>The problem an <see cref="EolentException"/> stands for.</summary>
    public static ProblemSpec From(EolentException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return new ProblemSpec(exception.Code, exception.Status, exception.Arguments, exception switch
        {
            EolentValidationException validation => validation.Items,
            EolentPermissionNotHeldException notHeld => notHeld.Items,
            _ => null,
        });
    }

    /// <summary>The platform code of a status that the framework answered with an empty body (spec/error-format.md section 2).</summary>
    public static ProblemSpec ForStatus(int status)
    {
        var code = status switch
        {
            401 => "Eolent.Unauthenticated",
            403 => "Eolent.Forbidden",
            404 => "Eolent.NotFound",
            405 => "Eolent.MethodNotAllowed",
            406 => "Eolent.NotAcceptable",
            412 => "Eolent.PreconditionFailed",
            413 => "Eolent.PayloadTooLarge",
            415 => "Eolent.UnsupportedMediaType",
            428 => "Eolent.PreconditionRequired",
            429 => "Eolent.RateLimited",
            503 => "Eolent.Unavailable",
            >= 400 and < 500 => "Eolent.BadRequest",
            _ => "Eolent.Internal",
        };
        return new ProblemSpec(code, status);
    }
}

/// <summary>
/// Writes an error response in the shape of spec/error-format.md: <c>application/problem+json</c> with <c>type</c>, <c>title</c>, <c>status</c>,
/// <c>code</c>, <c>traceId</c> and, where they apply, <c>detail</c>, <c>errors</c> and the named arguments; localized from <c>Accept-Language</c>
/// with <c>Content-Language</c>; never cached.
/// </summary>
public static partial class ProblemResponder
{
    private static readonly TimeSpan DefaultCultureTimeout = TimeSpan.FromSeconds(2);

    // The culture defaults come from a store that can be slow or down. An error response must still be written, so a failed or slow lookup falls back to the
    // fixed default (en) and is logged; a client disconnect does not cancel it, a time limit does.
    private static async Task<LocalizationContext> ContextAsync(HttpContext context, IMessageLocalizer localizer)
    {
        var acceptLanguage = context.Request.Headers.AcceptLanguage.ToString();
        var tenant = TenantOf(context, context.RequestServices);
        using var limit = new CancellationTokenSource(DefaultCultureTimeout);
        try
        {
            return await context.RequestServices.GetRequiredService<LocalizationContextFactory>().CreateAsync(acceptLanguage, tenant, limit.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            LogCultureLookupFailed(context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Eolent.Problems"), exception);
            return new LocalizationContext(localizer.ChooseCulture(acceptLanguage), tenant);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The default culture could not be read; the error response uses en")]
    private static partial void LogCultureLookupFailed(ILogger logger, Exception exception);

    // The tenancy middleware's ambient context has ended when an exception reaches the outer middleware, so the tenant it resolved is kept on the request.
    private static Guid? TenantOf(HttpContext context, IServiceProvider services)
        => context.Items.TryGetValue(TenantResolutionMiddleware.ResolvedTenantItem, out var resolved)
            ? resolved as Guid?
            : services.GetService<ITenantContext>()?.CurrentTenantId;

    /// <summary>The <c>Retry-After</c> of a 503 that set none: the seconds to wait. It matches the longest delay between the retries of the data providers (2 seconds), after which the same call is worth trying again.</summary>
    public const string UnavailableRetryAfterSeconds = "2";

    /// <summary>Writes <paramref name="problem"/> as the response of <paramref name="context"/>. The response must not have started.</summary>
    public static async Task WriteAsync(HttpContext context, ProblemSpec problem)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(problem);

        var localizer = context.RequestServices.GetRequiredService<IMessageLocalizer>();
        var localization = await ContextAsync(context, localizer).ConfigureAwait(false);
        var arguments = problem.Arguments ?? new Dictionary<string, object?>();

        var title = localizer.LocalizeOrKey(problem.Code + ".Title", localization);
        // A list of names is an array in the body and one text in a message.
        var detail = localizer.Localize(problem.Code + ".Detail", localization, arguments.ToDictionary(static a => a.Key, static a => a.Value is string[] names ? string.Join(", ", names) : a.Value, StringComparer.Ordinal));

        // Headers that earlier middleware set for the whole response (CORS, security, rate limits) and the ones that belong to the status (Allow, Retry-After)
        // stay; the headers that describe the failed body are dropped.
        foreach (var header in ContentHeaders)
        {
            context.Response.Headers.Remove(header);
        }

        context.Response.StatusCode = problem.Status;
        context.Response.ContentType = "application/problem+json";
        context.Response.Headers.CacheControl = "no-store";
        if (title.Culture != MessageLocalizer.UntranslatedCulture)
        {
            context.Response.Headers.ContentLanguage = title.Culture;
        }

        if (problem.Status == StatusCodes.Status401Unauthorized)
        {
            context.Response.Headers.WWWAuthenticate = "Bearer";
        }

        // spec/error-format.md section 2: a 503 SHOULD carry Retry-After; a handler that knows better (a longer wait) has already set its own.
        if (problem.Status == StatusCodes.Status503ServiceUnavailable && !context.Response.Headers.ContainsKey(HeaderNames.RetryAfter))
        {
            context.Response.Headers.RetryAfter = UnavailableRetryAfterSeconds;
        }

        await using var writer = new Utf8JsonWriter(context.Response.BodyWriter);
        writer.WriteStartObject();
        writer.WriteString("type", "urn:eolent:error:" + problem.Code);
        writer.WriteString("title", title.Text);
        writer.WriteNumber("status", problem.Status);
        if (detail is not null)
        {
            writer.WriteString("detail", detail.Text);
        }

        writer.WriteString("code", problem.Code);
        writer.WriteString("traceId", Activity.Current?.TraceId.ToString() ?? context.TraceIdentifier);
        foreach (var (name, value) in arguments)
        {
            // The named arguments of the messages are extension properties (spec/localization.md section 4). A name that would shadow a standard member is not written.
            if (!IsStandard(name))
            {
                writer.WritePropertyName(name);
                JsonSerializer.Serialize(writer, value);
            }
        }

        if (problem.Items is { Count: > 0 } items)
        {
            writer.WriteStartArray("errors");
            foreach (var item in items.Take(EolentValidationException.MaxItems))
            {
                writer.WriteStartObject();
                writer.WriteString("code", item.Code);
                if (item.Confirm is not null)
                {
                    writer.WriteString("confirm", item.Confirm);
                }

                if (item.BodyPath is not null)
                {
                    writer.WriteString("pointer", item.BodyPath);
                }
                else if (item.Parameter is not null)
                {
                    writer.WriteString("parameter", item.Parameter);
                }

                var itemDetail = localizer.Localize(item.Code + ".Detail", localization, item.Arguments ?? new Dictionary<string, object?>());
                if (itemDetail is not null)
                {
                    writer.WriteString("detail", itemDetail.Text);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            if (items.Count > EolentValidationException.MaxItems)
            {
                writer.WriteBoolean("errorsTruncated", true);
            }
        }

        writer.WriteEndObject();
        await writer.FlushAsync(context.RequestAborted).ConfigureAwait(false);
        await context.Response.BodyWriter.FlushAsync(context.RequestAborted).ConfigureAwait(false);
    }

    private static readonly string[] ContentHeaders = ["Content-Length", "Content-Type", "Content-Encoding", "Content-Language", "Content-Disposition", "Content-Range", "ETag", "Last-Modified"];

    private static bool IsStandard(string name) => name is "type" or "title" or "status" or "detail" or "instance" or "code" or "traceId" or "errors" or "errorsTruncated";
}
