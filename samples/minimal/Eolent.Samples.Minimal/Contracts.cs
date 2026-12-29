using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Contracts.Domain;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Numbering;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Validation;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

// The two entities of the conformance category "import" (hub spec/import.md). A contract has a key (its number), a second unique property that only the database enforces (its code), a number without gaps that the
// server gives (its serial) and a link to a partner, which has no key. The import is the ordinary create, which the kernel runs for many rows (MapImport).
namespace Eolent.Contracts.Domain
{
    /// <summary>A contract: numbered without gaps when it is saved.</summary>
    internal sealed class Contract : ITenantScoped, IVersioned, IRequiresNumber
    {
        public const string Series = "contracts.serial";

        public Guid Id { get; set; }

        public Guid TenantId { get; set; }

        public string Number { get; set; } = string.Empty;

        public string Title { get; set; } = string.Empty;

        public string? Code { get; set; }

        public Guid? PartnerId { get; set; }

        public long? Serial { get; set; }

        public DateTimeOffset CreatedAt { get; set; }

        [AuditIgnore]
        public string Version { get; set; } = string.Empty;

        [AuditIgnore]
        public DateTimeOffset UpdatedAt { get; set; }

        public string? NumberSequenceKey => Serial is null ? Series : null;

        public void AssignNumber(long counter) => Serial = counter;
    }

    /// <summary>A partner of contracts, named but with no key.</summary>
    internal sealed class Partner : ITenantScoped, IVersioned
    {
        public Guid Id { get; set; }

        public Guid TenantId { get; set; }

        public string Name { get; set; } = string.Empty;

        public DateTimeOffset CreatedAt { get; set; }

        [AuditIgnore]
        public string Version { get; set; } = string.Empty;

        [AuditIgnore]
        public DateTimeOffset UpdatedAt { get; set; }
    }
}

namespace Eolent.Samples.Minimal
{
    /// <summary>The sample's module of the import category.</summary>
    internal sealed class ContractsModule : EolentModule
    {
        public override ModuleManifest LoadManifest(ManifestOptions options) => SampleManifests.Load("modules/contracts.module.json", options);

        public override void ConfigureServices(IServiceCollection services)
        {
        }
    }

    internal sealed record ContractBody(string? Number, string? Title, string? Code, Guid? PartnerId);

    internal sealed record PartnerBody(string? Name);

