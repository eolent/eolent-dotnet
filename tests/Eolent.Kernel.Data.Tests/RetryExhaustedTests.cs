using System;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Data.Tests;

/// <summary>What the unit of work answers when the data layer has used up its retries.</summary>
public sealed class RetryExhaustedTests
{
    // A context type of its own (EF builds one model per context type) whose save always fails the way an exhausted retry does.
    private sealed class FailingContext(DbContextOptions<FailingContext> options, ITenantContext tenant, IModuleCatalog? catalog = null)
        : EolentDbContext(options, tenant, catalog)
    {
        public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
            => throw new RetryLimitExceededException("The maximum number of retries (3) was exceeded.", new TimeoutException("the connection dropped"));
    }

    [Fact]
    public async Task A_commit_whose_retries_are_used_up_is_503_with_the_cause_kept()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEolent(_ => { });
        services.AddEolentTenancy();
        services.AddEolentData<FailingContext>((_, options) => options.UseInMemoryDatabase(Guid.NewGuid().ToString()));
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        await using var scope = provider.CreateAsyncScope();

        var error = await Assert.ThrowsAsync<EolentUnavailableException>(() => scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None));

        Assert.Equal((503, "Eolent.Unavailable"), (error.Status, error.Code));
        Assert.IsType<RetryLimitExceededException>(error.InnerException);
    }
}
