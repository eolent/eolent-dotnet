using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Billing.Domain;
using Eolent.Kernel.Data.Contract;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Data.PostgreSql.Tests;

/// <summary>The provider options: a transient failure is retried unless the application turns it off.</summary>
public sealed class PostgreSqlRetryTests
{
    // A context type of its own: EF builds the model once per context type, and the contracts use BillingContext with module models.
    private sealed class RetryContext(DbContextOptions<RetryContext> options) : DbContext(options);

    private static bool Retries(bool? retryOnTransientFailure)
    {
        var builder = new DbContextOptionsBuilder<RetryContext>();
        _ = retryOnTransientFailure is { } flag
            ? builder.UseEolentPostgreSql("Host=localhost;Database=none", retryOnTransientFailure: flag)
            : builder.UseEolentPostgreSql("Host=localhost;Database=none");
        using var context = new RetryContext(builder.Options);
        return context.Database.CreateExecutionStrategy().RetriesOnFailure;
    }

    [Fact]
    public void Transient_failures_are_retried_by_default() => Assert.True(Retries(null));

    [Fact]
    public void The_retry_can_be_turned_off() => Assert.False(Retries(false));
}

/// <summary>The tenant isolation contract on a real PostgreSQL: the filter, the stamp, and the tenant in the SQL of every UPDATE and DELETE.</summary>
[Collection("postgresql")]
[Trait("Category", "Database")]
public sealed class PostgreSqlTenantIsolationTests(PostgreSqlFixture fixture) : TenantIsolationContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentPostgreSql(fixture.ConnectionString(database));
}

/// <summary>Money on a real PostgreSQL: the amount and the currency columns, the scale and magnitude guards, filters and sorting.</summary>
[Collection("postgresql")]
[Trait("Category", "Database")]
public sealed class PostgreSqlMoneyTests(PostgreSqlFixture fixture) : MoneyContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentPostgreSql(fixture.ConnectionString(database));

    [Fact]
    public Task Filters_and_sorting_on_the_amount_run_in_the_database() => FiltersAndSortingOnTheAmountRunInTheDatabaseAsync();
}

/// <summary>The search of a generated store on a real PostgreSQL: the lowered text translates, finds the other case, and stays in the tenant.</summary>
[Collection("postgresql")]
[Trait("Category", "Database")]
public sealed class PostgreSqlTextSearchTests(PostgreSqlFixture fixture) : TextSearchContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentPostgreSql(fixture.ConnectionString(database));
}

/// <summary>Keyset paging on a real PostgreSQL: the id comparison of the module template translates and agrees with the database's own ordering of uuids.</summary>
[Collection("postgresql")]
[Trait("Category", "Database")]
public sealed class PostgreSqlKeysetPagingTests(PostgreSqlFixture fixture) : KeysetPagingContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentPostgreSql(fixture.ConnectionString(database));
}

/// <summary>The sequence service on a real PostgreSQL: the counter statement and its lock, concurrent savers, a failed save, a failed commit and the transaction of the caller.</summary>
[Collection("postgresql")]
[Trait("Category", "Database")]
public sealed class PostgreSqlSequenceTests(PostgreSqlFixture fixture) : SequenceContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentPostgreSql(fixture.ConnectionString(database));

    [Fact]
    public Task Concurrent_savers_get_distinct_numbers_without_gaps() => ConcurrentSaversGetDistinctNumbersWithoutGapsAsync();

    [Fact]
    public Task A_failed_save_loses_no_number() => AFailedSaveLosesNoNumberAsync();

    [Fact]
    public Task A_save_inside_the_transaction_of_the_caller_uses_it() => ASaveInsideTheTransactionOfTheCallerUsesItAsync();

    [Fact]
    public Task A_commit_that_fails_once_is_retried_and_the_entity_is_stored() => ACommitThatFailsOnceIsRetriedAndTheEntityIsStoredAsync();
}

/// <summary>The idempotency store on a real PostgreSQL: the claim in the transaction of the work, and the unique index that decides a race.</summary>
[Collection("postgresql")]
[Trait("Category", "Database")]
public sealed class PostgreSqlIdempotencyTests(PostgreSqlFixture fixture) : IdempotencyContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentPostgreSql(fixture.ConnectionString(database));

    [Fact]
    public Task Of_two_requests_that_claim_the_same_key_only_one_commits() => OnlyOneOfTwoClaimsCommitsAsync();

    [Fact]
    public Task An_expired_key_that_two_requests_replace_at_once_is_decided_like_any_race() => AnExpiredKeyThatTwoRequestsReplaceAtOnceIsDecidedLikeAnyRaceAsync();
}

