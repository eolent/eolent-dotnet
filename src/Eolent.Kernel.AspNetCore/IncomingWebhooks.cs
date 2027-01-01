using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Events;
using Eolent.Kernel.Idempotency;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace Eolent.Kernel.AspNetCore;

/// <summary>Finds the tenant of an incoming-webhook endpoint from the URL segment that names a tenant's registration with the sender.</summary>
public interface IIncomingWebhookRegistrations
{
    /// <summary>The tenant registered under <paramref name="segment"/> for the endpoint <paramref name="endpoint"/>, or null when there is none.</summary>
    Task<Guid?> FindTenantAsync(string endpoint, string segment, CancellationToken cancellationToken);
}

/// <summary>The hash of an HMAC signature scheme.</summary>
public enum IncomingHmacAlgorithm
{
    /// <summary>HMAC-SHA256.</summary>
    Sha256,

    /// <summary>HMAC-SHA512.</summary>
    Sha512,
}

/// <summary>How an HMAC signature is written in its header.</summary>
public enum IncomingSignatureEncoding
{
    /// <summary>Lower- or upper-case hexadecimal.</summary>
    Hex,

    /// <summary>Base64.</summary>
    Base64,
}

/// <summary>A sender's own HMAC scheme: the header, the hash, how the signature is written and what is signed.</summary>
public sealed class IncomingHmacScheme
{
    /// <summary>The header that carries the signature, for example <c>X-Signature</c>.</summary>
    public required string Header { get; init; }

    /// <summary>The hash. Default SHA-256.</summary>
    public IncomingHmacAlgorithm Algorithm { get; init; } = IncomingHmacAlgorithm.Sha256;

    /// <summary>How the signature is written. Default hexadecimal.</summary>
    public IncomingSignatureEncoding Encoding { get; init; } = IncomingSignatureEncoding.Hex;

    /// <summary>A text before the signature in the header, for example <c>sha256=</c>; empty when there is none.</summary>
    public string Prefix { get; init; } = string.Empty;

    /// <summary>
    /// A header with the time of sending in Unix seconds, when the sender signs <c>{timestamp}.{body}</c>; then a request outside the tolerance is refused. Null: the body alone is signed and no
    /// replay window applies beyond the event id.
    /// </summary>
    public string? TimestampHeader { get; init; }

    /// <summary>Whether the secret setting holds the key as Base64 (true) or as text (false, default).</summary>
    public bool SecretIsBase64 { get; init; }
}

/// <summary>How an incoming-webhook endpoint checks and handles calls (spec/events.md section 10).</summary>
public sealed class IncomingWebhookOptions
{
    /// <summary>The route parameter that names the tenant's registration with the sender, resolved by <see cref="IIncomingWebhookRegistrations"/>. Set this or <see cref="BoundTenant"/>.</summary>
    public string? TenantRouteParameter { get; set; }

    /// <summary>The tenant of an endpoint bound to one tenant (the module's bound tenant, or the built-in tenant of a single deployment). Set this or <see cref="TenantRouteParameter"/>.</summary>
    public Func<IServiceProvider, Guid?>? BoundTenant { get; set; }

    /// <summary>The secret setting that holds the sender's signing secret, read in the endpoint's tenant.</summary>
    public string SecretSetting { get; set; } = string.Empty;

    /// <summary>A sender's own HMAC scheme; null (default) verifies Standard Webhooks (<c>webhook-id</c>, <c>webhook-timestamp</c>, <c>webhook-signature</c>, a <c>whsec_</c> secret).</summary>
    public IncomingHmacScheme? Hmac { get; set; }

    /// <summary>
    /// The user of an HTTP Basic credential (ADR 0035 decision 4), for a sender that cannot sign a request. When set, the request is verified by the <c>Authorization: Basic</c> header instead of a signature: the
    /// password is compared in constant time with <see cref="SecretSetting"/>, the user with this value. It carries no timestamp, so replay protection is the claimed event id only (set
    /// <see cref="EventIdJsonPath"/>), and the endpoint must be served over TLS. Not together with <see cref="Hmac"/>.
    /// </summary>
    public string? BasicUser { get; set; }

    /// <summary>The header with the sender's event id. Default <c>webhook-id</c>; not read when <see cref="EventIdJsonPath"/> is set.</summary>
    public string? EventIdHeader { get; set; } = "webhook-id";

    /// <summary>A dot path into the JSON body with the sender's event id (for example <c>id</c> or <c>event.id</c>), read only after verification; when set it is used instead of <see cref="EventIdHeader"/>.</summary>
    public string? EventIdJsonPath { get; set; }

