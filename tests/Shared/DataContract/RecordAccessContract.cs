using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Eolent.Billing.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.RecordAccess;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Billing.Domain
{
    /// <summary>An entity of rule person.</summary>
    public sealed class Note : ITenantScoped, IOwnedByPerson
    {
        public Guid Id { get; set; } = Guid.CreateVersion7();

        public Guid TenantId { get; set; }

        public Guid? OwnerUserId { get; set; }

        public string Title { get; set; } = string.Empty;
    }

    /// <summary>An entity of rule department.</summary>
    public sealed class Folder : ITenantScoped, IOwnedByDepartment
    {
        public Guid Id { get; set; } = Guid.CreateVersion7();

        public Guid TenantId { get; set; }

        public Guid? DepartmentId { get; set; }

        public string Title { get; set; } = string.Empty;
    }
}

namespace Eolent.Kernel.Data.Contract
{
    /// <summary>The record access contract (ADR 0034): the filter, the stamp of the owner and the refusals of a change, on every provider.</summary>
    public abstract class RecordAccessContract
    {
        /// <summary>Configures the provider for the database called <paramref name="database"/>.</summary>
        protected abstract void UseProvider(DbContextOptionsBuilder builder, string database);

        private static readonly Guid Tenant = Guid.Parse("6b1f0f7e-3b0e-4b8c-8f6f-1a2d6f7c9e10");
        private static readonly Guid Ann = Guid.Parse("00000000-0000-4000-8000-000000000001");
        private static readonly Guid Bob = Guid.Parse("00000000-0000-4000-8000-000000000002");
        private static readonly Guid Sales = Guid.Parse("00000000-0000-4000-8000-0000000000a1");
        private static readonly Guid Legal = Guid.Parse("00000000-0000-4000-8000-0000000000a2");

        private const string Manifest = """
        {
          "manifestVersion": "0.2", "name": "billing", "version": "0.1.0",
          "permissions": [
            { "name": "Billing.Notes.ReadAll", "description": "Read all notes." },
            { "name": "Billing.Notes.WriteAll", "description": "Change all notes." },
            { "name": "Billing.Folders.ReadAll", "description": "Read all folders." },
            { "name": "Billing.Folders.WriteAll", "description": "Change all folders." }
          ],
          "entities": [
            { "name": "Note", "recordAccess": { "rule": "person", "readAll": "Billing.Notes.ReadAll", "writeAll": "Billing.Notes.WriteAll" } },
            { "name": "Folder", "recordAccess": { "rule": "department", "readAll": "Billing.Folders.ReadAll", "writeAll": "Billing.Folders.WriteAll" } }
          ]
        }
        """;

        private sealed class OwnedContext(DbContextOptions<OwnedContext> options, ITenantContext tenant, IModuleCatalog catalog) : EolentDbContext(options, tenant, catalog)
        {
            public DbSet<Note> Notes => Set<Note>();

            public DbSet<Folder> Folders => Set<Folder>();
        }

        private sealed class Json(string json) : IEolentModule
        {
            public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(json, "billing", options);

            public void ConfigureServices(IServiceCollection services)
            {
            }
        }

        private static readonly IModuleCatalog Catalog = BuildCatalog();

        private static IModuleCatalog BuildCatalog()
        {
            var services = new ServiceCollection();
            services.AddEolent(b => b.AddModule(new Json(Manifest)));
            return services.BuildServiceProvider().GetRequiredService<IModuleCatalog>();
        }

        private (OwnedContext Context, IModuleCatalog Catalog) Create(string? database = null)
        {
            var builder = new DbContextOptionsBuilder<OwnedContext>();
            UseProvider(builder, database ?? Guid.NewGuid().ToString());
            var context = new OwnedContext(builder.Options, new AmbientTenantContext(), Catalog);
            context.Database.EnsureCreated();
            return (context, Catalog);
        }

        private static RecordScope Person(Guid user, IEnumerable<Guid>? departments = null, bool readAll = false, bool writeAll = false)
        {
            var read = readAll ? new HashSet<string> { "billing.Note", "billing.Folder" } : [];
            var write = writeAll ? new HashSet<string> { "billing.Note", "billing.Folder" } : [];
            return new RecordScope(user, [.. departments ?? []], read, write);
        }

