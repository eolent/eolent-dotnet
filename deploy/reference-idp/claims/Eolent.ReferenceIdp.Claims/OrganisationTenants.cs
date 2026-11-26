using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.ReferenceIdp.Claims;

/// <summary>Reads the tenant id of an organisation. Returns <c>null</c> when the organisation has no usable <c>tenant_id</c> metadata and <b>throws</b> when the lookup itself fails.</summary>
internal interface IOrganisationTenants
{
    /// <summary>The tenant of the organisation, or <c>null</c> when there is none (no metadata or a value that is not a UUID).</summary>
    Task<Guid?> FindAsync(string organisationId, CancellationToken cancellationToken);
}

/// <summary>ZITADEL's organisation metadata (<c>POST /v2/organizations/{id}/metadata/search</c>), read with the token of a read-only service user (read from its file on each call, so a rotated token needs no restart). The request goes to ZITADEL's own address and carries its external host as <c>Host</c>.</summary>
internal sealed class ZitadelOrganisationTenants(HttpClient http, Func<string> token, string host) : IOrganisationTenants
{
    /// <summary>The metadata key the setup writes.</summary>
    public const string Key = "tenant_id";

    public async Task<Guid?> FindAsync(string organisationId, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "v2/organizations/" + Uri.EscapeDataString(organisationId) + "/metadata/search")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token());
        request.Headers.Host = host;
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<SearchResult>(cancellationToken).ConfigureAwait(false);
        foreach (var item in body?.Metadata ?? [])
        {
            if (item.Key == Key)
            {
                try
                {
                    return Guid.TryParse(Encoding.UTF8.GetString(Convert.FromBase64String(item.Value ?? string.Empty)), out var tenant) ? tenant : null;
                }
                catch (FormatException)
                {
                    return null;
                }
            }
        }

        return null;
    }

    private sealed class SearchResult
    {
        [JsonPropertyName("metadata")]
        public List<Item>? Metadata { get; init; }
    }

    private sealed class Item
    {
        [JsonPropertyName("key")]
        public string? Key { get; init; }

        [JsonPropertyName("value")]
        public string? Value { get; init; }
    }
}
