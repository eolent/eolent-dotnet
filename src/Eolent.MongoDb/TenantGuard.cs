using System;
using System.Collections.Generic;
using MongoDB.Bson;

namespace Eolent.MongoDb;

/// <summary>A call that a tenant collection refuses because it could read or write outside the current tenant (spec/mongodb.md section 2). Nothing was sent to the database.</summary>
public sealed class TenantCollectionRefusedException : InvalidOperationException
{
    /// <summary>Creates the exception with the standard message.</summary>
    public TenantCollectionRefusedException()
        : base("The tenant collection refused the call.")
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    public TenantCollectionRefusedException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and its cause.</summary>
    public TenantCollectionRefusedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

// What may be in a filter, an update and a pipeline.
internal static class TenantGuard
{
    private static readonly HashSet<string> ServerCode = new(StringComparer.Ordinal) { "$where", "$function", "$accumulator" };

    private static readonly HashSet<string> Stages = new(StringComparer.Ordinal)
    {
        "$match", "$project", "$addFields", "$set", "$unset", "$group", "$sort", "$skip", "$limit", "$unwind", "$count",
        "$replaceRoot", "$replaceWith", "$facet", "$bucket", "$bucketAuto", "$sortByCount", "$sample", "$redact",
    };

    public static void NoServerCode(BsonValue value)
    {
        if (value is BsonDocument document)
        {
            foreach (var element in document)
            {
                if (ServerCode.Contains(element.Name))
                {
                    throw new TenantCollectionRefusedException(element.Name + " runs code on the server and is not allowed.");
                }

                NoServerCode(element.Value);
            }
        }
        else if (value is BsonArray array)
        {
            foreach (var item in array)
            {
                NoServerCode(item);
            }
        }
    }

    public static void Update(BsonValue update)
    {
        if (update is not BsonDocument { ElementCount: > 0 } operators)
        {
            throw new TenantCollectionRefusedException("An update is a document of update operators; a pipeline is not allowed.");
        }

        NoServerCode(operators);
        foreach (var op in operators)
        {
            if (!op.Name.StartsWith('$') || op.Value is not BsonDocument fields)
            {
                throw new TenantCollectionRefusedException("An update is a document of update operators.");
            }

            foreach (var field in fields)
            {
                if (IsTenantPath(field.Name) || (op.Name == "$rename" && field.Value is BsonString target && IsTenantPath(target.Value)))
                {
                    throw new TenantCollectionRefusedException("An update must not write, remove or rename " + TenantSerialization.TenantField + ".");
                }
            }
        }
    }

    public static void Pipeline(IEnumerable<BsonDocument> stages)
    {
        foreach (var stage in stages)
        {
            if (stage.ElementCount != 1 || !Stages.Contains(stage.GetElement(0).Name))
            {
                throw new TenantCollectionRefusedException("The stage " + (stage.ElementCount == 0 ? "(empty)" : stage.GetElement(0).Name) + " is not allowed: it could read or write outside the tenant's documents.");
            }

            var (name, body) = (stage.GetElement(0).Name, stage.GetElement(0).Value);
            NoServerCode(body);
            if (name == "$facet")
            {
                if (body is not BsonDocument facets)
                {
                    throw new TenantCollectionRefusedException("$facet takes a document of pipelines.");
                }

                foreach (var facet in facets)
                {
                    if (facet.Value is not BsonArray inner)
                    {
                        throw new TenantCollectionRefusedException("$facet takes a document of pipelines.");
                    }

                    var documents = new List<BsonDocument>(inner.Count);
                    foreach (var item in inner)
                    {
                        documents.Add(item as BsonDocument ?? throw new TenantCollectionRefusedException("A stage is a document."));
                    }

                    Pipeline(documents);
                }
            }
        }
    }

    private static bool IsTenantPath(string path)
        => path == TenantSerialization.TenantField || path.StartsWith(TenantSerialization.TenantField + ".", StringComparison.Ordinal);
}