        private async Task SeedAsync(string database)
        {
            using var system = AmbientRecordScope.UseSystem();
            using var tenant = AmbientTenantContext.Use(Tenant);
            var (db, _) = Create(database);
            await using (db)
            {
                db.Notes.AddRange(new Note { Title = "ann's", OwnerUserId = Ann }, new Note { Title = "bob's", OwnerUserId = Bob }, new Note { Title = "nobody's" });
                db.Folders.AddRange(new Folder { Title = "sales", DepartmentId = Sales }, new Folder { Title = "legal", DepartmentId = Legal }, new Folder { Title = "nobody's" });
                await db.SaveChangesAsync();
            }
        }

        private async Task<List<string>> TitlesAsync(string database, RecordScope? scope, bool folders = false)
        {
            using var restore = AmbientRecordScope.Use(scope);
            using var tenant = AmbientTenantContext.Use(Tenant);
            var (db, _) = Create(database);
            await using (db)
            {
                return folders ? await db.Folders.Select(static f => f.Title).OrderBy(static t => t).ToListAsync() : await db.Notes.Select(static n => n.Title).OrderBy(static t => t).ToListAsync();
            }
        }

        [Fact]
        public async Task A_person_sees_only_its_own_rows_of_a_person_entity()
        {
            var db = Guid.NewGuid().ToString();
            await SeedAsync(db);

            Assert.Equal(["ann's"], await TitlesAsync(db, Person(Ann)));
            Assert.Equal(["bob's"], await TitlesAsync(db, Person(Bob)));
        }

        [Fact]
        public async Task A_member_sees_the_rows_of_its_departments_only()
        {
            var db = Guid.NewGuid().ToString();
            await SeedAsync(db);

            Assert.Equal(["sales"], await TitlesAsync(db, Person(Ann, [Sales]), folders: true));
            Assert.Equal(["legal", "sales"], await TitlesAsync(db, Person(Ann, [Sales, Legal]), folders: true));
            Assert.Empty(await TitlesAsync(db, Person(Ann), folders: true));
        }

        [Fact]
        public async Task ReadAll_and_the_system_context_see_every_row_including_the_ones_with_no_owner()
        {
            var db = Guid.NewGuid().ToString();
            await SeedAsync(db);

            Assert.Equal(["ann's", "bob's", "nobody's"], await TitlesAsync(db, Person(Ann, readAll: true)));
            Assert.Equal(["ann's", "bob's", "nobody's"], await TitlesAsync(db, RecordScope.System));
        }

        [Fact]
        public async Task Code_with_no_scope_sees_nothing()
        {
            var db = Guid.NewGuid().ToString();
            await SeedAsync(db);

            Assert.Empty(await TitlesAsync(db, null));
            Assert.Empty(await TitlesAsync(db, null, folders: true));
        }

        [Fact]
        public async Task A_row_added_by_a_person_belongs_to_that_person()
        {
            var db = Guid.NewGuid().ToString();
            using (AmbientRecordScope.Use(Person(Ann)))
            using (AmbientTenantContext.Use(Tenant))
            {
                var (context, _) = Create(db);
                await using (context)
                {
                    context.Notes.Add(new Note { Title = "new" });
                    await context.SaveChangesAsync();
                }
            }

            Assert.Equal(["new"], await TitlesAsync(db, Person(Ann)));
            Assert.Empty(await TitlesAsync(db, Person(Bob)));
        }

        [Fact]
        public async Task Code_with_no_scope_cannot_add_an_owned_row()
        {
            using var tenant = AmbientTenantContext.Use(Tenant);
            var (context, _) = Create();
            await using (context)
            {
                context.Notes.Add(new Note { Title = "orphan" });
                await Assert.ThrowsAsync<InvalidOperationException>(() => context.SaveChangesAsync());
            }
        }

        [Fact]
        public async Task A_row_seen_only_through_ReadAll_needs_WriteAll_to_change_or_delete()
        {
            var db = Guid.NewGuid().ToString();
            await SeedAsync(db);
            using var tenant = AmbientTenantContext.Use(Tenant);

            using (AmbientRecordScope.Use(Person(Ann, readAll: true)))
            {
                var (context, _) = Create(db);
                await using (context)
                {
                    var bobs = await context.Notes.SingleAsync(static n => n.Title == "bob's");
                    bobs.Title = "taken";
                    var refused = await Assert.ThrowsAsync<EolentException>(() => context.SaveChangesAsync());
                    Assert.Equal("Eolent.Forbidden", refused.Code);
                }
            }

            using (AmbientRecordScope.Use(Person(Ann, readAll: true, writeAll: true)))
            {
                var (context, _) = Create(db);
                await using (context)
                {
                    var bobs = await context.Notes.SingleAsync(static n => n.Title == "bob's");
                    bobs.Title = "changed by the administrator";
                    await context.SaveChangesAsync();
                }
            }
        }

