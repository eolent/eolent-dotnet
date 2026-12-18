using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Cli.Hosting;

/// <summary>What the Console tells a command line about the sign-in (<c>GET /api/v1/cli/configuration</c>).</summary>
public sealed record CliConfiguration(string Authority, string Audience, string ClientId, string Scope);

/// <summary>The device authorization grant (RFC 8628) against the Console's identity provider, and the renewal of what it gives.</summary>
public static class DeviceLogin
{
    private const string DeviceGrant = "urn:ietf:params:oauth:grant-type:device_code";

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>Signs in at a Console: asks it for the configuration, starts the device flow, tells the person, waits, and returns what to store.</summary>
    /// <exception cref="LoginException">The installation or the provider does not allow it, the person refused, or the code ended.</exception>
    public static async Task<StoredLogin> RunAsync(HostingEnvironment environment, string server, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(environment);
        server = CredentialStore.Normalize(server);
        RequireSecure(server);
        var configuration = await ReadConfigurationAsync(environment.Http, server, cancellationToken).ConfigureAwait(false);
        RequireSecure(configuration.Authority);

        var metadataAddress = configuration.Authority.TrimEnd('/') + "/.well-known/openid-configuration";
        var metadata = await GetJsonAsync(environment.Http, metadataAddress, "The identity provider's description could not be read", cancellationToken).ConfigureAwait(false);
        var deviceEndpoint = Text(metadata, "device_authorization_endpoint");
        var tokenEndpoint = Text(metadata, "token_endpoint");
        if (tokenEndpoint is null || deviceEndpoint is null)
        {
            throw new LoginException("The identity provider of this installation does not offer the device sign-in (it has no device_authorization_endpoint). A build server can set EOLENT_TOKEN to a token of its own instead.");
        }

        RequireSecure(deviceEndpoint);
        RequireSecure(tokenEndpoint);

        using var start = await environment.Http.PostAsync(deviceEndpoint, Form(("client_id", configuration.ClientId), ("scope", configuration.Scope)), cancellationToken).ConfigureAwait(false);
        var started = await ReadAsync(start, "The identity provider refused to start the sign-in", cancellationToken).ConfigureAwait(false);
        var deviceCode = Text(started, "device_code") ?? throw new LoginException("The identity provider's answer has no device_code.");
        var userCode = Text(started, "user_code") ?? throw new LoginException("The identity provider's answer has no user_code.");
        var address = Text(started, "verification_uri_complete") ?? Text(started, "verification_uri") ?? Text(started, "verification_url") ?? throw new LoginException("The identity provider's answer has no verification address.");
        var interval = TimeSpan.FromSeconds(Math.Clamp(Number(started, "interval") ?? 5, 1, 60));
        var lifetime = TimeSpan.FromSeconds(Math.Clamp(Number(started, "expires_in") ?? 900, 30, 3600));

        await environment.Prompt.WriteLineAsync($"To sign in, open {address} and enter the code {userCode} (it is valid for {(int)lifetime.TotalMinutes} minutes).").ConfigureAwait(false);
        await environment.Prompt.FlushAsync(cancellationToken).ConfigureAwait(false);

        var deadline = environment.Now() + lifetime;
        while (true)
        {
            await environment.Delay(interval, cancellationToken).ConfigureAwait(false);
            if (environment.Now() >= deadline)
            {
                throw new LoginException("The code ended before the sign-in was finished. Run `eolent login " + server + "` again.");
            }

            using var poll = await environment.Http.PostAsync(tokenEndpoint, Form(("grant_type", DeviceGrant), ("client_id", configuration.ClientId), ("device_code", deviceCode)), cancellationToken).ConfigureAwait(false);
            var body = await ParseAsync(poll, cancellationToken).ConfigureAwait(false);
            if (poll.IsSuccessStatusCode)
            {
                return Stored(environment, server, tokenEndpoint, configuration.ClientId, configuration.Scope, body, previousRefresh: null);
            }

            switch (Text(body, "error"))
            {
                case "authorization_pending":
                    continue;
                case "slow_down":
                    interval += TimeSpan.FromSeconds(5);
                    continue;
                case "expired_token":
                    throw new LoginException("The code ended before the sign-in was finished. Run `eolent login " + server + "` again.");
                case "access_denied":
                    throw new LoginException("The sign-in was refused at the identity provider.");
                default:
                    throw new LoginException("The identity provider refused the sign-in" + Reason(body) + ".");
            }
        }
    }

