using System.Threading.Tasks;
using Eolent.Kernel.Data.Contract;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Kernel.Data.SqlServer.Tests;

/// <summary>The provider options: a transient failure is retried unless the application turns it off.</summary>
public sealed class SqlServerRetryTests
{
    // A context type of its own: EF builds the model once per context type, and the contracts use BillingContext with module models.
    private sealed class RetryContext(DbContextOptions<RetryContext> options) : DbContext(options);

    private static bool Retries(bool? retryOnTransientFailure)
    {
        var builder = new DbContextOptionsBuilder<RetryContext>();
        _ = retryOnTransientFailure is { } flag
            ? builder.UseEolentSqlServer("Server=localhost;Database=none", retryOnTransientFailure: flag)
            : builder.UseEolentSqlServer("Server=localhost;Database=none");
        using var context = new RetryContext(builder.Options);
        return context.Database.CreateExecutionStrategy().RetriesOnFailure;
    }

    [Fact]
    public void Transient_failures_are_retried_by_default() => Assert.True(Retries(null));

    [Fact]
    public void The_retry_can_be_turned_off() => Assert.False(Retries(false));
}

/// <summary>The tenant isolation contract on a real SQL Server: the filter, the stamp, and the tenant in the SQL of every UPDATE and DELETE.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
public sealed class SqlServerTenantIsolationTests(SqlServerFixture fixture) : TenantIsolationContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentSqlServer(fixture.ConnectionString(database));
}

/// <summary>Money on a real SQL Server: the amount and the currency columns, the scale and magnitude guards, filters and sorting.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
public sealed class SqlServerMoneyTests(SqlServerFixture fixture) : MoneyContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentSqlServer(fixture.ConnectionString(database));

    [Fact]
    public Task Filters_and_sorting_on_the_amount_run_in_the_database() => FiltersAndSortingOnTheAmountRunInTheDatabaseAsync();
}

/// <summary>The search of a generated store on a real SQL Server: the lowered text translates, finds the other case, and stays in the tenant.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
public sealed class SqlServerTextSearchTests(SqlServerFixture fixture) : TextSearchContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentSqlServer(fixture.ConnectionString(database));
}

/// <summary>Keyset paging on a real SQL Server: the id comparison of the module template translates and agrees with the database's own ordering of uuids.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
public sealed class SqlServerKeysetPagingTests(SqlServerFixture fixture) : KeysetPagingContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentSqlServer(fixture.ConnectionString(database));
}

/// <summary>The sequence service on a real SQL Server: the counter statement and its lock, concurrent savers, a failed save, a failed commit and the transaction of the caller.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
public sealed class SqlServerSequenceTests(SqlServerFixture fixture) : SequenceContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentSqlServer(fixture.ConnectionString(database));

    [Fact]
    public Task Concurrent_savers_get_distinct_numbers_without_gaps() => ConcurrentSaversGetDistinctNumbersWithoutGapsAsync();

    [Fact]
    public Task A_failed_save_loses_no_number() => AFailedSaveLosesNoNumberAsync();

    [Fact]
    public Task A_save_inside_the_transaction_of_the_caller_uses_it() => ASaveInsideTheTransactionOfTheCallerUsesItAsync();

    [Fact]
    public Task A_commit_that_fails_once_is_retried_and_the_entity_is_stored() => ACommitThatFailsOnceIsRetriedAndTheEntityIsStoredAsync();
}

/// <summary>The idempotency store on a real SQL Server: the claim in the transaction of the work, and the unique index that decides a race.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
public sealed class SqlServerIdempotencyTests(SqlServerFixture fixture) : IdempotencyContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentSqlServer(fixture.ConnectionString(database));

    [Fact]
    public Task Of_two_requests_that_claim_the_same_key_only_one_commits() => OnlyOneOfTwoClaimsCommitsAsync();

    [Fact]
    public Task An_expired_key_that_two_requests_replace_at_once_is_decided_like_any_race() => AnExpiredKeyThatTwoRequestsReplaceAtOnceIsDecidedLikeAnyRaceAsync();
}

/// <summary>The optimistic concurrency contract on a real SQL Server: the version in the WHERE clause of the UPDATE.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
public sealed class SqlServerVersioningTests(SqlServerFixture fixture) : VersioningContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentSqlServer(fixture.ConnectionString(database));
}