        [Fact]
        public async Task Giving_a_row_away_needs_WriteAll()
        {
            var db = Guid.NewGuid().ToString();
            await SeedAsync(db);
            using var tenant = AmbientTenantContext.Use(Tenant);

            using (AmbientRecordScope.Use(Person(Ann, [Sales])))
            {
                var (context, _) = Create(db);
                await using (context)
                {
                    var folder = await context.Folders.SingleAsync(static f => f.Title == "sales");
                    folder.DepartmentId = Legal;
                    var refused = await Assert.ThrowsAsync<EolentException>(() => context.SaveChangesAsync());
                    Assert.Equal("Eolent.Forbidden", refused.Code);
                }
            }
        }

        [Fact]
        public async Task A_row_attached_without_loading_it_is_checked_against_the_database_not_the_callers_object()
        {
            var db = Guid.NewGuid().ToString();
            await SeedAsync(db);
            using var tenant = AmbientTenantContext.Use(Tenant);
            Guid bobs;
            using (AmbientRecordScope.UseSystem())
            {
                var (reader, _) = Create(db);
                await using (reader)
                {
                    bobs = (await reader.Notes.SingleAsync(static n => n.Title == "bob's")).Id;
                }
            }

            using (AmbientRecordScope.Use(Person(Ann)))
            {
                var (update, _) = Create(db);
                await using (update)
                {
                    // The caller says the row is its own.
                    update.Notes.Update(new Note { Id = bobs, TenantId = Tenant, OwnerUserId = Ann, Title = "taken" });
                    Assert.Equal("Eolent.Forbidden", (await Assert.ThrowsAsync<EolentException>(() => update.SaveChangesAsync())).Code);
                }

                var (remove, _) = Create(db);
                await using (remove)
                {
                    remove.Notes.Remove(new Note { Id = bobs, TenantId = Tenant, OwnerUserId = Ann });
                    Assert.Equal("Eolent.Forbidden", (await Assert.ThrowsAsync<EolentException>(() => remove.SaveChangesAsync())).Code);
                }
            }
        }

        [Fact]
        public async Task Adding_a_row_for_somebody_else_needs_WriteAll()
        {
            var db = Guid.NewGuid().ToString();
            await SeedAsync(db);
            using var tenant = AmbientTenantContext.Use(Tenant);

            using (AmbientRecordScope.Use(Person(Ann, [Sales])))
            {
                var (context, _) = Create(db);
                await using (context)
                {
                    context.Notes.Add(new Note { Title = "for bob", OwnerUserId = Bob });
                    Assert.Equal("Eolent.Forbidden", (await Assert.ThrowsAsync<EolentException>(() => context.SaveChangesAsync())).Code);
                }

                var (other, _) = Create(db);
                await using (other)
                {
                    other.Folders.Add(new Folder { Title = "for legal", DepartmentId = Legal });
                    Assert.Equal("Eolent.Forbidden", (await Assert.ThrowsAsync<EolentException>(() => other.SaveChangesAsync())).Code);
                }

                var (own, _) = Create(db);
                await using (own)
                {
                    own.Folders.Add(new Folder { Title = "for sales", DepartmentId = Sales });
                    await own.SaveChangesAsync();
                }
            }

            using (AmbientRecordScope.Use(Person(Ann, [Sales], writeAll: true)))
            {
                var (context, _) = Create(db);
                await using (context)
                {
                    context.Folders.Add(new Folder { Title = "given to legal", DepartmentId = Legal });
                    await context.SaveChangesAsync();
                }
            }
        }

        [Fact]
        public async Task A_person_changes_its_own_rows_without_WriteAll()
        {
            var db = Guid.NewGuid().ToString();
            await SeedAsync(db);
            using var tenant = AmbientTenantContext.Use(Tenant);

            using (AmbientRecordScope.Use(Person(Ann, [Sales])))
            {
                var (context, _) = Create(db);
                await using (context)
                {
                    (await context.Notes.SingleAsync()).Title = "mine, changed";
                    (await context.Folders.SingleAsync()).Title = "ours, changed";
                    await context.SaveChangesAsync();
                }
            }
        }
    }
}
