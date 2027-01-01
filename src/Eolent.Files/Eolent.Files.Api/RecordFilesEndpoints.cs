using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Eolent.Files.Application;
using Eolent.Files.Contracts;
using Eolent.Files.Domain;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;

namespace Eolent.Files.Api;

/// <summary>What the module of a record says about its file operations (spec/files.md section 1).</summary>
public sealed class RecordFilesOperations
{
    /// <summary>The manifest name of the module of the record (<c>contracts</c>). Its manifest lists the operations and depends on <c>files</c>.</summary>
    public required string Module { get; init; }

    /// <summary>The manifest entity of the record (<c>Contract</c>).</summary>
    public required string Entity { get; init; }

    /// <summary>The path of one record, with its id as the only parameter (<c>/api/v1/contracts/{contractId}</c>).</summary>
    public required string RecordPath { get; init; }

    /// <summary>What the operation ids start with (<c>contractsContractFiles</c>): <c>List</c>, <c>Create</c>, <c>Download</c> and <c>Delete</c> follow.</summary>
    public required string OperationPrefix { get; init; }

    /// <summary>The permission of the record's <em>Get</em>: it lists and downloads.</summary>
    public required string ReadPermission { get; init; }

    /// <summary>The permission of the record's <em>Update</em>: it adds and removes.</summary>
    public required string UpdatePermission { get; init; }

    /// <summary>
    /// Finds the record by the rules of its own <em>Get</em> (the tenant and any rule about which records the caller sees) from the id in the path, and returns its id as it is stored, or null when the caller
    /// does not see such a record. Every operation starts with it.
    /// </summary>
    public required Func<HttpContext, string, Task<string?>> FindRecord { get; init; }

    /// <summary>Runs before a file is added or removed, with the id of the record. It throws the module's own error when the record is in a state in which it refuses an update.</summary>
    public Func<HttpContext, string, Task>? BeforeChange { get; init; }
}

/// <summary>A file as the API shows it (spec/files.md section 1).</summary>
public sealed record FileResponse(
    Guid Id,
    string Name,
    string ContentType,
    long Size,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? CreatedBy = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CreatedByName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PublicUrl = null);

/// <summary>The envelope of the list of files (spec/api-conventions.md section 5).</summary>
public sealed record FileListResponse(IReadOnlyList<FileResponse> Items, string? NextCursor, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TotalCount = null);

/// <summary>The operations on the files of a record, for the module that owns the record.</summary>
public static partial class RecordFilesEndpoints
{
    // What a message around the file may add: its boundary, the headers of the part and its end.
    private const long MessageOverhead = 64 * 1024;

    private static readonly object OwnerKey = new();

    private static readonly ListQuerySpec Spec = new()
    {
        Sortable = ["createdAt", "name", "size"],
        DefaultSort = new ListSort("createdAt", Descending: true),
    };

    /// <summary>Maps list, add, download and remove under the path of the record.</summary>
    public static IEndpointRouteBuilder MapRecordFiles(this IEndpointRouteBuilder endpoints, RecordFilesOperations operations)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(operations);
        var parameter = ParameterOf(operations.RecordPath);
        var ownerType = ManifestNaming.PascalModule(operations.Module) + "." + operations.Entity;
        var files = operations.RecordPath + "/files";
        if (endpoints.ServiceProvider.GetServices<RecordWithFiles>().All(r => r.OwnerType != ownerType))
        {
            throw new InvalidOperationException($"{ownerType} has file operations but is not registered, so its files would stay when a record is deleted: call services.AddRecordFiles<{operations.Entity}>(\"{operations.Module}\", static r => r.Id) in ConfigureServices of its module.");
        }

        // The record comes first, before the key of an idempotent request and before a byte of the body (spec/files.md section 2).
        async ValueTask<object?> FindOwner(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next, bool change)
        {
            var http = invocation.HttpContext;
            var given = http.GetRouteValue(parameter) as string ?? string.Empty;
            var id = await operations.FindRecord(http, given).ConfigureAwait(false) ?? throw EolentException.NotFound();
            if (change && operations.BeforeChange is { } before)
            {
                await before(http, id).ConfigureAwait(false);
            }

            http.Items[OwnerKey] = new FileOwner(ownerType, id);
            return await next(invocation).ConfigureAwait(false);
        }