    /// <summary>The largest body read. Default 256 KiB; a larger one is <c>413</c>.</summary>
    public int MaxBodyBytes { get; set; } = 256 * 1024;

    /// <summary>How far the sender's timestamp may be from now. Default 5 minutes.</summary>
    public TimeSpan Tolerance { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How long an event id and its response are kept. Default 7 days, the least the specification allows; keep it at least as long as the sender retries.</summary>
    public TimeSpan KeepEventIds { get; set; } = TimeSpan.FromDays(7);

    /// <summary>
    /// The error code of the module that answers <c>409</c> while the first request with the same event id is still being processed (a module code: the module declares it in its manifest's
    /// <c>errors</c> with its messages). Required.
    /// </summary>
    public string ProcessingErrorCode { get; set; } = string.Empty;
}

/// <summary>A verified notification, as the handler of an incoming-webhook endpoint gets it.</summary>
/// <param name="Endpoint">The endpoint's name.</param>
/// <param name="TenantId">The tenant of the endpoint, already the current tenant.</param>
/// <param name="EventId">The sender's event id.</param>
/// <param name="Body">The raw body, as verified.</param>
/// <param name="Headers">The request headers.</param>
public sealed record IncomingWebhook(string Endpoint, Guid TenantId, string EventId, ReadOnlyMemory<byte> Body, IHeaderDictionary Headers)
{
    /// <summary>The body as JSON.</summary>
    /// <exception cref="JsonException">The body is not JSON.</exception>
    public JsonDocument ReadJson() => JsonDocument.Parse(Body);
}

/// <summary>
/// Maps endpoints that receive calls from outside services (spec/events.md section 10, ADR 0021 decision 6). Before the handler runs the helper, in this order: limits the body while it is read
/// (<c>413</c>); sets the tenant from the endpoint's configuration, never from the body (an unknown registration is the same <c>401</c> as a bad signature); verifies the signature on the raw bytes
/// with the secret setting of that tenant and refuses a timestamp outside the tolerance (<c>401</c>); claims the sender's event id in the idempotency store, keyed with the endpoint and the tenant, so
/// a repeat returns the first response and has no second effect (<c>409</c> while the first still runs); and runs the handler as the <c>system</c> actor with <c>x-component</c>
/// <c>incoming-webhook:&lt;name&gt;</c>. The claim is saved with the handler's unit of work; a handler that fails releases it, so the sender's retry runs again.
/// </summary>
public static partial class EolentIncomingWebhooks
{
    private const string StandardPrefix = "whsec_";

    /// <summary>
    /// Maps <c>POST</c> <paramref name="pattern"/> (outside <c>/api/v1</c>, outside the user API's authentication and the API description) as the incoming-webhook endpoint
    /// <paramref name="name"/>, with <paramref name="handler"/> run for each verified notification that is new.
    /// </summary>
    public static IEndpointConventionBuilder MapEolentIncomingWebhook(
        this IEndpointRouteBuilder endpoints,
        string pattern,
        string name,
        Action<IncomingWebhookOptions> configure,
        Func<IncomingWebhook, IServiceProvider, CancellationToken, Task<IResult>> handler)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentException.ThrowIfNullOrEmpty(pattern);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(configure);
        ArgumentNullException.ThrowIfNull(handler);
        if (pattern.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("An incoming-webhook endpoint lives outside /api/: it is not an operation of the API.", nameof(pattern));
        }

        var options = new IncomingWebhookOptions();
        configure(options);
        Validate(name, options);
        return endpoints.MapPost(pattern, (HttpContext context) => HandleAsync(context, name, options, handler))
            .WithMetadata(new EolentTenancyAttribute(Tenancy.None))
            .ExcludeFromDescription();
    }

    private static void Validate(string name, IncomingWebhookOptions options)
    {
        if ((options.TenantRouteParameter is null) == (options.BoundTenant is null))
        {
            throw new ArgumentException($"The incoming webhook \"{name}\" needs exactly one of TenantRouteParameter and BoundTenant.");
        }

        if (options.BasicUser is not null && (options.Hmac is not null || options.BasicUser.Length == 0 || options.BasicUser.Contains(':', StringComparison.Ordinal)))
        {
            throw new ArgumentException($"The incoming webhook \"{name}\" has a Basic user that is empty or has a colon, or has an HMAC scheme as well.");
        }

        if (string.IsNullOrEmpty(options.SecretSetting) || string.IsNullOrEmpty(options.ProcessingErrorCode))
        {
            throw new ArgumentException($"The incoming webhook \"{name}\" needs a SecretSetting and a ProcessingErrorCode.");
        }

        if (options.MaxBodyBytes <= 0 || options.Tolerance <= TimeSpan.Zero || options.KeepEventIds < TimeSpan.FromDays(7))
        {
            throw new ArgumentException($"The incoming webhook \"{name}\" needs a positive body limit and tolerance, and keeps event ids at least 7 days.");
        }
    }