/// <summary>The JSON field contract on a real SQL Server.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
public sealed class SqlServerJsonFieldTests(SqlServerFixture fixture) : JsonFieldContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentSqlServer(fixture.ConnectionString(database));
}

/// <summary>The soft delete contract on a real SQL Server.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
public sealed class SqlServerSoftDeleteTests(SqlServerFixture fixture) : SoftDeleteContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentSqlServer(fixture.ConnectionString(database));
}

/// <summary>The lines of a record on a real SQL Server.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
public sealed class SqlServerRecordLinesTests(SqlServerFixture fixture) : RecordLinesContract
{
    // The contract opens the same database several times; it is created once, empty, for the model of the contract.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _databases = new();

    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentSqlServer(_databases.GetOrAdd(database, fixture.EmptyConnectionString));
}

/// <summary>A deleted row keeps its unique key, on a real SQL Server.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
public sealed class SqlServerSoftDeleteUniqueKeyTests(SqlServerFixture fixture) : SoftDeleteUniqueKeyContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentSqlServer(fixture.ConnectionString(database));
}

/// <summary>The unit of work and the outbox on a real SQL Server, including a rollback that only a database transaction gives.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
public sealed class SqlServerOutboxTests(SqlServerFixture fixture) : OutboxContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentSqlServer(fixture.ConnectionString(database));

    [Fact]
    public Task A_commit_the_database_rejects_saves_neither_the_change_nor_its_event() => RejectedCommitSavesNothingAsync();

    [Fact]
    public Task Two_instances_that_prune_at_the_same_time_delete_every_row_once() => TwoInstancesPruneEveryRowOnceAsync();
}

/// <summary>The audit store and log reader on a real SqlServer: the idempotent insert and its race, the column limits, keyset paging and filters.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
public sealed class SqlServerAuditStoreTests(SqlServerFixture fixture) : Eolent.Audit.Data.Contract.AuditStoreContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentSqlServer(fixture.ConnectionString(database));
}

/// <summary>What the database enforces for the identity module on a real SqlServer: the unique e-mail and role name per tenant, the binding to the identity provider, grants and assignments, the effective grants.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
public sealed class SqlServerIdentityTests(SqlServerFixture fixture) : Eolent.Identity.DataContract.IdentityDataContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentSqlServer(fixture.ConnectionString(database));
}

/// <summary>What the database enforces for the tenants module on a real SqlServer: the unique slug, the released slug, paging and filters, no tenant context needed.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
public sealed class SqlServerTenantsTests(SqlServerFixture fixture) : Eolent.Tenants.DataContract.TenantsDataContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentSqlServer(fixture.ConnectionString(database));
}

/// <summary>The unconditional update and the retry helper on a real SqlServer: concurrent writers of one row, the rollback of a lost attempt, a concurrent delete.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
public sealed class SqlServerConflictRetryTests(SqlServerFixture fixture) : ConflictRetryContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentSqlServer(fixture.ConnectionString(database));
}

/// <summary>The Serializable contract on a real SQL Server.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
public sealed class SqlServerSerializableTests(SqlServerFixture fixture) : SerializableContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentSqlServer(fixture.ConnectionString(database));
}

/// <summary>The UniqueViolation contract on a real SQL Server.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
public sealed class SqlServerUniqueViolationTests(SqlServerFixture fixture) : UniqueViolationContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentSqlServer(fixture.ConnectionString(database));
}

/// <summary>The contract of a unique rule that leaves the tenant out, on a real SQL Server.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
public sealed class SqlServerAcrossTenantsViolationTests(SqlServerFixture fixture) : AcrossTenantsViolationContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentSqlServer(fixture.ConnectionString(database));
}

/// <summary>The contract of a unique rule of a table an entity owns beside its own, on a real SQL Server.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
public sealed class SqlServerOwnedTableViolationTests(SqlServerFixture fixture) : OwnedTableViolationContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentSqlServer(fixture.ConnectionString(database));
}

/// <summary>The AfterNumbering contract on a real SQL Server.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
public sealed class SqlServerAfterNumberingTests(SqlServerFixture fixture) : AfterNumberingContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentSqlServer(fixture.ConnectionString(database));
}

