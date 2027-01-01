# Eolent.MongoDb

MongoDB **beside** the relational data of an Eolent application, for content and documents. Every call of a collection is limited to the current tenant. Contract: [spec/mongodb.md](https://github.com/eolent/eolent/blob/main/spec/mongodb.md).

Your entities stay in the relational database. There are no screens and no operations here: you write the documents and the queries.

## Set up

```csharp
builder.Services.AddEolentMongoDb(builder.Configuration);
```

```json
"Eolent": { "MongoDb": { "ConnectionString": "mongodb://db.example.com/?tls=true", "Database": "content" } }
```

The connection string is a secret: keep it where you keep the database's. Outside Development it needs TLS. `GET /health/ready` reports `mongodb_unreachable` while the server does not answer; the application starts all the same.

## Use

In the Infrastructure layer of a module (the other layers must not know the driver):

```csharp
public sealed class Article : ITenantDocument
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }   // written by the collection
    public string Title { get; set; } = string.Empty;
}

var articles = collections.Collection<Article>("cms_articles");
await articles.InsertAsync(new Article { Title = "Hello" }, cancellationToken);
var found = await articles.FindAsync(Builders<Article>.Filter.Eq(a => a.Title, "Hello"), cancellationToken: cancellationToken);
```

- Without a tenant every call throws `TenantRequiredException`. A job or an event handler works in one tenant's scope.
- An update may not touch `tenantId`; `$where`, `$function` and pipeline updates are refused; an aggregation may use only the stages of the contract (no `$lookup`, `$unionWith`, `$out`, `$merge`).
- `CreateIndexAsync` puts `tenantId` first, so a unique index is unique within a tenant.
- The collection writes no audit entries, has no soft delete and publishes no events. Erasure, export and backup of these documents are yours.

## Two databases are not one transaction

Do not write a relational change and a document and expect both or neither. Publish an event with the relational change and let a handler write the document; the handler must be safe to run again.

## Prove the isolation of your collections

```csharp
await TenantIsolationCheck.RunAsync(provider, "cms_articles", () => new Article { Title = "t" });
```

## The build check

With `Eolent.Architecture`, a module that uses the driver's client, database or collection does not compile. It guards against a mistake; it is not a security boundary.

## Licences

The MongoDB .NET driver is Apache-2.0. The MongoDB server is under the SSPL: Eolent does not ship it; you connect to yours.