    internal sealed record ContractResponse(Guid Id, string Number, string Title, string? Code, Guid? PartnerId, long Serial, string Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

    internal sealed record PartnerResponse(Guid Id, string Name, string Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

    internal sealed class ContractValidator : AbstractValidator<ContractBody>
    {
        public ContractValidator()
        {
            RuleFor(static c => c.Number).NotEmpty().MaximumLength(60);
            RuleFor(static c => c.Title).NotEmpty().MaximumLength(200);
            RuleFor(static c => c.Code).MaximumLength(60);
        }
    }

    /// <summary>The operations of the contracts module.</summary>
    internal static class ContractEndpoints
    {
        public const string Module = "contracts";

        private const string CursorPurpose = "contracts";

        private static readonly ListQuerySpec Spec = new() { Sortable = ["serial"], DefaultSort = new ListSort("serial", Descending: false) };

        private static readonly ImportAction<ContractBody> Import = new()
        {
            Module = Module,
            Entity = "Contract",
            CollectionPath = "/api/v1/contracts",
            OperationPrefix = "contractsContracts",
            ImportPermission = "Contracts.Contracts.Import",
            CreatePermission = "Contracts.Contracts.Create",
            Validate = Validate,
            Create = static async (services, body, cancellationToken) => (await CreateContractAsync(services, body, cancellationToken).ConfigureAwait(false)).Id,
            Key = new()
            {
                Property = "number",
                Of = static body => body.Number,
                Find = static async (services, body, cancellationToken) =>
                    await services.GetRequiredService<SampleContext>().Contracts.Where(c => c.Number == body.Number).Select(static c => (Guid?)c.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false),
            },
            References =
            [
                new ImportReference
                {
                    IdProperty = "partnerId",
                    Find = FindPartnersAsync,
                },
            ],
        };

        public static IEndpointRouteBuilder MapEolentContracts(this IEndpointRouteBuilder endpoints)
        {
            ArgumentNullException.ThrowIfNull(endpoints);
            endpoints.MapGet("/api/v1/contracts", (Func<HttpContext, SampleContext, ListCursorCodec, Task<IResult>>)ListAsync)
                .RequirePermission("Contracts.Contracts.Read")
                .EolentOperation(Module, "contractsContractsList", Tenancy.TenantScoped, "Contract", "The contracts of the current tenant.")
                .EolentList(Spec)
                .Produces<ListResponse<ContractResponse>>(StatusCodes.Status200OK);
            endpoints.MapPost("/api/v1/contracts", (Func<HttpContext, Task<IResult>>)CreateAsync)
                .RequirePermission("Contracts.Contracts.Create")
                .EolentOperation(Module, "contractsContractsCreate", Tenancy.TenantScoped, "Contract", "Create a contract.")
                .Accepts<ContractBody>("application/json")
                .EmitsETag()
                .Produces<ContractResponse>(StatusCodes.Status201Created);
            endpoints.MapImport(Import);
            endpoints.MapPost("/api/v1/partners", (Func<HttpContext, SampleContext, IUnitOfWork, IIdGenerator, TimeProvider, Task<IResult>>)CreatePartnerAsync)
                .RequirePermission("Contracts.Partners.Create")
                .EolentOperation(Module, "contractsPartnersCreate", Tenancy.TenantScoped, "Partner", "Create a partner.")
                .Accepts<PartnerBody>("application/json")
                .EmitsETag()
                .Produces<PartnerResponse>(StatusCodes.Status201Created);
            return endpoints;
        }

        private static void Validate(ContractBody body) => new ContractValidator().Validate(body).ThrowIfInvalid();

        private static async Task<Contract> CreateContractAsync(IServiceProvider services, ContractBody body, CancellationToken cancellationToken)
        {
            Validate(body);
            var db = services.GetRequiredService<SampleContext>();
            if (body.PartnerId is { } partner && !await db.Partners.AnyAsync(p => p.Id == partner, cancellationToken).ConfigureAwait(false))
            {
                throw new EolentValidationException([new ValidationItem("Eolent.Validation.UnknownValue", "/partnerId")]);
            }

            await services.GetRequiredService<ISequenceAdmin>().EnsureAsync(Contract.Series, 1, cancellationToken).ConfigureAwait(false);
            var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
            var contract = new Contract { Id = services.GetRequiredService<IIdGenerator>().NewId(), Number = body.Number!, Title = body.Title!, Code = body.Code, PartnerId = body.PartnerId, CreatedAt = now, UpdatedAt = now };
            db.Contracts.Add(contract);
            try
            {
                await services.GetRequiredService<IUnitOfWork>().CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (UniqueViolationException exception) when (exception.ConstraintName?.EndsWith("Number", StringComparison.Ordinal) == true)
            {
                throw EolentException.Of("Contracts.Contracts.NumberTaken", 409, ("number", body.Number));
            }
            catch (UniqueViolationException) when (body.Code is not null)
            {
                throw EolentException.Of("Contracts.Contracts.CodeTaken", 409, ("code", body.Code));
            }

            return contract;
        }

#pragma warning disable CA1304, CA1311, CA1862 // The calls are translated to the database.
        private static async Task<IReadOnlyList<ImportMatch>> FindPartnersAsync(IServiceProvider services, IReadOnlyList<string> names, CancellationToken cancellationToken)
        {
            var found = await services.GetRequiredService<SampleContext>().Partners.Where(p => names.Contains(p.Name.Trim().ToLower())).Select(static p => new { p.Name, p.Id }).ToListAsync(cancellationToken).ConfigureAwait(false);
            return [.. found.Select(static p => new ImportMatch(p.Name, p.Id))];
        }
#pragma warning restore CA1304, CA1311, CA1862

        private static ContractResponse Show(Contract c) => new(c.Id, c.Number, c.Title, c.Code, c.PartnerId, c.Serial!.Value, c.Version, c.CreatedAt, c.UpdatedAt);

        private static async Task<IResult> CreateAsync(HttpContext context)
        {
            var body = await context.Request.ReadJsonBodyAsync<ContractBody>(context.RequestAborted).ConfigureAwait(false);
            var contract = await CreateContractAsync(context.RequestServices, body, context.RequestAborted).ConfigureAwait(false);
            context.Response.SetETag(contract);
            return Results.Created($"/api/v1/contracts/{contract.Id}", Show(contract));
        }

        private static async Task<IResult> CreatePartnerAsync(HttpContext context, SampleContext db, IUnitOfWork unit, IIdGenerator ids, TimeProvider time)
        {
            var body = await context.Request.ReadJsonBodyAsync<PartnerBody>(context.RequestAborted).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(body.Name) || body.Name.Length > 200)
            {
                throw new EolentValidationException([ValidationItem.Invalid("/name")]);
            }

            var now = time.GetUtcNow();
            var partner = new Partner { Id = ids.NewId(), Name = body.Name, CreatedAt = now, UpdatedAt = now };
            db.Partners.Add(partner);
            await unit.CommitAsync(context.RequestAborted).ConfigureAwait(false);
            context.Response.SetETag(partner);
            return Results.Created($"/api/v1/partners/{partner.Id}", new PartnerResponse(partner.Id, partner.Name, partner.Version, partner.CreatedAt, partner.UpdatedAt));
        }

        private static async Task<IResult> ListAsync(HttpContext context, SampleContext db, ListCursorCodec codec)
        {
            var request = ListQueryParser.Parse(context.Request, Spec);
            var cancellation = context.RequestAborted;
            var contracts = db.Contracts.AsNoTracking();
            int? total = request.IncludeTotal ? await contracts.CountAsync(cancellation).ConfigureAwait(false) : null;
            var descending = request.Sort[0].Descending;
            if (request.Cursor is not null)
            {
                var position = codec.Decode(CursorPurpose, request, request.Cursor);
                if (position.Count != 1 || !long.TryParse(position[0], CultureInfo.InvariantCulture, out var after))
                {
                    throw new EolentValidationException([ValidationItem.InvalidParameter("cursor")]);
                }

                contracts = descending ? contracts.Where(c => c.Serial < after) : contracts.Where(c => c.Serial > after);
            }

            var ordered = descending ? contracts.OrderByDescending(static c => c.Serial) : contracts.OrderBy(static c => c.Serial);
            var rows = await ordered.Take(request.Limit + 1).ToListAsync(cancellation).ConfigureAwait(false);
            var page = rows.Take(request.Limit).ToList();
            var next = rows.Count > request.Limit ? codec.Encode(CursorPurpose, request, [page[^1].Serial!.Value.ToString(CultureInfo.InvariantCulture)]) : null;
            return Results.Json(new ListResponse<ContractResponse>([.. page.Select(Show)], next, total));
        }
    }
}
