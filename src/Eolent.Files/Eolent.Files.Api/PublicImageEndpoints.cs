using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.RateLimiting;
using System.Threading.Tasks;
using Eolent.Files.Application;
using Eolent.Files.Contracts;
using Eolent.Files.Infrastructure;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Data;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;

namespace Eolent.Files.Api;

public static partial class RecordFilesEndpoints
{
    /// <summary>The operation that serves a published picture.</summary>
    internal const string PublicImageOperationId = "filesPublicImageGet";

    // Publish and take back, for an entity whose manifest declares publicImages, and once the address that serves them.
    private static void MapPublicImages(
        IEndpointRouteBuilder endpoints,
        RecordFilesOperations operations,
        string files,
        Func<EndpointFilterInvocationContext, EndpointFilterDelegate, bool, ValueTask<object?>> findOwner)
    {
        var services = endpoints.ServiceProvider;
        var declared = services.GetRequiredService<IModuleCatalog>().Manifests.Where(m => m.Name == operations.Module)
            .SelectMany(static m => m.Entities).Any(e => e.Name == operations.Entity && e.PublicImages);
        var routes = services.GetService<PublicImageRoutes>();
        if (!declared || routes is null)
        {
            // Declared without the encoder: FilesStartupCheck stops the start with what to do.
            return;
        }

        // Module.Plural.Update and Module.Plural.PublishImages (spec/files.md section 8.1).
        var publish = operations.UpdatePermission[..operations.UpdatePermission.LastIndexOf('.')] + ".PublishImages";
        var path = files + "/{fileId}/public-image";
        endpoints.MapPut(path, (Func<string, HttpContext, IRecordFiles, PublicImagePublications, IUnitOfWork, FilesOptions, Task<IResult>>)PublishAsync)
            .RequirePermission(publish)
            .AlsoRequirePermission(operations.UpdatePermission)
            .EolentOperation(operations.Module, operations.OperationPrefix + "Publish", Tenancy.TenantScoped, operations.Entity, "Publish a picture of the record at a public address.")
            .AddEndpointFilter((invocation, next) => findOwner(invocation, next, true))
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .Produces<FileResponse>(StatusCodes.Status200OK);
        endpoints.MapDelete(path, (Func<string, HttpContext, IRecordFiles, PublicImagePublications, IUnitOfWork, TimeProvider, Task<IResult>>)UnpublishAsync)
            .RequirePermission(publish)
            .AlsoRequirePermission(operations.UpdatePermission)
            .EolentOperation(operations.Module, operations.OperationPrefix + "Unpublish", Tenancy.TenantScoped, operations.Entity, "Take a published picture back.")
            .AddEndpointFilter((invocation, next) => findOwner(invocation, next, true))
            .Produces(StatusCodes.Status204NoContent);
        if (routes.Claim())
        {
            endpoints.MapGet(PublicImages.Path + "{token}", (Func<string, HttpContext, Task<IResult>>)ServeAsync)
                .EolentOperation("files", PublicImageOperationId, Tenancy.None, summary: "A published picture. Public.")
                .ProducesProblem(StatusCodes.Status429TooManyRequests)
                .WithMetadata(new ProducesResponseTypeMetadata(StatusCodes.Status200OK, typeof(System.IO.Stream)));
        }
    }

    private static string Address(FilesOptions options, string token)
        => (options.PublicBaseUrl is { } url ? url.GetLeftPart(UriPartial.Authority) : string.Empty) + PublicImages.Path + token;

    private static async Task<Dictionary<Guid, string>?> AddressesAsync(HttpContext context, IReadOnlyCollection<Guid> fileIds)
    {
        if (context.RequestServices.GetService<PublicImagePublications>() is not { } publications)
        {
            return null;
        }

        var options = context.RequestServices.GetRequiredService<FilesOptions>();
        var tokens = await publications.TokensAsync(fileIds, context.RequestAborted).ConfigureAwait(false);
        return tokens.ToDictionary(static t => t.Key, t => Address(options, t.Value));
    }

    private static async Task<IResult> PublishAsync(
        string fileId,
        HttpContext context,
        [FromServices] IRecordFiles files,
        [FromServices] PublicImagePublications publications,
        [FromServices] IUnitOfWork unit,
        [FromServices] FilesOptions options)
    {
        var file = (Guid.TryParse(fileId, out var id) ? await files.FindAsync(OwnerOf(context), id, context.RequestAborted).ConfigureAwait(false) : null) ?? throw EolentException.NotFound();
        var token = await publications.PublishAsync(file, context.RequestAborted).ConfigureAwait(false);
        try
        {
            await unit.CommitAsync(context.RequestAborted).ConfigureAwait(false);
        }
        catch (UniqueViolationException)
        {
            // Somebody else published it between the read and the commit: their address is the answer (spec/files.md section 8, P2).
            var published = await publications.TokensAsync([file.Id], context.RequestAborted).ConfigureAwait(false);
            if (!published.TryGetValue(file.Id, out var theirs))
            {
                throw;
            }

            token = theirs;
        }

        return Results.Json(Show(file) with { PublicUrl = Address(options, token) });
    }

