using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Idempotency;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Tenants;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Eolent.Kernel.AspNetCore.Tests;

/// <summary><c>Idempotency-Key</c> through the real pipeline (spec/api-conventions.md section 7): replay, reuse, invalid keys, errors, a request that is still running, a lost race.</summary>
public sealed class IdempotencyPipelineTests
{
    private sealed class Localization : IEolentModule
    {
        public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(
            """{ "manifestVersion": "0.2", "name": "localization", "version": "0.1.0", "settings": [{ "name": "Localization.DefaultCulture", "valueType": "string", "default": "en", "scope": "tenant" }] }""", "localization", options);

        public void ConfigureServices(IServiceCollection services)
        {
        }
    }

    // A store in memory with the same contract: a claim is saved when the handler "commits" (the test handler calls Commit).
    private sealed class FakeStore : IIdempotencyStore
    {
        private readonly ConcurrentDictionary<(string, string), IdempotencyRecord> _records = new();
        private readonly ConcurrentDictionary<(string, string), string> _claims = new();

        public Task<IdempotencyRecord?> FindAsync(string subject, string key, CancellationToken cancellationToken)
            => Task.FromResult(_records.TryGetValue((subject, key), out var record) ? record : null);

        public void Claim(string subject, string key, string requestHash) => _claims[(subject, key)] = requestHash;

        public Task<bool> CompleteAsync(string subject, string key, IdempotencyResponse response, CancellationToken cancellationToken)
        {
            if (_records.TryGetValue((subject, key), out var record))
            {
                _records[(subject, key)] = record with { Response = response };
                return Task.FromResult(true);
            }

            return Task.FromResult(false);
        }

        public Task ReleaseAsync(string subject, string key, CancellationToken cancellationToken)
        {
            if (_records.TryGetValue((subject, key), out var record) && record.Response is null)
            {
                _records.TryRemove((subject, key), out _);
            }

            return Task.CompletedTask;
        }

        public void Commit(string subject, string key)
        {
            if (_claims.TryRemove((subject, key), out var hash))
            {
                _records[(subject, key)] = new IdempotencyRecord(hash, null);
            }
        }

        public void Seed(string subject, string key, IdempotencyRecord record) => _records[(subject, key)] = record;
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public FakeStore Store { get; } = new();

        public int Runs { get; set; }

        public string? LastBody { get; set; }

        public Func<HttpContext, Task<IResult>>? Handler { get; set; }

        public IHost Host { get; private set; } = null!;

        public HttpClient Client { get; private set; } = null!;

