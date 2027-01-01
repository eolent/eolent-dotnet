using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Audit.Api;
using Eolent.Files.Api;
using Eolent.Files.PublicImages;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Data;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Eolent.Kiosk.Domain;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SkiaSharp;

namespace Eolent.Kiosk.Domain
{
    public sealed class Product : ITenantScoped, Eolent.Kernel.Domain.ISoftDeletable
    {
        public Guid Id { get; set; }

        public Guid TenantId { get; set; }

        public bool IsDeleted { get; set; }

        public DateTimeOffset? DeletedAt { get; set; }

        public Guid? DeletedBy { get; set; }
    }

    public sealed class Banner : ITenantScoped
    {
        public Guid Id { get; set; }

        public Guid TenantId { get; set; }
    }
}

namespace Eolent.Files.DataContract
{
    /// <summary>
    /// Public pictures over HTTP on a real database (spec/files.md section 8): a copy opens without a token until it is taken back, its file is removed or its record is deleted, and only the holder of the permission publishes.
    /// </summary>
    public abstract class PublicImagesContract
    {
        private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-0000000000a1");
        private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-4000-8000-0000000000b1");
        private static readonly Guid Publisher = Guid.Parse("cccccccc-0000-4000-8000-0000000000c1");
        private static readonly Guid Editor = Guid.Parse("cccccccc-0000-4000-8000-0000000000c2");
        private const string Secret = "secret-place-50.0755N-14.4378E";

        private const string Manifest = """
        {
          "manifestVersion": "0.2", "name": "kiosk", "version": "0.2.0", "displayName": "Kiosk", "dependencies": [{ "name": "files", "versionRange": ">=0.2.0-alpha.20" }],
          "permissions": [
            { "name": "Kiosk.Products", "displayName": "Products", "scope": "tenant" },
            { "name": "Kiosk.Products.Read", "displayName": "Read", "parent": "Kiosk.Products", "scope": "tenant" },
            { "name": "Kiosk.Products.Update", "displayName": "Update", "parent": "Kiosk.Products", "scope": "tenant" },
            { "name": "Kiosk.Products.PublishImages", "displayName": "Publish pictures", "parent": "Kiosk.Products", "scope": "tenant" }
          ],
          "entities": [
            { "name": "Product", "softDelete": true, "publicImages": true },
            { "name": "Banner", "publicImages": true }
          ]
        }
        """;

        /// <summary>Configures the provider for the empty database called <paramref name="database"/>.</summary>
        protected abstract void UseProvider(DbContextOptionsBuilder builder, string database);

        private sealed class KioskModule : EolentModule
        {
            public override ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(Manifest, "kiosk", options);

            public override IReadOnlyDictionary<string, Eolent.Kernel.Localization.ResourceFile> LoadResources(ModuleManifest manifest, ICollection<string> problems)
                => new Dictionary<string, Eolent.Kernel.Localization.ResourceFile>();

            public override void ConfigureServices(IServiceCollection services)
            {
                services.AddRecordFiles<Product>("kiosk", static p => p.Id);
                services.AddRecordFiles<Banner>("kiosk", static b => b.Id);
            }
        }

        private sealed class KioskModel : IModuleModel
        {
            public void Configure(ModelBuilder modelBuilder)
            {
                modelBuilder.Entity<Product>().ToTable("kiosk_products");
                modelBuilder.Entity<Banner>().ToTable("kiosk_banners");
            }
        }

        private sealed class KioskContext(DbContextOptions<KioskContext> options, ITenantContext tenant, IEnumerable<IModuleModel> models, IModuleCatalog modules)
            : EolentDbContext(options, tenant, modules, models);

        private sealed class Tenants : ITenantDirectory
        {
            public HashSet<Guid> Suspended { get; } = [];

            public Task<TenantInfo?> FindByIdAsync(Guid id, CancellationToken cancellationToken)
                => Task.FromResult(id == TenantA || id == TenantB ? new TenantInfo(id, id == TenantA ? "a" : "b", Suspended.Contains(id) ? TenantStatus.Suspended : TenantStatus.Active) : null);

            public Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(null);
        }

