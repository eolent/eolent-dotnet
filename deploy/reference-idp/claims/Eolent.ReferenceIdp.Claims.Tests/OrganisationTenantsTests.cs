using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.ReferenceIdp.Claims.Tests;

public sealed class OrganisationTenantsTests
{
    private static readonly Guid Tenant = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s));

    private static (ZitadelOrganisationTenants Client, Capture Seen) Client(HttpStatusCode status, string json)
    {
        var seen = new Capture(status, json);
        return (new ZitadelOrganisationTenants(new HttpClient(seen) { BaseAddress = new Uri("http://zitadel-api:8080/") }, () => "the-token", "localhost:8080"), seen);
    }

    [Fact]
    public async Task The_tenant_is_read_from_the_base64_metadata_value_with_the_service_token_and_the_external_host()
    {
        var (client, seen) = Client(HttpStatusCode.OK, $$"""{"metadata":[{"key":"other","value":"{{B64("x")}}"},{"key":"tenant_id","value":"{{B64(Tenant.ToString())}}"}]}""");
        Assert.Equal(Tenant, await client.FindAsync("42", CancellationToken.None));
        Assert.Equal("http://zitadel-api:8080/v2/organizations/42/metadata/search", seen.Request!.RequestUri!.ToString());
        Assert.Equal("Bearer the-token", seen.Request.Headers.Authorization!.ToString());
        Assert.Equal("localhost:8080", seen.Request.Headers.Host);
    }

    [Theory]
    [InlineData("""{"metadata":[]}""")]
    [InlineData("""{}""")]
    [InlineData("""{"metadata":[{"key":"tenant_id","value":"!!not base64!!"}]}""")]
    public async Task No_usable_metadata_is_no_tenant(string json)
    {
        var (client, _) = Client(HttpStatusCode.OK, json);
        Assert.Null(await client.FindAsync("42", CancellationToken.None));
    }

    [Fact]
    public async Task A_value_that_is_not_a_UUID_is_no_tenant()
    {
        var (client, _) = Client(HttpStatusCode.OK, $$"""{"metadata":[{"key":"tenant_id","value":"{{B64("acme")}}"}]}""");
        Assert.Null(await client.FindAsync("42", CancellationToken.None));
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task An_error_status_is_a_failed_lookup_and_not_a_missing_tenant(HttpStatusCode status)
    {
        var (client, _) = Client(status, "{}");
        await Assert.ThrowsAsync<HttpRequestException>(() => client.FindAsync("42", CancellationToken.None));
    }

    [Fact]
    public async Task A_body_that_is_not_the_expected_JSON_is_a_failed_lookup()
    {
        var (client, _) = Client(HttpStatusCode.OK, "<html>not json</html>");
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => client.FindAsync("42", CancellationToken.None));
    }

    [Fact]
    public async Task The_organisation_id_cannot_change_the_path()
    {
        var (client, seen) = Client(HttpStatusCode.OK, "{}");
        await client.FindAsync("1/../../admin", CancellationToken.None);
        Assert.DoesNotContain("/admin", seen.Request!.RequestUri!.AbsolutePath.Replace("%2F", "%2F", StringComparison.Ordinal), StringComparison.Ordinal);
    }

    private sealed class Capture(HttpStatusCode status, string json) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }
}