/// <summary>The optimistic concurrency contract on a real PostgreSQL: the version in the WHERE clause of the UPDATE.</summary>
[Collection("postgresql")]
[Trait("Category", "Database")]
public sealed class PostgreSqlVersioningTests(PostgreSqlFixture fixture) : VersioningContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentPostgreSql(fixture.ConnectionString(database));
}

/// <summary>The JSON field contract on a real PostgreSQL.</summary>
[Collection("postgresql")]
[Trait("Category", "Database")]
public sealed class PostgreSqlJsonFieldTests(PostgreSqlFixture fixture) : JsonFieldContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentPostgreSql(fixture.ConnectionString(database));
}

/// <summary>The soft delete contract on a real PostgreSql.</summary>
[Collection("postgresql")]
[Trait("Category", "Database")]
public sealed class PostgreSqlSoftDeleteTests(PostgreSqlFixture fixture) : SoftDeleteContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentPostgreSql(fixture.ConnectionString(database));
}

/// <summary>The lines of a record on a real PostgreSql: the filter through the record translates, the order of the deletes holds.</summary>
[Collection("postgresql")]
[Trait("Category", "Database")]
public sealed class PostgreSqlRecordLinesTests(PostgreSqlFixture fixture) : RecordLinesContract
{
    // The contract opens the same database several times; it is created once, empty, for the model of the contract.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _databases = new();

    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentPostgreSql(_databases.GetOrAdd(database, fixture.EmptyConnectionString));
}

/// <summary>A deleted row keeps its unique key, on a real PostgreSQL.</summary>
[Collection("postgresql")]
[Trait("Category", "Database")]
public sealed class PostgreSqlSoftDeleteUniqueKeyTests(PostgreSqlFixture fixture) : SoftDeleteUniqueKeyContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentPostgreSql(fixture.ConnectionString(database));
}

/// <summary>The unit of work and the outbox on a real PostgreSQL, including a rollback that only a database transaction gives.</summary>
[Collection("postgresql")]
[Trait("Category", "Database")]
public sealed class PostgreSqlOutboxTests(PostgreSqlFixture fixture) : OutboxContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentPostgreSql(fixture.ConnectionString(database));

    [Fact]
    public Task A_commit_the_database_rejects_saves_neither_the_change_nor_its_event() => RejectedCommitSavesNothingAsync();

    [Fact]
    public Task Two_instances_that_prune_at_the_same_time_delete_every_row_once() => TwoInstancesPruneEveryRowOnceAsync();
}

/// <summary>The audit store and log reader on a real PostgreSql: the idempotent insert and its race, the column limits, keyset paging and filters.</summary>
[Collection("postgresql")]
[Trait("Category", "Database")]
public sealed class PostgreSqlAuditStoreTests(PostgreSqlFixture fixture) : Eolent.Audit.Data.Contract.AuditStoreContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentPostgreSql(fixture.ConnectionString(database));
}

/// <summary>What the database enforces for the identity module on a real PostgreSql: the unique e-mail and role name per tenant, the binding to the identity provider, grants and assignments, the effective grants.</summary>
[Collection("postgresql")]
[Trait("Category", "Database")]
public sealed class PostgreSqlIdentityTests(PostgreSqlFixture fixture) : Eolent.Identity.DataContract.IdentityDataContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentPostgreSql(fixture.ConnectionString(database));
}

/// <summary>What the database enforces for the tenants module on a real PostgreSql: the unique slug, the released slug, paging and filters, no tenant context needed.</summary>
[Collection("postgresql")]
[Trait("Category", "Database")]
public sealed class PostgreSqlTenantsTests(PostgreSqlFixture fixture) : Eolent.Tenants.DataContract.TenantsDataContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentPostgreSql(fixture.ConnectionString(database));
}

/// <summary>The unconditional update and the retry helper on a real PostgreSql: concurrent writers of one row, the rollback of a lost attempt, a concurrent delete.</summary>
[Collection("postgresql")]
[Trait("Category", "Database")]
public sealed class PostgreSqlConflictRetryTests(PostgreSqlFixture fixture) : ConflictRetryContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentPostgreSql(fixture.ConnectionString(database));
}

