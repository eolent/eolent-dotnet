using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Billing.Domain;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Kernel.Data.Contract;

/// <summary>
/// The soft delete contract of the data layer (hub ADR 0039, spec/soft-delete.md): a delete sets the flag and the version moves, a deleted row is hidden from every read and composes with
/// the tenant filter, a restore clears it, a purge removes the row, and a deleted row keeps its unique key. One derived class per provider runs it.
/// </summary>
public abstract class SoftDeleteContract
{
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");

    /// <summary>Configures the provider for the database called <paramref name="database"/>.</summary>
    protected abstract void UseProvider(DbContextOptionsBuilder builder, string database);

    private BillingContext Context(string database)
    {
        var builder = new DbContextOptionsBuilder<BillingContext>();
        UseProvider(builder, database);
        return new BillingContext(builder.Options, new AmbientTenantContext());
    }

    private async Task<Guid> CreateAsync(string database, string code)
    {
        await using var db = Context(database);
        var note = new Memo { Code = code };
        db.Memos.Add(note);
        await db.SaveChangesAsync();
        return note.Id;
    }

    [Fact]
    public async Task What_a_history_asks_finds_a_record_and_its_name_only_in_its_tenant_and_a_deleted_name_only_when_asked()
    {
        var database = Guid.NewGuid().ToString();
        using var scope = AmbientTenantContext.Use(TenantA);
        var id = await CreateAsync(database, "n-1");
        await using var db = Context(database);

        Assert.True(await db.HasRecordAsync<Memo>(id, CancellationToken.None));
        Assert.Equal("n-1", (await db.RecordNamesAsync<Memo>([id, Guid.CreateVersion7()], static m => m.Code, includeDeleted: false, CancellationToken.None))[id]);
        using (AmbientTenantContext.Use(TenantB))
        {
            await using var other = Context(database);
            Assert.False(await other.HasRecordAsync<Memo>(id, CancellationToken.None));
            Assert.Empty(await other.RecordNamesAsync<Memo>([id], static m => m.Code, includeDeleted: true, CancellationToken.None));
        }

        db.Memos.Remove(await db.Memos.SingleAsync());
        await db.SaveChangesAsync();

        Assert.False(await db.HasRecordAsync<Memo>(id, CancellationToken.None));
        Assert.Empty(await db.RecordNamesAsync<Memo>([id], static m => m.Code, includeDeleted: false, CancellationToken.None));
        Assert.Equal("n-1", (await db.RecordNamesAsync<Memo>([id], static m => m.Code, includeDeleted: true, CancellationToken.None))[id]);
    }

    [Fact]
    public async Task A_delete_sets_the_flag_moves_the_version_and_hides_the_row()
    {
        var database = Guid.NewGuid().ToString();
        using var _ = AmbientTenantContext.Use(TenantA);
        var id = await CreateAsync(database, "n-1");
        var before = await Context(database).Memos.AsNoTracking().Select(static n => n.Version).SingleAsync();

        await using (var db = Context(database))
        {
            var note = await db.Memos.SingleAsync(n => n.Id == id);
            db.Memos.Remove(note);
            await db.SaveChangesAsync();
            Assert.True(note.IsDeleted);
        }

        await using var fresh = Context(database);
        Assert.Empty(await fresh.Memos.ToListAsync());
        Assert.False(await fresh.Memos.AnyAsync(n => n.Id == id));
        Assert.Equal(0, await fresh.Memos.CountAsync());
        var row = await fresh.IncludingDeleted<Memo>().AsNoTracking().SingleAsync();
        Assert.True(row.IsDeleted);
        Assert.NotNull(row.DeletedAt);
        Assert.Null(row.DeletedBy);
        Assert.NotEqual(before, row.Version);
    }

