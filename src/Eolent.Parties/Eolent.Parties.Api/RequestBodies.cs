using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Eolent.Parties.Api;

/// <summary>
/// A request body read once and parsed later: a use case that may be repeated (PRD X3) cannot read the stream again, and the parse must come after the precondition (a stale or missing <c>If-Match</c>
/// is 412 or 428 whatever the body says).
/// </summary>
internal static class RequestBodies
{
    /// <summary>The raw bytes of the body.</summary>
    public static async Task<byte[]> ReadAsync(HttpContext context)
    {
        using var buffer = new MemoryStream();
        await context.Request.Body.CopyToAsync(buffer, context.RequestAborted).ConfigureAwait(false);
        return buffer.ToArray();
    }

    /// <summary>The body as a JSON value (a merge patch); a body that is not JSON throws the <see cref="JsonException"/> the problem-details middleware answers as malformed.</summary>
    public static JsonElement Json(byte[] body) => JsonSerializer.Deserialize<JsonElement>(body);

    /// <summary>The body as <typeparamref name="T"/> with the application's JSON options; an empty or null body is malformed.</summary>
    public static T Typed<T>(HttpContext context, byte[] body)
        where T : class
        => (body.Length == 0 ? null : JsonSerializer.Deserialize<T>(body, context.RequestServices.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions))
            ?? throw new Eolent.Kernel.Errors.EolentValidationException([new Eolent.Kernel.Errors.ValidationItem("Eolent.Validation.Malformed")]);
}