/// <summary>A serializable transaction that loses and is not repeated by the provider's retrying strategy (it is off here, or its attempts are used up) is a lost race, so ConflictRetry can repeat the use case.</summary>
[Collection("postgresql")]
[Trait("Category", "Database")]
public sealed class PostgreSqlSerializationFailureTests(PostgreSqlFixture fixture) : TransactionContractBase
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentPostgreSql(fixture.ConnectionString(database), retryOnTransientFailure: false);

    [Fact]
    public async Task A_serialization_failure_is_the_typed_lost_race_with_the_database_error_as_the_cause()
    {
        using var host = Host(Guid.NewGuid().ToString());
        var read = 0;
        var both = new TaskCompletionSource();

        // The same write skew as the serializable contract: both read zero rows, both insert one; with no retry of the provider the loser's commit fails with 40001.
        async Task RunAsync(string code)
        {
            await using var scope = host.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<BillingContext>();
            var unit = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            await unit.ExecuteSerializableAsync(async token =>
            {
                var count = await db.Currencies.CountAsync(token);
                if (Interlocked.Increment(ref read) == 2)
                {
                    both.SetResult();
                }

                await both.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
                if (count == 0)
                {
                    db.Currencies.Add(new Currency { Code = code });
                    await unit.CommitAsync(token);
                }

                return true;
            }, CancellationToken.None);
        }

        var results = await Task.WhenAll(Capture(RunAsync("AAA")), Capture(RunAsync("BBB")));

        var lost = Assert.Single(results.OfType<ConcurrencyConflictException>());
        Assert.Equal((412, "Eolent.PreconditionFailed"), (lost.Status, lost.Code));
        Assert.Contains(Chain(lost), static e => e.GetType().Name == "PostgresException");
        Assert.Single(results, static r => r is null);

        static async Task<Exception?> Capture(Task task)
        {
            try
            {
                await task;
                return null;
            }
            catch (Exception exception)
            {
                return exception;
            }
        }

        static System.Collections.Generic.IEnumerable<Exception> Chain(Exception exception)
        {
            for (var current = exception; current is not null; current = current.InnerException!)
            {
                yield return current;
                if (current.InnerException is null)
                {
                    yield break;
                }
            }
        }
    }
}

/// <summary>The Serializable contract on a real PostgreSql.</summary>
[Collection("postgresql")]
[Trait("Category", "Database")]
public sealed class PostgreSqlSerializableTests(PostgreSqlFixture fixture) : SerializableContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentPostgreSql(fixture.ConnectionString(database));
}

/// <summary>The UniqueViolation contract on a real PostgreSql.</summary>
[Collection("postgresql")]
[Trait("Category", "Database")]
public sealed class PostgreSqlUniqueViolationTests(PostgreSqlFixture fixture) : UniqueViolationContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentPostgreSql(fixture.ConnectionString(database));
}

/// <summary>The contract of a unique rule that leaves the tenant out, on a real PostgreSql.</summary>
[Collection("postgresql")]
[Trait("Category", "Database")]
public sealed class PostgreSqlAcrossTenantsViolationTests(PostgreSqlFixture fixture) : AcrossTenantsViolationContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentPostgreSql(fixture.ConnectionString(database));
}

/// <summary>The contract of a unique rule of a table an entity owns beside its own, on a real PostgreSql.</summary>
[Collection("postgresql")]
[Trait("Category", "Database")]
public sealed class PostgreSqlOwnedTableViolationTests(PostgreSqlFixture fixture) : OwnedTableViolationContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentPostgreSql(fixture.ConnectionString(database));
}

/// <summary>The AfterNumbering contract on a real PostgreSql.</summary>
[Collection("postgresql")]
[Trait("Category", "Database")]
public sealed class PostgreSqlAfterNumberingTests(PostgreSqlFixture fixture) : AfterNumberingContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentPostgreSql(fixture.ConnectionString(database));
}

/// <summary>A context of its own with one migration (EF builds the model once per context type): its history table does not exist until the migration is applied.</summary>
public sealed class ReadinessContext(DbContextOptions<ReadinessContext> options, Eolent.Kernel.Tenants.ITenantContext tenant) : EolentDbContext(options, tenant);

