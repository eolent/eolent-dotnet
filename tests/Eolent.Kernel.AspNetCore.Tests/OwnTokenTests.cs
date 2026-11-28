using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Eolent.Kernel.AspNetCore.Tests;

/// <summary>A host that issues its own tokens: what it accepts, what it refuses, the checks of its key and the development command.</summary>
public sealed class OwnTokenTests
{
    // 64 bytes: long enough for HS384 and HS512 too, so that a token with another algorithm and this very key is refused for its algorithm alone.
    private const string Key = "a-random-signing-key-of-at-least-32-bytes-and-this-one-has-64-ok";
    private static readonly Guid Jana = Guid.Parse("11111111-0000-4000-8000-000000000001");
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");

    private static WebApplicationBuilder Builder(string environment, string? key = Key)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment });
        builder.WebHost.UseTestServer();
        if (key is not null)
        {
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Tokens:SigningKey"] = key });
        }

        return builder;
    }

    private static async Task<WebApplication> StartAsync(string environment = "Development", string? key = Key)
    {
        var builder = Builder(environment, key);
        builder.AddEolentOwnTokens(static o => o.Issuer = "shop");
        var app = builder.Build();
        app.UseAuthentication();
        app.MapGet("/who", (HttpContext context) => context.User.Identity?.IsAuthenticated == true
            ? Results.Ok(new { sub = context.User.FindFirstValue(EolentClaims.Subject), tenant = context.User.FindFirstValue(EolentClaims.Tenant) })
            : Results.Unauthorized());
        await app.StartAsync();
        return app;
    }

    private static async Task<HttpStatusCode> CallAsync(WebApplication app, string? token)
    {
        using var client = app.GetTestClient();
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return (await client.GetAsync("/who")).StatusCode;
    }

    private static string Sign(string algorithm, string key = Key, string issuer = "shop", string audience = "shop", DateTime? expires = null, bool withSubject = true)
    {
        var claims = new List<Claim>();
        if (withSubject)
        {
            claims.Add(new Claim(EolentClaims.Subject, Jana.ToString()));
        }

        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            IssuedAt = DateTime.UtcNow.AddMinutes(-10),
            NotBefore = DateTime.UtcNow.AddMinutes(-10),
            Expires = expires ?? DateTime.UtcNow.AddHours(1),
            Subject = new ClaimsIdentity(claims),
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)), algorithm),
        });
    }

    [Fact]
    public async Task A_token_the_host_issued_is_accepted_with_its_subject_and_tenant_and_a_host_principal_has_no_tenant()
    {
        await using var app = await StartAsync();
        var issuer = app.Services.GetRequiredService<IOwnTokenIssuer>();
        using var client = app.GetTestClient();

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", issuer.Issue(Jana, TenantA));
        var body = await client.GetStringAsync("/who");
        Assert.Contains(Jana.ToString(), body, StringComparison.Ordinal);
        Assert.Contains(TenantA.ToString(), body, StringComparison.Ordinal);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", issuer.Issue(Jana, null));
        Assert.Contains("\"tenant\":null", await client.GetStringAsync("/who"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_claims_of_an_issued_token_are_sub_and_tenant_id_with_the_issuer_the_audience_and_a_lifetime()
    {
        await using var app = await StartAsync();
        var token = new JsonWebTokenHandler().ReadJsonWebToken(app.Services.GetRequiredService<IOwnTokenIssuer>().Issue(Jana, TenantA, TimeSpan.FromMinutes(5)));
        Assert.Equal("HS256", token.Alg);
        Assert.Equal("shop", token.Issuer);
        Assert.Contains("shop", token.Audiences);
        Assert.Equal(Jana.ToString(), token.GetClaim(EolentClaims.Subject).Value);
        Assert.Equal(TenantA.ToString(), token.GetClaim(EolentClaims.Tenant).Value);
        Assert.InRange(token.ValidTo - DateTime.UtcNow, TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(6));
    }

    [Theory]
    [InlineData("another key")]
    [InlineData("HS384")]
    [InlineData("another issuer")]
    [InlineData("another audience")]
    [InlineData("expired")]
    [InlineData("no token")]
    [InlineData("not a token")]
    public async Task A_token_that_is_not_the_hosts_is_401(string kind)
    {
        await using var app = await StartAsync();
        string? token = kind switch
        {
            "another key" => Sign(SecurityAlgorithms.HmacSha256, "another-random-signing-key-of-at-least-32-bytes"),
            "HS384" => Sign(SecurityAlgorithms.HmacSha384),
            "another issuer" => Sign(SecurityAlgorithms.HmacSha256, issuer: "other"),
            "another audience" => Sign(SecurityAlgorithms.HmacSha256, audience: "other"),
            "expired" => Sign(SecurityAlgorithms.HmacSha256, expires: DateTime.UtcNow.AddMinutes(-5)),
            "no token" => null,
            _ => "abc.def.ghi",
        };
        Assert.Equal(HttpStatusCode.Unauthorized, await CallAsync(app, token));
    }

    [Fact]
    public async Task A_token_signed_correctly_is_accepted_by_the_same_helper_used_in_the_cases_above()
    {
        // The control of the theory above: the same helper with nothing wrong is accepted, so a 401 there is the fault it names.
        await using var app = await StartAsync();
        Assert.Equal(HttpStatusCode.OK, await CallAsync(app, Sign(SecurityAlgorithms.HmacSha256)));
    }

    [Fact]
    public async Task An_unsigned_token_is_401()
    {
        await using var app = await StartAsync();
        var none = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor { Issuer = "shop", Audience = "shop", Expires = DateTime.UtcNow.AddHours(1), Subject = new ClaimsIdentity([new Claim(EolentClaims.Subject, Jana.ToString())]) });
        Assert.Equal(HttpStatusCode.Unauthorized, await CallAsync(app, none));
    }

    [Theory]
    [InlineData(null, "is not set")]
    [InlineData("", "is not set")]
    [InlineData("too-short", "too short")]
    [InlineData("development-only-signing-key-of-the-shop-do-not-use-elsewhere", "development key")]
    public void A_host_outside_Development_does_not_start_with_a_missing_short_or_development_key_and_never_prints_the_key(string? key, string reason)
    {
        var builder = Builder("Production", key);
        var failure = Assert.Throws<InvalidOperationException>(() => builder.AddEolentOwnTokens(static o => o.Issuer = "shop"));
        Assert.Contains("Tokens:SigningKey", failure.Message, StringComparison.Ordinal);
        Assert.Contains(reason, failure.Message, StringComparison.Ordinal);
        if (!string.IsNullOrEmpty(key))
        {
            Assert.DoesNotContain(key, failure.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_host_outside_Development_starts_with_a_key_of_its_own()
    {
        await using var app = await StartAsync("Production");
        Assert.Equal(HttpStatusCode.OK, await CallAsync(app, app.Services.GetRequiredService<IOwnTokenIssuer>().Issue(Jana, TenantA)));
    }

    [Fact]
    public async Task A_development_key_is_fine_in_Development_but_a_missing_one_is_not_even_there()
    {
        await using var app = await StartAsync("Development", "development-only-signing-key-of-the-shop-do-not-use-elsewhere");
        Assert.Equal(HttpStatusCode.OK, await CallAsync(app, app.Services.GetRequiredService<IOwnTokenIssuer>().Issue(Jana, TenantA)));
        Assert.Throws<InvalidOperationException>(() => Builder("Development", null).AddEolentOwnTokens(static o => o.Issuer = "shop"));
    }

    [Fact]
    public void The_issuer_and_the_setting_name_are_options()
    {
        Assert.Throws<ArgumentException>(() => Builder("Development").AddEolentOwnTokens(static _ => { }));
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        var failure = Assert.Throws<InvalidOperationException>(() => builder.AddEolentOwnTokens(static o => (o.Issuer, o.SigningKeySetting) = ("shop", "Jwt:Key")));
        Assert.Contains("Jwt:Key", failure.Message, StringComparison.Ordinal);
        Assert.Contains("Jwt__Key", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_development_command_prints_a_token_in_Development_and_refuses_elsewhere()
    {
        await using var development = await StartAsync();
        var output = new StringWriter();
        var error = new StringWriter();
        Assert.True(EolentDevelopmentTokens.TryRun(["--mint-token", $"sub={Jana}", $"tenant={TenantA}"], development.Services, development.Environment, out var code, output, error));
        Assert.Equal(0, code);
        var token = output.ToString().Trim();
        Assert.Equal(HttpStatusCode.OK, await CallAsync(development, token));
        Assert.Equal(TenantA.ToString(), new JsonWebTokenHandler().ReadJsonWebToken(token).GetClaim(EolentClaims.Tenant).Value);

        output = new StringWriter();
        Assert.True(EolentDevelopmentTokens.TryRun(["--mint-token", $"sub={Jana}", "tenant=none"], development.Services, development.Environment, out code, output, error));
        Assert.Throws<ArgumentException>(() => new JsonWebTokenHandler().ReadJsonWebToken(output.ToString().Trim()).GetClaim(EolentClaims.Tenant));

        await using var production = await StartAsync("Production");
        output = new StringWriter();
        error = new StringWriter();
        Assert.True(EolentDevelopmentTokens.TryRun(["--mint-token", $"sub={Jana}", $"tenant={TenantA}"], production.Services, production.Environment, out code, output, error));
        Assert.Equal(2, code);
        Assert.Equal(string.Empty, output.ToString());
        Assert.Contains("Development", error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("sub=not-a-uuid", "tenant=none")]
    [InlineData("tenant=none")]
    [InlineData("sub=11111111-0000-4000-8000-000000000001")]
    [InlineData("sub=11111111-0000-4000-8000-000000000001", "tenant=xyz")]
    public async Task The_development_command_refuses_a_missing_or_bad_argument_and_ignores_a_command_line_without_it(params string[] arguments)
    {
        await using var app = await StartAsync();
        var output = new StringWriter();
        var error = new StringWriter();
        Assert.True(EolentDevelopmentTokens.TryRun(["--mint-token", .. arguments], app.Services, app.Environment, out var code, output, error));
        Assert.Equal(2, code);
        Assert.Equal(string.Empty, output.ToString());
        Assert.Contains("tenant=<uuid>|none", error.ToString(), StringComparison.Ordinal);
        Assert.False(EolentDevelopmentTokens.TryRun(["--urls", "http://x"], app.Services, app.Environment, out _));
    }
}