    /// <summary>Renews a sign-in with its refresh token.</summary>
    /// <exception cref="LoginException">The provider refused: the person signs in again.</exception>
    public static async Task<StoredLogin> RefreshAsync(HostingEnvironment environment, StoredLogin login, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(login);
        using var response = await environment.Http.PostAsync(
            login.TokenEndpoint,
            Form(("grant_type", "refresh_token"), ("client_id", login.ClientId), ("refresh_token", login.RefreshToken ?? string.Empty), ("scope", login.Scope)),
            cancellationToken).ConfigureAwait(false);
        var body = await ParseAsync(response, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new LoginException("The sign-in could not be renewed" + Reason(body) + ". Run `eolent login " + login.Server + "` again.");
        }

        return Stored(environment, login.Server, login.TokenEndpoint, login.ClientId, login.Scope, body, login.RefreshToken);
    }

    private static async Task<CliConfiguration> ReadConfigurationAsync(HttpClient http, string server, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(server + "/api/v1/cli/configuration", cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new LoginException("This installation does not allow the command line yet: its operator has not set the command line's client (Applications__Cli__ClientId).");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new LoginException($"{server} answered {(int)response.StatusCode} to the question what the command line signs in with. Is that the address of a Console?");
        }

        var configuration = await response.Content.ReadFromJsonAsync<CliConfiguration>(Web, cancellationToken).ConfigureAwait(false);
        return configuration is { Authority.Length: > 0, ClientId.Length: > 0 } ? configuration : throw new LoginException("The Console's description of the sign-in is incomplete.");
    }

    private static async Task<JsonElement> GetJsonAsync(HttpClient http, string address, string failure, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(address, cancellationToken).ConfigureAwait(false);
        return await ReadAsync(response, failure, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response, string failure, CancellationToken cancellationToken)
    {
        var body = await ParseAsync(response, cancellationToken).ConfigureAwait(false);
        return response.IsSuccessStatusCode ? body : throw new LoginException($"{failure} ({(int)response.StatusCode}{Reason(body)}).");
    }

    private static async Task<JsonElement> ParseAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static StoredLogin Stored(HostingEnvironment environment, string server, string tokenEndpoint, string clientId, string scope, JsonElement body, string? previousRefresh)
    {
        var access = Text(body, "access_token") ?? throw new LoginException("The identity provider's answer has no access token.");
        return new StoredLogin
        {
            Server = server,
            TokenEndpoint = tokenEndpoint,
            ClientId = clientId,
            AccessToken = access,
            ExpiresAt = environment.Now() + TimeSpan.FromSeconds(Number(body, "expires_in") ?? 3600),
            RefreshToken = Text(body, "refresh_token") ?? previousRefresh,
            Scope = scope,
        };
    }

    private static FormUrlEncodedContent Form(params (string Name, string Value)[] fields)
    {
        var pairs = new List<KeyValuePair<string, string>>();
        foreach (var (name, value) in fields)
        {
            pairs.Add(new KeyValuePair<string, string>(name, value));
        }

        return new FormUrlEncodedContent(pairs);
    }

    private static string? Text(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? Number(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out var n) => n,
            JsonValueKind.String when int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) => n,
            _ => null,
        };
    }

    private static string Reason(JsonElement body) => Text(body, "error") is { } error ? ": " + error : string.Empty;

    /// <summary>A token or a code travels only over https (a local address may use http, for a Console on the same computer).</summary>
    internal static void RequireSecure(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
        {
            throw new LoginException($"{address} is not an https address. The command line sends tokens only over https (a Console on this computer may use http://localhost).");
        }
    }
}
