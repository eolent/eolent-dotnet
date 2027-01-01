using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Idempotency;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Eolent.Kernel.AspNetCore;

/// <summary>Declares that an operation accepts an <c>Idempotency-Key</c> header; read by the OpenAPI generator.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
public sealed class EolentIdempotentAttribute : Attribute;

/// <summary>Declares that an operation can answer a warning and takes the keys in <c>Eolent-Confirm</c> (spec/warnings.md); read by the OpenAPI generator.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
public sealed class EolentWarnsAttribute : Attribute;

/// <summary>Marks the operations whose rules report warnings.</summary>
public static class EolentWarningEndpoints
{
    /// <summary>Says in the OpenAPI description that the operation takes <c>Eolent-Confirm</c>.</summary>
    public static TBuilder Warns<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.WithMetadata(new EolentWarnsAttribute());
        return builder;
    }
}

/// <summary>
/// <c>Idempotency-Key</c> for operations that create resources or have side effects (spec/api-conventions.md section 7): a repeated request with the same key and the same body gets the original response,
/// the same key with another body is <c>422 Eolent.IdempotencyKeyReuse</c>.
/// </summary>
public static class EolentIdempotency
{
    private const string KeyHeader = "Idempotency-Key";
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);
    private static readonly Action<ILogger, string, Exception?> LogNotClaimed = LoggerMessage.Define<string>(LogLevel.Warning, new EventId(2, "IdempotencyNotClaimed"), "The idempotent operation {Path} succeeded without saving its work through the unit of work, so its Idempotency-Key does not protect it.");
    private static readonly Action<ILogger, Exception?> LogNotStored = LoggerMessage.Define(LogLevel.Error, new EventId(1, "IdempotencyResponseNotStored"), "The response of an idempotent request could not be stored.");

    /// <summary>
    /// Makes the operation accept <c>Idempotency-Key</c>. Call it after <c>RequirePermission</c>, so a caller who may not use the operation never reaches the store, and only for a tenant-scoped operation whose handler
    /// saves its work with the unit of work (the claim on the key is saved in the same transaction). Without the header the request runs as usual. Only a success (2xx) is stored; an error is not, so a repeated request runs again.
    /// A key belongs to the caller (the subject of the token) in the tenant, and lasts 24 hours.
    /// </summary>
    public static TBuilder Idempotent<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.WithMetadata(new EolentIdempotentAttribute());
        builder.AddEndpointFilter(InvokeAsync);
        return builder;
    }

    /// <summary>
    /// Like <see cref="Idempotent{TBuilder}(TBuilder)"/> for an operation whose body can be the same content in other bytes, such as a multipart message, whose boundary is new each time.
    /// <paramref name="fingerprint"/> returns a text that is equal for two bodies with the same meaning. It runs only when the request has a key, before the operation, and may read the body: the body is
    /// buffered first and starts over for the operation. It must stop reading at the limit of the operation itself.
    /// </summary>
    public static TBuilder Idempotent<TBuilder>(this TBuilder builder, Func<HttpContext, Task<string>> fingerprint)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(fingerprint);
        builder.WithMetadata(new EolentIdempotentAttribute());
        builder.AddEndpointFilter((invocation, next) => InvokeAsync(invocation, next, fingerprint));
        return builder;
    }

    // For an operation that only for some requests has a side effect (the check of an import writes nothing): for the others the header is not looked at.
    internal static TBuilder IdempotentWhen<TBuilder>(this TBuilder builder, Func<HttpContext, Task<bool>> applies)
        where TBuilder : IEndpointConventionBuilder
    {
        builder.WithMetadata(new EolentIdempotentAttribute());
        builder.AddEndpointFilter(async (invocation, next) => await applies(invocation.HttpContext).ConfigureAwait(false)
            ? await InvokeAsync(invocation, next, null).ConfigureAwait(false)
            : await next(invocation).ConfigureAwait(false));
        return builder;
    }

    private static ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next) => InvokeAsync(invocation, next, null);

    private static async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next, Func<HttpContext, Task<string>>? fingerprint)
    {
        var http = invocation.HttpContext;
        if (!http.Request.Headers.TryGetValue(KeyHeader, out var values))
        {
            return await next(invocation).ConfigureAwait(false);
        }

        // A header that is present but empty is a client mistake, not "no key": the request is refused instead of silently running without the protection the client asked for.

        var key = values.Count == 1 ? values[0] : null;
        if (!ValidKey(key))
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter(KeyHeader)]);
        }

        var store = http.RequestServices.GetService<IIdempotencyStore>()
            ?? throw new InvalidOperationException("An operation is declared Idempotent but no IIdempotencyStore is registered; call AddEolentData.");
        var subject = http.User.FindFirst(EolentClaims.Subject)?.Value ?? throw EolentException.Unauthenticated();
        var cancellation = http.RequestAborted;
        var hash = fingerprint is null ? await HashAsync(http.Request, cancellation).ConfigureAwait(false) : await HashAsync(http, fingerprint).ConfigureAwait(false);

        var existing = await store.FindAsync(subject, key!, cancellation).ConfigureAwait(false);
        if (existing is null)
        {
            store.Claim(subject, key!, hash);
            object? result;
            try
            {
                result = await next(invocation).ConfigureAwait(false);
            }
            catch (IdempotencyConflictException)
            {
                // Another request with the same key committed first and this one saved nothing: answer from it.
                existing = await store.FindAsync(subject, key!, cancellation).ConfigureAwait(false)
                    ?? throw Unavailable(http);
                return await ReplayAsync(http, store, subject, key!, hash, existing, cancellation).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The request failed. If its claim was committed (the work was saved and something failed after it), the key is released so that a repeated request runs again: errors are not stored.
                await store.ReleaseAsync(subject, key!, CancellationToken.None).ConfigureAwait(false);
                throw;
            }

            return await WriteAndStoreAsync(http, store, subject, key!, result, cancellation).ConfigureAwait(false);
        }

        return await ReplayAsync(http, store, subject, key!, hash, existing, cancellation).ConfigureAwait(false);
    }

    private static bool ValidKey(string? key)
    {
        if (string.IsNullOrEmpty(key) || key.Length > IdempotencyLimits.MaxKeyLength)
        {
            return false;
        }

        foreach (var c in key)
        {
            if (c is < '!' or > '~')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The hash that identifies a request: method, path, query and body (not the headers, so the same body sent in another encoding counts as the same request). Public to the tests only.</summary>
    internal static async Task<string> HashAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        request.EnableBuffering();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{request.Method}\n{request.Path}{request.QueryString}\n{Confirmation(request)}")));
        var buffer = new byte[8192];
        int read;
        while ((read = await request.Body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            hash.AppendData(buffer.AsSpan(0, read));
        }

        request.Body.Position = 0;
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    // Confirming a warning makes another request (spec/warnings.md section 3). A request with no keys hashes as before.
    private static string Confirmation(HttpRequest request)
        => request.Headers.TryGetValue(AmbientConfirmation.Header, out var values) ? $"{AmbientConfirmation.Header}:{values}\n" : string.Empty;

    private static async Task<string> HashAsync(HttpContext http, Func<HttpContext, Task<string>> fingerprint)
    {
        http.Request.EnableBuffering();
        var body = await fingerprint(http).ConfigureAwait(false);
        http.Request.Body.Position = 0;
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{http.Request.Method}\n{http.Request.Path}{http.Request.QueryString}\n{Confirmation(http.Request)}{body}"))));
    }

    // Executes the result into a buffer so that the response can be both sent and stored.
    private static async Task<object?> WriteAndStoreAsync(HttpContext http, IIdempotencyStore store, string subject, string key, object? result, CancellationToken cancellationToken)
    {
        var executable = result as IResult ?? (result is null ? Results.Empty : Results.Json(result));
        var response = http.Response;
        var original = response.Body;
        using var buffer = new MemoryStream();
        response.Body = buffer;
        try
        {
            await executable.ExecuteAsync(http).ConfigureAwait(false);
        }
        finally
        {
            response.Body = original;
        }

        var bytes = buffer.ToArray();
        await original.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is < 200 or >= 300)
        {
            // An error is not stored: a claim that the work committed is released, and a repeated request runs again.
            await store.ReleaseAsync(subject, key, CancellationToken.None).ConfigureAwait(false);
        }
        else
        {
            try
            {
                var stored = await store.CompleteAsync(subject, key, new IdempotencyResponse(response.StatusCode, response.ContentType, response.Headers.Location.ToString() is { Length: > 0 } location ? location : null, response.Headers.ETag.ToString() is { Length: > 0 } etag ? etag : null, bytes), cancellationToken).ConfigureAwait(false);
                if (!stored && http.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("Eolent.Idempotency") is { } warning)
                {
                    // The handler answered with a success but saved nothing through the unit of work, so its key is not protected: a repeated request would run again.
                    LogNotClaimed(warning, http.Request.Path.ToString(), null);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The work is committed and the client has its response; the claim stays until it expires, and a repeated request meanwhile is told to try again.
                if (http.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("Eolent.Idempotency") is { } logger)
                {
                    LogNotStored(logger, exception);
                }
            }
        }

        return Results.Empty;
    }

    private static async Task<object?> ReplayAsync(HttpContext http, IIdempotencyStore store, string subject, string key, string hash, IdempotencyRecord record, CancellationToken cancellationToken)
    {
        var current = record;
        var waited = TimeSpan.Zero;
        while (true)
        {
            if (!string.Equals(current.RequestHash, hash, StringComparison.Ordinal))
            {
                throw EolentException.IdempotencyKeyReuse();
            }

            if (current.Response is { } stored)
            {
                http.Response.StatusCode = stored.Status;
                if (stored.ContentType is not null)
                {
                    http.Response.ContentType = stored.ContentType;
                }

                if (stored.Location is not null)
                {
                    http.Response.Headers.Location = stored.Location;
                }

                if (stored.ETag is not null)
                {
                    http.Response.Headers.ETag = stored.ETag;
                }

                await http.Response.Body.WriteAsync(stored.Body, cancellationToken).ConfigureAwait(false);
                return Results.Empty;
            }

            // The first request has claimed the key and not finished: give it a moment, then ask the client to come back.
            if (waited >= WaitLimit)
            {
                throw Unavailable(http);
            }

            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
            waited += PollInterval;
            current = await store.FindAsync(subject, key, cancellationToken).ConfigureAwait(false) ?? throw Unavailable(http);
        }
    }

    private static EolentException Unavailable(HttpContext http)
    {
        http.Response.Headers.RetryAfter = "1";
        return EolentException.Of("Eolent.Unavailable", 503);
    }
}
