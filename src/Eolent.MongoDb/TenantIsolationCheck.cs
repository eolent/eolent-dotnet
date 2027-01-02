using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Tenants;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;

namespace Eolent.MongoDb;

/// <summary>
/// The test kit (spec/mongodb.md section 6): proves on a real database that a second tenant cannot read, change or delete the first one's documents, and that nothing works
/// without a tenant. Call it from a test of your application with your own document type and collection:
/// <c>await TenantIsolationCheck.RunAsync(provider, "cms_articles", () =&gt; new Article { Title = "t" });</c>. It uses two random tenants and removes what it wrote.
/// </summary>
public static class TenantIsolationCheck
{
    /// <summary>Runs the checks. Throws <see cref="InvalidOperationException"/> naming every check that failed.</summary>
    public static async Task RunAsync<TDocument>(IServiceProvider services, string collectionName, Func<TDocument> newDocument, CancellationToken cancellationToken = default)
        where TDocument : class, ITenantDocument
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(newDocument);
        await using var scope = services.CreateAsyncScope();
        var collection = scope.ServiceProvider.GetRequiredService<ITenantCollections>().Collection<TDocument>(collectionName);
        var first = Guid.CreateVersion7();
        var second = Guid.CreateVersion7();
        var failures = new List<string>();
        var document = newDocument();
        var all = Builders<TDocument>.Filter.Empty;

        using (AmbientTenantContext.Use(first))
        {
            await collection.InsertAsync(document, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            using (AmbientTenantContext.Use(second))
            {
                var theirs = Builders<TDocument>.Filter.Eq(d => d.Id, document.Id);
                var widened = Builders<TDocument>.Filter.Or(theirs, Builders<TDocument>.Filter.Eq(d => d.TenantId, first));
                Expect(await collection.GetAsync(document.Id, cancellationToken).ConfigureAwait(false) is null, "another tenant read the document by its id");
                Expect((await collection.FindAsync(widened, cancellationToken: cancellationToken).ConfigureAwait(false)).Count == 0, "another tenant found the document with a filter that names it");
                Expect(await collection.CountAsync(widened, cancellationToken).ConfigureAwait(false) == 0, "another tenant counted the document");
                Expect((await collection.AggregateAsync(new EmptyPipelineDefinition<TDocument>(), cancellationToken).ConfigureAwait(false)).Count == 0, "another tenant aggregated the document");
                Expect(await collection.DeleteManyAsync(widened, cancellationToken).ConfigureAwait(false) == 0, "another tenant deleted the document with a filter");
                Expect(!await collection.DeleteAsync(document.Id, cancellationToken).ConfigureAwait(false), "another tenant deleted the document by its id");
                var copy = newDocument();
                copy.Id = document.Id;
                Expect(!await collection.ReplaceAsync(copy, cancellationToken).ConfigureAwait(false), "another tenant replaced the document");
            }

            using (AmbientTenantContext.Use(null))
            {
                try
                {
                    await collection.FindAsync(all, cancellationToken: cancellationToken).ConfigureAwait(false);
                    failures.Add("a read without a tenant worked");
                }
                catch (TenantRequiredException)
                {
                }
            }

            using (AmbientTenantContext.Use(first))
            {
                var still = await collection.FindAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                Expect(still.Count(d => d.Id == document.Id && d.TenantId == first) == 1, "the document did not stay as it was in its own tenant");
            }
        }
        finally
        {
            using (AmbientTenantContext.Use(first))
            {
                await collection.DeleteAsync(document.Id, CancellationToken.None).ConfigureAwait(false);
            }
        }

        if (failures.Count > 0)
        {
            throw new InvalidOperationException("The collection " + collectionName + " does not keep tenants apart: " + string.Join("; ", failures) + ".");
        }

        void Expect(bool ok, string failure)
        {
            if (!ok)
            {
                failures.Add(failure);
            }
        }
    }
}
