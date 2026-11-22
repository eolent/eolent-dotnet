using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Billing.Domain;
using Eolent.Kernel.Idempotency;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Data.Contract;

/// <summary>
/// The idempotency store over a real database provider (spec/api-conventions.md section 7): the claim on a key is saved in the same transaction as the work and only then, a stored response is returned for the key,
/// keys expire, belong to a caller and a tenant, and of two requests that claim the same key only one commits.
/// </summary>
public abstract class IdempotencyContract
{
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");

    /// <summary>Configures the provider for the database called <paramref name="database"/>.</summary>
    protected abstract void UseProvider(DbContextOptionsBuilder builder, string database);

    private sealed class Module : IEolentModule
    {
        public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(
            """{ "manifestVersion": "0.2", "name": "billing", "version": "0.1.0", "entities": [{ "name": "Invoice" }] }""", "billing", options);

        public void ConfigureServices(IServiceCollection services)
        {
        }
    }

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class Host : IDisposable
    {
        public Host(IdempotencyContract owner, string database)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddEolent(b => b.AddModule(new Module()));
            services.AddEolentTenancy();
            services.AddSingleton<TimeProvider>(Clock);
            services.AddEolentData<BillingContext>((_, options) => owner.UseProvider(options, database));
            Provider = services.BuildServiceProvider(validateScopes: true);
        }

        public Clock Clock { get; } = new(new DateTimeOffset(2026, 11, 22, 9, 0, 0, TimeSpan.Zero));

        public ServiceProvider Provider { get; }

