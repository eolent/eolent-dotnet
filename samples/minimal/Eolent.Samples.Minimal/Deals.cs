using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Deals.Domain;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

// The entity of the conformance category "warnings" (hub spec/warnings.md). A deal warns of a name that another deal has (which needs a permission), of a large amount and of the delete of a won deal, and refuses
// a discount above 50. Every change runs in a serialisable transaction, so that the rules are judged again on what is there when the change is saved.
namespace Eolent.Deals.Domain
{
    /// <summary>A deal.</summary>
    internal sealed class Deal : ITenantScoped, IVersioned
    {
        public Guid Id { get; set; }

        public Guid TenantId { get; set; }

        public string Name { get; set; } = string.Empty;

        public decimal Amount { get; set; }

        public decimal Discount { get; set; }

        public string State { get; set; } = "open";

        public DateTimeOffset CreatedAt { get; set; }

        [AuditIgnore]
        public string Version { get; set; } = string.Empty;

        [AuditIgnore]
        public DateTimeOffset UpdatedAt { get; set; }
    }
}

namespace Eolent.Samples.Minimal
{
    /// <summary>The sample's module of the warnings category.</summary>
    internal sealed class DealsModule : EolentModule
    {
        public override ModuleManifest LoadManifest(ManifestOptions options) => SampleManifests.Load("modules/deals.module.json", options);

        public override void ConfigureServices(IServiceCollection services)
        {
        }
    }

    internal sealed record DealBody(string? Name, decimal? Amount, decimal? Discount, string? State);

