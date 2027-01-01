using System.Threading.Tasks;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Data.LoadContract;

// The legacyId of a loaded record is unique by its characters: two old keys that differ only in case are two records (spec/load.md section 8.1), also where the database compares text without regard to case.
public abstract partial class LoadContract
{
    [Fact]
    public async Task Two_legacy_identifiers_that_differ_only_in_case_are_two_values_of_a_unique_column()
    {
        await using var host = await HostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var options = new DbContextOptionsBuilder<ExactContext>();
        UseProvider(options, NewDatabase());
        await using var db = new ExactContext(options.Options, scope.ServiceProvider.GetRequiredService<ITenantContext>());
        await db.Database.EnsureCreatedAsync();

        db.AddRange(new Loaded { Id = 1, LegacyId = "old:tag:ab" }, new Loaded { Id = 2, LegacyId = "old:tag:AB" }, new Loaded { Id = 3 }, new Loaded { Id = 4 });
        // Two records that no load made, in one owner of the unique index, as a generated entity has it in one tenant: the database does not take their nulls for one value.
        await db.SaveChangesAsync();

        Assert.Equal(1, await db.Set<Loaded>().CountAsync(static r => r.LegacyId == "old:tag:ab"));
        db.Add(new Loaded { Id = 5, LegacyId = "old:tag:ab" });
        await Assert.ThrowsAsync<UniqueViolationException>(() => db.SaveChangesAsync());
    }

    private sealed class Loaded
    {
        public int Id { get; set; }

        public int Owner { get; set; }

        public string? LegacyId { get; set; }
    }

    private sealed class ExactContext(DbContextOptions<ExactContext> options, ITenantContext tenant) : EolentDbContext(options, tenant)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<Loaded>(e =>
            {
                e.Property(r => r.Id).ValueGeneratedNever();
                e.Property(r => r.LegacyId).HasMaxLength(100).HasExactText();
                e.HasIndex(r => new { r.Owner, r.LegacyId }).IsUnique();
            });
        }
    }
}