        // The caller is the header X-Caller: the user's id and the tenant's.
        private sealed class HeaderAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
            : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
        {
            protected override Task<AuthenticateResult> HandleAuthenticateAsync()
            {
                var parts = Request.Headers["X-Caller"].ToString().Split(';');
                if (parts.Length != 2)
                {
                    return Task.FromResult(AuthenticateResult.NoResult());
                }

                var identity = new ClaimsIdentity([new Claim("sub", parts[0]), new Claim("tenant_id", parts[1])], Scheme.Name);
                return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
            }
        }

        private sealed class App : IAsyncDisposable
        {
            private WebApplication _app = null!;
            private readonly string _folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "eolent-public-images-" + Guid.NewGuid().ToString("N"));

            public HttpClient Client { get; private set; } = null!;

            public Tenants Directory { get; } = new();

            public static async Task<App> StartAsync(PublicImagesContract contract, Dictionary<string, string?>? configuration = null)
            {
                var app = new App();
                var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
                builder.Logging.ClearProviders();
                builder.WebHost.UseUrls("http://127.0.0.1:0");
                builder.Configuration.AddInMemoryCollection(configuration ?? []);
                builder.Configuration["Eolent:Files:Folder"] = app._folder;
                var database = "images_" + Guid.NewGuid().ToString("N");
                builder.Services.AddEolent(b =>
                {
                    b.AddModule(new AuditModule());
                    b.AddModule(new FilesModule(builder.Configuration) { PublicImageEncoder = new SkiaPublicImageEncoder() });
                    b.AddModule(new KioskModule());
                });
                builder.Services.AddSingleton<IModuleModel, KioskModel>();
                builder.Services.AddSingleton<ITenantDirectory>(app.Directory);
                builder.Services.AddEolentTenancy();
                builder.Services.AddEolentAuthorization();
                var grants = new InMemoryGrantStore();
                foreach (var tenant in new[] { TenantA, TenantB })
                {
                    grants.Set(Publisher, tenant, false, "Kiosk.Products.Read", "Kiosk.Products.Update", "Kiosk.Products.PublishImages");
                }

                grants.Set(Editor, TenantA, false, "Kiosk.Products.Read", "Kiosk.Products.Update");
                builder.Services.AddSingleton<IGrantStore>(grants);
                builder.Services.AddSingleton<IFeatureOverrideStore, InMemoryFeatureOverrideStore>();
                builder.Services.AddSingleton<ISettingStore, InMemorySettingStore>();
                builder.Services.AddEolentSettings();
                builder.Services.AddEolentListQueries();
                builder.Services.AddEolentData<KioskContext>((_, o) => contract.UseProvider(o, database));
                builder.Services.AddEolentAudit();
                builder.Services.AddAuthentication("header").AddScheme<AuthenticationSchemeOptions, HeaderAuthentication>("header", null);

                var web = builder.Build();
                web.UseEolentProblemDetails();
                web.UseRouting();
                web.UseAuthentication();
                web.UseEolentAuthenticationCheck();
                web.UseEolentTenancy();
                web.UseEolentAuthorization();
                foreach (var (entity, path) in new[] { ("Product", "products"), ("Banner", "banners") })
                {
                    web.MapRecordFiles(new RecordFilesOperations
                    {
                        Module = "kiosk",
                        Entity = entity,
                        RecordPath = "/api/v1/" + path + "/{recordId}",
                        OperationPrefix = "kiosk" + entity + "Files",
                        ReadPermission = "Kiosk.Products.Read",
                        UpdatePermission = "Kiosk.Products.Update",
                        FindRecord = async (context, given) =>
                        {
                            var db = context.RequestServices.GetRequiredService<KioskContext>();
                            var found = Guid.TryParse(given, out var id)
                                && (entity == "Product" ? await db.Set<Product>().AnyAsync(p => p.Id == id) : await db.Set<Banner>().AnyAsync(b => b.Id == id));
                            return found ? id.ToString("D") : null;
                        },
                    });
                }

                await using (var scope = web.Services.CreateAsyncScope())
                {
                    await scope.ServiceProvider.GetRequiredService<KioskContext>().Database.EnsureCreatedAsync();
                }

                await web.StartAsync();
                app._app = web;
                var address = web.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
                app.Client = new HttpClient { BaseAddress = new Uri(address) };
                return app;
            }