/// <summary>The one migration of <see cref="ReadinessContext"/>: it changes nothing, the tests only need it to be pending or applied.</summary>
[Microsoft.EntityFrameworkCore.Infrastructure.DbContext(typeof(ReadinessContext))]
[Microsoft.EntityFrameworkCore.Migrations.Migration("20260101000000_Init")]
public sealed class ReadinessInit : Microsoft.EntityFrameworkCore.Migrations.Migration
{
    protected override void Up(Microsoft.EntityFrameworkCore.Migrations.MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql("select 1");
    }
}

/// <summary>What <c>GET /health/ready</c> asks of the database (docs/plans/deployment-kit.md, K1), on a real PostgreSQL: a database that answers and has nothing pending is ready, one that is behind its migrations says so by a reason code, and one that does not answer says that.</summary>
[Collection("postgresql")]
[Trait("Category", "Database")]
public sealed class PostgreSqlReadinessTests(PostgreSqlFixture fixture)
{
    private static async Task<string?> CheckAsync<TContext>(string connection)
        where TContext : EolentDbContext
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<Eolent.Kernel.Tenants.ITenantContext, Eolent.Kernel.Tenants.AmbientTenantContext>();
        services.AddEolentData<TContext>((_, options) => options.UseEolentPostgreSql(connection));
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var checks = scope.ServiceProvider.GetServices<Eolent.Kernel.Health.IReadinessCheck>().ToList();
        Assert.Single(checks);
        return await checks[0].CheckAsync(default);
    }

    [Fact]
    public async Task A_database_that_answers_and_whose_application_has_no_migrations_is_ready()
        => Assert.Null(await CheckAsync<BillingContext>(fixture.ConnectionString("ready-no-migrations")));

    [Fact]
    public async Task A_database_that_is_behind_its_migrations_says_so_and_is_ready_once_they_are_applied()
    {
        var connection = fixture.EmptyConnectionString("ready-migrations");

        Assert.Equal(Eolent.Kernel.Health.ReadinessReasons.MigrationsPending, await CheckAsync<ReadinessContext>(connection));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<Eolent.Kernel.Tenants.ITenantContext, Eolent.Kernel.Tenants.AmbientTenantContext>();
        services.AddEolentData<ReadinessContext>((_, options) => options.UseEolentPostgreSql(connection));
        await using var provider = services.BuildServiceProvider();
        await EolentDatabase.MigrateAsync<ReadinessContext>(provider);

        Assert.Null(await CheckAsync<ReadinessContext>(connection));
    }

    [Fact]
    public async Task A_database_that_does_not_answer_is_reported_as_unreachable_and_its_connection_string_is_nowhere_in_the_reason()
    {
        var reason = await CheckAsync<BillingContext>("Host=127.0.0.1;Port=1;Database=none;Username=u;Password=secret-password;Timeout=2;Command Timeout=2");

        Assert.Equal(Eolent.Kernel.Health.ReadinessReasons.DatabaseUnreachable, reason);
    }

    private static ServiceProvider ProviderFor<TContext>(string connection)
        where TContext : EolentDbContext
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<Eolent.Kernel.Tenants.ITenantContext, Eolent.Kernel.Tenants.AmbientTenantContext>();
        services.AddEolentData<TContext>((_, options) => options.UseEolentPostgreSql(connection));
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task Migrating_an_empty_database_applies_the_migrations_and_migrating_again_changes_nothing()
    {
        var connection = fixture.EmptyConnectionString("migrate-empty");
        await using var provider = ProviderFor<ReadinessContext>(connection);

        await EolentDatabase.MigrateAsync<ReadinessContext>(provider);
        await EolentDatabase.MigrateAsync<ReadinessContext>(provider);

        Assert.Null(await CheckAsync<ReadinessContext>(connection));
    }

    [Fact]
    public async Task A_database_made_from_the_model_is_refused_with_the_sentence_that_says_what_to_do_and_is_left_as_it_was()
    {
        var connection = fixture.ConnectionString("migrate-ensure-created");
        await using var provider = ProviderFor<ReadinessContext>(connection);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => EolentDatabase.MigrateAsync<ReadinessContext>(provider));

        Assert.Contains("created from the model", failure.Message, StringComparison.Ordinal);
        Assert.Contains("Drop the database", failure.Message, StringComparison.Ordinal);
        // Nothing was applied: the migration is still pending.
        Assert.Equal(Eolent.Kernel.Health.ReadinessReasons.MigrationsPending, await CheckAsync<ReadinessContext>(connection));
    }
}

