using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Eolent.Kernel.AspNetCore.Tests;

/// <summary>The error responses of the real pipeline (routing, endpoints, tenancy) against the conformance rules of spec/error-format.md section 8.</summary>
public sealed class ProblemDetailsPipelineTests
{
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");

    private sealed class Directory : ITenantDirectory
    {
        public Task<TenantInfo?> FindByIdAsync(Guid id, System.Threading.CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(id == Tenant ? new TenantInfo(Tenant, "acme", TenantStatus.Active) : null);

        public Task<TenantInfo?> FindBySlugAsync(string slug, System.Threading.CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(slug == "acme" ? new TenantInfo(Tenant, "acme", TenantStatus.Active) : null);
    }

    private sealed class ShopModule : IEolentModule, IProvidesResources
    {
        private const string Manifest = """
            { "manifestVersion": "0.2", "name": "shop", "version": "0.1.0",
              "errors": [{ "code": "Shop.Orders.Empty", "status": 409, "arguments": ["orderId"] }],
              "localization": { "defaultCulture": "en", "resources": ["i18n/en.json", "i18n/cs.json"] } }
            """;

        public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(Manifest, "shop", options);

        public void ConfigureServices(IServiceCollection services)
        {
        }

        public IReadOnlyDictionary<string, Eolent.Kernel.Localization.ResourceFile> LoadResources(ModuleManifest manifest, ICollection<string> problems)
        {
            var en = Eolent.Kernel.Localization.ResourceFile.Parse("i18n/en.json", """{ "Shop.Orders.Empty.Title": "Order is empty", "Shop.Orders.Empty.Detail": "Order {orderId} has no lines." }""", problems);
            var cs = Eolent.Kernel.Localization.ResourceFile.Parse("i18n/cs.json", """{ "Shop.Orders.Empty.Title": "Objednávka je prázdná", "Shop.Orders.Empty.Detail": "Objednávka {orderId} nemá řádky." }""", problems);
            return new Dictionary<string, Eolent.Kernel.Localization.ResourceFile> { ["i18n/en.json"] = en, ["i18n/cs.json"] = cs };
        }
    }

    private sealed class LocalizationModule : IEolentModule
    {
        private const string Manifest = """
            { "manifestVersion": "0.2", "name": "localization", "version": "0.1.0",
              "settings": [{ "name": "Localization.DefaultCulture", "valueType": "string", "default": "en", "scope": "tenant" }] }
            """;

        public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(Manifest, "localization", options);

        public void ConfigureServices(IServiceCollection services)
        {
        }
    }

    private static async Task<IHost> StartAsync(Action<IServiceCollection>? configure = null)
    {
        var host = new HostBuilder().ConfigureWebHost(web => web
            .UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddLogging();
                services.AddRouting();
                services.AddEolent(b =>
                {
                    b.AddModule(new ShopModule());
                    b.AddModule(new LocalizationModule());
                });
                services.AddEolentTenancy();
                services.AddSingleton<ITenantDirectory, Directory>();
                configure?.Invoke(services);
            })
            .Configure(app =>
            {
                app.UseEolentProblemDetails();
                app.UseRouting();
                app.UseEolentTenancy();
                app.UseEndpoints(endpoints =>
                {
                    endpoints.MapGet("/api/v1/orders/empty", (HttpContext _) => throw EolentException.Of("Shop.Orders.Empty", 409, ("orderId", "o-1")));
                    endpoints.MapGet("/api/v1/orders/taken", (Func<HttpContext, IResult>)((HttpContext context) => throw new UniqueViolationException("A unique index rejected the save.", new TimeoutException("duplicate key value (number)=(N-7)"))
                    {
                        ConstraintName = "IX_orders_number",
                        Properties = context.Request.Query["of"].ToString() is { Length: > 0 } of ? of.Split(',') : [],
                        AcrossTenants = context.Request.Query.ContainsKey("across"),
                    })).Produces<TakenOrder>(StatusCodes.Status200OK);
                    endpoints.MapGet("/api/v1/orders/boom", (HttpContext _) => throw new InvalidOperationException("secret connection string xyz"));
                    endpoints.MapGet("/api/v1/orders/message-only", (HttpContext _) => throw new EolentValidationException("the order number is wrong"));
                    endpoints.MapGet("/api/v1/orders/binding", (HttpContext _) => throw new BadHttpRequestException("Failed to read parameter \"int n\" from the query string"));
                    endpoints.MapGet("/api/v1/orders/header-kept", (HttpContext context) =>
                    {
                        context.Response.Headers["Access-Control-Allow-Origin"] = "https://app.example.com";
                        context.Response.Headers["RateLimit-Remaining"] = "7";
                        throw EolentException.NotFound();
                    });
                    endpoints.MapGet("/api/v1/orders/stored-json", (HttpContext _) => { using var d = JsonDocument.Parse("{ stored but broken"); return Results.Ok(); });
                    endpoints.MapGet("/api/v1/orders/cookie", (HttpContext context) =>
                    {
                        context.Response.Headers.SetCookie = "session=abc; Path=/; HttpOnly";
                        throw EolentException.NotFound();
                    });
                    endpoints.MapGet("/api/v1/orders/unavailable", (HttpContext _) => throw new EolentUnavailableException("the database is down", new TimeoutException()));
                    endpoints.MapGet("/api/v1/orders/lost-race", (HttpContext _) => throw new ConcurrencyConflictException("a versioned row changed", new TimeoutException("cause kept for the log")));
                    endpoints.MapGet("/api/v1/orders/stale-tag", (HttpContext _) => throw EolentException.PreconditionFailed());
                    endpoints.MapGet("/api/v1/orders/missing", (HttpContext _) => throw EolentException.NotFound());
                    endpoints.MapGet("/api/v1/orders/invalid", (HttpContext _) => throw new EolentValidationException([new ValidationItem("Eolent.Validation.Required", "/email"), ValidationItem.InvalidParameter("sort")]));
                    endpoints.MapGet("/api/v1/orders/many", (HttpContext _) => throw new EolentValidationException([.. Enumerable.Range(0, 150).Select(i => new ValidationItem("Eolent.Validation.Invalid", "/items/" + i))]));
                    endpoints.MapPost("/api/v1/orders", (HttpContext _) => Results.Ok());
                    endpoints.MapGet("/api/v1/orders/denied", (HttpContext _) => Results.StatusCode(StatusCodes.Status403Forbidden));
                    endpoints.MapPost("/api/v1/orders/numbers", async (HttpContext context) => Results.Ok((await context.Request.ReadFromJsonAsync<int[]>())!.Length));
                    endpoints.MapPost("/api/v1/orders/body", async (HttpContext context) => Results.Ok((await context.Request.ReadJsonBodyAsync<int[]>(context.RequestAborted)).Length));
                    endpoints.MapPost("/api/v1/orders/json", async (HttpContext context) =>
                    {
                        using var document = await JsonDocument.ParseAsync(context.Request.Body);
                        return Results.Ok();
                    });
                });
            }));
        return await host.StartAsync();
    }

