using System;
using System.Threading.Tasks;
using Eolent.Billing.Domain;
using Eolent.Kernel.Data.Contract;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Data.Tests;

/// <summary>The isolation contract on the EF in-memory provider: fast, no database. The real databases run the same contract.</summary>
public sealed class InMemoryTenantIsolationTests : TenantIsolationContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseInMemoryDatabase(database);
}

/// <summary>The sequence service on the in-memory provider (no transactions: the concurrency and the failed save are checked on the real databases).</summary>
public sealed class InMemorySequenceTests : SequenceContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseInMemoryDatabase(database);
}

/// <summary>The idempotency store on the in-memory provider (no transactions, so the race of two commits is checked on the real databases).</summary>
public sealed class InMemoryIdempotencyTests : IdempotencyContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseInMemoryDatabase(database);
}

/// <summary>The optimistic concurrency contract on the in-memory provider.</summary>
public sealed class InMemoryVersioningTests : VersioningContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseInMemoryDatabase(database);
}

/// <summary>The lines of a record on the in-memory provider.</summary>
public sealed class InMemoryRecordLinesTests : RecordLinesContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseInMemoryDatabase(database);
}

/// <summary>The soft delete contract on the in-memory provider.</summary>
public sealed class InMemorySoftDeleteTests : SoftDeleteContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseInMemoryDatabase(database);
}

/// <summary>The unconditional update and the retry helper on the in-memory provider (no transactions: the rollback of a lost attempt is checked on the real databases).</summary>
public sealed class InMemoryConflictRetryTests : ConflictRetryContract
{
    protected override bool RollsBackFailedAttempts => false;

    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseInMemoryDatabase(database);
}

/// <summary>The outbox contract on the in-memory provider. It has no transactions, so the rejected-commit rollback is checked only on PostgreSQL (PostgreSqlOutboxTests).</summary>
public sealed class InMemoryOutboxTests : OutboxContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseInMemoryDatabase(database);
}

public sealed class ModelCheckTests
{
    // EF builds the model once per context type, so each model-check test needs a type of its own.
    private sealed class DisagreeingContext(DbContextOptions<DisagreeingContext> options, ITenantContext tenant, IModuleCatalog catalog)
        : EolentDbContext(options, tenant, catalog)
    {
        public DbSet<Invoice> Invoices => Set<Invoice>();
    }

    private sealed class ReceiptContext(DbContextOptions<ReceiptContext> options, ITenantContext tenant, IModuleCatalog catalog)
        : EolentDbContext(options, tenant, catalog)
    {
        public DbSet<Receipt> Receipts => Set<Receipt>();
    }

    private sealed class MemoContext(DbContextOptions<MemoContext> options, ITenantContext tenant, IModuleCatalog catalog)
        : EolentDbContext(options, tenant, catalog)
    {
        public DbSet<Memo> Memos => Set<Memo>();
    }

    private sealed class InvoiceAndMemoContext(DbContextOptions<InvoiceAndMemoContext> options, ITenantContext tenant, IModuleCatalog catalog)
        : EolentDbContext(options, tenant, catalog)
    {
        public DbSet<Invoice> Invoices => Set<Invoice>();

        public DbSet<Memo> Memos => Set<Memo>();
    }

    private static DbContextOptions<T> Options<T>(string database)
        where T : DbContext
        => new DbContextOptionsBuilder<T>().UseInMemoryDatabase(database).Options;

    private static IModuleCatalog Catalog(string entitiesJson)
    {
        var manifest = $$"""{ "manifestVersion": "0.2", "name": "billing", "version": "0.1.0", "entities": {{entitiesJson}} }""";
        var services = new ServiceCollection();
        services.AddEolent(b => b.AddModule(new Json(manifest)));
        return services.BuildServiceProvider().GetRequiredService<IModuleCatalog>();
    }

    private sealed class Json(string json) : IEolentModule
    {
        public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(json, "billing", options);

        public void ConfigureServices(IServiceCollection services)
        {
        }
    }

    [Fact]
    public async Task The_model_is_accepted_when_it_agrees_with_the_manifest()
    {
        var catalog = Catalog("""[{ "name": "Invoice" }, { "name": "Currency", "tenancy": "none" }]""");
        await using var db = new BillingContext(Options<BillingContext>(Guid.NewGuid().ToString()), new AmbientTenantContext(), catalog);

        Assert.NotNull(db.Model.FindEntityType(typeof(Invoice)));
    }

    [Fact]
    public void A_tenant_scoped_entity_that_does_not_implement_ITenantScoped_stops_the_model_from_building()
    {
        var catalog = Catalog("""[{ "name": "Receipt" }]""");
        using var db = new ReceiptContext(Options<ReceiptContext>(Guid.NewGuid().ToString()), new AmbientTenantContext(), catalog);

        var exception = Assert.Throws<ManifestException>(() => db.Model);

        Assert.Contains("does not implement ITenantScoped", Assert.Single(exception.Problems), StringComparison.Ordinal);
    }

    [Fact]
    public void An_entity_that_is_tenant_scoped_in_code_but_none_in_the_manifest_stops_the_model_from_building()
    {
        var catalog = Catalog("""[{ "name": "Invoice", "tenancy": "none" }]""");
        using var db = new DisagreeingContext(Options<DisagreeingContext>(Guid.NewGuid().ToString()), new AmbientTenantContext(), catalog);

        var exception = Assert.Throws<ManifestException>(() => db.Model);

        Assert.Contains("implements ITenantScoped", Assert.Single(exception.Problems), StringComparison.Ordinal);
    }

    [Fact]
    public void A_soft_deletable_class_whose_manifest_has_no_softDelete_stops_the_model_from_building()
    {
        var catalog = Catalog("""[{ "name": "Memo" }]""");
        using var db = new MemoContext(Options<MemoContext>(Guid.NewGuid().ToString()), new AmbientTenantContext(), catalog);

        var exception = Assert.Throws<ManifestException>(() => db.Model);

        Assert.Contains("does not set softDelete", Assert.Single(exception.Problems), StringComparison.Ordinal);
    }

    [Fact]
    public void A_soft_deletable_class_that_the_manifest_declares_softDelete_for_is_accepted_and_one_that_is_not_soft_deletable_is_refused()
    {
        var catalog = Catalog("""[{ "name": "Invoice", "softDelete": true }, { "name": "Memo", "softDelete": true }]""");
        using var db = new InvoiceAndMemoContext(Options<InvoiceAndMemoContext>(Guid.NewGuid().ToString()), new AmbientTenantContext(), catalog);

        var exception = Assert.Throws<ManifestException>(() => db.Model);

        Assert.Contains("Invoice", Assert.Single(exception.Problems), StringComparison.Ordinal);
        Assert.Contains("does not implement ISoftDeletable", exception.Problems[0], StringComparison.Ordinal);
    }

    [Fact]
    public void Pascal_case_names_map_hyphenated_module_names_to_namespaces()
    {
        Assert.Equal("UserAdmin", ManifestNaming.PascalModule("user-admin"));
        Assert.Equal("Billing.Invoices", ManifestNaming.PascalModule("billing.invoices"));
    }
}
