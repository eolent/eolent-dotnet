using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Billing.Domain;
using Eolent.Identity.Domain;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.RecordAccess;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Data.Contract;

/// <summary>The department of an owned record named in a row (spec/import.md section 4), over the identity module's departments on a real database.</summary>
public abstract partial class BatchContract
{
    private const string Owned = "billing.Ticket";

    private sealed record OwnedRow(string Code, Guid? DepartmentId);

    // The departments as the create asks about them.
    private sealed class TableDepartments(EolentDbContext context) : IDepartmentMembership
    {
        public Task<IReadOnlyList<Guid>> ActiveDepartmentsOfAsync(Guid userId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Guid>>([]);

        public Task<bool> IsActiveAsync(Guid departmentId, CancellationToken cancellationToken) => context.Set<Department>().AnyAsync(d => d.Id == departmentId && d.IsActive, cancellationToken);
    }

    private static readonly ImportAction<OwnedRow> OwnedTickets = new()
    {
        Module = "billing",
        Entity = "Ticket",
        CollectionPath = "/api/v1/tickets",
        OperationPrefix = "billingTickets",
        ImportPermission = "Billing.Tickets.Import",
        CreatePermission = "Billing.Tickets.Create",
        Validate = static _ => { },
        Create = static async (services, row, token) =>
        {
            var db = services.GetRequiredService<BillingContext>();
            var department = await RecordOwnership.ChooseDepartmentAsync(new TableDepartments(db), Owned, row.DepartmentId, token);
            var account = new Account { Code = row.Code + " " + department.ToString("N") };
            db.Accounts.Add(account);
            await services.GetRequiredService<IUnitOfWork>().CommitAsync(token);
            return account.Id;
        },
        References = [ImportReferences.Department(Owned)],
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_department_is_named_among_those_the_caller_may_name(bool writeAll)
    {
        using var ambient = new Ambient();
        using var host = Host(Guid.NewGuid().ToString());
        var now = DateTimeOffset.UtcNow;
        Department New(string name, bool active) => new() { Id = Guid.CreateVersion7(), Name = name, NormalizedName = name.ToLowerInvariant(), IsActive = active, CreatedAt = now, UpdatedAt = now };
        var own = New("Sales", true);
        var foreign = New("Support", true);
        await using (var scope = host.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BillingContext>();
            db.AddRange(own, foreign, New("Closed", false));
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        }

        var everything = new HashSet<string>(writeAll ? [Owned] : []);
        using var caller = AmbientRecordScope.Use(new RecordScope(Jana, [own.Id], everything, everything));
        object[] rows =
        [
            new { code = "own", department = " SALES " },
            new { code = "none" },
            new { code = "foreign", department = "Support" },
            new { code = "closed", department = "Closed" },
            new { code = "unknown", department = "Nobody" },
        ];

        var answer = await RunOwnedAsync(host, true, rows);

        string[] foreignRefused = writeAll ? [] : ["3 department Eolent.Validation.UnknownValue"];
        Assert.Equal([.. foreignRefused, "4 department Eolent.Validation.UnknownValue", "5 department Eolent.Validation.UnknownValue"], Found(answer));

        var done = await RunOwnedAsync(host, false, writeAll ? rows[..3] : rows[..2]);

        Assert.Empty(done.Errors);
        await using var read = host.CreateAsyncScope();
        var written = await read.ServiceProvider.GetRequiredService<BillingContext>().Accounts.Select(static a => a.Code).ToListAsync();
        Assert.Contains("own " + own.Id.ToString("N"), written);
        Assert.Contains("none " + own.Id.ToString("N"), written);
        Assert.Equal(writeAll, written.Contains("foreign " + foreign.Id.ToString("N")));
    }

    private static async Task<ImportResponse> RunOwnedAsync(ServiceProvider host, bool dryRun, object[] rows)
    {
        await using var scope = host.CreateAsyncScope();
        var parsed = rows.Select(static r => JsonSerializer.SerializeToElement(r)).ToList();
        return await ImportRunner.RunAsync(OwnedTickets, parsed, dryRun, scope.ServiceProvider, JsonSerializerOptions.Web, CancellationToken.None);
    }
}
