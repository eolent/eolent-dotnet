using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Kernel.Testing;

namespace Eolent.Invoicing.Tests;

/// <summary>What the Invoicing endpoints do over HTTP in the real pipeline, with the real Parties module behind the customer: the version precondition (X1), idempotency keys (X2), permissions and the tenant boundary (X3), the list (I10).</summary>
public sealed class HttpTests : IDisposable
{
    private readonly InvoicingHost _host = new();

    public void Dispose() => _host.DisposeAsync().AsTask().GetAwaiter().GetResult();

    private static HttpRequestMessage Request(HttpMethod method, string url, object? body = null, string? ifMatch = null, string? key = null, string contentType = "application/json")
    {
        var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = InvoicingHost.Json(body, contentType);
        }

        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        if (key is not null)
        {
            request.Headers.TryAddWithoutValidation("Idempotency-Key", key);
        }

        return request;
    }

    private async Task<HttpResponseMessage> ExpectAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        Assert.True(response.StatusCode == status, $"{(int)response.StatusCode} instead of {(int)status}: {await response.Content.ReadAsStringAsync()} {string.Join(Environment.NewLine, _host.Errors)}");
        return response;
    }

    private async Task<(string Id, string ETag)> PostAsync(HttpClient client, string url, object? body, HttpStatusCode status = HttpStatusCode.Created, string? ifMatch = null)
    {
        var response = await ExpectAsync(await client.SendAsync(Request(HttpMethod.Post, url, body, ifMatch, Guid.NewGuid().ToString())), status);
        return ((await InvoicingHost.ReadAsync(response)).GetProperty("id").GetString()!, response.Headers.ETag?.Tag ?? string.Empty);
    }

    private sealed record World(string Seller, string Customer, string Standard, string Reduced);

    private async Task<World> SetUpAsync(HttpClient client)
    {
        var sellerCompany = (await PostAsync(client, "/api/v1/companies", new { name = "Seller Ltd", kind = "legalEntity", country = "CZ", registrationNumber = "11111111" })).Id;
        var customer = (await PostAsync(client, "/api/v1/companies", new { name = "Customer Ltd", kind = "legalEntity" })).Id;
        var (seller, tag) = await PostAsync(client, "/api/v1/sellers", new { companyId = sellerCompany, defaultCurrency = "CZK", defaultPaymentTermDays = 14, defaultPrintLanguage = "cs" });
        await PostAsync(client, $"/api/v1/sellers/{seller}/series", new { format = "{yyyy}{counter:0000}", firstCounter = 1 }, ifMatch: tag);
        var standard = (await PostAsync(client, "/api/v1/tax-rates", new { name = "Standard", ratePercent = 21 })).Id;
        var reduced = (await PostAsync(client, "/api/v1/tax-rates", new { name = "Reduced", ratePercent = 12 })).Id;
        return new World(seller, customer, standard, reduced);
    }

    private async Task<(string Id, string ETag)> DraftAsync(HttpClient client, World world, string issue = "2026-11-24")
        => await PostAsync(client, "/api/v1/invoices", new { sellerId = world.Seller, customerCompanyId = world.Customer, issueDate = issue });

    private async Task<string> AddLineAsync(HttpClient client, string invoice, string etag, string rate, decimal total, string key)
    {
        var response = await ExpectAsync(await client.SendAsync(Request(HttpMethod.Post, $"/api/v1/invoices/{invoice}/lines", new { taxRateId = rate, narration = "Work", lineTotal = total }, etag, key)), HttpStatusCode.Created);
        return response.Headers.ETag!.Tag;
    }

    [Fact]
    [Trait("requirement", "I3")]
    [Trait("requirement", "I8")]
    public async Task A_draft_is_filled_in_confirmed_and_read_back_with_its_number_totals_and_VAT_rows()
    {
        var client = _host.Client(InvoicingHost.Admin);
        var world = await SetUpAsync(client);
        var (id, tag) = await DraftAsync(client, world);
        var draft = await InvoicingHost.ReadAsync(await client.GetAsync($"/api/v1/invoices/{id}"));
        Assert.Equal("draft", draft.GetProperty("status").GetString());
        Assert.Equal("2026-10-31", draft.GetProperty("taxPointDate").GetString());
        Assert.Equal("2026-12-08", draft.GetProperty("dueDate").GetString());
        Assert.Equal(JsonValueKind.Null, draft.GetProperty("documentNumber").ValueKind);

        tag = await AddLineAsync(client, id, tag, world.Standard, 100m, "l1");
        tag = await AddLineAsync(client, id, tag, world.Reduced, 50m, "l2");
        var preview = await InvoicingHost.ReadAsync(await client.GetAsync($"/api/v1/invoices/{id}/preview"));
        Assert.Equal(177m, preview.GetProperty("grandTotal").GetDecimal());

        var confirmed = await ExpectAsync(await client.SendAsync(Request(HttpMethod.Post, $"/api/v1/invoices/{id}/confirm", ifMatch: tag, key: "c1")), HttpStatusCode.OK);
        var body = await InvoicingHost.ReadAsync(confirmed);
        Assert.Equal("20260001", body.GetProperty("documentNumber").GetString());
        Assert.Equal((150m, 177m), (body.GetProperty("totalLines").GetDecimal(), body.GetProperty("grandTotal").GetDecimal()));
        Assert.Equal(2, body.GetProperty("vatRows").GetArrayLength());
        Assert.Equal("confirmed", body.GetProperty("status").GetString());
    }

    [Fact]
    [Trait("requirement", "X1")]
    public async Task A_change_needs_the_version_the_user_saw_and_a_confirmed_invoice_answers_with_a_conflict()
    {
        var client = _host.Client(InvoicingHost.Admin);
        var world = await SetUpAsync(client);
        var (id, tag) = await DraftAsync(client, world);
        var url = $"/api/v1/invoices/{id}";
        await ExpectAsync(await client.SendAsync(Request(HttpMethod.Patch, url, new { note = "x" }, contentType: "application/merge-patch+json")), HttpStatusCode.PreconditionRequired);
        var changed = await ExpectAsync(await client.SendAsync(Request(HttpMethod.Patch, url, new { note = "x" }, tag, contentType: "application/merge-patch+json")), HttpStatusCode.OK);
        await ExpectAsync(await client.SendAsync(Request(HttpMethod.Patch, url, new { note = "y" }, tag, contentType: "application/merge-patch+json")), HttpStatusCode.PreconditionFailed);
        var current = await AddLineAsync(client, id, changed.Headers.ETag!.Tag, world.Standard, 10m, "l1");
        await ExpectAsync(await client.SendAsync(Request(HttpMethod.Post, url + "/confirm", ifMatch: tag, key: "c0")), HttpStatusCode.PreconditionFailed);
        var confirmed = await ExpectAsync(await client.SendAsync(Request(HttpMethod.Post, url + "/confirm", ifMatch: current, key: "c1")), HttpStatusCode.OK);
        var final = confirmed.Headers.ETag!.Tag;
        var refused = await ExpectAsync(await client.SendAsync(Request(HttpMethod.Patch, url, new { note = "z" }, final, contentType: "application/merge-patch+json")), HttpStatusCode.Conflict);
        Assert.Contains("Invoicing.Invoice.NotDraft", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        await ExpectAsync(await client.SendAsync(Request(HttpMethod.Delete, url, ifMatch: final)), HttpStatusCode.Conflict);
    }

    [Fact]
    [Trait("requirement", "X2")]
    public async Task Confirming_twice_with_the_same_key_takes_one_number_and_creating_twice_makes_one_draft()
    {
        var client = _host.Client(InvoicingHost.Admin);
        var world = await SetUpAsync(client);
        var body = new { sellerId = world.Seller, customerCompanyId = world.Customer, issueDate = "2026-11-24" };
        var first = await ExpectAsync(await client.SendAsync(Request(HttpMethod.Post, "/api/v1/invoices", body, key: "same")), HttpStatusCode.Created);
        var second = await ExpectAsync(await client.SendAsync(Request(HttpMethod.Post, "/api/v1/invoices", body, key: "same")), HttpStatusCode.Created);
        var id = (await InvoicingHost.ReadAsync(first)).GetProperty("id").GetString()!;
        Assert.Equal(id, (await InvoicingHost.ReadAsync(second)).GetProperty("id").GetString());
        Assert.Equal(1, (await InvoicingHost.ReadAsync(await client.GetAsync("/api/v1/invoices"))).GetProperty("items").GetArrayLength());

        var tag = await AddLineAsync(client, id, first.Headers.ETag!.Tag, world.Standard, 10m, "line");
        var one = await ExpectAsync(await client.SendAsync(Request(HttpMethod.Post, $"/api/v1/invoices/{id}/confirm", ifMatch: tag, key: "confirm-key")), HttpStatusCode.OK);
        var two = await ExpectAsync(await client.SendAsync(Request(HttpMethod.Post, $"/api/v1/invoices/{id}/confirm", ifMatch: tag, key: "confirm-key")), HttpStatusCode.OK);
        Assert.Equal("20260001", (await InvoicingHost.ReadAsync(one)).GetProperty("documentNumber").GetString());
        Assert.Equal("20260001", (await InvoicingHost.ReadAsync(two)).GetProperty("documentNumber").GetString());
        var next = await DraftAsync(client, world);
        var nextTag = await AddLineAsync(client, next.Id, next.ETag, world.Standard, 10m, "line2");
        var confirmedNext = await ExpectAsync(await client.SendAsync(Request(HttpMethod.Post, $"/api/v1/invoices/{next.Id}/confirm", ifMatch: nextTag, key: "k2")), HttpStatusCode.OK);
        Assert.Equal("20260002", (await InvoicingHost.ReadAsync(confirmedNext)).GetProperty("documentNumber").GetString());
    }

    [Fact]
    [Trait("requirement", "X3")]
    public async Task A_reader_reads_and_cannot_change_and_another_tenant_sees_nothing()
    {
        var admin = _host.Client(InvoicingHost.Admin);
        var world = await SetUpAsync(admin);
        var (id, _) = await DraftAsync(admin, world);
        var reader = _host.Client(InvoicingHost.Reader);
        await ExpectAsync(await reader.GetAsync($"/api/v1/invoices/{id}"), HttpStatusCode.OK);
        await ExpectAsync(await reader.GetAsync("/api/v1/tax-rates"), HttpStatusCode.OK);
        await ExpectAsync(await reader.SendAsync(Request(HttpMethod.Post, "/api/v1/invoices", new { sellerId = world.Seller, customerCompanyId = world.Customer, issueDate = "2026-11-24" }, key: "r1")), HttpStatusCode.Forbidden);
        await ExpectAsync(await reader.SendAsync(Request(HttpMethod.Post, "/api/v1/tax-rates", new { name = "X", ratePercent = 1 }, key: "r2")), HttpStatusCode.Forbidden);
        await ExpectAsync(await reader.SendAsync(Request(HttpMethod.Post, $"/api/v1/invoices/{id}/confirm", ifMatch: "\"x\"", key: "r3")), HttpStatusCode.Forbidden);

        var beta = _host.Client(ConformanceFixture.UserB.Subject, ConformanceFixture.TenantB);
        await ExpectAsync(await beta.GetAsync($"/api/v1/invoices/{id}"), HttpStatusCode.NotFound);
        Assert.Equal(0, (await InvoicingHost.ReadAsync(await beta.GetAsync("/api/v1/invoices"))).GetProperty("items").GetArrayLength());
        Assert.Equal(0, (await InvoicingHost.ReadAsync(await beta.GetAsync("/api/v1/sellers"))).GetProperty("items").GetArrayLength());
    }

    [Fact]
    [Trait("requirement", "I10")]
    public async Task The_list_is_filtered_by_status_seller_dates_and_found_by_number()
    {
        var client = _host.Client(InvoicingHost.Admin);
        var world = await SetUpAsync(client);
        var (draftId, _) = await DraftAsync(client, world, "2026-11-02");
        var (confirmedId, confirmedTag) = await DraftAsync(client, world, "2026-11-20");
        var tag = await AddLineAsync(client, confirmedId, confirmedTag, world.Standard, 10m, "line");
        await ExpectAsync(await client.SendAsync(Request(HttpMethod.Post, $"/api/v1/invoices/{confirmedId}/confirm", ifMatch: tag, key: "c")), HttpStatusCode.OK);

        async Task<int> CountAsync(string query) => (await InvoicingHost.ReadAsync(await ExpectAsync(await client.GetAsync("/api/v1/invoices" + query), HttpStatusCode.OK))).GetProperty("items").GetArrayLength();
        Assert.Equal(2, await CountAsync(string.Empty));
        Assert.Equal(1, await CountAsync("?filter[status]=draft"));
        Assert.Equal(1, await CountAsync("?filter[status]=confirmed"));
        Assert.Equal(1, await CountAsync("?filter[issuedFrom]=2026-11-10"));
        Assert.Equal(1, await CountAsync("?filter[issuedTo]=2026-11-10"));
        Assert.Equal(2, await CountAsync($"?filter[sellerId]={world.Seller}"));
        Assert.Equal(0, await CountAsync($"?filter[sellerId]={Guid.NewGuid()}"));
        Assert.Equal(1, await CountAsync("?q=0001"));
        await ExpectAsync(await client.GetAsync("/api/v1/invoices?filter[status]=weird"), HttpStatusCode.BadRequest);
        await ExpectAsync(await client.GetAsync("/api/v1/invoices?filter[issuedFrom]=yesterday"), HttpStatusCode.BadRequest);
        Assert.NotEqual(draftId, confirmedId);
    }

    [Fact]
    [Trait("requirement", "S1")]
    public async Task A_second_seller_for_the_same_company_is_a_validation_error_naming_the_first()
    {
        var client = _host.Client(InvoicingHost.Admin);
        var company = (await PostAsync(client, "/api/v1/companies", new { name = "Seller Ltd", kind = "legalEntity" })).Id;
        var (seller, _) = await PostAsync(client, "/api/v1/sellers", new { companyId = company, defaultCurrency = "CZK" });
        var second = await ExpectAsync(await client.SendAsync(Request(HttpMethod.Post, "/api/v1/sellers", new { companyId = company, defaultCurrency = "CZK" }, key: "again")), HttpStatusCode.BadRequest);
        var text = await second.Content.ReadAsStringAsync();
        Assert.Contains("Invoicing.Seller.AlreadyRegistered", text, StringComparison.Ordinal);
        Assert.Contains(seller, text, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("requirement", "I6")]
    public async Task A_confirmed_invoice_is_duplicated_into_a_new_draft_over_HTTP()
    {
        var client = _host.Client(InvoicingHost.Admin);
        var world = await SetUpAsync(client);
        var (id, tag) = await DraftAsync(client, world);
        tag = await AddLineAsync(client, id, tag, world.Standard, 100m, "line");
        await ExpectAsync(await client.SendAsync(Request(HttpMethod.Post, $"/api/v1/invoices/{id}/confirm", ifMatch: tag, key: "c")), HttpStatusCode.OK);
        var copy = await ExpectAsync(await client.SendAsync(Request(HttpMethod.Post, $"/api/v1/invoices/{id}/duplicate", key: "d")), HttpStatusCode.Created);
        var body = await InvoicingHost.ReadAsync(copy);
        Assert.Equal("draft", body.GetProperty("status").GetString());
        Assert.Equal(1, body.GetProperty("lines").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("documentNumber").ValueKind);
    }
}
