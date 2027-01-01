using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Errors;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Net.Http.Headers;

namespace Eolent.Kernel.AspNetCore;

/// <summary>Declares that an operation needs <c>If-Match</c> (spec/api-conventions.md section 7); read by the OpenAPI generator.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
public sealed class EolentIfMatchAttribute : Attribute;

/// <summary>Declares that an operation repeats its use case when it loses a race and can answer <c>503</c> when the attempts are used up; read by the OpenAPI generator.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
public sealed class EolentRetriesOnConflictAttribute : Attribute;

/// <summary>Declares that an operation's success responses carry the <c>ETag</c> of the resource; read by the OpenAPI generator.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
public sealed class EolentETagAttribute : Attribute;

/// <summary>The text of the response description of a declared error status (<c>ProducesProblem</c>, <c>Produces&lt;T&gt;</c>); read by the OpenAPI generator. Without it the description is the operation's summary.</summary>
public sealed record EolentResponseDescription(int StatusCode, string Description);

/// <summary>Optimistic concurrency at the HTTP edge: <c>ETag</c> on responses and <c>If-Match</c> on changes of an <see cref="IVersioned"/> resource.</summary>
public static class EolentPreconditions
{
    /// <summary>The strong entity tag of a version: <c>"&lt;version&gt;"</c>.</summary>
    public static string ETagOf(IVersioned resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        return string.Create(CultureInfo.InvariantCulture, $"\"{resource.Version}\"");
    }

    /// <summary>Puts the <c>ETag</c> of the resource on the response.</summary>
    public static void SetETag(this HttpResponse response, IVersioned resource)
    {
        ArgumentNullException.ThrowIfNull(response);
        response.Headers.ETag = ETagOf(resource);
    }

    /// <summary>
    /// Checks <c>If-Match</c> against the current version of the resource, with the strong comparison of RFC 9110 section 13.1.1: no header is <c>428</c>; a header that names no tag
    /// (a value that is not an entity tag, or a weak tag) or one that is not the current version is <c>412</c>; <c>*</c> matches any existing resource.
    /// The caller loaded <paramref name="current"/>, so a resource that does not exist is a <c>404</c> before this runs.
    /// </summary>
    /// <exception cref="EolentException">428 when the header is missing, 412 when it does not match.</exception>
    public static void CheckIfMatch(this HttpRequest request, IVersioned current)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(current);
        var raw = request.Headers.IfMatch;
        if (raw.Count == 0 || raw.All(static v => string.IsNullOrWhiteSpace(v)))
        {
            throw EolentException.PreconditionRequired();
        }

