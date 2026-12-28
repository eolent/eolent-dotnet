using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.RecordAccess;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Data.Tests;

/// <summary>Restore and purge of a soft-deleted record (<see cref="SoftDeleteOperations{TContext}"/>) and what each runs.</summary>
public sealed class SoftDeleteOperationsTests
{
    private sealed class Folder : ISoftDeletable
    {
        public Guid Id { get; init; } = Guid.CreateVersion7();

        public bool IsDeleted { get; set; }

        public DateTimeOffset? DeletedAt { get; set; }

        public Guid? DeletedBy { get; set; }
    }

    private sealed class FolderContext(DbContextOptions<FolderContext> options, ITenantContext tenant, IModuleCatalog catalog) : EolentDbContext(options, tenant, catalog)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<Folder>();
        }
    }

    private sealed class Seen
    {
        public List<string> Deletions { get; } = [];
    }

    private sealed class Watcher(Seen seen) : IDeletionHandler
    {
        public Task DeletingAsync(IReadOnlyList<object> deleted, CancellationToken cancellationToken)
        {
            seen.Deletions.AddRange(deleted.Select(static d => d.GetType().Name));
            return Task.CompletedTask;
        }
    }

    private static ServiceProvider Services(Seen seen)
    {
        var database = Guid.NewGuid().ToString();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddEolent(static _ => { });
        services.AddEolentTenancy();
        services.AddEolentData<FolderContext>((_, options) => options.UseInMemoryDatabase(database));
        services.AddSingleton(seen);
        services.AddScoped<IDeletionHandler, Watcher>();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    private static async Task<Guid> CreateAsync(ServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        var folder = new Folder();
        scope.ServiceProvider.GetRequiredService<FolderContext>().Add(folder);
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        return folder.Id;
    }

    private static async Task DeleteAsync(ServiceProvider services, Guid id)
    {
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<FolderContext>();
        context.Remove(await context.Set<Folder>().SingleAsync(f => f.Id == id));
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
    }

    [Fact]
    public async Task The_operations_resolve_for_the_base_context_so_a_generated_module_need_not_know_the_applications_context()
    {
        // The endpoints that `eolent entity add` writes ask for SoftDeleteOperations<EolentDbContext>: it is the same scoped context and unit of work as the application's own, so a restore through it works.
        var seen = new Seen();
        await using var services = Services(seen);
        var id = await CreateAsync(services);
        await DeleteAsync(services, id);
        await using var scope = services.CreateAsyncScope();
        Assert.Same(scope.ServiceProvider.GetRequiredService<FolderContext>(), scope.ServiceProvider.GetRequiredService<EolentDbContext>());
        var restored = await scope.ServiceProvider.GetRequiredService<SoftDeleteOperations<EolentDbContext>>().RestoreAsync<Folder>(id, CancellationToken.None);
        Assert.False(restored.IsDeleted);
        Assert.Single(await scope.ServiceProvider.GetRequiredService<FolderContext>().Set<Folder>().ToListAsync());
    }

    [Fact]
    public async Task A_delete_through_the_unit_of_work_stamps_the_caller_and_does_not_run_the_deletion_handlers()
    {
        var seen = new Seen();
        await using var services = Services(seen);
        var id = await CreateAsync(services);
        var person = Guid.NewGuid();
        using (AmbientRecordScope.Use(new RecordScope(person, [], new HashSet<string>(), new HashSet<string>())))
        {
            await DeleteAsync(services, id);
        }

        Assert.Empty(seen.Deletions);
        await using var scope = services.CreateAsyncScope();
        var row = await scope.ServiceProvider.GetRequiredService<FolderContext>().Deleted<Folder>().SingleAsync();
        Assert.Equal(person, row.DeletedBy);
        Assert.True(row.DeletedAt > DateTimeOffset.UtcNow.AddMinutes(-1));
    }

    [Fact]
    public async Task A_delete_with_no_record_scope_stamps_the_caller_of_the_request_and_leaves_the_system_empty()
    {
        // An application with no owned entity never resolves a record scope: the caller comes from the ambient caller.
        var seen = new Seen();
        await using var services = Services(seen);
        var person = Guid.NewGuid();
        var byPerson = await CreateAsync(services);
        using (AmbientCaller.Use(new Caller(PrincipalKind.User, person, Guid.NewGuid())))
        {
            await DeleteAsync(services, byPerson);
        }

        var bySystem = await CreateAsync(services);
        await DeleteAsync(services, bySystem);

        await using var scope = services.CreateAsyncScope();
        var rows = await scope.ServiceProvider.GetRequiredService<FolderContext>().Deleted<Folder>().ToListAsync();
        Assert.Equal(person, rows.Single(r => r.Id == byPerson).DeletedBy);
        Assert.Null(rows.Single(r => r.Id == bySystem).DeletedBy);
    }

    [Fact]
    public async Task A_delete_names_the_caller_itself_the_agent_for_an_agent_and_the_operator_for_a_host_principal()
    {
        // spec/soft-delete.md section 2: deletedBy is the principal whose token made the request, not the user an agent acts for.
        var seen = new Seen();
        await using var services = Services(seen);
        var user = Guid.NewGuid();
        var agent = Guid.NewGuid();
        var operatorId = Guid.NewGuid();
        var byAgent = await CreateAsync(services);
        using (AmbientCaller.Use(new Caller(PrincipalKind.Agent, agent, Guid.NewGuid(), user)))
        {
            await DeleteAsync(services, byAgent);
        }

        var byOperator = await CreateAsync(services);
        using (AmbientCaller.Use(new Caller(PrincipalKind.Host, operatorId)))
        {
            await DeleteAsync(services, byOperator);
        }

        await using var scope = services.CreateAsyncScope();
        var rows = await scope.ServiceProvider.GetRequiredService<FolderContext>().Deleted<Folder>().ToListAsync();
        Assert.Equal(agent, rows.Single(r => r.Id == byAgent).DeletedBy);
        Assert.Equal(operatorId, rows.Single(r => r.Id == byOperator).DeletedBy);
    }

    [Fact]
    public async Task Restore_brings_the_record_back_and_a_record_that_is_not_deleted_is_404()
    {
        var seen = new Seen();
        await using var services = Services(seen);
        var id = await CreateAsync(services);
        await using (var scope = services.CreateAsyncScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<SoftDeleteOperations<FolderContext>>();
            Assert.Equal(404, (await Assert.ThrowsAsync<EolentException>(() => operations.RestoreAsync<Folder>(id, CancellationToken.None))).Status);
        }

        await DeleteAsync(services, id);
        await using (var scope = services.CreateAsyncScope())
        {
            var restored = await scope.ServiceProvider.GetRequiredService<SoftDeleteOperations<FolderContext>>().RestoreAsync<Folder>(id, CancellationToken.None);
            Assert.False(restored.IsDeleted);
            Assert.Null(restored.DeletedAt);
        }

        await using var check = services.CreateAsyncScope();
        Assert.Single(await check.ServiceProvider.GetRequiredService<FolderContext>().Set<Folder>().ToListAsync());
    }

    [Fact]
    public async Task Purge_removes_the_record_runs_the_deletion_handlers_and_a_live_record_is_404()
    {
        var seen = new Seen();
        await using var services = Services(seen);
        var id = await CreateAsync(services);
        await using (var scope = services.CreateAsyncScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<SoftDeleteOperations<FolderContext>>();
            Assert.Equal(404, (await Assert.ThrowsAsync<EolentException>(() => operations.PurgeAsync<Folder>(id, CancellationToken.None))).Status);
        }

        await DeleteAsync(services, id);
        await using (var scope = services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SoftDeleteOperations<FolderContext>>().PurgeAsync<Folder>(id, CancellationToken.None);
        }

        Assert.Equal(["Folder"], seen.Deletions);
        await using var check = services.CreateAsyncScope();
        Assert.Empty(await check.ServiceProvider.GetRequiredService<FolderContext>().IncludingDeleted<Folder>().ToListAsync());
    }

    [Fact]
    public async Task A_route_value_id_works_and_one_that_is_not_a_key_is_404()
    {
        var seen = new Seen();
        await using var services = Services(seen);
        var id = await CreateAsync(services);
        await DeleteAsync(services, id);
        await using var scope = services.CreateAsyncScope();
        var operations = scope.ServiceProvider.GetRequiredService<SoftDeleteOperations<FolderContext>>();

        Assert.Equal(404, (await Assert.ThrowsAsync<EolentException>(() => operations.RestoreAsync<Folder>("not-a-guid", CancellationToken.None))).Status);
        var restored = await operations.RestoreAsync<Folder>(id.ToString(), CancellationToken.None);

        Assert.Equal(id, restored.Id);
    }
}
