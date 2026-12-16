using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using HttpJsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;

namespace Eolent.Kernel.AspNetCore;

/// <summary>Reads a request's JSON body the way every generated endpoint does.</summary>
public static class JsonBody
{
    private static readonly JsonSerializerOptions WebDefaults = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Reads the request body as <typeparamref name="T"/> with the application's JSON options. An empty body, a body of <c>null</c> and a body that is not JSON are a
    /// <c>Eolent.Validation.Malformed</c> validation error (400), whatever the content type says; a value that cannot be read as its type is
    /// <c>Eolent.Validation.Invalid</c> at its pointer. A body that is JSON of the right shape but not valid is left to the validator.
    /// </summary>
    /// <exception cref="EolentValidationException">The body is empty, <c>null</c>, or not readable as <typeparamref name="T"/>.</exception>
    public static async Task<T> ReadJsonBodyAsync<T>(this HttpRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var options = request.HttpContext.RequestServices?.GetService<IOptions<HttpJsonOptions>>()?.Value.SerializerOptions
            ?? WebDefaults;
        T? value;
        try
        {
            value = await JsonSerializer.DeserializeAsync<T>(request.Body, options, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException json)
        {
            throw new EolentValidationException([ProblemDetailsMiddleware.UnreadableBody(json)]);
        }

        return value is null || (value is JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined })
            ? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")])
            : value;
    }
}
