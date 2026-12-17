using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Data.Tests;

/// <summary>What a module does when a row of another module is deleted (<see cref="IDeletionHandler"/>).</summary>
public sealed class DeletionHandlerTests
{
    private sealed class Box
    {
        public Guid Id { get; init; } = Guid.CreateVersion7();
    }

    private sealed class Label
    {
        public Guid Id { get; init; } = Guid.CreateVersion7();

        public Guid BoxId { get; init; }
    }

    private sealed class BoxContext(DbContextOptions<BoxContext> options, ITenantContext tenant, IModuleCatalog catalog) : EolentDbContext(options, tenant, catalog)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<Box>();
            modelBuilder.Entity<Label>();
        }
    }

    private sealed class Seen
    {
        public List<string> Deletions { get; } = [];
    }

    // It asks for the unit of work, as a service that saves by itself does (the settings store): the two must not be a circle.
    private sealed class LabelsOfBoxes(BoxContext context, IUnitOfWork unit, Seen seen) : IDeletionHandler
    {
        public async Task DeletingAsync(IReadOnlyList<object> deleted, CancellationToken cancellationToken)
        {
            Assert.NotNull(unit);
            seen.Deletions.Add(string.Join(',', deleted.Select(static d => d.GetType().Name)));
            foreach (var box in deleted.OfType<Box>())
            {
                context.RemoveRange(await context.Set<Label>().Where(l => l.BoxId == box.Id).ToListAsync(cancellationToken));
            }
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
        services.AddEolentData<BoxContext>((_, options) => options.UseInMemoryDatabase(database));
        services.AddSingleton(seen);
        services.AddScoped<IDeletionHandler, LabelsOfBoxes>();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    [Fact]
    public async Task A_handler_deletes_in_the_same_unit_of_work_and_is_asked_about_what_it_deleted_too()
    {
        var seen = new Seen();
        await using var services = Services(seen);
        var box = new Box();
        await using (var scope = services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<BoxContext>().AddRange(box, new Label { BoxId = box.Id }, new Label { BoxId = Guid.CreateVersion7() });
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        }

        Assert.Empty(seen.Deletions);
        await using (var scope = services.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<BoxContext>();
            context.Remove(await context.Set<Box>().SingleAsync());
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        }

        Assert.Equal(["Box", "Label"], seen.Deletions);
        await using var check = services.CreateAsyncScope();
        Assert.Single(await check.ServiceProvider.GetRequiredService<BoxContext>().Set<Label>().ToListAsync());
    }
}