/// <summary>The scheduler's claim on a real SqlServer: one run per occurrence across instances, the lock, conditional attempts, and the takeover of a stopped instance's attempt.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
public sealed class SqlServerJobsTests(SqlServerFixture fixture) : Eolent.Jobs.DataContract.JobsDataContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentSqlServer(fixture.ConnectionString(database));
}

/// <summary>The Kafka module on a real SqlServer: stored messages, the claim of source and id, the two jobs.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
public sealed class SqlServerKafkaTests(SqlServerFixture fixture) : Eolent.Kafka.DataContract.KafkaDataContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentSqlServer(fixture.ConnectionString(database));
}

/// <summary>The settings store on a real SQL Server: levels, tenants, protected secrets and their re-encryption.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
public sealed class SqlServerSettingsTests(SqlServerFixture fixture) : Eolent.Settings.DataContract.SettingsDataContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentSqlServer(fixture.ConnectionString(database));
}

/// <summary>Webhook deliveries on a real SQL Server: a verified signature, one send per claim, retries, the pause, a resend, a slow receiver.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
public sealed class SqlServerWebhooksTests(SqlServerFixture fixture) : Eolent.Webhooks.DataContract.WebhooksDataContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentSqlServer(fixture.ConnectionString(database));
}

/// <summary>Mail on a real SqlServer: queued in the unit of work, one send per claim, retries, an ended message keeps no address.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
public sealed class SqlServerMailTests(SqlServerFixture fixture) : Eolent.Mail.DataContract.MailDataContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentSqlServer(fixture.ConnectionString(database));
}

/// <summary>Public pictures over HTTP on a real SqlServer.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
public sealed class SqlServerPublicImagesTests(SqlServerFixture fixture) : Eolent.Files.DataContract.PublicImagesContract
{
    // The contract opens its database once for every host.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _databases = new();

    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentSqlServer(_databases.GetOrAdd(database, fixture.EmptyConnectionString));
}

/// <summary>The files of records on a real SQL Server: added and removed in the unit of work, opened only with an audit entry, cleaned up seven days later.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
public sealed class SqlServerFilesTests(SqlServerFixture fixture) : Eolent.Files.DataContract.FilesDataContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentSqlServer(fixture.ConnectionString(database));

    [Fact]
    public Task A_batch_that_is_not_kept_leaves_no_file_and_no_content() => ABatchThatIsNotKeptLeavesNoFileAndNoContentAsync();
}

/// <summary>The record access filter on a real SQL Server.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
public sealed class SqlServerRecordAccessTests(SqlServerFixture fixture) : RecordAccessContract
{
    // The contract opens the same database several times; it is created once.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _databases = new();

    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentSqlServer(_databases.GetOrAdd(database, fixture.EmptyConnectionString));
}

/// <summary>Many units of work in one (spec/import.md) on a real SqlServer.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
public sealed class SqlServerBatchTests(SqlServerFixture fixture) : BatchContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentSqlServer(fixture.ConnectionString(database));
}

/// <summary>The example of a call to another system between two commits (docs/integrations.md), on a real SqlServer.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
public sealed class SqlServerOutsideCallTests(SqlServerFixture fixture) : Eolent.Bookings.DataContract.OutsideCallContract
{
    protected override string EmptyDatabase() => fixture.EmptyConnectionString(System.Guid.NewGuid().ToString("N"));

    protected override void UseProvider(DbContextOptionsBuilder builder, string connectionString) => builder.UseEolentSqlServer(connectionString);
}

/// <summary>The load of old data (spec/load.md) on a real SqlServer.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
public sealed class SqlServerLoadTests(SqlServerFixture fixture) : Eolent.Kernel.Data.LoadContract.LoadContract
{
    protected override string NewDatabase() => fixture.EmptyConnectionString(System.Guid.NewGuid().ToString("N"));

    protected override void UseProvider(DbContextOptionsBuilder builder, string connectionString) => builder.UseEolentSqlServer(connectionString);
}

[Collection("sqlserver")]
[Trait("Category", "Database")]
public sealed class SqlServerTranslationsTests(SqlServerFixture fixture) : TranslationsContract
{
    protected override string NewDatabase() => fixture.EmptyConnectionString(System.Guid.NewGuid().ToString("N"));

    protected override void UseProvider(DbContextOptionsBuilder builder, string connectionString) => builder.UseEolentSqlServer(connectionString);
}