            public async Task ChangeAsync(Guid tenant, Func<KioskContext, Task> change)
            {
                using var ambient = AmbientTenantContext.Use(tenant);
                await using var scope = _app.Services.CreateAsyncScope();
                var context = scope.ServiceProvider.GetRequiredService<KioskContext>();
                await change(context);
                await scope.ServiceProvider.GetRequiredService<Eolent.Kernel.Persistence.IUnitOfWork>().CommitAsync(CancellationToken.None);
            }

            public async Task<string> OutboxAsync(Guid tenant)
            {
                using var ambient = AmbientTenantContext.Use(tenant);
                await using var scope = _app.Services.CreateAsyncScope();
                return string.Join('\n', await scope.ServiceProvider.GetRequiredService<KioskContext>().Outbox.AsNoTracking().Select(static r => r.Json).ToListAsync());
            }

            public Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, Guid? user = null, Guid? tenant = null, HttpContent? content = null)
            {
                var request = new HttpRequestMessage(method, path) { Content = content };
                if (user is { } caller)
                {
                    request.Headers.Add("X-Caller", $"{caller};{tenant ?? TenantA}");
                }

                return Client.SendAsync(request);
            }

            public async Task<(string Record, string File)> AddAsync(string collection, byte[] bytes, string name)
            {
                var id = Guid.CreateVersion7();
                await ChangeAsync(TenantA, db =>
                {
                    db.Add(collection == "products" ? new Product { Id = id } : new Banner { Id = id });
                    return Task.CompletedTask;
                });
                var record = $"/api/v1/{collection}/{id}";
                return (record, await FileAsync(record, bytes, name));
            }

            public async Task<string> FileAsync(string record, byte[] bytes, string name)
            {
                using var form = new MultipartFormDataContent { { new ByteArrayContent(bytes), "file", name } };
                using var response = await SendAsync(HttpMethod.Post, record + "/files", Publisher, content: form);
                Assert.Equal(HttpStatusCode.Created, response.StatusCode);
                return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            }

            public async Task<string> PublishAsync(string record, string file)
            {
                using var response = await SendAsync(HttpMethod.Put, $"{record}/files/{file}/public-image", Publisher);
                Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
                return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("publicUrl").GetString()!;
            }

            public async Task<HttpStatusCode> StatusAsync(string url)
            {
                using var response = await SendAsync(HttpMethod.Get, url);
                return response.StatusCode;
            }