    [Fact]
    public async Task Deleted_lists_only_the_deleted_rows_of_the_current_tenant()
    {
        var database = Guid.NewGuid().ToString();
        using (AmbientTenantContext.Use(TenantA))
        {
            await CreateAsync(database, "kept");
            var gone = await CreateAsync(database, "gone");
            await using var db = Context(database);
            db.Memos.Remove(await db.Memos.SingleAsync(n => n.Id == gone));
            await db.SaveChangesAsync();
        }

        using (AmbientTenantContext.Use(TenantB))
        {
            await using var db = Context(database);
            Assert.Empty(await db.Deleted<Memo>().ToListAsync());
            Assert.Empty(await db.IncludingDeleted<Memo>().ToListAsync());
        }

        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            Assert.Equal(["gone"], (await db.Deleted<Memo>().ToListAsync()).Select(static n => n.Code));
            Assert.Equal(["gone", "kept"], (await db.IncludingDeleted<Memo>().ToListAsync()).Select(static n => n.Code).Order(StringComparer.Ordinal));
            Assert.Equal(["kept"], (await db.Memos.ToListAsync()).Select(static n => n.Code));
        }
    }

    [Fact]
    public async Task A_restore_clears_the_deletion_and_the_row_is_listed_again()
    {
        var database = Guid.NewGuid().ToString();
        using var _ = AmbientTenantContext.Use(TenantA);
        var id = await CreateAsync(database, "n-1");
        await using (var db = Context(database))
        {
            db.Memos.Remove(await db.Memos.SingleAsync(n => n.Id == id));
            await db.SaveChangesAsync();
        }

        await using (var db = Context(database))
        {
            var note = await db.Deleted<Memo>().SingleAsync();
            var version = note.Version;
            note.IsDeleted = false;
            note.DeletedAt = null;
            note.DeletedBy = null;
            await db.SaveChangesAsync();
            Assert.NotEqual(version, note.Version);
        }

        await using var fresh = Context(database);
        var back = await fresh.Memos.SingleAsync();
        Assert.Equal(id, back.Id);
        Assert.Null(back.DeletedAt);
    }

    [Fact]
    public async Task A_purge_removes_the_row_for_good()
    {
        var database = Guid.NewGuid().ToString();
        using var _ = AmbientTenantContext.Use(TenantA);
        var id = await CreateAsync(database, "n-1");
        await using (var db = Context(database))
        {
            db.Memos.Remove(await db.Memos.SingleAsync(n => n.Id == id));
            await db.SaveChangesAsync();
        }

        await using (var db = Context(database))
        {
            var note = await db.Deleted<Memo>().SingleAsync();
            using (db.Purging())
            {
                db.Memos.Remove(note);
                await db.SaveChangesAsync();
            }
        }

        await using var fresh = Context(database);
        Assert.Empty(await fresh.IncludingDeleted<Memo>().ToListAsync());
        // The key is free again.
        await CreateAsync(database, "n-1");
    }
}

/// <summary>
/// A deleted row keeps its unique key (spec/soft-delete.md section 6). Only for providers that enforce unique indexes: the in-memory provider does not, so it has no derived class and the
/// test does not pass there without asserting anything.
/// </summary>
public abstract class SoftDeleteUniqueKeyContract
{
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");

    /// <summary>Configures the provider for the database called <paramref name="database"/>.</summary>
    protected abstract void UseProvider(DbContextOptionsBuilder builder, string database);

    private BillingContext Context(string database)
    {
        var builder = new DbContextOptionsBuilder<BillingContext>();
        UseProvider(builder, database);
        return new BillingContext(builder.Options, new AmbientTenantContext());
    }

    private async Task<Guid> CreateAsync(string database, string code)
    {
        await using var db = Context(database);
        var memo = new Memo { Code = code };
        db.Memos.Add(memo);
        await db.SaveChangesAsync();
        return memo.Id;
    }

    [Fact]
    public async Task A_deleted_row_keeps_its_unique_key_so_a_second_record_with_it_is_refused()
    {
        var database = Guid.NewGuid().ToString();
        using var _ = AmbientTenantContext.Use(TenantA);
        var id = await CreateAsync(database, "n-1");
        await using (var db = Context(database))
        {
            db.Memos.Remove(await db.Memos.SingleAsync(n => n.Id == id));
            await db.SaveChangesAsync();
        }

        await Assert.ThrowsAsync<UniqueViolationException>(() => CreateAsync(database, "n-1"));

        // A restore never clashes: the deleted row held the key all along.
        await using var restoring = Context(database);
        var note = await restoring.Deleted<Memo>().SingleAsync();
        note.IsDeleted = false;
        note.DeletedAt = null;
        await restoring.SaveChangesAsync();
        Assert.Single(await restoring.Memos.ToListAsync());
    }
}
