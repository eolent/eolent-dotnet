using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Testing;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Eolent.Samples.Minimal;

/// <summary>
/// The tokens of people the sample's test identity provider signs in, as a company's identity provider would: issuer <see cref="Issuer"/>, the person's own subject, a verified address
/// <c>&lt;subject&gt;@&lt;tenant slug&gt;.example</c> and a groups claim, signed with the key of the test token issuer, so for tests only. The identity module binds such a person to a user of the tenant (an invitation of
/// the address, else auto-provisioning). A subject that is a principal id (a seeded user) gets a token of the test token issuer instead, which names the user itself: a seeded user is active already, so no sign-in
/// binds a provider's person to it.
/// </summary>
internal sealed class ProviderTokens(RSA key, TestTokenIssuer own)
{
    /// <summary>The issuer of the provider's tokens; the bearer authentication accepts it next to the test token issuer.</summary>
    public const string Issuer = "urn:eolent:conformance-provider";

    /// <summary>The person whose grants come from the permission service in the external grants run.</summary>
    public const string ExternalMember = "conformance-external-member";

    private static readonly Dictionary<Guid, string> Slugs = new()
    {
        [ConformanceFixture.TenantA] = "alpha",
        [ConformanceFixture.TenantB] = "beta",
        [Development.TenantGamma] = "gamma",
    };

    private readonly JsonWebTokenHandler _handler = new();

    /// <summary>A token of <paramref name="subject"/> in <paramref name="tenant"/> (null: a host operator's), with <paramref name="groups"/> (null: no groups claim), issued now.</summary>
    public string Issue(string subject, Guid? tenant, IReadOnlyList<string>? groups, TimeSpan lifetime)
    {
        var now = DateTimeOffset.UtcNow;
        var claims = new Dictionary<string, object> { ["sub"] = subject, ["iat"] = now.ToUnixTimeSeconds() };
        if (tenant is { } id)
        {
            claims["tenant_id"] = id.ToString();
        }

        if (groups is not null)
        {
            claims["groups"] = groups.ToArray();
        }

        if (Guid.TryParse(subject, out _))
        {
            return own.IssueClaims(claims, lifetime);
        }

        if (tenant is { } known)
        {
            claims["email"] = subject + "@" + (Slugs.TryGetValue(known, out var slug) ? slug : throw new ArgumentException("Unknown tenant " + known, nameof(tenant))) + ".example";
            claims["email_verified"] = true;
        }

        claims.Remove("iat");
        return _handler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = TestTokenIssuer.Audience,
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = (now + lifetime).UtcDateTime,
            Claims = claims,
            SigningCredentials = new SigningCredentials(new RsaSecurityKey(key) { KeyId = "eolent-test-key" }, SecurityAlgorithms.RsaSha256),
        });
    }
}

/// <summary>
/// The group token endpoint of the hub's conformance suite (its <c>EOLENT_GROUP_TOKEN_URL</c>): <c>POST /group-tokens</c> with <c>{"subject", "tenantId", "groups"}</c> answers <c>{"token"}</c>, a
/// <see cref="ProviderTokens"/> token that lives 60 seconds. A listener of its own on the loopback interface, at <c>EOLENT_GROUP_TOKENS_PORT</c>, so it is never part of the API or its description.
/// </summary>
internal sealed class GroupTokenEndpoint(ProviderTokens tokens, int port) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var listener = new HttpListener();
        listener.Prefixes.Add("http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/group-tokens/");
        listener.Start();
        using var stop = stoppingToken.Register(listener.Stop);
        while (!stoppingToken.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }

            await AnswerAsync(context).ConfigureAwait(false);
        }
    }

    private async Task AnswerAsync(HttpListenerContext context)
    {
        int status;
        object body;
        try
        {
            if (context.Request.HttpMethod != "POST")
            {
                throw new InvalidOperationException("POST only.");
            }

            using var request = await JsonDocument.ParseAsync(context.Request.InputStream).ConfigureAwait(false);
            var root = request.RootElement;
            var subject = root.TryGetProperty("subject", out var s) && s.ValueKind == JsonValueKind.String && s.GetString() is { Length: > 0 } text ? text : throw new InvalidOperationException("A subject is required.");
            Guid? tenant = root.TryGetProperty("tenantId", out var t) && t.ValueKind == JsonValueKind.String ? Guid.Parse(t.GetString()!) : null;
            IReadOnlyList<string>? groups = root.TryGetProperty("groups", out var g) ? [.. g.EnumerateArray().Select(static x => x.GetString()!)] : null;
            status = 200;
            body = new { token = tokens.Issue(subject, tenant, groups, TimeSpan.FromSeconds(60)) };
        }
        catch (Exception failure) when (failure is InvalidOperationException or FormatException or JsonException or ArgumentException)
        {
            status = 400;
            body = new { error = failure.Message };
        }

        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(body));
        try
        {
            context.Response.StatusCode = status;
            context.Response.ContentType = "application/json";
            await context.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
            context.Response.Close();
        }
        catch (Exception failure) when (failure is IOException or HttpListenerException or ObjectDisposedException)
        {
            // The client went away: its request is lost, the listener and the sample go on.
        }
    }
}