        endpoints.MapGet(files, (Func<HttpContext, IRecordFiles, ListCursorCodec, Task<IResult>>)ListAsync)
            .RequirePermission(operations.ReadPermission)
            .EolentOperation(operations.Module, operations.OperationPrefix + "List", Tenancy.TenantScoped, operations.Entity, "The files of the record.")
            .EolentList(Spec)
            .AddEndpointFilter((invocation, next) => FindOwner(invocation, next, change: false))
            .Produces<FileListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost(files, (Func<HttpContext, IRecordFiles, IUnitOfWork, Task<IResult>>)AddAsync)
            .RequirePermission(operations.UpdatePermission)
            .EolentOperation(operations.Module, operations.OperationPrefix + "Create", Tenancy.TenantScoped, operations.Entity, "Add a file to the record.")
            .AddEndpointFilter((invocation, next) => FindOwner(invocation, next, change: true))
            .AddEndpointFilter(static async (invocation, next) =>
            {
                await AllowLimitAsync(invocation.HttpContext).ConfigureAwait(false);
                return await next(invocation).ConfigureAwait(false);
            })
            .Idempotent(FingerprintAsync)
            .Accepts<IFormFile>("multipart/form-data")
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .Produces<FileResponse>(StatusCodes.Status201Created);
        endpoints.MapGet(files + "/{fileId}/content", (Func<string, HttpContext, IRecordFiles, Task<IResult>>)DownloadAsync)
            .RequirePermission(operations.ReadPermission)
            .EolentOperation(operations.Module, operations.OperationPrefix + "Download", Tenancy.TenantScoped, operations.Entity, "The content of a file of the record.")
            .AddEndpointFilter((invocation, next) => FindOwner(invocation, next, change: false))
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .WithMetadata(new ProducesResponseTypeMetadata(StatusCodes.Status200OK, typeof(Stream)));
        endpoints.MapDelete(files + "/{fileId}", (Func<string, HttpContext, IRecordFiles, IUnitOfWork, Task<IResult>>)RemoveAsync)
            .RequirePermission(operations.UpdatePermission)
            .EolentOperation(operations.Module, operations.OperationPrefix + "Delete", Tenancy.TenantScoped, operations.Entity, "Remove a file from the record.")
            .AddEndpointFilter((invocation, next) => FindOwner(invocation, next, change: true))
            .Produces(StatusCodes.Status204NoContent);
        MapPublicImages(endpoints, operations, files, FindOwner);
        return endpoints;
    }

    private static string ParameterOf(string recordPath)
    {
        var parameters = Microsoft.AspNetCore.Routing.Patterns.RoutePatternFactory.Parse(recordPath).Parameters;
        return parameters.Count == 1 && recordPath.EndsWith('}')
            ? parameters[0].Name
            : throw new ArgumentException($"\"{recordPath}\" must end with the id of the record and have no other parameter, such as /api/v1/contracts/{{contractId}}.", nameof(recordPath));
    }

    private static FileOwner OwnerOf(HttpContext context) => (FileOwner)context.Items[OwnerKey]!;

    private static FileResponse Show(RecordFile file) => new(file.Id, file.Name, file.ContentType, file.Size, file.CreatedAt, file.CreatedAt, file.CreatedBy, file.CreatedByName);

    private static async Task<IResult> ListAsync(HttpContext context, [FromServices] IRecordFiles files, [FromServices] ListCursorCodec codec)
    {
        var request = ListQueryParser.Parse(context.Request, Spec);
        if (request.Sort.Count > 1)
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("sort")]);
        }

        var owner = OwnerOf(context);
        var sort = request.Sort[0];
        var by = sort.Property switch { "name" => FileSort.Name, "size" => FileSort.Size, _ => FileSort.CreatedAt };

        // The cursor belongs to this record: that of another one is refused.
        var purpose = "files:" + owner.Type + ":" + owner.Id;
        var after = request.Cursor is null ? null : PositionOf(by, codec.Decode(purpose, request, request.Cursor));
        int? total = request.IncludeTotal ? await files.CountAsync(owner, context.RequestAborted).ConfigureAwait(false) : null;
        var rows = await files.ListAsync(owner, new FilePage(by, sort.Descending, request.Limit + 1, after), context.RequestAborted).ConfigureAwait(false);
        var page = rows.Take(request.Limit).ToList();
        var next = rows.Count > request.Limit ? codec.Encode(purpose, request, [ValueOf(by, page[^1]), page[^1].Id.ToString("D")]) : null;
        var addresses = await AddressesAsync(context, [.. page.Select(static f => f.Id)]).ConfigureAwait(false);
        return Results.Json(new FileListResponse([.. page.Select(f => Show(f) with { PublicUrl = addresses?.GetValueOrDefault(f.Id) })], next, total));
    }

    private static string ValueOf(FileSort sort, RecordFile file) => sort switch
    {
        FileSort.Name => file.Name,
        FileSort.Size => file.Size.ToString(CultureInfo.InvariantCulture),
        _ => file.CreatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
    };

    private static FilePosition PositionOf(FileSort sort, IReadOnlyList<string> position)
    {
        if (position.Count == 2 && Guid.TryParse(position[1], out var id))
        {
            switch (sort)
            {
                case FileSort.Name:
                    return new FilePosition(id, Name: position[0]);
                case FileSort.Size when long.TryParse(position[0], NumberStyles.None, CultureInfo.InvariantCulture, out var size):
                    return new FilePosition(id, Size: size);
                case FileSort.CreatedAt when DateTimeOffset.TryParse(position[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var created):
                    return new FilePosition(id, CreatedAt: created);
                default:
                    break;
            }
        }

        throw new EolentValidationException([ValidationItem.InvalidParameter("cursor")]);
    }

    // The setting is the limit and not that of the web server (30 MB in Kestrel), which would refuse a larger file first or let a much larger message in.
    private static async Task AllowLimitAsync(HttpContext context)
    {
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature)
        {
            var limit = await LimitAsync(context).ConfigureAwait(false);
            feature.MaxRequestBodySize = limit > long.MaxValue - MessageOverhead ? null : Math.Max(0, limit) + MessageOverhead;
        }
    }

    private static Task<long> LimitAsync(HttpContext context) => context.RequestServices.GetRequiredService<ISettings>().GetAsync<long>(FileSettings.MaxBytes, null, context.RequestAborted);

    // Two messages are the same upload when the name and the content are: the boundary is new in each.
    private static async Task<string> FingerprintAsync(HttpContext context)
    {
        var upload = await UploadReader.ReadAsync(context.Request, context.RequestAborted).ConfigureAwait(false);
        var content = await UploadStream.StartAsync(upload.Content, await LimitAsync(context).ConfigureAwait(false), FileTypes.HeaderLength, context.RequestAborted).ConfigureAwait(false);
        await using (content.ConfigureAwait(false))
        {
            await content.CopyToAsync(Stream.Null, context.RequestAborted).ConfigureAwait(false);
            return content.Checksum() + "\n" + upload.Name;
        }
    }

    private static async Task<IResult> AddAsync(HttpContext context, [FromServices] IRecordFiles files, [FromServices] IUnitOfWork unit)
    {
        var upload = await UploadReader.ReadAsync(context.Request, context.RequestAborted).ConfigureAwait(false);
        var file = await files.AddAsync(OwnerOf(context), upload with { AddedByName = context.User.FindFirst("name")?.Value }, context.RequestAborted).ConfigureAwait(false);
        await unit.CommitAsync(context.RequestAborted).ConfigureAwait(false);
        return Results.Created($"{context.Request.PathBase}{context.Request.Path}/{file.Id:D}/content", Show(file));
    }

    private static async Task<IResult> DownloadAsync(string fileId, HttpContext context, [FromServices] IRecordFiles files)
    {
        var opened = (Guid.TryParse(fileId, out var id) ? await files.OpenAsync(OwnerOf(context), id, context.RequestAborted).ConfigureAwait(false) : null) ?? throw EolentException.NotFound();
        context.Response.RegisterForDisposeAsync(opened);
        var disposition = new ContentDispositionHeaderValue("attachment");
        disposition.SetHttpFileName(opened.File.Name);
        var headers = context.Response.Headers;
        headers.ContentDisposition = disposition.ToString();
        headers.XContentTypeOptions = "nosniff";
        headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        headers.CacheControl = "private, no-store";
        return Results.Stream(opened.Content, opened.File.ContentType);
    }

    private static async Task<IResult> RemoveAsync(string fileId, HttpContext context, [FromServices] IRecordFiles files, [FromServices] IUnitOfWork unit)
    {
        if (!Guid.TryParse(fileId, out var id) || !await files.RemoveAsync(OwnerOf(context), id, context.RequestAborted).ConfigureAwait(false))
        {
            throw EolentException.NotFound();
        }

        try
        {
            await unit.CommitAsync(context.RequestAborted).ConfigureAwait(false);
        }
        catch (ConcurrencyConflictException)
        {
            // Somebody else removed it between the read and the commit.
            throw EolentException.NotFound();
        }

        return Results.NoContent();
    }
}
