using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Catalog.Domain;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Catalog.Domain
{
    public sealed class Product : ITenantScoped, IVersioned, ISoftDeletable
    {
        public Guid Id { get; set; }

        public Guid TenantId { get; set; }

        public string Name { get; set; } = string.Empty;

        public string? Description { get; set; }

        public string Version { get; set; } = string.Empty;

        public bool IsDeleted { get; set; }

        public DateTimeOffset? DeletedAt { get; set; }

        public Guid? DeletedBy { get; set; }
    }
}

namespace Eolent.Kernel.Data.Contract
{
    public sealed class CatalogContext(DbContextOptions<CatalogContext> options, ITenantContext tenant, IModuleCatalog? catalog = null, IEnumerable<IModuleModel>? models = null)
        : EolentDbContext(options, tenant, catalog, models)
    {
        public DbSet<Product> Products => Set<Product>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<Product>(entity =>
            {
                entity.HasKey(static p => p.Id);
                entity.Property(static p => p.Name).HasMaxLength(100).IsRequired();
                entity.Property(static p => p.Description).HasMaxLength(500);
            });
        }
    }

    /// <summary>The translations of records in the data layer (hub ADR 0054, spec/content-languages.md). One derived class per provider runs it.</summary>
    public abstract class TranslationsContract
    {
        private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
        private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");

        private const string Manifest = """
            {
              "manifestVersion": "0.2",
              "name": "catalog",
              "version": "0.1.0",
              "displayName": "Catalog",
              "dependencies": [ { "name": "localization", "versionRange": ">=0.1.0" } ],
              "entities": [
                { "name": "Product", "tenancy": "tenantScoped", "softDelete": true, "auditing": false, "translatedProperties": ["name", "description"] }
              ]
            }
            """;

        private const string Localization = """{ "manifestVersion": "0.2", "name": "localization", "version": "0.1.0", "displayName": "Localization" }""";

        /// <summary>The connection string of a new empty database.</summary>
        protected abstract string NewDatabase();

        /// <summary>Configures the provider for the database of <paramref name="connectionString"/>.</summary>
        protected abstract void UseProvider(DbContextOptionsBuilder builder, string connectionString);

        [Fact]
        public async Task Texts_of_offered_languages_are_written_merged_replaced_and_read()
        {
            await using var app = await App.StartAsync(this);
            using var _ = AmbientTenantContext.Use(TenantA);
            var id = await app.CreateAsync("Židle", """{ "translations": { "EN": { "name": "Chair", "description": "Wood" }, "de": { "name": "Stuhl", "description": "  " } } }""");
            Assert.Equal("""{"en":{"name":"Chair","description":"Wood"},"de":{"name":"Stuhl"}}""", await app.TextsAsync(id));

            // A merge patch: a property, a language, then everything; a blank text is a removal.
            var before = await app.VersionAsync(id);
            Assert.True(await app.ApplyAsync(id, """{ "translations": { "en": { "description": null }, "de": null } }""", TranslationWrite.Merge));
            Assert.Equal("""{"en":{"name":"Chair"}}""", await app.TextsAsync(id));
            Assert.NotEqual(before, await app.VersionAsync(id));
            Assert.False(await app.ApplyAsync(id, """{ "name": "x" }""", TranslationWrite.Merge));
            Assert.False(await app.ApplyAsync(id, """{ "translations": { "en": { "name": "Chair" } } }""", TranslationWrite.Merge));
            Assert.True(await app.ApplyAsync(id, """{ "translations": null }""", TranslationWrite.Merge));
            Assert.Equal("{}", await app.TextsAsync(id));

            // A replacement: absent or null changes nothing, an object replaces what is there.
            await app.ApplyAsync(id, """{ "translations": { "en": { "name": "Chair" }, "de": { "name": "Stuhl" } } }""", TranslationWrite.Replace);
            Assert.False(await app.ApplyAsync(id, """{ "translations": null }""", TranslationWrite.Replace));
            Assert.False(await app.ApplyAsync(id, "{}", TranslationWrite.Replace));
            await app.ApplyAsync(id, """{ "translations": { "de": { "name": "Sessel" } } }""", TranslationWrite.Replace);
            Assert.Equal("""{"de":{"name":"Sessel"}}""", await app.TextsAsync(id));
        }

        [Theory]
        [InlineData("""{ "fr": { "name": "x" } }""", "/translations/fr", "Eolent.Validation.UnknownValue")]
        [InlineData("""{ "cs": { "name": "x" } }""", "/translations/cs", "Eolent.Validation.UnknownValue")]
        [InlineData("""{ "en": { "price": "x" } }""", "/translations/en/price", "Eolent.Validation.UnknownValue")]
        [InlineData("""{ "en": { "name": 3 } }""", "/translations/en/name", "Eolent.Validation.Invalid")]
        [InlineData("""{ "en": "x" }""", "/translations/en", "Eolent.Validation.Invalid")]
        [InlineData("[]", "/translations", "Eolent.Validation.Invalid")]
        public async Task What_is_not_a_text_of_an_offered_language_is_refused_and_nothing_is_staged(string translations, string at, string code)
        {
            await using var app = await App.StartAsync(this);
            using var _ = AmbientTenantContext.Use(TenantA);
            var id = await app.CreateAsync("Židle", "{}");
            var error = await Assert.ThrowsAsync<EolentValidationException>(() => app.ApplyAsync(id, "{ \"translations\": " + translations + " }", TranslationWrite.Merge));
            var item = Assert.Single(error.Items);
            Assert.Equal((code, at), (item.Code, item.BodyPath));
            Assert.Equal("{}", await app.TextsAsync(id));
        }

        [Fact]
        public async Task A_text_longer_than_the_plain_property_is_too_long()
        {
            await using var app = await App.StartAsync(this);
            using var _ = AmbientTenantContext.Use(TenantA);
            var id = await app.CreateAsync("Židle", "{}");
            var body = "{ \"translations\": { \"en\": { \"name\": \"" + new string('a', 101) + "\" } } }";
            var error = await Assert.ThrowsAsync<EolentValidationException>(() => app.ApplyAsync(id, body, TranslationWrite.Merge));
            Assert.Equal(("Eolent.Validation.TooLong", "/translations/en/name"), (error.Items[0].Code, error.Items[0].BodyPath));
        }

        [Fact]
        public async Task One_language_falls_back_to_its_parent_and_then_to_the_main_one()
        {
            await using var app = await App.StartAsync(this);
            using var _ = AmbientTenantContext.Use(TenantA);
            var id = await app.CreateAsync("Židle", """{ "translations": { "en": { "name": "Chair" }, "en-GB": { "description": "Colour" } } }""");

            Assert.Equal("""{"language":"en-gb","name":"Chair","description":"Colour"}""", await app.LocalizedAsync(id, "en-gb"));
            Assert.Equal("""{"language":"de","name":"Židle","description":"Dřevo"}""", await app.LocalizedAsync(id, "de"));
            Assert.Equal("""{"language":"pl","name":"Židle"}""", await app.LocalizedAsync(id, "pl", leftOut: ["description"]));
        }

        [Fact]
        public async Task A_search_finds_a_record_by_a_text_of_an_offered_language_only()
        {
            await using var app = await App.StartAsync(this);
            Guid id;
            using (AmbientTenantContext.Use(TenantA))
            {
                id = await app.CreateAsync("Židle", """{ "translations": { "en": { "name": "Chair" }, "de": { "name": "Chair" } } }""");
                Assert.Equal([id], await app.SearchAsync("Chai"));
                Assert.Equal([id], await app.SearchAsync("idle"));
                app.Settings.Languages = "cs,de";
                Assert.Equal([id], await app.SearchAsync("Chai"));
                app.Settings.Languages = "cs,pl";
                Assert.Empty(await app.SearchAsync("Chai"));
                Assert.Equal("{}", await app.TextsAsync(id));
                // A replacement leaves the texts of a language that is not offered; offering it again shows them.
                await app.ApplyAsync(id, """{ "translations": {} }""", TranslationWrite.Replace);
                app.Settings.Languages = "cs,EN";
                Assert.Equal("""{"EN":{"name":"Chair"}}""", await app.TextsAsync(id));
                Assert.Equal([id], await app.SearchAsync("Chai"));
            }

            using (AmbientTenantContext.Use(TenantB))
            {
                Assert.Empty(await app.SearchAsync("Chai"));
            }
        }

        [Fact]
        public async Task The_texts_stay_with_a_soft_deleted_record_and_go_with_a_purged_one()
        {
            await using var app = await App.StartAsync(this);
            using var _ = AmbientTenantContext.Use(TenantA);
            var id = await app.CreateAsync("Židle", """{ "translations": { "en": { "name": "Chair" } } }""");

            await app.DeleteAsync(id, purge: false);
            Assert.Empty(await app.SearchAsync("Chai"));
            Assert.Equal(1, await app.RowsAsync());

            await app.DeleteAsync(id, purge: true);
            Assert.Equal(0, await app.RowsAsync());
        }

        private sealed class Languages : ISettings
        {
            public string Value { get; set; } = "cs,en,de,en-GB";

            public Task<T> GetAsync<T>(string name, SettingContext? context = null, CancellationToken cancellationToken = default) => Task.FromResult((T)(object)Value);

            public Task<T?> GetAtLevelAsync<T>(string name, SettingLevel level, SettingContext? context = null, CancellationToken cancellationToken = default)
                where T : struct => throw new NotSupportedException();

            public Task<string?> GetStringAtLevelAsync(string name, SettingLevel level, SettingContext? context = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

            public Task SetAsync(string name, SettingLevel level, object value, SettingContext? context = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

            public Task RemoveAsync(string name, SettingLevel level, SettingContext? context = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

            public Task<SettingState> GetStateAsync(string name, SettingLevel level, SettingContext? context = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        }

        private sealed class SettingValue
        {
            private readonly Languages _settings = new();

            public ISettings Service => _settings;

            public string Languages
            {
                set => _settings.Value = value;
            }
        }

        private sealed class Module(string name, string manifest) : IEolentModule
        {
            public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(manifest, name, options);

            public void ConfigureServices(IServiceCollection services)
            {
            }
        }

        private sealed class App : IAsyncDisposable
        {
            private readonly ServiceProvider _provider;

            private App(ServiceProvider provider, SettingValue settings)
            {
                _provider = provider;
                Settings = settings;
            }

            public SettingValue Settings { get; }

            public static async Task<App> StartAsync(TranslationsContract owner)
            {
                var database = owner.NewDatabase();
                var settings = new SettingValue();
                var services = new ServiceCollection();
                services.AddLogging();
                services.AddEolent(b =>
                {
                    b.AddModule(new Module("localization", Localization));
                    b.AddModule(new Module("catalog", Manifest));
                });
                services.AddEolentTenancy();
                services.AddEolentData<CatalogContext>((_, options) => owner.UseProvider(options, database));
                services.AddEolentTranslations<Product>("catalog", "Product");
                services.AddSingleton(settings.Service);
                var provider = services.BuildServiceProvider(validateScopes: true);
                using (AmbientTenantContext.Use(TenantA))
                await using (var scope = provider.CreateAsyncScope())
                {
                    await scope.ServiceProvider.GetRequiredService<CatalogContext>().Database.EnsureCreatedAsync();
                }

                return new App(provider, settings);
            }

            public ValueTask DisposeAsync() => _provider.DisposeAsync();

            public async Task<Guid> CreateAsync(string name, string body)
            {
                var id = Guid.CreateVersion7();
                await RunAsync(async (db, texts) =>
                {
                    var product = new Product { Id = id, Name = name, Description = "Dřevo" };
                    db.Products.Add(product);
                    await texts.ApplyAsync(product, Json(body), TranslationWrite.Merge, default);
                    return true;
                });
                return id;
            }

            public Task<bool> ApplyAsync(Guid id, string body, TranslationWrite write)
                => RunAsync(async (db, texts) => await texts.ApplyAsync(await db.Products.SingleAsync(p => p.Id == id), Json(body), write, default));

            public Task<string> VersionAsync(Guid id) => RunAsync(async (db, _) => (await db.Products.AsNoTracking().SingleAsync(p => p.Id == id)).Version);

            public Task<string> TextsAsync(Guid id)
                => RunAsync(async (db, texts) => Show(await texts.ReadAsync(await db.Products.AsNoTracking().SingleAsync(p => p.Id == id), default)));

            public Task<string> LocalizedAsync(Guid id, string language, IReadOnlyCollection<string>? leftOut = null)
                => RunAsync(async (db, texts) => Show((await texts.LocalizeAsync([await db.Products.AsNoTracking().SingleAsync(p => p.Id == id)], language, leftOut, default))[0]));

            public Task<List<Guid>> SearchAsync(string search)
                => RunAsync(async (db, texts) =>
                {
                    var query = await texts.SearchAsync(db.Products.AsNoTracking(), p => p.Name.Contains(search), search, ["name"], default);
                    return await query.Select(static p => p.Id).ToListAsync();
                });

            public Task<int> RowsAsync() => RunAsync(async (db, _) => await db.Set<TranslationRow>().CountAsync());

            public Task<bool> DeleteAsync(Guid id, bool purge)
                => RunAsync(async (db, _) =>
                {
                    var unit = Scoped!.GetRequiredService<IUnitOfWork>();
                    var product = await db.IncludingDeleted<Product>().SingleAsync(p => p.Id == id);
                    using (purge ? db.Purging() : null)
                    {
                        db.Products.Remove(product);
                        await unit.CommitAsync(default);
                    }

                    return true;
                });

            private IServiceProvider? Scoped { get; set; }

            // One scope, as one request; what it staged is saved at its end.
            private async Task<T> RunAsync<T>(Func<CatalogContext, ContentTranslations, Task<T>> act)
            {
                await using var scope = _provider.CreateAsyncScope();
                Scoped = scope.ServiceProvider;
                var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
                var result = await act(db, scope.ServiceProvider.GetRequiredService<ContentTranslations>());
                await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(default);
                return result;
            }

            private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

            private static readonly JsonSerializerOptions Readable = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

            private static string Show<T>(T value) => JsonSerializer.Serialize(value, Readable);
        }
    }
}