    internal sealed record DealResponse(Guid Id, string Name, decimal Amount, decimal Discount, string State, string Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

    /// <summary>The operations of the deals module.</summary>
    internal static class DealEndpoints
    {
        public const string Module = "deals";

        private static readonly ImportAction<DealBody> Import = new()
        {
            Module = Module,
            Entity = "Deal",
            CollectionPath = "/api/v1/deals",
            OperationPrefix = "dealsDeals",
            ImportPermission = "Deals.Deals.Import",
            CreatePermission = "Deals.Deals.Create",
            Validate = static body => Check(From(new Deal(), body)),
            Create = static async (services, body, cancellationToken) => (await CreateDealAsync(services, body, cancellationToken).ConfigureAwait(false)).Id,
        };

        public static IEndpointRouteBuilder MapEolentDeals(this IEndpointRouteBuilder endpoints)
        {
            ArgumentNullException.ThrowIfNull(endpoints);
            endpoints.MapPost("/api/v1/deals", (Func<HttpContext, IUnitOfWork, Task<IResult>>)CreateAsync)
                .RequirePermission("Deals.Deals.Create")
                .EolentOperation(Module, "dealsDealsCreate", Tenancy.TenantScoped, "Deal", "Create a deal.")
                .Idempotent()
                .Warns()
                .Accepts<DealBody>("application/json")
                .EmitsETag()
                .Produces<DealResponse>(StatusCodes.Status201Created);
            endpoints.MapImport(Import);
            endpoints.MapGet("/api/v1/deals/{dealId}", (Func<string, HttpContext, SampleContext, Task<IResult>>)GetAsync)
                .RequirePermission("Deals.Deals.Read")
                .EolentOperation(Module, "dealsDealsGet", Tenancy.TenantScoped, "Deal", "One deal.")
                .EmitsETag()
                .Produces<DealResponse>(StatusCodes.Status200OK);
            endpoints.MapPatch("/api/v1/deals/{dealId}", (Func<string, HttpContext, IUnitOfWork, Task<IResult>>)UpdateAsync)
                .RequirePermission("Deals.Deals.Update")
                .EolentOperation(Module, "dealsDealsUpdate", Tenancy.TenantScoped, "Deal", "Change a deal (JSON Merge Patch).")
                .Warns()
                .Accepts<DealBody>("application/merge-patch+json", "application/json")
                .RequiresIfMatch()
                .EmitsETag()
                .Produces<DealResponse>(StatusCodes.Status200OK);
            endpoints.MapDelete("/api/v1/deals/{dealId}", (Func<string, HttpContext, IUnitOfWork, Task<IResult>>)DeleteAsync)
                .RequirePermission("Deals.Deals.Delete")
                .EolentOperation(Module, "dealsDealsDelete", Tenancy.TenantScoped, "Deal", "Delete a deal.")
                .Warns()
                .RequiresIfMatch()
                .Produces(StatusCodes.Status204NoContent);
            // Several deals at once: nothing is confirmed there, so a warning on one of them is an error and nothing is saved (hub spec/warnings.md section 6).
            endpoints.MapBulk(new BulkActions
            {
                Module = Module,
                Entity = "Deal",
                CollectionPath = "/api/v1/deals",
                OperationPrefix = "dealsDeals",
                Delete = new BulkDelete
                {
                    Permission = "Deals.Deals.Delete",
                    ManyPermission = "Deals.Deals.DeleteMany",
                    Run = static async (services, id, version, cancellation) =>
                    {
                        var deal = await FindAsync(services.GetRequiredService<SampleContext>(), id, cancellation).ConfigureAwait(false);
                        EolentPreconditions.CheckVersion(deal, version);
                        await RemoveDealAsync(services, deal, cancellation).ConfigureAwait(false);
                        return null;
                    },
                },
                Change = new BulkChange
                {
                    Permission = "Deals.Deals.Update",
                    ManyPermission = "Deals.Deals.ChangeMany",
                    Request = typeof(DealBody),
                    Run = static async (services, id, version, set, cancellation) =>
                    {
                        var deal = await FindAsync(services.GetRequiredService<SampleContext>(), id, cancellation).ConfigureAwait(false);
                        EolentPreconditions.CheckVersion(deal, version);
                        await ChangeDealAsync(services, deal, set, cancellation).ConfigureAwait(false);
                        return deal.Version;
                    },
                },
            });
            return endpoints;
        }

        private static Deal From(Deal deal, DealBody body)
        {
            deal.Name = body.Name ?? string.Empty;
            deal.Amount = body.Amount ?? 0;
            deal.Discount = body.Discount ?? 0;
            deal.State = body.State ?? "open";
            return deal;
        }

        // The form of the values. What is wrong here stops the request before the rules run.
        private static void Check(Deal deal)
        {
            var problems = new List<ValidationItem>();
            if (deal.Name.Length is 0 or > 200)
            {
                problems.Add(deal.Name.Length == 0 ? ValidationItem.Required("/name") : ValidationItem.Invalid("/name"));
            }

            if (deal.Amount is < 0 or > 1_000_000_000)
            {
                problems.Add(ValidationItem.Invalid("/amount"));
            }

            if (deal.Discount is < 0 or > 100)
            {
                problems.Add(ValidationItem.Invalid("/discount"));
            }

            if (deal.State is not ("open" or "won"))
            {
                problems.Add(ValidationItem.Invalid("/state"));
            }

            if (problems.Count > 0)
            {
                throw new EolentValidationException(problems);
            }
        }

        // The rules of a create and of a change. A rule that looks at one value is asked when that value is being saved.
        private static async Task RulesAsync(IServiceProvider services, Deal deal, WarningRecord record, bool name, bool amount, CancellationToken cancellationToken)
        {
            var warnings = services.GetRequiredService<IWarnings>();
            var problems = new List<ValidationItem>();
            if (deal.Discount > 50)
            {
                problems.Add(new ValidationItem("Deals.Deal.DiscountTooHigh", "/discount"));
            }

            if (name)
            {
                var wanted = deal.Name;
                var id = deal.Id;
                var namesakes = await services.GetRequiredService<SampleContext>().Deals.AsNoTracking().Where(d => d.Name == wanted && d.Id != id).Select(static d => d.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
                if (namesakes.Count > 0)
                {
                    await warnings.AddAsync(problems, record, "Deals.Deal.NameExists", [wanted, .. namesakes.Order()], "/name", cancellationToken: cancellationToken).ConfigureAwait(false);
                }
            }

            if (amount && deal.Amount > 1000)
            {
                await warnings.AddAsync(problems, record, "Deals.Deal.LargeAmount", [deal.Amount], "/amount", cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            if (problems.Count > 0)
            {
                throw new EolentValidationException(problems);
            }
        }

        // The one create, of a request and of a row of an import. The caller gives the transaction.
        private static async Task<Deal> CreateDealAsync(IServiceProvider services, DealBody body, CancellationToken cancellationToken)
        {
            var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
            var deal = From(new Deal { Id = services.GetRequiredService<IIdGenerator>().NewId(), CreatedAt = now, UpdatedAt = now }, body);
            Check(deal);
            await RulesAsync(services, deal, WarningRecord.New(deal.Id), name: true, amount: true, cancellationToken).ConfigureAwait(false);
            services.GetRequiredService<SampleContext>().Deals.Add(deal);
            await services.GetRequiredService<IUnitOfWork>().CommitAsync(cancellationToken).ConfigureAwait(false);
            return deal;
        }

        // The one change, of a request and of each record of a change of many.
        private static async Task ChangeDealAsync(IServiceProvider services, Deal deal, JsonElement patch, CancellationToken cancellationToken)
        {
            var (name, amount) = (deal.Name, deal.Amount);
            Apply(deal, patch);
            Check(deal);
            await RulesAsync(services, deal, WarningRecord.Existing(deal.Id), deal.Name != name, deal.Amount != amount, cancellationToken).ConfigureAwait(false);
            if (services.GetRequiredService<SampleContext>().ChangeTracker.HasChanges())
            {
                deal.UpdatedAt = services.GetRequiredService<TimeProvider>().GetUtcNow();
            }

            await services.GetRequiredService<IUnitOfWork>().CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        // The one delete, of a request and of each record of a delete of many.
        private static async Task RemoveDealAsync(IServiceProvider services, Deal deal, CancellationToken cancellationToken)
        {
            var problems = new List<ValidationItem>();
            if (deal.State == "won")
            {
                await services.GetRequiredService<IWarnings>()
                    .AddAsync(problems, WarningRecord.Existing(deal.Id), "Deals.Deal.AlreadyWon", [deal.State], cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            if (problems.Count > 0)
            {
                throw new EolentValidationException(problems);
            }

            services.GetRequiredService<SampleContext>().Deals.Remove(deal);
            await services.GetRequiredService<IUnitOfWork>().CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        private static async Task<IResult> CreateAsync(HttpContext context, IUnitOfWork unit)
        {
            var body = await context.Request.ReadJsonBodyAsync<DealBody>(context.RequestAborted).ConfigureAwait(false);
            var deal = await unit.ExecuteSerializableAsync(cancellation => CreateDealAsync(context.RequestServices, body, cancellation), context.RequestAborted).ConfigureAwait(false);
            context.Response.SetETag(deal);
            return Results.Created($"/api/v1/deals/{deal.Id}", Show(deal));
        }

        private static async Task<IResult> GetAsync(string dealId, HttpContext context, SampleContext db)
        {
            var deal = await FindAsync(db, dealId, context.RequestAborted).ConfigureAwait(false);
            context.Response.SetETag(deal);
            return Results.Ok(Show(deal));
        }

        private static async Task<IResult> UpdateAsync(string dealId, HttpContext context, IUnitOfWork unit)
        {
            var patch = await context.Request.ReadJsonBodyAsync<JsonElement>(context.RequestAborted).ConfigureAwait(false);
            if (patch.ValueKind != JsonValueKind.Object)
            {
                throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
            }

            var deal = await unit.ExecuteSerializableAsync(
                async cancellation =>
                {
                    var db = context.RequestServices.GetRequiredService<SampleContext>();
                    var found = await FindAsync(db, dealId, cancellation).ConfigureAwait(false);
                    context.Request.CheckIfMatch(found);
                    await ChangeDealAsync(context.RequestServices, found, patch, cancellation).ConfigureAwait(false);
                    return found;
                },
                context.RequestAborted).ConfigureAwait(false);
            context.Response.SetETag(deal);
            return Results.Ok(Show(deal));
        }

        private static async Task<IResult> DeleteAsync(string dealId, HttpContext context, IUnitOfWork unit)
        {
            await unit.ExecuteSerializableAsync(
                async cancellation =>
                {
                    var db = context.RequestServices.GetRequiredService<SampleContext>();
                    var deal = await FindAsync(db, dealId, cancellation).ConfigureAwait(false);
                    context.Request.CheckIfMatch(deal);
                    await RemoveDealAsync(context.RequestServices, deal, cancellation).ConfigureAwait(false);
                    return true;
                },
                context.RequestAborted).ConfigureAwait(false);
            return Results.NoContent();
        }

        private static void Apply(Deal deal, JsonElement patch)
        {
            try
            {
                // A null cannot clear a value: each is required.
                if (patch.TryGetProperty("name", out var name))
                {
                    deal.Name = name.ValueKind == JsonValueKind.Null ? string.Empty : name.GetString()!;
                }

                if (patch.TryGetProperty("amount", out var amount))
                {
                    deal.Amount = amount.GetDecimal();
                }

                if (patch.TryGetProperty("discount", out var discount))
                {
                    deal.Discount = discount.GetDecimal();
                }

                if (patch.TryGetProperty("state", out var state))
                {
                    deal.State = state.ValueKind == JsonValueKind.Null ? string.Empty : state.GetString()!;
                }
            }
            catch (Exception exception) when (exception is InvalidOperationException or FormatException)
            {
                throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
            }
        }

        private static async Task<Deal> FindAsync(SampleContext db, string dealId, CancellationToken cancellationToken)
            => Guid.TryParse(dealId, out var id) && await db.Deals.SingleOrDefaultAsync(d => d.Id == id, cancellationToken).ConfigureAwait(false) is { } deal
                ? deal
                : throw EolentException.NotFound();

        private static DealResponse Show(Deal d) => new(d.Id, d.Name, d.Amount, d.Discount, d.State, d.Version, d.CreatedAt, d.UpdatedAt);
    }
}
