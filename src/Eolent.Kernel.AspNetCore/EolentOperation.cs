using System;
using Eolent.Kernel.Manifests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;

namespace Eolent.Kernel.AspNetCore;

/// <summary>
/// Marks an endpoint as an operation of a module: the one declaration from which the OpenAPI description and the manifest <c>operations</c> are generated (decision MF1: never hand-written).
/// Use <see cref="EolentOperationExtensions.EolentOperation"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
public sealed class EolentOperationAttribute : Attribute
{
    /// <summary>Creates the attribute.</summary>
    public EolentOperationAttribute(string module, string operationId, Tenancy tenancy, string? entity, string? summary)
    {
        ArgumentException.ThrowIfNullOrEmpty(module);
        ArgumentException.ThrowIfNullOrEmpty(operationId);
        Module = module;
        OperationId = operationId;
        Tenancy = tenancy;
        Entity = entity;
        Summary = summary;
    }

    /// <summary>The manifest name of the module that owns the operation; its tag in the description.</summary>
    public string Module { get; }

    /// <summary>The unique <c>operationId</c>: <c>&lt;module&gt;&lt;Resource&gt;&lt;Action&gt;</c> (spec/api-conventions.md section 2).</summary>
    public string OperationId { get; }

    /// <summary><c>x-eolent-tenancy</c>.</summary>
    public Tenancy Tenancy { get; }

    /// <summary>The manifest entity the operation is about, if any.</summary>
    public string? Entity { get; }

    /// <summary>A sentence for the description of the operation.</summary>
    public string? Summary { get; }
}

/// <summary>A list operation: what it filters and sorts by (<c>x-eolent-filterable</c>, <c>x-eolent-sortable</c>, <c>x-eolent-searchable</c>), and the standard list parameters.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
public sealed class EolentListAttribute : Attribute
{
    /// <summary>Creates the attribute.</summary>
    public EolentListAttribute(ListQuerySpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        Spec = spec;
    }

    /// <summary>What the list operation declares.</summary>
    public ListQuerySpec Spec { get; }
}

/// <summary>A query parameter that an operation reads itself and declares (<c>WithQueryParameter</c>).</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true)]
public sealed class EolentQueryParameterAttribute : Attribute
{
    /// <summary>Creates the attribute.</summary>
    public EolentQueryParameterAttribute(string name, string type, string description)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(type);
        Name = name;
        Type = type;
        Description = description;
    }

    /// <summary>The name of the parameter.</summary>
    public string Name { get; }

    /// <summary>The JSON Schema type.</summary>
    public string Type { get; }

    /// <summary>What it does.</summary>
    public string Description { get; }

    /// <summary>Whether the operation refuses a request without it.</summary>
    public bool Required { get; init; }

    /// <summary>The JSON Schema format of the value, or null.</summary>
    public string? Format { get; init; }
}

/// <summary>A response described by a JSON Schema written for it, for a body that has no CLR type of its own (for example a stored JSON document). <c>Produces&lt;T&gt;</c> is the normal way.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true)]
public sealed class EolentResponseSchemaAttribute : Attribute
{
    /// <summary>Creates the attribute.</summary>
    public EolentResponseSchemaAttribute(int statusCode, System.Text.Json.Nodes.JsonObject schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        StatusCode = statusCode;
        Schema = schema;
    }

    /// <summary>The success status the schema describes.</summary>
    public int StatusCode { get; }

    /// <summary>The schema of the response body.</summary>
    public System.Text.Json.Nodes.JsonObject Schema { get; }
}

// A request body whose schema is written by the kernel, because it is narrower than a type of the module (the listed properties of change-many).
[AttributeUsage(AttributeTargets.Method)]
internal sealed class EolentRequestSchemaAttribute(System.Text.Json.Nodes.JsonObject schema) : Attribute
{
    public System.Text.Json.Nodes.JsonObject Schema { get; } = schema;
}

/// <summary>Declares operations.</summary>
public static class EolentOperationExtensions
{
    /// <summary>
    /// Declares the endpoint as the operation <paramref name="operationId"/> of <paramref name="module"/>: it sets the endpoint name, the tenancy and the operation metadata that the OpenAPI
    /// description and the manifest <c>operations</c> are generated from. The permission and feature come from <c>RequirePermission</c> and <c>RequireFeature</c>.
    /// </summary>
    public static TBuilder EolentOperation<TBuilder>(this TBuilder builder, string module, string operationId, Tenancy tenancy = Tenancy.TenantScoped, string? entity = null, string? summary = null)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.WithMetadata(new EolentOperationAttribute(module, operationId, tenancy, entity, summary), new EolentTenancyAttribute(tenancy), new EndpointNameMetadata(operationId));
        return builder;
    }

    /// <summary>Describes the body of the success response <paramref name="statusCode"/> with a schema that is written out.</summary>
    public static TBuilder ProducesSchema<TBuilder>(this TBuilder builder, int statusCode, System.Text.Json.Nodes.JsonObject schema)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.WithMetadata(new EolentResponseSchemaAttribute(statusCode, schema));
        return builder;
    }

    /// <summary>Marks a read of records that another application also writes (<c>x-eolent-imported</c>, hub ADR 0018): a client says that its changes are not in the history.</summary>
    public static TBuilder EolentImported<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.WithMetadata(new EolentImportedAttribute());
        return builder;
    }

    /// <summary>Declares a list operation: <paramref name="spec"/> says what it filters and sorts by.</summary>
    public static TBuilder EolentList<TBuilder>(this TBuilder builder, ListQuerySpec spec)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.WithMetadata(new EolentListAttribute(spec));
        return builder;
    }
}

/// <summary>Marks the operation as a read of imported records.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class EolentImportedAttribute : Attribute
{
}