        public static async Task<Fixture> StartAsync(bool authenticated = true)
        {
            var fixture = new Fixture();
            fixture.Host = await new HostBuilder().ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(services =>
                {
                    services.AddLogging();
                    services.AddRouting();
                    services.AddEolent(b => b.AddModule(new Localization()));
                    services.AddEolentTenancy();
                    services.AddSingleton<ITenantDirectory, Directory>();
                    services.AddSingleton<IIdempotencyStore>(fixture.Store);
                })
                .Configure(app =>
                {
                    app.UseEolentProblemDetails();
                    app.Use(async (context, next) =>
                    {
                        if (authenticated)
                        {
                            context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "user-1"), new Claim(EolentClaims.Tenant, Tenant.ToString())], "test"));
                        }

                        await next();
                    });
                    app.UseRouting();
                    app.UseEolentTenancy();
                    app.UseEndpoints(endpoints =>
                    {
                        // The same content in other bytes: the first line of the body is a boundary that means nothing.
                        endpoints.MapPost("/api/v1/messages", async (HttpContext context) =>
                        {
                            fixture.Runs++;
                            fixture.LastBody = await new StreamReader(context.Request.Body).ReadToEndAsync();
                            return Created(context, fixture.Store);
                        }).Idempotent(static async context => (await new StreamReader(context.Request.Body, leaveOpen: true).ReadToEndAsync()).Split('\n', 2)[1]);
                        endpoints.MapPost("/api/v1/things", async (HttpContext context) =>
                    {
                        fixture.Runs++;
                        return fixture.Handler is null ? Created(context, fixture.Store) : await fixture.Handler(context);
                    }).Idempotent();
                    });
                })).StartAsync();
            fixture.Client = fixture.Host.GetTestClient();
            return fixture;
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Host.StopAsync();
            Host.Dispose();
        }

        public async Task<HttpResponseMessage> PostAsync(string body, string? key = "k-1", Action<HttpRequestMessage>? configure = null, string path = "/api/v1/things")
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            request.Headers.Add("X-Eolent-Tenant", Tenant.ToString());
            if (key is not null)
            {
                request.Headers.Add("Idempotency-Key", key);
            }

            configure?.Invoke(request);
            return await Client.SendAsync(request);
        }
    }

    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");

    private sealed class Directory : ITenantDirectory
    {
        public Task<TenantInfo?> FindByIdAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(id == Tenant ? new TenantInfo(Tenant, "acme", TenantStatus.Active) : null);

        public Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(null);
    }

    private static IResult Created(HttpContext context, FakeStore store)
    {
        store.Commit("user-1", context.Request.Headers["Idempotency-Key"].ToString());
        context.Response.Headers.ETag = "\"v1\"";
        return Results.Created("/api/v1/things/1", new { id = 1 });
    }

    [Fact]
    public async Task With_a_fingerprint_two_bodies_of_the_same_meaning_are_one_request_and_the_operation_gets_the_whole_body()
    {
        await using var fixture = await Fixture.StartAsync();
        const string Path = "/api/v1/messages";
        Assert.Equal(HttpStatusCode.Created, (await fixture.PostAsync("boundary-1\nhello", path: Path)).StatusCode);
        Assert.Equal("boundary-1\nhello", fixture.LastBody);
        Assert.Equal(HttpStatusCode.Created, (await fixture.PostAsync("boundary-2\nhello", path: Path)).StatusCode);
        Assert.Equal(1, fixture.Runs);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await fixture.PostAsync("boundary-1\nother", path: Path)).StatusCode);
    }

    [Fact]
    public async Task Without_the_header_the_request_runs_as_usual_every_time()
    {
        await using var fixture = await Fixture.StartAsync();
        Assert.Equal(HttpStatusCode.Created, (await fixture.PostAsync("{}", key: null)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await fixture.PostAsync("{}", key: null)).StatusCode);
        Assert.Equal(2, fixture.Runs);
    }

    [Fact]
    public async Task A_repeated_request_gets_the_original_response_and_does_not_run_again()
    {
        await using var fixture = await Fixture.StartAsync();

        var first = await fixture.PostAsync("""{"name":"a"}""");
        var again = await fixture.PostAsync("""{"name":"a"}""");

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, again.StatusCode);
        Assert.Equal(1, fixture.Runs);
        Assert.Equal(await first.Content.ReadAsStringAsync(), await again.Content.ReadAsStringAsync());
        Assert.Equal("/api/v1/things/1", again.Headers.Location?.ToString());
        Assert.Equal("\"v1\"", again.Headers.ETag?.ToString());
        Assert.Equal("application/json", again.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task The_same_key_with_another_body_is_422_and_does_not_run()
    {
        await using var fixture = await Fixture.StartAsync();
        await fixture.PostAsync("""{"name":"a"}""");

        var other = await fixture.PostAsync("""{"name":"b"}""");

        Assert.Equal((HttpStatusCode)422, other.StatusCode);
        Assert.Contains("Eolent.IdempotencyKeyReuse", await other.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(1, fixture.Runs);
    }

    [Theory]
    [InlineData("has space")]
    [InlineData("café")]
    public async Task A_key_that_is_not_visible_ASCII_is_a_validation_error(string key)
    {
        await using var fixture = await Fixture.StartAsync();
        var response = await fixture.PostAsync("{}", key: null, configure: request => request.Headers.TryAddWithoutValidation("Idempotency-Key", key));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, fixture.Runs);
    }

    [Fact]
    public async Task A_key_that_is_too_long_or_sent_twice_is_a_validation_error()
    {
        await using var fixture = await Fixture.StartAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await fixture.PostAsync("{}", key: new string('k', IdempotencyLimits.MaxKeyLength + 1))).StatusCode);
        var twice = await fixture.PostAsync("{}", key: "one", configure: request => request.Headers.Add("Idempotency-Key", "two"));
        Assert.Equal(HttpStatusCode.BadRequest, twice.StatusCode);
        Assert.Equal(0, fixture.Runs);
    }

    [Fact]
    public async Task An_error_is_not_stored_so_a_repeated_request_runs_again()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Handler = _ => throw new EolentValidationException([ValidationItem.Required("/name")]);

        Assert.Equal(HttpStatusCode.BadRequest, (await fixture.PostAsync("{}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await fixture.PostAsync("{}")).StatusCode);
        Assert.Equal(2, fixture.Runs);
        Assert.Null(await fixture.Store.FindAsync("user-1", "k-1", CancellationToken.None));
    }

    [Fact]
    public async Task A_claim_that_was_committed_by_a_request_that_answered_with_an_error_is_released()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Handler = context =>
        {
            fixture.Store.Commit("user-1", "k-1");
            return Task.FromResult(Results.Conflict());
        };

        Assert.Equal(HttpStatusCode.Conflict, (await fixture.PostAsync("{}")).StatusCode);
        Assert.Null(await fixture.Store.FindAsync("user-1", "k-1", CancellationToken.None));
        Assert.Equal(HttpStatusCode.Conflict, (await fixture.PostAsync("{}")).StatusCode);
        Assert.Equal(2, fixture.Runs);
    }

    [Fact]
    public async Task A_claim_that_was_committed_by_a_request_that_then_failed_is_released()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Handler = _ =>
        {
            fixture.Store.Commit("user-1", "k-1");
            throw EolentException.Of("Shop.Orders.Failed", 409);
        };

        Assert.Equal(HttpStatusCode.Conflict, (await fixture.PostAsync("{}")).StatusCode);
        Assert.Null(await fixture.Store.FindAsync("user-1", "k-1", CancellationToken.None));
    }

    [Fact]
    public async Task A_success_that_saved_nothing_through_the_unit_of_work_is_still_answered_but_not_protected()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Handler = _ => Task.FromResult(Results.Ok(new { id = 1 }));

        Assert.Equal(HttpStatusCode.OK, (await fixture.PostAsync("{}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await fixture.PostAsync("{}")).StatusCode);
        Assert.Equal(2, fixture.Runs);
    }

    [Fact]
    public async Task A_request_that_is_still_running_is_waited_for_and_then_answered_from()
    {
        await using var fixture = await Fixture.StartAsync();
        var hashOfBody = await HashOfAsync("{}");
        fixture.Store.Seed("user-1", "k-1", new IdempotencyRecord(hashOfBody, null));
        var done = new IdempotencyResponse(201, "application/json", "/api/v1/things/9", null, "{\"id\":9}"u8.ToArray());

        var pending = fixture.PostAsync("{}");
        await Task.Delay(500);
        Assert.False(pending.IsCompleted, "the repeated request should wait while the first one runs");
        await fixture.Store.CompleteAsync("user-1", "k-1", done, CancellationToken.None);

        var response = await pending;
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("{\"id\":9}", await response.Content.ReadAsStringAsync());
        Assert.Equal(0, fixture.Runs);
    }

    [Fact]
    public async Task A_request_that_lost_the_race_answers_from_the_winner()
    {
        await using var fixture = await Fixture.StartAsync();
        var winner = new IdempotencyResponse(201, "application/json", "/api/v1/things/7", null, "{\"id\":7}"u8.ToArray());
        fixture.Handler = async context =>
        {
            // Between this request's lookup and its commit another request with the same key committed and finished.
            fixture.Store.Seed("user-1", "k-1", new IdempotencyRecord(await HashOfAsync("{}"), winner));
            throw new IdempotencyConflictException();
        };

        var response = await fixture.PostAsync("{}");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("{\"id\":7}", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_hash_follows_the_body_and_nothing_else_about_the_encoding()
    {
        Assert.Equal(await HashOfAsync("{\"a\":1}"), await HashOfAsync("{\"a\":1}"));
        Assert.NotEqual(await HashOfAsync("{\"a\":1}"), await HashOfAsync("{\"a\":2}"));
        Assert.Equal(64, (await HashOfAsync("{}")).Length);
    }

    [Fact]
    public async Task Without_a_subject_the_request_is_unauthenticated()
    {
        await using var fixture = await Fixture.StartAsync(authenticated: false);
        var response = await fixture.PostAsync("{}");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(0, fixture.Runs);
    }

    // The hash the filter computes for a request with this body, from the filter's own function.
    private static async Task<string> HashOfAsync(string body)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/api/v1/things";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        return await EolentIdempotency.HashAsync(context.Request, CancellationToken.None);
    }
}
