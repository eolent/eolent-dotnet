using System;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Conventions;
using MongoDB.Bson.Serialization.Serializers;

namespace Eolent.MongoDb;

// UUIDs in the standard binary form, and TenantId of a tenant document as the field tenantId (spec/mongodb.md section 2). Once per process, before the first class map.
internal static class TenantSerialization
{
    public const string TenantField = "tenantId";

    private static readonly Lazy<bool> Once = new(() =>
    {
        // Also the UUIDs of nested documents and of filters written by hand. An application that registered its own serializer keeps it.
        BsonSerializer.TryRegisterSerializer(new GuidSerializer(GuidRepresentation.Standard));
        var pack = new ConventionPack();
        pack.AddMemberMapConvention("eolentTenantId", map =>
        {
            if (map.MemberName == nameof(ITenantDocument.TenantId))
            {
                map.SetElementName(TenantField);
                map.SetSerializer(new GuidSerializer(GuidRepresentation.Standard));
            }
        });
        ConventionRegistry.Register("Eolent.MongoDb", pack, type => typeof(ITenantDocument).IsAssignableFrom(type));
        return true;
    });

    public static void Register() => _ = Once.Value;

    // A document type whose TenantId is stored elsewhere (an attribute, or a class map made before this one) cannot be kept apart.
    public static void Require<TDocument>()
        where TDocument : class, ITenantDocument
    {
        Register();
        var map = BsonClassMap.LookupClassMap(typeof(TDocument));
        for (var current = map; current is not null; current = current.BaseClassMap)
        {
            if (current.GetMemberMap(nameof(ITenantDocument.TenantId)) is { } member)
            {
                if (member.ElementName == TenantField)
                {
                    return;
                }

                break;
            }
        }

        throw new InvalidOperationException(typeof(TDocument).Name + " must store TenantId as the field " + TenantField + ": remove the other mapping of the member.");
    }
}