    private static async Task<IResult> UnpublishAsync(
        string fileId,
        HttpContext context,
        [FromServices] IRecordFiles files,
        [FromServices] PublicImagePublications publications,
        [FromServices] IUnitOfWork unit,
        [FromServices] TimeProvider time)
    {
        var file = (Guid.TryParse(fileId, out var id) ? await files.FindAsync(OwnerOf(context), id, context.RequestAborted).ConfigureAwait(false) : null) ?? throw EolentException.NotFound();
        if (await publications.EndAsync([file.Id], time.GetUtcNow(), context.RequestAborted).ConfigureAwait(false) > 0)
        {
            try
            {
                await unit.CommitAsync(context.RequestAborted).ConfigureAwait(false);
            }
            catch (ConcurrencyConflictException)
            {
                // Somebody else took it back between the read and the commit. A transaction that lost for another reason left it published, and the caller must be told.
                if ((await publications.TokensAsync([file.Id], context.RequestAborted).ConfigureAwait(false)).ContainsKey(file.Id))
                {
                    throw;
                }
            }
        }

        return Results.NoContent();
    }

    // No caller and no tenant: the token alone finds the publication. Everything that can end it is the same 404.
    private static async Task<IResult> ServeAsync(string token, HttpContext context)
    {
        var services = context.RequestServices;
        var cancellation = context.RequestAborted;
        using var permit = services.GetRequiredService<PublicImageRoutes>().Acquire(context.Connection.RemoteIpAddress);
        if (!permit.IsAcquired)
        {
            context.Response.Headers.RetryAfter = "60";
            throw EolentException.Of("Eolent.RateLimited", StatusCodes.Status429TooManyRequests);
        }

        var image = await services.GetRequiredService<PublicImagePublications>().FindAsync(token, cancellation).ConfigureAwait(false) ?? throw EolentException.NotFound();
        if (services.GetService<ITenantDirectory>() is { } directory
            && (await directory.FindByIdAsync(image.TenantId, cancellation).ConfigureAwait(false))?.Status != TenantStatus.Active)
        {
            throw EolentException.NotFound();
        }

        var record = services.GetServices<RecordWithFiles>().FirstOrDefault(r => r.OwnerType == image.OwnerType);
        var publishes = services.GetRequiredService<IModuleCatalog>().Manifests
            .Any(m => m.Entities.Any(e => e.PublicImages && ManifestNaming.PascalModule(m.Name) + "." + e.Name == image.OwnerType));
        if (record is null || !publishes || !Guid.TryParse(image.OwnerId, out var recordId))
        {
            throw EolentException.NotFound();
        }

        using (AmbientTenantContext.Use(image.TenantId))
        {
            var scope = services.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                if (!await scope.ServiceProvider.GetRequiredService<EolentDbContext>().HasLiveRowAsync(record.EntityType, recordId, cancellation).ConfigureAwait(false))
                {
                    throw EolentException.NotFound();
                }
            }
        }

        var seconds = Math.Max(0, await services.GetRequiredService<ISettings>().GetAsync<long>(PublicImages.CacheSeconds, null, cancellation).ConfigureAwait(false));
        var content = await services.GetRequiredService<IFileStore>().OpenReadAsync(image.StorageKey, cancellation).ConfigureAwait(false)
            ?? throw new EolentUnavailableException("The copy of a published picture is not in the store.");
        context.Response.RegisterForDisposeAsync(content);
        var headers = context.Response.Headers;
        headers.ContentDisposition = "inline";
        headers.XContentTypeOptions = "nosniff";
        headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        headers["Cross-Origin-Resource-Policy"] = "cross-origin";
        headers.CacheControl = "public, max-age=" + seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        context.Response.ContentLength = image.Size;
        return Results.Stream(content, image.ContentType, entityTag: new EntityTagHeaderValue("\"" + image.Token + "\""));
    }
}

/// <summary>What the public address needs once for the application: whether it is mapped, and the limit per client address.</summary>
internal sealed class PublicImageRoutes : IDisposable
{
    private readonly PartitionedRateLimiter<string> _limiter;
    private int _mapped;

    public PublicImageRoutes(FilesOptions options)
    {
        var limit = options.PublicRequestsPerMinute;
        _limiter = PartitionedRateLimiter.Create<string, string>(address => RateLimitPartition.GetFixedWindowLimiter(address, _ => new FixedWindowRateLimiterOptions { PermitLimit = limit, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    }

    // True for the first caller: the address is mapped with the first entity that publishes.
    public bool Claim() => Interlocked.Exchange(ref _mapped, 1) == 0;

    public RateLimitLease Acquire(System.Net.IPAddress? address) => _limiter.AttemptAcquire(address?.ToString() ?? string.Empty);

    public void Dispose() => _limiter.Dispose();
}

/// <summary>On the host name of <c>Eolent:Files:Public:BaseUrl</c> the application answers public pictures and nothing else.</summary>
internal sealed class PublicImageHostFilter(FilesOptions options) : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        var host = options.PublicBaseUrl!.Host;
        app.Use((context, rest) =>
        {
            if (string.Equals(context.Request.Host.Host, host, StringComparison.OrdinalIgnoreCase)
                && !(HttpMethods.IsGet(context.Request.Method) && context.Request.Path.StartsWithSegments(PublicImages.Path.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return Task.CompletedTask;
            }

            return rest(context);
        });
        next(app);
    };
}