        var tags = request.GetTypedHeaders().IfMatch;
        var expected = ETagOf(current);
        var matches = tags.Any(tag => tag.Equals(EntityTagHeaderValue.Any) || (!tag.IsWeak && string.Equals(tag.Tag.Value, expected, StringComparison.Ordinal)));
        if (!matches)
        {
            throw EolentException.PreconditionFailed();
        }
    }

    /// <summary>
    /// The check of <see cref="CheckIfMatch"/> for a version that came in a body, as in the operations over several records (spec/many-rows.md), where there is no header for each.
    /// </summary>
    /// <exception cref="EolentException">412 when it is not the current version.</exception>
    public static void CheckVersion(IVersioned current, string version)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (!string.Equals(current.Version, version, StringComparison.Ordinal))
        {
            throw EolentException.PreconditionFailed();
        }
    }

    private static readonly HashSet<string> ReservedQueryNames = new(["limit", "cursor", "sort", "includeTotal", "q"], StringComparer.Ordinal);

    /// <summary>
    /// Says in the generated description when the operation answers <paramref name="statusCode"/>, for a status declared with <c>ProducesProblem</c> or <c>Produces&lt;T&gt;</c>.
    /// Without it the response is described by the operation's summary, which suits a summary that names the cause and misleads one that says what the operation does.
    /// </summary>
    public static TBuilder WithResponseDescription<TBuilder>(this TBuilder builder, int statusCode, string description)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        return builder.WithMetadata(new EolentResponseDescription(statusCode, description));
    }

    /// <summary>Declares that the operation requires <c>If-Match</c>: the generated description lists the header as required and the <c>412</c> and <c>428</c> responses.</summary>
    public static TBuilder RequiresIfMatch<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.WithMetadata(new EolentIfMatchAttribute());
        builder.Add(RefuseIfMatchWithRetry);
        return builder;
    }

    // Both conventions add this check, so that whichever comes second sees the other's metadata. It runs when the endpoint is built (the first use of the route table), as an exception that names the route
    // and both calls, instead of as the problem list of the OpenAPI check at the first request of /openapi/v1.json.
    private static void RefuseIfMatchWithRetry(EndpointBuilder endpoint)
    {
        if (endpoint.Metadata.OfType<EolentIfMatchAttribute>().Any() && endpoint.Metadata.OfType<EolentRetriesOnConflictAttribute>().Any())
        {
            var route = (endpoint as RouteEndpointBuilder)?.RoutePattern.RawText ?? endpoint.DisplayName;
            throw new InvalidOperationException($"The endpoint \"{route}\" is declared with both RetriesOnConflict and RequiresIfMatch: with a precondition the 412 is the contract and nothing is retried, and without one the update is last-write-wins; use one of them.");
        }
    }

    /// <summary>
    /// Declares that the operation has no precondition and runs its use case through <c>ConflictRetry</c> (<c>Eolent.Kernel.Data</c>), so that a lost race is repeated instead of answered with <c>412</c>:
    /// when the attempts are used up it answers <c>503 Eolent.Unavailable</c> with <c>Retry-After</c>, which the generated description lists. Not for an operation with <see cref="RequiresIfMatch{TBuilder}"/>:
    /// there the 412 is the contract; the two on one endpoint fail when the route table is built, with a message that names the route.
    /// </summary>
    public static TBuilder RetriesOnConflict<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.WithMetadata(new EolentRetriesOnConflictAttribute());
        builder.Add(RefuseIfMatchWithRetry);
        return builder;
    }

    /// <summary>
    /// Declares a query parameter of the operation that the handler reads itself (for example <c>includeDeactivated</c>): the generated description lists it, so a typed client can send it.
    /// The list parameters (<c>limit</c>, <c>cursor</c>, <c>sort</c>, ...) are declared by <see cref="EolentListAttribute"/>, not here.
    /// </summary>
    /// <param name="builder">The endpoint.</param>
    /// <param name="name">The name of the parameter.</param>
    /// <param name="type">The JSON Schema type: <c>boolean</c>, <c>integer</c>, <c>number</c> or <c>string</c>.</param>
    /// <param name="description">What the parameter does.</param>
    /// <param name="required">Whether the operation refuses a request without it.</param>
    /// <param name="format">The JSON Schema format of the value (for example <c>uuid</c> or <c>date</c>), or null.</param>
    public static TBuilder WithQueryParameter<TBuilder>(this TBuilder builder, string name, string type, string description, bool required = false, string? format = null)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        if (ReservedQueryNames.Contains(name))
        {
            throw new ArgumentException($"\"{name}\" is a list parameter that EolentListAttribute declares; it cannot be declared again.", nameof(name));
        }

        if (type is not ("boolean" or "integer" or "number" or "string"))
        {
            throw new ArgumentException("The type of a query parameter is boolean, integer, number or string.", nameof(type));
        }

        builder.WithMetadata(new EolentQueryParameterAttribute(name, type, description) { Required = required, Format = format });
        return builder;
    }

    /// <summary>Declares that the operation's success responses carry the <c>ETag</c> header of the resource.</summary>
    public static TBuilder EmitsETag<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.WithMetadata(new EolentETagAttribute());
        return builder;
    }
}