        public void Dispose() => Provider.Dispose();
    }

    private static readonly IdempotencyResponse Created = new(201, "application/json", "/invoices/1", "\"v1\"", "{\"id\":1}"u8.ToArray());

    private static async Task<IdempotencyRecord?> FindAsync(Host host, Guid tenant, string subject, string key)
    {
        using var _ = AmbientTenantContext.Use(tenant);
        await using var scope = host.Provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IIdempotencyStore>().FindAsync(subject, key, CancellationToken.None);
    }

    // One request: claims the key, does its work (an invoice), commits, and optionally stores the response.
    private static async Task CommitAsync(Host host, Guid tenant, string subject, string key, string hash, string number, bool complete = false)
    {
        using var _ = AmbientTenantContext.Use(tenant);
        await using var scope = host.Provider.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IIdempotencyStore>();
        store.Claim(subject, key, hash);
        scope.ServiceProvider.GetRequiredService<BillingContext>().Invoices.Add(new Invoice { Number = number });
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        if (complete)
        {
            await store.CompleteAsync(subject, key, Created, CancellationToken.None);
        }
    }

    private static async Task<int> InvoiceCountAsync(Host host, Guid tenant)
    {
        using var _ = AmbientTenantContext.Use(tenant);
        await using var scope = host.Provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<BillingContext>().Invoices.CountAsync();
    }

    [Fact]
    public async Task A_claim_is_saved_with_the_work_and_a_request_that_does_not_commit_leaves_none()
    {
        using var host = new Host(this, Guid.NewGuid().ToString());
        using (AmbientTenantContext.Use(TenantA))
        {
            await using var scope = host.Provider.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<IIdempotencyStore>().Claim("user-1", "key-abandoned", "hash");
        }

        Assert.Null(await FindAsync(host, TenantA, "user-1", "key-abandoned"));

        await CommitAsync(host, TenantA, "user-1", "key-1", "hash-1", "A-1");
        var record = await FindAsync(host, TenantA, "user-1", "key-1");
        Assert.NotNull(record);
        Assert.Equal("hash-1", record.RequestHash);
        Assert.Null(record.Response);
        Assert.Equal(1, await InvoiceCountAsync(host, TenantA));
    }

    [Fact]
    public async Task A_stored_response_comes_back_with_its_status_headers_and_body()
    {
        using var host = new Host(this, Guid.NewGuid().ToString());
        await CommitAsync(host, TenantA, "user-1", "key-1", "hash-1", "A-1", complete: true);

        var response = (await FindAsync(host, TenantA, "user-1", "key-1"))!.Response!;

        Assert.Equal(201, response.Status);
        Assert.Equal("application/json", response.ContentType);
        Assert.Equal("/invoices/1", response.Location);
        Assert.Equal("\"v1\"", response.ETag);
        Assert.Equal("{\"id\":1}", System.Text.Encoding.UTF8.GetString(response.Body));
    }

    [Fact]
    public async Task A_key_belongs_to_a_caller_and_a_tenant()
    {
        using var host = new Host(this, Guid.NewGuid().ToString());
        await CommitAsync(host, TenantA, "user-1", "key-1", "hash-1", "A-1", complete: true);

        Assert.Null(await FindAsync(host, TenantA, "user-2", "key-1"));
        Assert.Null(await FindAsync(host, TenantB, "user-1", "key-1"));

        // The same key may be used by the other caller and the other tenant for their own requests.
        await CommitAsync(host, TenantA, "user-2", "key-1", "hash-2", "A-2");
        await CommitAsync(host, TenantB, "user-1", "key-1", "hash-3", "B-1");
        Assert.NotNull(await FindAsync(host, TenantB, "user-1", "key-1"));
    }

    [Fact]
    public async Task A_claim_expires_after_its_lifetime_and_a_stored_response_after_a_day()
    {
        using var host = new Host(this, Guid.NewGuid().ToString());
        await CommitAsync(host, TenantA, "user-1", "claimed", "hash", "A-1");
        await CommitAsync(host, TenantA, "user-1", "done", "hash", "A-2", complete: true);

        host.Clock.Advance(IdempotencyLimits.ClaimLifetime + TimeSpan.FromSeconds(1));
        Assert.Null(await FindAsync(host, TenantA, "user-1", "claimed"));
        Assert.NotNull(await FindAsync(host, TenantA, "user-1", "done"));

        host.Clock.Advance(IdempotencyLimits.ResponseLifetime);
        Assert.Null(await FindAsync(host, TenantA, "user-1", "done"));

        // An expired key can be used again: the old row goes in the same save as the new claim, so the unique index does not refuse it.
        await CommitAsync(host, TenantA, "user-1", "claimed", "hash-new", "A-3");
        await CommitAsync(host, TenantA, "user-1", "done", "hash-new", "A-4", complete: true);
        Assert.Equal("hash-new", (await FindAsync(host, TenantA, "user-1", "claimed"))!.RequestHash);
        Assert.Equal("hash-new", (await FindAsync(host, TenantA, "user-1", "done"))!.RequestHash);
    }

    [Fact]
    public async Task A_key_committed_by_a_request_that_failed_is_released_and_a_key_that_was_never_committed_is_left_alone()
    {
        using var host = new Host(this, Guid.NewGuid().ToString());
        using (AmbientTenantContext.Use(TenantA))
        {
            await using var scope = host.Provider.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IIdempotencyStore>();
            store.Claim("user-1", "key-failed", "hash");
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
            Assert.NotNull(await store.FindAsync("user-1", "key-failed", CancellationToken.None));
            await store.ReleaseAsync("user-1", "key-failed", CancellationToken.None);

            // Completing a key this request did not commit stores nothing and says so.
            Assert.False(await store.CompleteAsync("user-1", "key-never", Created, CancellationToken.None));
        }

        Assert.Null(await FindAsync(host, TenantA, "user-1", "key-failed"));
    }

    /// <summary>
    /// Run by the providers that enforce unique indexes and concurrency tokens (the in-memory provider does not): two requests both found the same expired row and both mean to replace it. The one that saves second
    /// deletes a row that is already gone (zero rows affected, a concurrency exception), and must still be told it lost the race instead of failing.
    /// </summary>
    protected async Task AnExpiredKeyThatTwoRequestsReplaceAtOnceIsDecidedLikeAnyRaceAsync()
    {
        using var host = new Host(this, Guid.NewGuid().ToString());
        await CommitAsync(host, TenantA, "user-1", "key-old", "hash-old", "A-1");
        host.Clock.Advance(IdempotencyLimits.ClaimLifetime + TimeSpan.FromSeconds(1));

        using var tenant = AmbientTenantContext.Use(TenantA);
        await using var first = host.Provider.CreateAsyncScope();
        await using var second = host.Provider.CreateAsyncScope();
        // The second request has already read the expired row and marked it for deletion, as its commit would.
        var secondDb = second.ServiceProvider.GetRequiredService<BillingContext>();
        secondDb.RemoveRange(await secondDb.Idempotency.Where(r => r.Key == "key-old").ToListAsync());
        foreach (var (scope, number) in new[] { (first, "first"), (second, "second") })
        {
            scope.ServiceProvider.GetRequiredService<IIdempotencyStore>().Claim("user-1", "key-old", "hash-new");
            scope.ServiceProvider.GetRequiredService<BillingContext>().Invoices.Add(new Invoice { Number = number });
        }

        await first.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        await Assert.ThrowsAsync<IdempotencyConflictException>(() => second.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None));

        Assert.Equal(2, await InvoiceCountAsync(host, TenantA));
    }

    /// <summary>Run by the providers that enforce unique indexes (the in-memory provider does not).</summary>
    protected async Task OnlyOneOfTwoClaimsCommitsAsync()
    {
        using var host = new Host(this, Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        await using var first = host.Provider.CreateAsyncScope();
        await using var second = host.Provider.CreateAsyncScope();
        foreach (var (scope, number) in new[] { (first, "first"), (second, "second") })
        {
            scope.ServiceProvider.GetRequiredService<IIdempotencyStore>().Claim("user-1", "key-race", "hash");
            scope.ServiceProvider.GetRequiredService<BillingContext>().Invoices.Add(new Invoice { Number = number });
        }

        await first.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        await Assert.ThrowsAsync<IdempotencyConflictException>(() => second.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None));

        Assert.Equal(1, await InvoiceCountAsync(host, TenantA));
    }

    [Fact]
    public async Task A_response_that_is_too_large_to_keep_releases_the_key()
    {
        using var host = new Host(this, Guid.NewGuid().ToString());
        using (AmbientTenantContext.Use(TenantA))
        {
            await using var scope = host.Provider.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IIdempotencyStore>();
            store.Claim("user-1", "key-big", "hash");
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
            await store.CompleteAsync("user-1", "key-big", Created with { Body = new byte[IdempotencyLimits.MaxStoredBodyBytes + 1] }, CancellationToken.None);
        }

        Assert.Null(await FindAsync(host, TenantA, "user-1", "key-big"));
    }
}