/// <summary>The scheduler's claim on a real PostgreSql: one run per occurrence across instances, the lock, conditional attempts, and the takeover of a stopped instance's attempt.</summary>
[Collection("postgresql")]
[Trait("Category", "Database")]
public sealed class PostgreSqlJobsTests(PostgreSqlFixture fixture) : Eolent.Jobs.DataContract.JobsDataContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentPostgreSql(fixture.ConnectionString(database));
}

/// <summary>The Kafka module on a real PostgreSql: stored messages, the claim of source and id, the two jobs.</summary>
[Collection("postgresql")]
[Trait("Category", "Database")]
public sealed class PostgreSqlKafkaTests(PostgreSqlFixture fixture) : Eolent.Kafka.DataContract.KafkaDataContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentPostgreSql(fixture.ConnectionString(database));
}

/// <summary>The settings store on a real PostgreSql: levels, tenants, protected secrets and their re-encryption.</summary>
[Collection("postgresql")]
[Trait("Category", "Database")]
public sealed class PostgreSqlSettingsTests(PostgreSqlFixture fixture) : Eolent.Settings.DataContract.SettingsDataContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentPostgreSql(fixture.ConnectionString(database));
}

/// <summary>Webhook deliveries on a real PostgreSql: a verified signature, one send per claim, retries, the pause, a resend, a slow receiver.</summary>
[Collection("postgresql")]
[Trait("Category", "Database")]
public sealed class PostgreSqlWebhooksTests(PostgreSqlFixture fixture) : Eolent.Webhooks.DataContract.WebhooksDataContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentPostgreSql(fixture.ConnectionString(database));
}

/// <summary>Mail on a real PostgreSql: queued in the unit of work, one send per claim, retries, an ended message keeps no address.</summary>
[Collection("postgresql")]
[Trait("Category", "Database")]
public sealed class PostgreSqlMailTests(PostgreSqlFixture fixture) : Eolent.Mail.DataContract.MailDataContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentPostgreSql(fixture.ConnectionString(database));
}

/// <summary>Public pictures over HTTP on a real PostgreSql.</summary>
[Collection("postgresql")]
[Trait("Category", "Database")]
public sealed class PostgreSqlPublicImagesTests(PostgreSqlFixture fixture) : Eolent.Files.DataContract.PublicImagesContract
{
    // The contract opens its database once for every host.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _databases = new();

    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentPostgreSql(_databases.GetOrAdd(database, fixture.EmptyConnectionString));
}

/// <summary>The files of records on a real PostgreSQL: added and removed in the unit of work, opened only with an audit entry, cleaned up seven days later.</summary>
[Collection("postgresql")]
[Trait("Category", "Database")]
public sealed class PostgreSqlFilesTests(PostgreSqlFixture fixture) : Eolent.Files.DataContract.FilesDataContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentPostgreSql(fixture.ConnectionString(database));

    [Fact]
    public Task A_batch_that_is_not_kept_leaves_no_file_and_no_content() => ABatchThatIsNotKeptLeavesNoFileAndNoContentAsync();
}

/// <summary>The record access filter on a real PostgreSQL: the filter, the departments list and the refusals translate and run in the database.</summary>
[Collection("postgresql")]
[Trait("Category", "Database")]
public sealed class PostgreSqlRecordAccessTests(PostgreSqlFixture fixture) : RecordAccessContract
{
    // The contract opens the same database several times; it is created once.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _databases = new();

    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentPostgreSql(_databases.GetOrAdd(database, fixture.EmptyConnectionString));
}

