using System.Linq;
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

    [Fact]
    [Trait("requirement", "P4")]
    [Trait("requirement", "P5")]
    public async Task A_line_with_a_product_takes_the_price_of_the_customers_group_and_the_client_cannot_override_it()
    {
        var client = _host.Client(InvoicingHost.Admin);
        var world = await SetUpAsync(client);
        var unit = (await PostAsync(client, "/api/v1/units", new { name = "pcs" })).Id;
        var group = (await PostAsync(client, "/api/v1/customer-groups", new { name = "Wholesale" })).Id;
        var product = (await PostAsync(client, "/api/v1/products", new { name = "Widget", sku = "W-1", unitId = unit })).Id;
        var list = (await PostAsync(client, "/api/v1/price-lists", new { name = "2026", customerGroupId = group, validFrom = "2026-01-01", validTo = "2026-12-31" })).Id;
        await PostAsync(client, $"/api/v1/price-lists/{list}/prices", new { productId = product, unitPrice = 19.99m });
        await ExpectAsync(await client.SendAsync(Request(HttpMethod.Put, $"/api/v1/customers/{world.Customer}/invoicing-settings", new { customerGroupId = group, invoicingEmail = "billing@example.test" })), HttpStatusCode.OK);

        var (id, tag) = await DraftAsync(client, world);
        var query = await InvoicingHost.ReadAsync(await ExpectAsync(await client.GetAsync($"/api/v1/invoices/{id}/price?productId={product}"), HttpStatusCode.OK));
        Assert.Equal((true, 19.99m), (query.GetProperty("found").GetBoolean(), query.GetProperty("unitPrice").GetDecimal()));
        Assert.False((await InvoicingHost.ReadAsync(await client.GetAsync($"/api/v1/invoices/{id}/price?productId={Guid.NewGuid()}"))).GetProperty("found").GetBoolean());

        // The client sends another price and a total: the price list wins.
        var line = await ExpectAsync(await client.SendAsync(Request(HttpMethod.Post, $"/api/v1/invoices/{id}/lines", new { taxRateId = world.Standard, narration = "Widgets", productId = product, quantity = 2.5m, unitPrice = 1m, lineTotal = 1m }, tag, "pl")), HttpStatusCode.Created);
        var body = await InvoicingHost.ReadAsync(line);
        var first = body.GetProperty("lines")[0];
        Assert.Equal((19.99m, 49.98m), (first.GetProperty("unitPrice").GetDecimal(), first.GetProperty("lineTotal").GetDecimal()));

        // A product without a price needs a price or a total from the client.
        var other = (await PostAsync(client, "/api/v1/products", new { name = "Gadget", unitId = unit })).Id;
        var missing = await ExpectAsync(await client.SendAsync(Request(HttpMethod.Post, $"/api/v1/invoices/{id}/lines", new { taxRateId = world.Standard, narration = "Gadget", productId = other }, line.Headers.ETag!.Tag, "pl2")), HttpStatusCode.BadRequest);
        Assert.Contains("Invoicing.Line.PriceRequired", await missing.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("requirement", "C2")]
    public async Task A_duplicate_unit_name_is_a_validation_error_that_names_the_existing_unit()
    {
        var client = _host.Client(InvoicingHost.Admin);
        var first = (await PostAsync(client, "/api/v1/units", new { name = "kg" })).Id;
        var refused = await ExpectAsync(await client.SendAsync(Request(HttpMethod.Post, "/api/v1/units", new { name = "kg" }, key: "again")), HttpStatusCode.BadRequest);
        var text = await refused.Content.ReadAsStringAsync();
        Assert.Contains("Invoicing.Unit.NameExists", text, StringComparison.Ordinal);
        Assert.Contains(first, text, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("requirement", "U1")]
    public async Task Master_records_are_changed_deactivated_and_reactivated_with_the_version()
    {
        var client = _host.Client(InvoicingHost.Admin);
        foreach (var path in new[] { "units", "customer-groups" })
        {
            var (id, tag) = await PostAsync(client, "/api/v1/" + path, new { name = "First " + path });
            var renamed = await ExpectAsync(await client.SendAsync(Request(HttpMethod.Patch, $"/api/v1/{path}/{id}", new { name = "Second " + path }, tag, contentType: "application/merge-patch+json")), HttpStatusCode.OK);
            var off = await ExpectAsync(await client.SendAsync(Request(HttpMethod.Post, $"/api/v1/{path}/{id}/deactivate", ifMatch: renamed.Headers.ETag!.Tag)), HttpStatusCode.OK);
            Assert.Equal("deactivated", (await InvoicingHost.ReadAsync(off)).GetProperty("status").GetString());
            var on = await ExpectAsync(await client.SendAsync(Request(HttpMethod.Post, $"/api/v1/{path}/{id}/reactivate", ifMatch: off.Headers.ETag!.Tag)), HttpStatusCode.OK);
            Assert.Equal("active", (await InvoicingHost.ReadAsync(on)).GetProperty("status").GetString());
            await ExpectAsync(await client.SendAsync(Request(HttpMethod.Post, $"/api/v1/{path}/{id}/deactivate")), HttpStatusCode.PreconditionRequired);
        }
    }

    [Fact]
    [Trait("requirement", "I11")]
    public async Task The_print_is_a_page_from_the_snapshot_in_the_invoices_language_with_everything_encoded_and_a_draft_is_not_printed()
    {
        var client = _host.Client(InvoicingHost.Admin);
        var world = await SetUpAsync(client);
        var (id, tag) = await DraftAsync(client, world);
        await ExpectAsync(await client.GetAsync($"/api/v1/invoices/{id}/print"), HttpStatusCode.Conflict);
        var line = await ExpectAsync(await client.SendAsync(Request(HttpMethod.Post, $"/api/v1/invoices/{id}/lines", new { taxRateId = world.Standard, narration = "<script>alert(1)</script> & co", lineTotal = 100m }, tag, "l")), HttpStatusCode.Created);
        await ExpectAsync(await client.SendAsync(Request(HttpMethod.Post, $"/api/v1/invoices/{id}/confirm", ifMatch: line.Headers.ETag!.Tag, key: "c")), HttpStatusCode.OK);

        // The customer is renamed after the invoice was issued: the print still shows the name of the day of confirmation.
        var company = await client.GetAsync($"/api/v1/companies/{world.Customer}");
        await ExpectAsync(await client.SendAsync(Request(HttpMethod.Patch, $"/api/v1/companies/{world.Customer}", new { name = "Renamed Ltd" }, company.Headers.ETag!.Tag, contentType: "application/merge-patch+json")), HttpStatusCode.OK);

        var response = await ExpectAsync(await client.GetAsync($"/api/v1/invoices/{id}/print"), HttpStatusCode.OK);
        Assert.StartsWith("text/html", response.Content.Headers.ContentType!.MediaType, StringComparison.Ordinal);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("Faktura 20260001", html, StringComparison.Ordinal);
        Assert.Contains(System.Net.WebUtility.HtmlEncode("Variabilní symbol"), html, StringComparison.Ordinal);
        Assert.Contains("Customer Ltd", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Renamed", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<script>", html, StringComparison.Ordinal);
        Assert.Contains("&lt;script&gt;", html, StringComparison.Ordinal);
        Assert.Contains("121.00", html, StringComparison.Ordinal);
    }

    private async Task<(string Id, string Number)> ConfirmedAsync(HttpClient client, World world)
    {
        var (id, tag) = await DraftAsync(client, world);
        var line = await ExpectAsync(await client.SendAsync(Request(HttpMethod.Post, $"/api/v1/invoices/{id}/lines", new { taxRateId = world.Standard, narration = "Work", lineTotal = 100m }, tag, "l")), HttpStatusCode.Created);
        var confirmed = await ExpectAsync(await client.SendAsync(Request(HttpMethod.Post, $"/api/v1/invoices/{id}/confirm", ifMatch: line.Headers.ETag!.Tag, key: "c")), HttpStatusCode.OK);
        return (id, (await InvoicingHost.ReadAsync(confirmed)).GetProperty("documentNumber").GetString()!);
    }

    private static string Token(string url) => url[(url.LastIndexOf('/') + 1)..];

    [Fact]
    [Trait("requirement", "I9")]
    public async Task The_deactivated_records_are_listed_only_when_asked_in_any_case_of_true()
    {
        var client = _host.Client(InvoicingHost.Admin);
        var (id, tag) = await PostAsync(client, "/api/v1/units", new { name = "piece" });
        await ExpectAsync(await client.SendAsync(Request(HttpMethod.Post, $"/api/v1/units/{id}/deactivate", ifMatch: tag)), HttpStatusCode.OK);

        async Task<int> CountAsync(string query)
            => (await InvoicingHost.ReadAsync(await ExpectAsync(await client.GetAsync("/api/v1/units" + query), HttpStatusCode.OK))).GetProperty("items").GetArrayLength();

        Assert.Equal(0, await CountAsync(""));
        Assert.Equal(0, await CountAsync("?includeDeactivated=false"));
        Assert.Equal(1, await CountAsync("?includeDeactivated=true"));
        Assert.Equal(1, await CountAsync("?includeDeactivated=True"));
        Assert.Equal(1, await CountAsync("?includeDeactivated=TRUE"));
    }

    [Fact]
    [Trait("requirement", "I12")]
    [Trait("requirement", "I12a")]
    public async Task Only_a_confirmed_invoice_of_the_callers_tenant_has_a_print_link_and_a_reader_may_ask_for_one()
    {
        var client = _host.Client(InvoicingHost.Admin);
        var world = await SetUpAsync(client);
        var (draft, _) = await DraftAsync(client, world);
        await ExpectAsync(await client.PostAsync($"/api/v1/invoices/{draft}/print-link", null), HttpStatusCode.Conflict);
        await ExpectAsync(await client.PostAsync($"/api/v1/invoices/{Guid.NewGuid()}/print-link", null), HttpStatusCode.NotFound);
        var (confirmed, _) = await ConfirmedAsync(client, world);
        await ExpectAsync(await _host.Client(Eolent.Kernel.Testing.ConformanceFixture.UserB.Subject, Eolent.Kernel.Testing.ConformanceFixture.TenantB).PostAsync($"/api/v1/invoices/{confirmed}/print-link", null), HttpStatusCode.NotFound);
        await ExpectAsync(await _host.Client(InvoicingHost.Reader).PostAsync($"/api/v1/invoices/{confirmed}/print-link", null), HttpStatusCode.Created);
    }

    [Fact]
    [Trait("requirement", "I12b")]
    [Trait("requirement", "I12c")]
    [Trait("requirement", "I12e")]
    public async Task A_link_opens_the_page_once_without_a_credential_and_every_later_request_unknown_or_expired_link_is_gone()
    {
        var client = _host.Client(InvoicingHost.Admin);
        var world = await SetUpAsync(client);
        var (id, number) = await ConfirmedAsync(client, world);
        var created = await ExpectAsync(await client.PostAsync($"/api/v1/invoices/{id}/print-link", null), HttpStatusCode.Created);
        var link = await InvoicingHost.ReadAsync(created);
        var url = link.GetProperty("url").GetString()!;
        Assert.StartsWith("http", url, StringComparison.Ordinal);
        Assert.True(link.GetProperty("expiresAt").GetDateTimeOffset() > DateTimeOffset.UtcNow);
        Assert.True(link.GetProperty("expiresAt").GetDateTimeOffset() <= DateTimeOffset.UtcNow.AddSeconds(61));
        Assert.Equal("no-store", created.Headers.CacheControl?.ToString());

        // No bearer header, no tenant: the link is the only credential.
        var anonymous = _host.Anonymous();
        var page = await ExpectAsync(await anonymous.GetAsync(new Uri(url).AbsolutePath), HttpStatusCode.OK);
        Assert.Contains($"Faktura {number}", await page.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal("default-src 'none'; style-src 'unsafe-inline'; img-src data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'", string.Join(";", page.Headers.GetValues("Content-Security-Policy")));
        Assert.Equal("no-referrer", string.Join(",", page.Headers.GetValues("Referrer-Policy")));
        Assert.Equal("no-store", page.Headers.CacheControl?.ToString());

        // A reload, an unknown link and a made-up one are gone, with a problem and no page.
        var again = await ExpectAsync(await anonymous.GetAsync(new Uri(url).AbsolutePath), HttpStatusCode.Gone);
        Assert.Equal("Invoicing.PrintLink.Gone", (await InvoicingHost.ReadAsync(again)).GetProperty("code").GetString());
        await ExpectAsync(await anonymous.GetAsync("/api/v1/print/" + new string('x', 43)), HttpStatusCode.Gone);
        await ExpectAsync(await anonymous.GetAsync("/api/v1/print/" + new string('y', 500)), HttpStatusCode.Gone);

        // A link that expired is gone, even though it was never used: its clock is the moment it was created, one minute.
        var second = await InvoicingHost.ReadAsync(await ExpectAsync(await client.PostAsync($"/api/v1/invoices/{id}/print-link", null), HttpStatusCode.Created));
        await _host.ExpireAllPrintLinksAsync();
        await ExpectAsync(await anonymous.GetAsync(new Uri(second.GetProperty("url").GetString()!).AbsolutePath), HttpStatusCode.Gone);
    }

    [Fact]
    [Trait("requirement", "I12b")]
    public async Task A_link_of_a_suspended_tenant_is_gone()
    {
        var client = _host.Client(InvoicingHost.Admin);
        var world = await SetUpAsync(client);
        var (id, _) = await ConfirmedAsync(client, world);
        var path = new Uri((await InvoicingHost.ReadAsync(await ExpectAsync(await client.PostAsync($"/api/v1/invoices/{id}/print-link", null), HttpStatusCode.Created))).GetProperty("url").GetString()!).AbsolutePath;

        _host.Suspend(Eolent.Kernel.Testing.ConformanceFixture.TenantA);

        await ExpectAsync(await _host.Anonymous().GetAsync(path), HttpStatusCode.Gone);
    }

    [Fact]
    [Trait("requirement", "I12d")]
    public async Task A_failure_while_opening_a_link_is_logged_with_the_route_and_never_with_the_link()
    {
        var client = _host.Client(InvoicingHost.Admin);
        var world = await SetUpAsync(client);
        var (id, _) = await ConfirmedAsync(client, world);
        var url = (await InvoicingHost.ReadAsync(await ExpectAsync(await client.PostAsync($"/api/v1/invoices/{id}/print-link", null), HttpStatusCode.Created))).GetProperty("url").GetString()!;
        var token = Token(url);

        _host.BreakPrintLinkReads = true;
        var answer = await _host.Anonymous().GetAsync(new Uri(url).AbsolutePath);

        Assert.Equal(HttpStatusCode.InternalServerError, answer.StatusCode);
        Assert.Contains(_host.Errors, static line => line.Contains("/api/v1/print/{token}", StringComparison.Ordinal));
        Assert.DoesNotContain(_host.Errors, line => line.Contains(token, StringComparison.Ordinal));
        lock (_host.Logs)
        {
            Assert.DoesNotContain(_host.Logs, line => line.Contains(token, StringComparison.Ordinal));
        }
    }

    [Fact]
    [Trait("requirement", "I12c")]
    public async Task Of_two_requests_for_the_same_link_at_once_exactly_one_gets_the_page()
    {
        var client = _host.Client(InvoicingHost.Admin);
        var world = await SetUpAsync(client);
        var (id, _) = await ConfirmedAsync(client, world);
        var url = (await InvoicingHost.ReadAsync(await ExpectAsync(await client.PostAsync($"/api/v1/invoices/{id}/print-link", null), HttpStatusCode.Created))).GetProperty("url").GetString()!;
        var path = new Uri(url).AbsolutePath;

        var answers = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => _host.Anonymous().GetAsync(path)));

        Assert.Single(answers, static a => a.StatusCode == HttpStatusCode.OK);
        Assert.Equal(5, answers.Count(static a => a.StatusCode == HttpStatusCode.Gone));
    }

    [Fact]
    [Trait("requirement", "I12d")]
    public async Task The_link_is_not_written_to_any_log_or_audit_entry_and_not_to_the_output_of_the_gone_path()
    {
        var client = _host.Client(InvoicingHost.Admin);
        var world = await SetUpAsync(client);
        var (id, _) = await ConfirmedAsync(client, world);
        var url = (await InvoicingHost.ReadAsync(await ExpectAsync(await client.PostAsync($"/api/v1/invoices/{id}/print-link", null), HttpStatusCode.Created))).GetProperty("url").GetString()!;
        var token = Token(url);
        var anonymous = _host.Anonymous();
        await ExpectAsync(await anonymous.GetAsync(new Uri(url).AbsolutePath), HttpStatusCode.OK);
        var gone = await ExpectAsync(await anonymous.GetAsync(new Uri(url).AbsolutePath), HttpStatusCode.Gone);

        Assert.DoesNotContain(token, await gone.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        lock (_host.Logs)
        {
            Assert.DoesNotContain(_host.Logs, line => line.Contains(token, StringComparison.Ordinal));
        }

        Assert.DoesNotContain(token, await _host.OutboxAndRowsAsText(), StringComparison.Ordinal);
    }
}
