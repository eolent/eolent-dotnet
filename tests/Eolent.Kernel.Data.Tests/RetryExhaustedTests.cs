using System;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Data.Tests;

/// <summary>What every save of an Eolent context answers when the data layer has used up its retries: <c>503 Eolent.Unavailable</c> with the cause kept, never a raw EF exception.</summary>
public sealed class RetryExhaustedTests
{
    // Fails the way the provider's execution strategy does when it gives up, from inside the save, so the mapping of the context is what is tested.
    private sealed class GivingUp : SaveChangesInterceptor
    {
        private static RetryLimitExceededException Exhausted() => new("The maximum number of retries (3) was exceeded.", new TimeoutException("the connection dropped"));

        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result) => throw Exhausted();

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) => throw Exhausted();
    }

    // A context type of its own: EF builds one model per context type.
    private sealed class ExhaustedContext(DbContextOptions<ExhaustedContext> options, ITenantContext tenant, IModuleCatalog? catalog = null)
        : EolentDbContext(options, tenant, catalog);

    private static ServiceProvider Provider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEolent(_ => { });
        services.AddEolentTenancy();
        services.AddEolentData<ExhaustedContext>((_, options) => options.UseInMemoryDatabase(Guid.NewGuid().ToString()).AddInterceptors(new GivingUp()));
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static void AssertUnavailable(EolentUnavailableException error)
    {
        Assert.Equal((503, "Eolent.Unavailable"), (error.Status, error.Code));
        Assert.IsType<RetryLimitExceededException>(error.InnerException);
    }

    [Fact]
    public async Task An_async_save_of_the_context_is_503_with_the_cause_kept()
    {
        await using var provider = Provider();
        await using var scope = provider.CreateAsyncScope();
        AssertUnavailable(await Assert.ThrowsAsync<EolentUnavailableException>(() => scope.ServiceProvider.GetRequiredService<ExhaustedContext>().SaveChangesAsync()));
    }

    [Fact]
    public async Task A_synchronous_save_of_the_context_is_503_too()
    {
        await using var provider = Provider();
        await using var scope = provider.CreateAsyncScope();
        AssertUnavailable(Assert.Throws<EolentUnavailableException>(() => scope.ServiceProvider.GetRequiredService<ExhaustedContext>().SaveChanges()));
    }

    [Fact]
    public async Task A_commit_of_the_unit_of_work_is_503_too()
    {
        await using var provider = Provider();
        await using var scope = provider.CreateAsyncScope();
        AssertUnavailable(await Assert.ThrowsAsync<EolentUnavailableException>(() => scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None)));
    }
}