            public async ValueTask DisposeAsync()
            {
                Client.Dispose();
                await _app.DisposeAsync();
                if (System.IO.Directory.Exists(_folder))
                {
                    System.IO.Directory.Delete(_folder, recursive: true);
                }
            }
        }

        private static byte[] Png(int width = 40, int height = 20)
        {
            using var bitmap = new SKBitmap(width, height);
            bitmap.Erase(SKColors.Teal);
            using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            return data.ToArray();
        }

        [Fact]
        public async Task A_published_picture_opens_for_anybody_as_a_picture_and_holds_no_metadata()
        {
            await using var app = await App.StartAsync(this);
            using var bitmap = new SKBitmap(40, 20);
            bitmap.Erase(SKColors.Teal);
            using var encoded = bitmap.Encode(SKEncodedImageFormat.Jpeg, 90);
            var jpeg = encoded.ToArray();
            var comment = Encoding.ASCII.GetBytes(Secret);
            byte[] withPlace = [.. jpeg[..2], 0xFF, 0xFE, 0, (byte)(comment.Length + 2), .. comment, .. jpeg[2..]];
            var (record, file) = await app.AddAsync("banners", withPlace, "photo.jpg");
            var url = await app.PublishAsync(record, file);

            Assert.Matches("^/api/v1/public-images/[A-Za-z0-9_-]{22}$", url);
            Assert.DoesNotContain(file, url, StringComparison.Ordinal);
            using var response = await app.SendAsync(HttpMethod.Get, url);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("image/jpeg", response.Content.Headers.ContentType!.MediaType);
            Assert.Equal("inline", response.Content.Headers.ContentDisposition!.DispositionType);
            Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
            Assert.Equal("default-src 'none'; sandbox", response.Headers.GetValues("Content-Security-Policy").Single());
            Assert.Equal("cross-origin", response.Headers.GetValues("Cross-Origin-Resource-Policy").Single());
            Assert.Equal((true, TimeSpan.FromHours(1)), (response.Headers.CacheControl!.Public, response.Headers.CacheControl.MaxAge!.Value));
            Assert.False(response.Headers.Contains("Set-Cookie"));
            var copy = await response.Content.ReadAsByteArrayAsync();
            Assert.DoesNotContain(Secret, Encoding.Latin1.GetString(copy), StringComparison.Ordinal);
            Assert.Equal(response.Content.Headers.ContentLength, copy.Length);

            // The file itself stays private, and publishing again keeps the address.
            Assert.Equal(HttpStatusCode.Unauthorized, await app.StatusAsync($"{record}/files/{file}/content"));
            Assert.Equal(url, await app.PublishAsync(record, file));
            using var list = await app.SendAsync(HttpMethod.Get, record + "/files", Publisher);
            Assert.Equal(url, (await list.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("items")[0].GetProperty("publicUrl").GetString());

            var events = await app.OutboxAsync(TenantA);
            Assert.Contains("files.image.published", events, StringComparison.Ordinal);
            var audit = events.Split('\n').Where(static line => line.Contains("audit.entry.recorded", StringComparison.Ordinal)).ToList();
            Assert.Contains(audit, static line => line.Contains("/public", StringComparison.Ordinal));
            Assert.DoesNotContain(audit, line => line.Contains(url.Split('/')[^1], StringComparison.Ordinal));
        }

        [Fact]
        public async Task The_address_ends_when_the_picture_is_taken_back_its_file_removed_or_its_record_deleted()
        {
            await using var app = await App.StartAsync(this);
            var (record, file) = await app.AddAsync("banners", Png(), "picture.png");
            var url = await app.PublishAsync(record, file);

            using (var taken = await app.SendAsync(HttpMethod.Delete, $"{record}/files/{file}/public-image", Publisher))
            {
                Assert.Equal(HttpStatusCode.NoContent, taken.StatusCode);
            }

            using (var gone = await app.SendAsync(HttpMethod.Get, url))
            {
                Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
                Assert.NotEqual(true, gone.Headers.CacheControl?.Public);
            }

            var again = await app.PublishAsync(record, file);
            Assert.NotEqual(url, again);
            using (var removed = await app.SendAsync(HttpMethod.Delete, $"{record}/files/{file}", Publisher))
            {
                Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
            }

            Assert.Equal(HttpStatusCode.NotFound, await app.StatusAsync(again));

            var second = await app.FileAsync(record, Png(), "second.png");
            var third = await app.PublishAsync(record, second);
            var id = Guid.Parse(record.Split('/')[^1]);
            await app.ChangeAsync(TenantA, async db => db.Remove(await db.Set<Banner>().SingleAsync(b => b.Id == id)));
            Assert.Equal(HttpStatusCode.NotFound, await app.StatusAsync(third));
            Assert.Contains("files.image.unpublished", await app.OutboxAsync(TenantA), StringComparison.Ordinal);
        }

        [Fact]
        public async Task A_soft_deleted_record_hides_its_picture_until_it_is_restored_and_a_suspended_tenant_has_none()
        {
            await using var app = await App.StartAsync(this);
            var (record, file) = await app.AddAsync("products", Png(), "picture.png");
            var url = await app.PublishAsync(record, file);
            var id = Guid.Parse(record.Split('/')[^1]);

            await app.ChangeAsync(TenantA, async db => db.Remove(await db.Set<Product>().SingleAsync(p => p.Id == id)));
            Assert.Equal(HttpStatusCode.NotFound, await app.StatusAsync(url));
            await app.ChangeAsync(TenantA, async db => (await db.IncludingDeleted<Product>().SingleAsync(p => p.Id == id)).IsDeleted = false);
            Assert.Equal(HttpStatusCode.OK, await app.StatusAsync(url));

            app.Directory.Suspended.Add(TenantA);
            Assert.Equal(HttpStatusCode.NotFound, await app.StatusAsync(url));
        }

        [Fact]
        public async Task Only_the_permission_publishes_another_tenant_finds_nothing_and_what_is_no_picture_is_refused()
        {
            await using var app = await App.StartAsync(this);
            var (record, file) = await app.AddAsync("banners", Png(), "picture.png");

            using (var editor = await app.SendAsync(HttpMethod.Put, $"{record}/files/{file}/public-image", Editor))
            {
                Assert.Equal(HttpStatusCode.Forbidden, editor.StatusCode);
            }

            using (var other = await app.SendAsync(HttpMethod.Put, $"{record}/files/{file}/public-image", Publisher, TenantB))
            {
                Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
            }

            var url = await app.PublishAsync(record, file);
            using (var other = await app.SendAsync(HttpMethod.Delete, $"{record}/files/{file}/public-image", Publisher, TenantB))
            {
                Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
            }

            Assert.Equal(HttpStatusCode.OK, await app.StatusAsync(url));
            Assert.Equal(HttpStatusCode.NotFound, await app.StatusAsync("/api/v1/public-images/" + new string('A', 22)));
            Assert.Equal(HttpStatusCode.NotFound, await app.StatusAsync("/api/v1/public-images/" + file));

            // A picture of 100000 by 100000 pixels by its header alone.
            var huge = Png();
            huge[16] = huge[20] = 0;
            huge[17] = huge[21] = 1;
            huge[18] = huge[22] = 0x86;
            huge[19] = huge[23] = 0xA0;
            var crc = Crc32(huge.AsSpan(12, 17));
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(huge.AsSpan(29), crc);
            foreach (var (bytes, name, code) in new[]
            {
                ("<svg xmlns='http://www.w3.org/2000/svg'><script>alert(1)</script></svg>"u8.ToArray(), "drawing.txt", "Files.Public.NotAnImage"),
                ("not a picture"u8.ToArray(), "note.txt", "Files.Public.NotAnImage"),
                (Png()[..40], "cut.png", "Files.Public.NotAnImage"),
                (huge, "huge.png", "Files.Public.ImageTooLarge"),
            })
            {
                var added = await app.FileAsync(record, bytes, name);
                using var refused = await app.SendAsync(HttpMethod.Put, $"{record}/files/{added}/public-image", Publisher);
                Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
                Assert.Contains(code, await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }
        }

        private static uint Crc32(ReadOnlySpan<byte> bytes)
        {
            var crc = uint.MaxValue;
            foreach (var b in bytes)
            {
                crc ^= b;
                for (var i = 0; i < 8; i++)
                {
                    crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
                }
            }

            return ~crc;
        }

        [Fact]
        public async Task The_limit_per_client_and_the_separate_host_name_hold()
        {
            await using var app = await App.StartAsync(this, new()
            {
                ["Eolent:Files:Public:BaseUrl"] = "https://images.example.test",
                ["Eolent:Files:Public:RequestsPerMinute"] = "3",
            });
            var (record, file) = await app.AddAsync("banners", Png(), "picture.png");
            var url = await app.PublishAsync(record, file);
            Assert.StartsWith("https://images.example.test/api/v1/public-images/", url, StringComparison.Ordinal);
            var path = new Uri(url).AbsolutePath;

            async Task<HttpResponseMessage> OnImagesAsync(string target)
            {
                var request = new HttpRequestMessage(HttpMethod.Get, target);
                request.Headers.Host = "images.example.test";
                request.Headers.Add("X-Caller", $"{Publisher};{TenantA}");
                return await app.Client.SendAsync(request);
            }

            using (var api = await OnImagesAsync(record + "/files"))
            {
                Assert.Equal(HttpStatusCode.NotFound, api.StatusCode);
            }

            for (var i = 0; i < 3; i++)
            {
                using var served = await OnImagesAsync(path);
                Assert.Equal(HttpStatusCode.OK, served.StatusCode);
            }

            using var limited = await OnImagesAsync(path);
            Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(60), limited.Headers.RetryAfter!.Delta);
        }
    }
}