    private static async Task HandleAsync(HttpContext context, string name, IncomingWebhookOptions options, Func<IncomingWebhook, IServiceProvider, CancellationToken, Task<IResult>> handler)
    {
        var services = context.RequestServices;
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("Eolent.IncomingWebhooks");
        var cancellation = context.RequestAborted;

        // Nobody can confirm a warning for a message of another system (spec/warnings.md section 6).
        using var confirmation = AmbientConfirmation.Use(null);

        // 1. The body, capped while it is read.
        var body = await ReadBodyAsync(context.Request, options.MaxBodyBytes, cancellation).ConfigureAwait(false);

        // 2. The tenant, from the endpoint's configuration only.
        var tenant = await TenantAsync(context, name, options, services, cancellation).ConfigureAwait(false);
        if (tenant is not { } tenantId)
        {
            LogRefused(logger, name, "no registration");
            throw EolentException.Unauthenticated();
        }

        using var ambientTenant = AmbientTenantContext.Use(tenantId);
        using var actor = AmbientEventContext.Use(new EventContext(tenantId, ActorType.System, null)
        {
            ActorExtensions = new Dictionary<string, string> { ["x-component"] = "incoming-webhook:" + name },
        });

        // 3. The signature, on the raw bytes, with the tenant's secret.
        var secret = await services.GetRequiredService<ISettings>().GetAsync<string>(options.SecretSetting, new SettingContext(tenantId), cancellation).ConfigureAwait(false);
        var now = (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
        var failure = options.BasicUser is { } basicUser ? VerifyBasic(context.Request.Headers, basicUser, secret) : options.Hmac is null ? VerifyStandard(context.Request.Headers, body, secret, now, options.Tolerance) : VerifyHmac(options.Hmac, context.Request.Headers, body, secret, now, options.Tolerance);
        if (failure is not null)
        {
            LogRefused(logger, name, failure);
            throw EolentException.Unauthenticated();
        }

        // 4. The sender's event id, read only now, claimed for the endpoint in the tenant.
        var eventId = EventId(options, context.Request.Headers, body);
        if (string.IsNullOrEmpty(eventId))
        {
            LogRefused(logger, name, "no event id");
            throw new EolentValidationException([new ValidationItem("Eolent.Validation.Required", options.EventIdJsonPath is null ? null : "/" + options.EventIdJsonPath.Replace('.', '/'), options.EventIdJsonPath is null ? options.EventIdHeader ?? "webhook-id" : null)]);
        }

        var store = services.GetRequiredService<IIdempotencyStore>();
        if (!store.KeepsResponsesForAGivenTime)
        {
            // Checked before any work: a store that keeps event ids only 24 hours would let a sender's late retry run the effect again.
            throw new InvalidOperationException($"The incoming webhook \"{name}\" needs an idempotency store that keeps a response for {options.KeepEventIds.TotalDays} days (the data layer's, AddEolentData).");
        }

        var subject = "incoming-webhook:" + name;
        var key = eventId.Length <= IdempotencyLimits.MaxKeyLength ? eventId : "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(eventId)));
        var hash = Convert.ToHexStringLower(SHA256.HashData(body));
        var existing = await store.FindAsync(subject, key, cancellation).ConfigureAwait(false);
        if (existing is not null)
        {
            await ReplayAsync(context, existing, hash, logger, name, options).ConfigureAwait(false);
            return;
        }

        store.Claim(subject, key, hash);
        var unitOfWork = services.GetRequiredService<IUnitOfWork>();
        IdempotencyResponse response;
        try
        {
            var result = await handler(new IncomingWebhook(name, tenantId, eventId, body, context.Request.Headers), services, cancellation).ConfigureAwait(false);
            response = await BufferAsync(context, result).ConfigureAwait(false);

            // Only a 2xx answer commits what the scope holds, the claim with it (a handler that saved nothing still gets its event id protected); a failed answer commits nothing more,
            // so the sender's retry runs again. A handler that commits its own work must therefore answer 2xx once it has saved.
            if (response.Status is >= 200 and < 300)
            {
                await unitOfWork.CommitAsync(cancellation).ConfigureAwait(false);
            }

            await context.Response.Body.WriteAsync(response.Body, context.RequestAborted).ConfigureAwait(false);
        }
        catch (IdempotencyConflictException)
        {
            // Another request with the same event id committed first: this one did nothing, and answers from that one.
            var winner = await store.FindAsync(subject, key, cancellation).ConfigureAwait(false);
            await ReplayAsync(context, winner, hash, logger, name, options).ConfigureAwait(false);
            return;
        }
        catch
        {
            await store.ReleaseAsync(subject, key, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        if (response.Status is >= 200 and < 300)
        {
            // The effect is committed, so the event id must stay claimed whatever the size of the answer: a body too large to keep is kept empty (a repeat gets the status), never dropped.
            var kept = response.Body.Length > IdempotencyLimits.MaxStoredBodyBytes ? response with { Body = [] } : response;
            await store.CompleteAsync(subject, key, kept, options.KeepEventIds, CancellationToken.None).ConfigureAwait(false);
        }
        else
        {
            await store.ReleaseAsync(subject, key, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static async Task<byte[]> ReadBodyAsync(HttpRequest request, int limit, CancellationToken cancellation)
    {
        if (request.ContentLength > limit)
        {
            throw EolentException.Of("Eolent.PayloadTooLarge", StatusCodes.Status413PayloadTooLarge);
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, cancellation).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > limit)
            {
                throw EolentException.Of("Eolent.PayloadTooLarge", StatusCodes.Status413PayloadTooLarge);
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static async Task<Guid?> TenantAsync(HttpContext context, string name, IncomingWebhookOptions options, IServiceProvider services, CancellationToken cancellation)
    {
        if (options.BoundTenant is { } bound)
        {
            return bound(services);
        }

        var segment = context.Request.RouteValues[options.TenantRouteParameter!] as string;
        if (string.IsNullOrEmpty(segment))
        {
            return null;
        }

        var registrations = services.GetService<IIncomingWebhookRegistrations>()
            ?? throw new InvalidOperationException($"The incoming webhook \"{name}\" takes its tenant from a registration: register an IIncomingWebhookRegistrations.");
        return await registrations.FindTenantAsync(name, segment, cancellation).ConfigureAwait(false);
    }

    // Standard Webhooks: the signed content is "{webhook-id}.{webhook-timestamp}.{body}", the key the Base64 after "whsec_", the header a space-separated list of "v1,<base64>".
    private static string? VerifyStandard(IHeaderDictionary headers, byte[] body, string secret, DateTimeOffset now, TimeSpan tolerance)
    {
        var id = Single(headers, "webhook-id");
        var timestamp = Single(headers, "webhook-timestamp");
        var signatures = Single(headers, "webhook-signature");
        if (id is null || timestamp is null || signatures is null)
        {
            return "missing headers";
        }

        if (OutsideTolerance(timestamp, now, tolerance))
        {
            return "timestamp outside the tolerance";
        }

        if (!TryKey(secret.StartsWith(StandardPrefix, StringComparison.Ordinal) ? secret[StandardPrefix.Length..] : secret, base64: true, out var key))
        {
            return "no secret";
        }

        var signed = Encoding.UTF8.GetBytes(id + "." + timestamp + ".").Concat(body).ToArray();
        var expected = HMACSHA256.HashData(key, signed);
        foreach (var part in signatures.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var comma = part.IndexOf(',', StringComparison.Ordinal);
            if (comma > 0 && part[..comma] == "v1" && TryBase64(part[(comma + 1)..], out var given) && CryptographicOperations.FixedTimeEquals(given, expected))
            {
                return null;
            }
        }

        return "signature does not match";
    }

    // Basic credentials (ADR 0035 decision 4): the user and the password, each compared in constant time (as hashes, so the length does not show).
    private static string? VerifyBasic(IHeaderDictionary headers, string user, string secret)
    {
        var header = Single(headers, "Authorization");
        if (header is null || !header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(secret))
        {
            return "no credential";
        }

        string decoded;
        try
        {
            decoded = Encoding.UTF8.GetString(Convert.FromBase64String(header["Basic ".Length..].Trim()));
        }
        catch (FormatException)
        {
            return "credential is not readable";
        }

        var colon = decoded.IndexOf(':', StringComparison.Ordinal);
        if (colon < 0)
        {
            return "credential is not readable";
        }

        var userMatches = CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(decoded[..colon])), SHA256.HashData(Encoding.UTF8.GetBytes(user)));
        var passwordMatches = CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(decoded[(colon + 1)..])), SHA256.HashData(Encoding.UTF8.GetBytes(secret)));
        return userMatches && passwordMatches ? null : "credential does not match";
    }

    private static string? VerifyHmac(IncomingHmacScheme scheme, IHeaderDictionary headers, byte[] body, string secret, DateTimeOffset now, TimeSpan tolerance)
    {
        var header = Single(headers, scheme.Header);
        if (header is null || !header.StartsWith(scheme.Prefix, StringComparison.Ordinal))
        {
            return "missing signature";
        }

        var signed = body;
        if (scheme.TimestampHeader is { } timestampHeader)
        {
            var timestamp = Single(headers, timestampHeader);
            if (timestamp is null || OutsideTolerance(timestamp, now, tolerance))
            {
                return "timestamp outside the tolerance";
            }

            signed = Encoding.UTF8.GetBytes(timestamp + ".").Concat(body).ToArray();
        }

        if (!TryKey(secret, scheme.SecretIsBase64, out var key))
        {
            return "no secret";
        }

        var expected = scheme.Algorithm == IncomingHmacAlgorithm.Sha512 ? HMACSHA512.HashData(key, signed) : HMACSHA256.HashData(key, signed);
        var text = header[scheme.Prefix.Length..].Trim();
        byte[] given;
        try
        {
            given = scheme.Encoding == IncomingSignatureEncoding.Hex ? Convert.FromHexString(text) : Convert.FromBase64String(text);
        }
        catch (FormatException)
        {
            return "signature is not readable";
        }

        return CryptographicOperations.FixedTimeEquals(given, expected) ? null : "signature does not match";
    }

    private static bool OutsideTolerance(string timestamp, DateTimeOffset now, TimeSpan tolerance)
        => !long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || Math.Abs((now - DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(seconds, 0, 253402300799))).TotalSeconds) > tolerance.TotalSeconds;

    private static bool TryKey(string secret, bool base64, out byte[] key)
    {
        key = [];
        if (string.IsNullOrEmpty(secret))
        {
            return false;
        }

        if (!base64)
        {
            key = Encoding.UTF8.GetBytes(secret);
            return true;
        }

        return TryBase64(secret, out key);
    }

    private static bool TryBase64(string text, out byte[] bytes)
    {
        bytes = new byte[(text.Length * 3 / 4) + 3];
        if (Convert.TryFromBase64String(text, bytes, out var written))
        {
            bytes = bytes[..written];
            return true;
        }

        bytes = [];
        return false;
    }

    private static string? Single(IHeaderDictionary headers, string name)
        => headers.TryGetValue(name, out StringValues values) && values.Count == 1 && !string.IsNullOrEmpty(values[0]) ? values[0] : null;

    // A JSON path wins when it is set (a sender's own scheme); otherwise the header, webhook-id by default.
    private static string? EventId(IncomingWebhookOptions options, IHeaderDictionary headers, byte[] body)
    {
        if (options.EventIdJsonPath is null)
        {
            return Single(headers, options.EventIdHeader ?? "webhook-id");
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var element = document.RootElement;
            foreach (var part in options.EventIdJsonPath!.Split('.'))
            {
                if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(part, out element))
                {
                    return null;
                }
            }

            return element.ValueKind switch
            {
                JsonValueKind.String => element.GetString(),
                JsonValueKind.Number => element.GetRawText(),
                _ => null,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task ReplayAsync(HttpContext context, IdempotencyRecord? record, string hash, ILogger logger, string name, IncomingWebhookOptions options)
    {
        if (record?.Response is not { } stored)
        {
            // The first notification with this id is still being processed (or died before its response was kept): the sender tries again later.
            throw EolentException.Of(options.ProcessingErrorCode, StatusCodes.Status409Conflict);
        }

        if (!string.Equals(record.RequestHash, hash, StringComparison.Ordinal))
        {
            LogDifferentBody(logger, name);
        }

        context.Response.StatusCode = stored.Status;
        if (stored.ContentType is not null)
        {
            context.Response.ContentType = stored.ContentType;
        }

        await context.Response.Body.WriteAsync(stored.Body, context.RequestAborted).ConfigureAwait(false);
    }

    // Runs the handler's result into a buffer, so the status can decide the commit and the response can be kept for repeats; the caller sends the body.
    private static async Task<IdempotencyResponse> BufferAsync(HttpContext context, IResult result)
    {
        var original = context.Response.Body;
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        try
        {
            await result.ExecuteAsync(context).ConfigureAwait(false);
        }
        finally
        {
            context.Response.Body = original;
        }

        return new IdempotencyResponse(context.Response.StatusCode, context.Response.ContentType, null, null, buffer.ToArray());
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "An incoming webhook for {Endpoint} was refused: {Reason}")]
    private static partial void LogRefused(ILogger logger, string endpoint, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "An incoming webhook for {Endpoint} repeated an event id with another body; the first response was returned")]
    private static partial void LogDifferentBody(ILogger logger, string endpoint);
}
