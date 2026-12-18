using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Cli.Hosting;

/// <summary>An answer of the Console: the status and the JSON body, if there was one.</summary>
public sealed record ConsoleAnswer(HttpStatusCode Status, JsonElement? Body)
{
    /// <summary>Whether the status is a success.</summary>
    public bool Success => (int)Status is >= 200 and < 300;

    /// <summary>The error code of a problem answer (<c>Applications.Deployments.SettingsMissing</c>).</summary>
    public string? Code => Text("code");

    /// <summary>A sentence for the person: the title and the detail (the detail alone when it says the title already), else the title, else the code, with the status.</summary>
    public string Message => (Text("detail") is { } detail ? (Text("title") is { } title && !detail.Contains(title, StringComparison.OrdinalIgnoreCase) ? title.TrimEnd('.') + ": " + detail : detail) : Text("title") ?? Code ?? "no reason given") + $" ({(int)Status})";

    /// <summary>A text property of the body.</summary>
    public string? Text(string name) => Body is { ValueKind: JsonValueKind.Object } b && b.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

/// <summary>The calls <c>deploy</c> makes to a Console, with the token on each (B8a).</summary>
public sealed class ConsoleClient(HttpClient http, string server, string token)
{
    /// <summary>Sends a request and reads the answer.</summary>
    public async Task<ConsoleAnswer> SendAsync(HttpMethod method, string path, HttpContent? content, string? idempotencyKey, string? ifMatch, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, server + path) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (idempotencyKey is not null)
        {
            request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
        }

        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", "\"" + ifMatch + "\"");
        }

        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        JsonElement? body = null;
        if (text.Length > 0)
        {
            try
            {
                using var document = JsonDocument.Parse(text);
                body = document.RootElement.Clone();
            }
            catch (JsonException)
            {
                // Not JSON (a proxy's page): the status says enough.
            }
        }

        return new ConsoleAnswer(response.StatusCode, body);
    }

    /// <summary>A call with a JSON body.</summary>
    public Task<ConsoleAnswer> JsonAsync(HttpMethod method, string path, object body, string? idempotencyKey, string? ifMatch, CancellationToken cancellationToken)
        => SendAsync(method, path, new StringContent(JsonSerializer.Serialize(body, JsonSerializerOptions.Web), Encoding.UTF8, method == HttpMethod.Patch ? "application/merge-patch+json" : "application/json"), idempotencyKey, ifMatch, cancellationToken);

    /// <summary>A call with no body.</summary>
    public Task<ConsoleAnswer> GetAsync(string path, CancellationToken cancellationToken) => SendAsync(HttpMethod.Get, path, null, null, null, cancellationToken);
}
