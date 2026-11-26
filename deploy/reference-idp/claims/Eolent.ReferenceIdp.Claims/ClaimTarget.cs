using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Eolent.ReferenceIdp.Claims;

/// <summary>What the target answers ZITADEL.</summary>
/// <param name="Status">The HTTP status.</param>
/// <param name="Body">The JSON body, or <c>null</c> for none.</param>
internal sealed record ClaimAnswer(HttpStatusCode Status, JsonNode? Body);

/// <summary>
/// The action target of ZITADEL's Actions v2 (functions <c>preaccesstoken</c> and <c>preuserinfo</c>, target type <c>restCall</c>): it gives every token the <c>tenant_id</c> claim, the tenant UUID read from the
/// metadata of the user's organisation. Four cases are kept apart:
/// <list type="bullet">
/// <item>a call that is unsigned, wrongly signed or stale: <c>401</c>;</item>
/// <item>a lookup that <b>fails</b> (ZITADEL's API unreachable, an error status, a timeout): <c>503</c>, so the token request fails instead of issuing a token that looks like a no-metadata one;</item>
/// <item>an organisation with no usable metadata, or in conflict with the first binding: <c>200</c> with <b>no</b> <c>tenant_id</c> (the kernel then refuses the token with 401);</item>
/// <item>a valid, first or repeated binding: <c>200</c> with the claim.</item>
/// </list>
/// The access token also gets <c>email</c>, <c>email_verified</c> and <c>name</c> from the user's data, because ZITADEL puts them only in the id token and the userinfo response and the identity module binds a
/// person by the verified e-mail of the access token.
/// </summary>
internal sealed partial class ClaimTarget(Func<string?> signingKey, IOrganisationTenants tenants, TenantBindings bindings, TimeProvider time, ILogger<ClaimTarget> logger)
{
    /// <summary>The claim the kernel reads.</summary>
    public const string TenantClaim = "tenant_id";

    /// <summary>Answers one call.</summary>
    public async Task<ClaimAnswer> HandleAsync(ReadOnlyMemory<byte> body, string? signatureHeader, CancellationToken cancellationToken)
    {
        var key = signingKey();
        if (string.IsNullOrEmpty(key))
        {
            LogNoKey(logger);
            return new ClaimAnswer(HttpStatusCode.ServiceUnavailable, null);
        }

        if (!RequestSignature.IsValid(key, signatureHeader, body.Span, time.GetUtcNow()))
        {
            LogRejected(logger);
            return new ClaimAnswer(HttpStatusCode.Unauthorized, null);
        }

        JsonElement root;
        try
        {
            root = JsonDocument.Parse(body).RootElement;
        }
        catch (JsonException)
        {
            return new ClaimAnswer(HttpStatusCode.BadRequest, null);
        }

        var function = root.TryGetProperty("function", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() ?? string.Empty : string.Empty;
        var organisation = root.TryGetProperty("org", out var org) && org.ValueKind == JsonValueKind.Object && org.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null;
        var claims = new List<JsonObject>();

        if (function.EndsWith("preaccesstoken", StringComparison.Ordinal) && root.TryGetProperty("userinfo", out var user) && user.ValueKind == JsonValueKind.Object && user.TryGetProperty("email", out _))
        {
            foreach (var name in new[] { "email", "email_verified", "name" })
            {
                if (user.TryGetProperty(name, out var value))
                {
                    claims.Add(Claim(name, JsonValue.Create(value.Clone())));
                }
            }
        }

        if (string.IsNullOrEmpty(organisation))
        {
            LogNoOrganisation(logger, function);
        }
        else
        {
            Guid? tenant;
            try
            {
                tenant = await tenants.FindAsync(organisation, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or JsonException)
            {
                LogLookupFailed(logger, organisation, ex);
                return new ClaimAnswer(HttpStatusCode.ServiceUnavailable, null);
            }

            if (tenant is null)
            {
                LogNoTenant(logger, organisation);
            }
            else if (bindings.Bind(organisation, tenant.Value) == BindingOutcome.Bound)
            {
                claims.Insert(0, Claim(TenantClaim, tenant.Value.ToString()));
            }
            else
            {
                LogConflict(logger, organisation, tenant.Value);
            }
        }

        LogAnswered(logger, function, organisation ?? "-", claims.Count);
        return new ClaimAnswer(HttpStatusCode.OK, new JsonObject { ["append_claims"] = new JsonArray(claims.Select(static c => (JsonNode?)c).ToArray()) });
    }

    private static JsonObject Claim(string key, JsonNode? value) => new() { ["key"] = key, ["value"] = value };

    [LoggerMessage(Level = LogLevel.Error, Message = "No signing key yet: the target answers 503 until bootstrap.sh has written it.")]
    private static partial void LogNoKey(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Rejected a call with a missing, wrong or stale signature.")]
    private static partial void LogRejected(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The call names no organisation (function {Function}): no tenant_id.")]
    private static partial void LogNoOrganisation(ILogger logger, string function);

    [LoggerMessage(Level = LogLevel.Error, Message = "The metadata lookup for organisation {Organisation} FAILED: answering 503 so the token request fails.")]
    private static partial void LogLookupFailed(ILogger logger, string organisation, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Organisation {Organisation} has no usable tenant_id metadata: no tenant_id claim.")]
    private static partial void LogNoTenant(ILogger logger, string organisation);

    [LoggerMessage(Level = LogLevel.Warning, Message = "CONFLICT: organisation {Organisation} reports tenant {Tenant}, which is bound to another organisation or differs from its own binding: no tenant_id claim.")]
    private static partial void LogConflict(ILogger logger, string organisation, Guid tenant);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Function} organisation={Organisation} appended {Count} claim(s).")]
    private static partial void LogAnswered(ILogger logger, string function, string organisation, int count);
}
