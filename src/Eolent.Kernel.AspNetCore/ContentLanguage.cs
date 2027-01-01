using System;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Localization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Eolent.Kernel.AspNetCore;

/// <summary>Marks an operation that accepts the query parameter <c>language</c>, for the OpenAPI description.</summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class EolentContentLanguageAttribute : Attribute;

/// <summary>The query parameter <c>language</c> of the read and the list of an entity with translated properties (spec/content-languages.md section 5).</summary>
public static class ContentLanguageQuery
{
    /// <summary>The name of the parameter.</summary>
    public const string Parameter = "language";

    /// <summary>The asked tag, as asked; null when the request names none. <c>Accept-Language</c> does not choose it.</summary>
    /// <exception cref="EolentValidationException"><c>400 Eolent.Validation</c> for a value that is not a tag.</exception>
    public static string? Read(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.Query.TryGetValue(Parameter, out var values))
        {
            return null;
        }

        var tag = values.ToString();
        return CultureNegotiator.IsValidTag(tag) ? tag : throw new EolentValidationException([ValidationItem.InvalidParameter(Parameter)]);
    }

    /// <summary>Declares the parameter in the description of the operation.</summary>
    public static TBuilder AcceptsContentLanguage<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.WithMetadata(new EolentContentLanguageAttribute());
        return builder;
    }
}
