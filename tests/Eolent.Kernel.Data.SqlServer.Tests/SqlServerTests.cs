using System.Threading.Tasks;
using Eolent.Kernel.Data.Contract;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Kernel.Data.SqlServer.Tests;

/// <summary>The tenant isolation contract on a real SQL Server: the filter, the stamp, and the tenant in the SQL of every UPDATE and DELETE.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
public sealed class SqlServerTenantIsolationTests(SqlServerFixture fixture) : TenantIsolationContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentSqlServer(fixture.ConnectionString(database));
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

/// <summary>The unit of work and the outbox on a real SQL Server, including a rollback that only a database transaction gives.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
public sealed class SqlServerOutboxTests(SqlServerFixture fixture) : OutboxContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentSqlServer(fixture.ConnectionString(database));

    [Fact]
    public Task A_commit_the_database_rejects_saves_neither_the_change_nor_its_event() => RejectedCommitSavesNothingAsync();
}

/// <summary>The audit store and log reader on a real SqlServer: the idempotent insert and its race, the column limits, keyset paging and filters.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
public sealed class SqlServerAuditStoreTests(SqlServerFixture fixture) : Eolent.Audit.Data.Contract.AuditStoreContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentSqlServer(fixture.ConnectionString(database));
}