    private static async Task<(HttpResponseMessage Response, JsonElement Body)> Send(HttpClient client, HttpMethod method, string url, Action<HttpRequestMessage>? configure = null, string? content = null)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Add("X-Eolent-Tenant", Tenant.ToString());
        if (content is not null)
        {
            request.Content = new StringContent(content, Encoding.UTF8, "application/json");
        }

        configure?.Invoke(request);
        var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response, text.Length == 0 ? default : JsonElement.Parse(text));
    }

    private static void AssertProblem(HttpResponseMessage response, JsonElement body, int status, string code)
    {
        Assert.Equal(status, (int)response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(status, body.GetProperty("status").GetInt32());
        Assert.Equal(code, body.GetProperty("code").GetString());
        Assert.Equal("urn:eolent:error:" + code, body.GetProperty("type").GetString());
        Assert.False(string.IsNullOrEmpty(body.GetProperty("title").GetString()));
        Assert.False(string.IsNullOrEmpty(body.GetProperty("traceId").GetString()));
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString(), StringComparison.Ordinal);
    }

    private sealed record TakenOrder(Guid Id, string Number, string CustomerCode);

    [Theory]
    [InlineData("?of=Number", "en", "Another record has the same number.", "number")]
    [InlineData("?of=CustomerCode,Number", "cs", "Jiný záznam má stejnou hodnotu: customerCode, number.", "customerCode|number")]
    [InlineData("", "en", null, null)]
    [InlineData("?of=Number,SecretHash", "en", null, null)]
    public async Task A_unique_violation_that_nobody_answered_is_a_409_that_names_only_what_the_answer_shows(string query, string culture, string? detail, string? properties)
    {
        using var host = await StartAsync();

        var (response, body) = await Send(host.GetTestClient(), HttpMethod.Get, "/api/v1/orders/taken" + query, r => r.Headers.Add("Accept-Language", culture));

        AssertProblem(response, body, 409, "Eolent.Duplicate");
        Assert.DoesNotContain("IX_orders", body.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("N-7", body.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(detail, body.TryGetProperty("detail", out var said) ? said.GetString() : null);
        Assert.Equal(properties, body.TryGetProperty("properties", out var names) ? string.Join('|', names.EnumerateArray().Select(static n => n.GetString())) : null);
    }

    [Fact]
    public async Task The_log_names_the_rule_of_a_taken_value_and_not_the_value()
    {
        var log = new Lines();
        using var host = await StartAsync(services => services.AddSingleton<ILoggerProvider>(log));

        await Send(host.GetTestClient(), HttpMethod.Get, "/api/v1/orders/taken?of=Number");

        Assert.Contains("IX_orders_number", Assert.Single(log.Written, static l => l.Contains("unique rule", StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.DoesNotContain(log.Written, static l => l.Contains("N-7", StringComparison.Ordinal));
    }

    private sealed class Lines : ILoggerProvider, ILogger
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Written { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Written.Enqueue(formatter(state, exception) + exception);

        public void Dispose()
        {
        }
    }

    [Fact]
    public async Task A_rule_that_leaves_out_the_tenant_is_not_answered_as_a_taken_value()
    {
        using var host = await StartAsync();

        var (response, body) = await Send(host.GetTestClient(), HttpMethod.Get, "/api/v1/orders/taken?of=Number&across=1");

        AssertProblem(response, body, 500, "Eolent.Internal");
    }

    [Fact]
    public async Task A_503_carries_Retry_After_and_never_the_cause()
    {
        using var host = await StartAsync();
        using var client = host.GetTestClient();

        var (response, body) = await Send(client, HttpMethod.Get, "/api/v1/orders/unavailable");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("2", string.Join(",", response.Headers.GetValues("Retry-After")));
        Assert.Equal("Eolent.Unavailable", body.GetProperty("code").GetString());
        Assert.DoesNotContain("the database is down", body.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_lost_race_answers_exactly_like_a_stale_If_Match_and_does_not_leak_its_cause()
    {
        using var host = await StartAsync();
        using var client = host.GetTestClient();

        var (lost, lostBody) = await Send(client, HttpMethod.Get, "/api/v1/orders/lost-race");
        var (stale, staleBody) = await Send(client, HttpMethod.Get, "/api/v1/orders/stale-tag");

        Assert.Equal(HttpStatusCode.PreconditionFailed, lost.StatusCode);
        Assert.Equal(stale.StatusCode, lost.StatusCode);
        Assert.Equal("Eolent.PreconditionFailed", lostBody.GetProperty("code").GetString());
        Assert.Equal(staleBody.GetProperty("code").GetString(), lostBody.GetProperty("code").GetString());
        Assert.Equal(staleBody.GetProperty("title").GetString(), lostBody.GetProperty("title").GetString());
        Assert.Equal(staleBody.GetProperty("type").GetString(), lostBody.GetProperty("type").GetString());
        Assert.DoesNotContain("cause kept for the log", lostBody.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_module_error_is_localized_from_accept_language_with_its_arguments_and_content_language()
    {
        using var host = await StartAsync();
        var client = host.GetTestClient();

        var (english, englishBody) = await Send(client, HttpMethod.Get, "/api/v1/orders/empty");
        var (czech, czechBody) = await Send(client, HttpMethod.Get, "/api/v1/orders/empty", r => r.Headers.Add("Accept-Language", "cs-CZ, en;q=0.5"));

        AssertProblem(english, englishBody, 409, "Shop.Orders.Empty");
        AssertProblem(czech, czechBody, 409, "Shop.Orders.Empty");
        Assert.Equal("Order is empty", englishBody.GetProperty("title").GetString());
        Assert.Equal("Order o-1 has no lines.", englishBody.GetProperty("detail").GetString());
        Assert.Equal("o-1", englishBody.GetProperty("orderId").GetString());
        Assert.Equal("en", english.Content.Headers.ContentLanguage.Single());
        Assert.Equal("Objednávka je prázdná", czechBody.GetProperty("title").GetString());
        Assert.Equal("Objednávka o-1 nemá řádky.", czechBody.GetProperty("detail").GetString());
        Assert.Equal("cs", czech.Content.Headers.ContentLanguage.Single());
        Assert.Equal(englishBody.GetProperty("code").GetString(), czechBody.GetProperty("code").GetString());
    }

    [Fact]
    public async Task The_default_culture_setting_of_the_tenant_decides_when_the_request_names_no_culture()
    {
        var store = new Eolent.Kernel.Settings.InMemorySettingStore();
        await store.SetAsync("Localization.DefaultCulture", Eolent.Kernel.Settings.SettingLevel.Tenant, Tenant, null, JsonSerializer.SerializeToElement("cs"), default);
        using var host = await StartAsync(services =>
        {
            services.AddSingleton<Eolent.Kernel.Settings.ISettingStore>(store);
            services.AddEolentSettings();
        });
        var client = host.GetTestClient();

        var (fallback, fallbackBody) = await Send(client, HttpMethod.Get, "/api/v1/orders/empty");
        var (named, namedBody) = await Send(client, HttpMethod.Get, "/api/v1/orders/empty", r => r.Headers.Add("Accept-Language", "en"));

        Assert.Equal("Objednávka je prázdná", fallbackBody.GetProperty("title").GetString());
        Assert.Equal("cs", fallback.Content.Headers.ContentLanguage.Single());
        Assert.Equal("Order is empty", namedBody.GetProperty("title").GetString());
        Assert.Equal("en", named.Content.Headers.ContentLanguage.Single());
    }

    private sealed class FailingStore : Eolent.Kernel.Settings.ISettingStore
    {
        public Task<JsonElement?> GetAsync(string name, Eolent.Kernel.Settings.SettingLevel level, Guid? tenantId, Guid? userId, System.Threading.CancellationToken cancellationToken)
            => throw new InvalidOperationException("the settings database is down");

        public Task SetAsync(string name, Eolent.Kernel.Settings.SettingLevel level, Guid? tenantId, Guid? userId, JsonElement value, System.Threading.CancellationToken cancellationToken)
            => throw new InvalidOperationException("the settings database is down");

        public Task RemoveAsync(string name, Eolent.Kernel.Settings.SettingLevel level, Guid? tenantId, Guid? userId, System.Threading.CancellationToken cancellationToken)
            => throw new InvalidOperationException("the settings database is down");
    }

    [Fact]
    public async Task An_error_is_still_written_when_the_settings_store_fails()
    {
        using var host = await StartAsync(services =>
        {
            services.AddSingleton<Eolent.Kernel.Settings.ISettingStore, FailingStore>();
            services.AddEolentSettings();
        });

        var (response, body) = await Send(host.GetTestClient(), HttpMethod.Get, "/api/v1/orders/empty", r => r.Headers.Add("Accept-Language", "cs"));

        AssertProblem(response, body, 409, "Shop.Orders.Empty");
        Assert.Equal("Objednávka je prázdná", body.GetProperty("title").GetString());
    }

    [Fact]
    public async Task An_unexpected_exception_is_a_500_without_any_internal_detail()
    {
        using var host = await StartAsync();

        var (response, body) = await Send(host.GetTestClient(), HttpMethod.Get, "/api/v1/orders/boom");

        AssertProblem(response, body, 500, "Eolent.Internal");
        Assert.DoesNotContain("secret", body.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.False(body.TryGetProperty("detail", out _));
    }

    [Fact]
    public async Task An_unknown_path_and_a_wrong_method_are_problem_details_and_the_allow_header_stays()
    {
        using var host = await StartAsync();
        var client = host.GetTestClient();

        var (notFound, notFoundBody) = await Send(client, HttpMethod.Get, "/api/v1/nothing", r => r.Headers.Remove("X-Eolent-Tenant"));
        var (wrong, wrongBody) = await Send(client, HttpMethod.Delete, "/api/v1/orders", r => r.Headers.Remove("X-Eolent-Tenant"));

        AssertProblem(notFound, notFoundBody, 404, "Eolent.NotFound");
        AssertProblem(wrong, wrongBody, 405, "Eolent.MethodNotAllowed");
        Assert.Contains("POST", wrong.Content.Headers.Allow.Concat(wrong.Headers.TryGetValues("Allow", out var values) ? values : []), StringComparer.Ordinal);
    }

    [Fact]
    public async Task A_framework_status_without_a_body_gets_the_platform_code()
    {
        using var host = await StartAsync();

        var (response, body) = await Send(host.GetTestClient(), HttpMethod.Get, "/api/v1/orders/denied");

        AssertProblem(response, body, 403, "Eolent.Forbidden");
    }

    [Fact]
    public async Task An_unreadable_body_is_a_validation_error_with_a_malformed_item()
    {
        using var host = await StartAsync();

        var (response, body) = await Send(host.GetTestClient(), HttpMethod.Post, "/api/v1/orders/json", content: "{ not json");

        AssertProblem(response, body, 400, "Eolent.Validation");
        Assert.Equal("Eolent.Validation.Malformed", body.GetProperty("errors")[0].GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("application/json")]
    [InlineData(null)]
    public async Task An_empty_body_read_by_the_kernel_is_a_validation_error_with_a_malformed_item(string? contentType)
    {
        using var host = await StartAsync();

        var (response, body) = await Send(host.GetTestClient(), HttpMethod.Post, "/api/v1/orders/body", r =>
        {
            r.Content = new ByteArrayContent([]);
            if (contentType is not null)
            {
                r.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);
            }
        });

        AssertProblem(response, body, 400, "Eolent.Validation");
        Assert.Equal("Eolent.Validation.Malformed", body.GetProperty("errors")[0].GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("null", "Eolent.Validation.Malformed", null)]
    [InlineData("{ not json", "Eolent.Validation.Malformed", null)]
    [InlineData("[1, \"x\"]", "Eolent.Validation.Invalid", "/1")]
    public async Task A_body_read_by_the_kernel_that_is_null_or_unreadable_is_a_validation_error(string content, string code, string? at)
    {
        using var host = await StartAsync();

        var (response, body) = await Send(host.GetTestClient(), HttpMethod.Post, "/api/v1/orders/body", content: content);

        AssertProblem(response, body, 400, "Eolent.Validation");
        var item = body.GetProperty("errors")[0];
        Assert.Equal(code, item.GetProperty("code").GetString());
        Assert.Equal(at, item.TryGetProperty("pointer", out var p) ? p.GetString() : null);
    }

    [Fact]
    public async Task A_wrong_typed_item_of_an_array_body_is_invalid_at_its_index()
    {
        using var host = await StartAsync();

        var (response, body) = await Send(host.GetTestClient(), HttpMethod.Post, "/api/v1/orders/numbers", content: "[1, \"x\"]");

        AssertProblem(response, body, 400, "Eolent.Validation");
        var item = body.GetProperty("errors")[0];
        Assert.Equal(("Eolent.Validation.Invalid", "/1"), (item.GetProperty("code").GetString(), item.GetProperty("pointer").GetString()));
    }

    [Fact]
    public async Task A_validation_error_lists_every_item_with_pointer_or_parameter_and_a_localized_detail()
    {
        using var host = await StartAsync();

        var (response, body) = await Send(host.GetTestClient(), HttpMethod.Get, "/api/v1/orders/invalid");

        AssertProblem(response, body, 400, "Eolent.Validation");
        var errors = body.GetProperty("errors");
        Assert.Equal(2, errors.GetArrayLength());
        Assert.Equal(("Eolent.Validation.Required", "/email", "A value is required."), (errors[0].GetProperty("code").GetString(), errors[0].GetProperty("pointer").GetString(), errors[0].GetProperty("detail").GetString()));
        Assert.Equal("sort", errors[1].GetProperty("parameter").GetString());
        Assert.False(errors[1].TryGetProperty("pointer", out _));
        Assert.False(body.TryGetProperty("errorsTruncated", out _));
    }

    [Fact]
    public async Task A_validation_error_with_more_than_a_hundred_items_is_cut_and_says_so()
    {
        using var host = await StartAsync();

        var (_, body) = await Send(host.GetTestClient(), HttpMethod.Get, "/api/v1/orders/many");

        Assert.Equal(100, body.GetProperty("errors").GetArrayLength());
        Assert.True(body.GetProperty("errorsTruncated").GetBoolean());
    }

    [Fact]
    public async Task A_validation_error_made_with_a_message_only_is_still_a_400_validation_error_and_the_message_stays_out_of_the_response()
    {
        using var host = await StartAsync();

        var (response, body) = await Send(host.GetTestClient(), HttpMethod.Get, "/api/v1/orders/message-only");

        AssertProblem(response, body, 400, "Eolent.Validation");
        Assert.DoesNotContain("order number", body.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_binding_failure_that_is_not_a_json_body_is_an_invalid_value_not_a_malformed_body()
    {
        using var host = await StartAsync();

        var (response, body) = await Send(host.GetTestClient(), HttpMethod.Get, "/api/v1/orders/binding");

        AssertProblem(response, body, 400, "Eolent.Validation");
        Assert.Equal("Eolent.Validation.Invalid", body.GetProperty("errors")[0].GetProperty("code").GetString());
    }

    [Fact]
    public async Task Headers_set_for_the_whole_response_by_earlier_code_stay_on_an_error_response()
    {
        using var host = await StartAsync();

        var (response, _) = await Send(host.GetTestClient(), HttpMethod.Get, "/api/v1/orders/header-kept");

        Assert.Equal("https://app.example.com", response.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.Equal("7", response.Headers.GetValues("RateLimit-Remaining").Single());
    }

    [Fact]
    public void Repeated_argument_names_keep_the_last_value_and_never_throw()
    {
        var exception = EolentException.Of("Shop.Orders.Empty", 409, ("orderId", "a"), ("orderId", "b"));

        Assert.Equal("b", exception.Arguments["orderId"]);
    }

    [Fact]
    public async Task A_json_failure_in_server_code_without_a_request_body_is_a_500_not_the_callers_malformed_body()
    {
        using var host = await StartAsync();

        var (response, body) = await Send(host.GetTestClient(), HttpMethod.Get, "/api/v1/orders/stored-json");

        AssertProblem(response, body, 500, "Eolent.Internal");
        Assert.DoesNotContain("stored but broken", body.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_cookie_set_by_earlier_code_stays_on_an_error_response()
    {
        using var host = await StartAsync();

        var (response, _) = await Send(host.GetTestClient(), HttpMethod.Get, "/api/v1/orders/cookie");

        Assert.Contains("session=abc", response.Headers.GetValues("Set-Cookie").Single(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_resource_that_is_not_found_is_the_same_response_whatever_the_reason()
    {
        using var host = await StartAsync();

        var (response, body) = await Send(host.GetTestClient(), HttpMethod.Get, "/api/v1/orders/missing");

        AssertProblem(response, body, 404, "Eolent.NotFound");
    }

    [Fact]
    public async Task Tenancy_errors_come_from_the_same_writer_and_are_localized()
    {
        using var host = await StartAsync();
        var client = host.GetTestClient();

        var (required, requiredBody) = await Send(client, HttpMethod.Get, "/api/v1/orders/empty", r => r.Headers.Remove("X-Eolent-Tenant"));
        var (invalid, invalidBody) = await Send(client, HttpMethod.Get, "/api/v1/orders/empty", r => { r.Headers.Remove("X-Eolent-Tenant"); r.Headers.Add("X-Eolent-Tenant", "nope"); });
        var (unknown, unknownBody) = await Send(client, HttpMethod.Get, "/api/v1/orders/empty", r => { r.Headers.Remove("X-Eolent-Tenant"); r.Headers.Add("X-Eolent-Tenant", Guid.NewGuid().ToString()); });

        AssertProblem(required, requiredBody, 400, "Eolent.TenantRequired");
        AssertProblem(invalid, invalidBody, 400, "Eolent.Validation");
        Assert.Equal("X-Eolent-Tenant", invalidBody.GetProperty("errors")[0].GetProperty("parameter").GetString());
        AssertProblem(unknown, unknownBody, 404, "Eolent.TenantNotFound");
        Assert.Equal("A tenant is required", requiredBody.GetProperty("title").GetString());
    }
}