/// <summary>Many units of work in one (spec/import.md) on a real PostgreSql.</summary>
[Collection("postgresql")]
[Trait("Category", "Database")]
public sealed class PostgreSqlBatchTests(PostgreSqlFixture fixture) : BatchContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentPostgreSql(fixture.ConnectionString(database));

    // PostgreSQL refuses the commit itself; SQL Server blocks the other writer instead.
    [Fact]
    public async Task A_commit_that_the_database_refuses_for_certain_undoes_what_the_attempt_did_outside_the_database()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = Eolent.Kernel.Tenants.AmbientTenantContext.Use(Guid.NewGuid());
        await using var scope = host.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<BillingContext>();
        var unit = services.GetRequiredService<IUnitOfWork>();
        var (attempts, overtaken) = (0, false);
        db.Tickets.Add(new Ticket { Series = "first" });
        await unit.CommitAsync(CancellationToken.None);
        var undone = new System.Collections.Generic.List<int>();

        await unit.ExecuteBatchAsync(
            async (batch, token) =>
            {
                var attempt = ++attempts;
                await batch.RunAsync(t => CountAndAddAsync(services, "batch", t), token);
                db.OnBatchRollback(() =>
                {
                    undone.Add(attempt);
                    return Task.CompletedTask;
                });
                if (!overtaken)
                {
                    overtaken = true;

                    // Each counts the rows the other adds to, and the other commits first: the commit of the batch is refused.
                    await using var connection = new Npgsql.NpgsqlConnection(db.Database.GetConnectionString());
                    await connection.OpenAsync(token);
                    await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, token);
                    await using var command = new Npgsql.NpgsqlCommand("SELECT COUNT(*) FROM \"Accounts\"; UPDATE \"Tickets\" SET \"Series\" = 'other'", connection, transaction);
                    await command.ExecuteNonQueryAsync(token);
                    await transaction.CommitAsync(token);
                }

                return true;
            },
            static keep => keep,
            CancellationToken.None);

        // The first attempt only asked for a serializable transaction; the second was refused at its commit; the third is kept.
        Assert.Equal(3, attempts);
        Assert.Equal([2], undone);
    }

    private static Task<bool> CountAndAddAsync(IServiceProvider services, string code, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<BillingContext>();
        var unit = services.GetRequiredService<IUnitOfWork>();
        return unit.ExecuteSerializableAsync(
            async token =>
            {
                await db.Tickets.CountAsync(token);
                db.Accounts.Add(new Account { Code = code });
                await unit.CommitAsync(token);
                return true;
            },
            cancellationToken);
    }

    // Usual in a database that another framework made: the rule is checked only at the commit, which a check never reaches.
    [Fact]
    public async Task A_deferred_unique_constraint_fails_the_item_that_broke_it()
    {
        var database = Guid.NewGuid().ToString();
        using var host = Host(database);
        using var tenant = Eolent.Kernel.Tenants.AmbientTenantContext.Use(Guid.NewGuid());
        await using var scope = host.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<BillingContext>();
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Tickets\" ADD CONSTRAINT tickets_series_once UNIQUE (\"Series\") DEFERRABLE INITIALLY DEFERRED");
        var failed = new System.Collections.Generic.List<int>();

        await services.GetRequiredService<IUnitOfWork>().ExecuteBatchAsync(
            async (batch, token) =>
            {
                string[] series = ["a", "a", "b"];
                for (var i = 0; i < series.Length; i++)
                {
                    try
                    {
                        var name = series[i];
                        await batch.RunAsync(
                            async t =>
                            {
                                db.Tickets.Add(new Eolent.Billing.Domain.Ticket { Series = name });
                                await services.GetRequiredService<IUnitOfWork>().CommitAsync(t);
                            },
                            token);
                    }
                    catch (UniqueViolationException)
                    {
                        failed.Add(i);
                    }
                }

                return 0;
            },
            _ => false,
            CancellationToken.None);

        Assert.Equal([1], failed);
    }

    // Two items, because the check at the end of the first one must not turn the rule into a deferred one for the second.
    [Fact]
    public async Task A_constraint_that_is_not_deferred_from_the_start_stays_checked_by_each_statement()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = Eolent.Kernel.Tenants.AmbientTenantContext.Use(Guid.NewGuid());
        await using var scope = host.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<BillingContext>();
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Tickets\" ADD CONSTRAINT tickets_series_at_once UNIQUE (\"Series\") DEFERRABLE INITIALLY IMMEDIATE");
        var saved = new System.Collections.Generic.List<int>();

        await services.GetRequiredService<IUnitOfWork>().ExecuteBatchAsync(
            async (batch, token) =>
            {
                Func<int, Task> add = item => batch.RunAsync(
                    async t =>
                    {
                        db.Tickets.Add(new Ticket { Series = "a" });
                        await services.GetRequiredService<IUnitOfWork>().CommitAsync(t);
                        saved.Add(item);
                    },
                    token);
                await add(1);
                await Assert.ThrowsAsync<UniqueViolationException>(() => add(2));
                return 0;
            },
            _ => false,
            CancellationToken.None);

        // The second one was refused by its own statement, before the end of the item.
        Assert.Equal([1], saved);
    }

    // The names go into the statement as they are: with a schema, quoted, and with braces that are not placeholders of parameters.
    [Fact]
    public async Task A_deferred_constraint_of_another_schema_with_braces_in_its_name_is_checked_after_each_item()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = Eolent.Kernel.Tenants.AmbientTenantContext.Use(Guid.NewGuid());
        await using var scope = host.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<BillingContext>();
        await db.Database.ExecuteSqlRawAsync("CREATE SCHEMA \"Old Shop\"; CREATE TABLE \"Old Shop\".codes (code text CONSTRAINT \"Once {{0}} {{x\" UNIQUE DEFERRABLE INITIALLY DEFERRED)");

        await services.GetRequiredService<IUnitOfWork>().ExecuteBatchAsync(
            async (batch, token) =>
            {
                Func<string, Task> add = code => batch.RunAsync(t => db.Database.ExecuteSqlAsync($"INSERT INTO \"Old Shop\".codes VALUES ({code})", t), token);
                await add("a");
                await Assert.ThrowsAnyAsync<Exception>(() => add("a"));
                // Still deferred for the next item: twice the same within it, but not at its end.
                await batch.RunAsync(
                    async t =>
                    {
                        await db.Database.ExecuteSqlRawAsync("INSERT INTO \"Old Shop\".codes VALUES ('b'), ('b')", t);
                        await db.Database.ExecuteSqlRawAsync("DELETE FROM \"Old Shop\".codes WHERE ctid = (SELECT max(ctid) FROM \"Old Shop\".codes WHERE code = 'b')", t);
                    },
                    token);
                return 0;
            },
            _ => true,
            CancellationToken.None);

        Assert.Equal(["a", "b"], await db.Database.SqlQueryRaw<string>("SELECT code AS \"Value\" FROM \"Old Shop\".codes ORDER BY code").ToListAsync());
    }

    // The commit itself meets the broken rule: nothing of an item checks what was written beside the items.
    [Fact]
    public async Task A_commit_refused_by_a_constraint_undoes_what_the_batch_did_outside_the_database()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = Eolent.Kernel.Tenants.AmbientTenantContext.Use(Guid.NewGuid());
        await using var scope = host.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<BillingContext>();
        await db.Database.ExecuteSqlRawAsync("CREATE TABLE once (code text CONSTRAINT once_code UNIQUE DEFERRABLE INITIALLY DEFERRED)");
        var undone = 0;

        await Assert.ThrowsAnyAsync<Exception>(() => services.GetRequiredService<IUnitOfWork>().ExecuteBatchAsync(
            async (batch, token) =>
            {
                await batch.RunAsync(
                    t =>
                    {
                        db.OnBatchRollback(() =>
                        {
                            undone++;
                            return Task.CompletedTask;
                        });
                        return Task.FromResult(true);
                    },
                    token);
                await db.Database.ExecuteSqlRawAsync("INSERT INTO once VALUES ('a'), ('a')", token);
                return true;
            },
            static keep => keep,
            CancellationToken.None));

        Assert.Equal(1, undone);
    }
}

/// <summary>The example of a call to another system between two commits (docs/integrations.md), on a real PostgreSql.</summary>
[Collection("postgresql")]
[Trait("Category", "Database")]
public sealed class PostgreSqlOutsideCallTests(PostgreSqlFixture fixture) : Eolent.Bookings.DataContract.OutsideCallContract
{
    protected override string EmptyDatabase() => fixture.EmptyConnectionString(Guid.NewGuid().ToString("N"));

    protected override void UseProvider(DbContextOptionsBuilder builder, string connectionString) => builder.UseEolentPostgreSql(connectionString);
}

[Collection("postgresql")]
[Trait("Category", "Database")]
public sealed class PostgreSqlTranslationsTests(PostgreSqlFixture fixture) : TranslationsContract
{
    protected override string NewDatabase() => fixture.EmptyConnectionString(System.Guid.NewGuid().ToString("N"));

    protected override void UseProvider(DbContextOptionsBuilder builder, string connectionString) => builder.UseEolentPostgreSql(connectionString);
}
