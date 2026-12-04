using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eolent.ReferenceIdp.Claims.Tests;

public sealed class ClaimTargetTests : IDisposable
{
    private const string Key = "signing-key";
    private static readonly Guid TenantA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private readonly string _folder = Directory.CreateTempSubdirectory("claims").FullName;
    private readonly FakeTenants _tenants = new();
    private readonly FixedTime _time = new(new DateTimeOffset(2026, 11, 26, 12, 0, 0, TimeSpan.Zero));

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private ClaimTarget Target(string? key = Key) => new(() => key, _tenants, new TenantBindings(Path.Combine(_folder, "bindings.json")), _time, NullLogger<ClaimTarget>.Instance);

    private Task<ClaimAnswer> Call(ClaimTarget target, string function, string organisation, string? userinfo = null, bool sign = true, string key = Key)
    {
        var body = Encoding.UTF8.GetBytes($$"""{"function":"function/{{function}}","org":{"id":"{{organisation}}"},"userinfo":{{userinfo ?? "{}"}}}""");
        var at = _time.GetUtcNow().ToUnixTimeSeconds();
        return target.HandleAsync(body, sign ? $"t={at},v1={RequestSignature.Sign(key, at, body)}" : null, CancellationToken.None);
    }

    private static string[] Claims(ClaimAnswer answer)
    {
        var list = answer.Body!["append_claims"]!.AsArray();
        return [.. list.Select(static c => c!["key"]!.GetValue<string>() + "=" + c["value"]!.ToJsonString().Trim('"'))];
    }

    [Fact]
    public async Task An_unsigned_call_is_refused()
    {
        var answer = await Call(Target(), "preaccesstoken", "1", sign: false);
        Assert.Equal(HttpStatusCode.Unauthorized, answer.Status);
        Assert.Equal(0, _tenants.Lookups);
    }

    [Fact]
    public async Task A_call_signed_with_another_key_is_refused_and_looks_nothing_up()
    {
        var answer = await Call(Target(), "preaccesstoken", "1", key: "other");
        Assert.Equal(HttpStatusCode.Unauthorized, answer.Status);
        Assert.Equal(0, _tenants.Lookups);
    }

    [Fact]
    public async Task Without_a_signing_key_yet_the_target_answers_503()
    {
        var answer = await Call(Target(key: null), "preaccesstoken", "1");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, answer.Status);
    }

    [Fact]
    public async Task An_organisation_with_metadata_gets_its_tenant_in_the_claim()
    {
        _tenants.Set("1", TenantA);
        var answer = await Call(Target(), "preuserinfo", "1");
        Assert.Equal(HttpStatusCode.OK, answer.Status);
        Assert.Equal(["tenant_id=" + TenantA], Claims(answer));
    }

    [Fact]
    public async Task An_organisation_without_metadata_gets_a_normal_answer_and_no_tenant_id()
    {
        var answer = await Call(Target(), "preaccesstoken", "9");
        Assert.Equal(HttpStatusCode.OK, answer.Status);
        Assert.Empty(Claims(answer));
    }

    [Fact]
    public async Task A_failed_lookup_is_a_503_and_never_a_no_metadata_answer()
    {
        _tenants.Fail = true;
        var answer = await Call(Target(), "preaccesstoken", "1");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, answer.Status);
        Assert.Null(answer.Body);
    }

    [Fact]
    public async Task A_lookup_answered_with_something_that_is_not_JSON_is_also_a_503()
    {
        _tenants.Garbage = true;
        var answer = await Call(Target(), "preaccesstoken", "1");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, answer.Status);
    }

    [Fact]
    public async Task An_organisation_that_repeats_a_bound_tenant_gets_no_tenant_id()
    {
        _tenants.Set("1", TenantA);
        _tenants.Set("2", TenantA);
        var target = Target();
        Assert.Equal(["tenant_id=" + TenantA], Claims(await Call(target, "preaccesstoken", "1")));
        Assert.Empty(Claims(await Call(target, "preaccesstoken", "2")));
    }

    [Fact]
    public async Task The_access_token_gets_the_email_claims_even_when_the_organisation_has_no_tenant()
    {
        var answer = await Call(Target(), "preaccesstoken", "9", """{"email":"a@b.test","email_verified":true,"name":"A B"}""");
        Assert.Equal(["email=a@b.test", "email_verified=true", "name=A B"], Claims(answer));
    }

    [Fact]
    public async Task The_id_token_function_adds_no_email_claims_because_ZITADEL_already_puts_them_there()
    {
        _tenants.Set("1", TenantA);
        var answer = await Call(Target(), "preuserinfo", "1", """{"email":"a@b.test","email_verified":true}""");
        Assert.Equal(["tenant_id=" + TenantA], Claims(answer));
    }

    [Fact]
    public async Task A_machine_user_without_an_email_gets_the_tenant_only()
    {
        _tenants.Set("1", TenantA);
        var answer = await Call(Target(), "preaccesstoken", "1");
        Assert.Equal(["tenant_id=" + TenantA], Claims(answer));
    }

    private sealed class FakeTenants : IOrganisationTenants
    {
        private readonly System.Collections.Generic.Dictionary<string, Guid> _known = [];

        public bool Fail { get; set; }

        public bool Garbage { get; set; }

        public int Lookups { get; private set; }

        public void Set(string organisation, Guid tenant) => _known[organisation] = tenant;

        public Task<Guid?> FindAsync(string organisationId, CancellationToken cancellationToken)
        {
            Lookups++;
            if (Garbage)
            {
                throw new System.Text.Json.JsonException("not json");
            }

            return Fail ? throw new HttpRequestException("unreachable") : Task.FromResult<Guid?>(_known.TryGetValue(organisationId, out var t) ? t : null);
        }
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
