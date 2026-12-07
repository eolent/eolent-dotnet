using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Identity.Application;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Manifests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Identity.Api;

/// <summary>The identity module's operations that change roles, their grants or role assignments answer <c>409 Eolent.ExternallyManaged</c> while grants come from an external source (hub ADR 0016).</summary>
public static class ExternallyManagedEndpoints
{
    /// <summary>
    /// Refuses the operation with <c>409 Eolent.ExternallyManaged</c> while <see cref="ExternalGrantOptions.Enabled"/>: it would edit data that decides nothing. An endpoint filter, so it runs after
    /// authentication and the operation's permission and feature checks (a caller without the permission still gets <c>401</c> or <c>403</c>) and before the operation's own checks.
    /// </summary>
    public static TBuilder ExternallyManaged<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.AddEndpointFilter(static async (context, next) =>
        {
            if (context.HttpContext.RequestServices.GetRequiredService<IdentityOptions>().ExternalGrants.Enabled)
            {
                throw EolentException.ExternallyManaged();
            }

            return await next(context).ConfigureAwait(false);
        });
        return builder;
    }
}

/// <summary>
/// Asks the company's permission service one check at a time: GET <see cref="ExternalGrantOptions.CheckUri"/> with the placeholders replaced. Only a 2xx answer whose
/// <see cref="ExternalGrantOptions.AllowedPointer"/> is a JSON boolean counts; a timeout, an error status or another body is <see cref="ExternalGrantsUnavailableException"/>.
/// </summary>
public sealed class HttpExternalGrantSource : IExternalGrantSource
{
    private readonly HttpClient _http;
    private readonly ExternalGrantOptions _options;

    /// <summary>Creates the source.</summary>
    public HttpExternalGrantSource(HttpClient http, IdentityOptions options)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(options);
        _http = http;
        _options = options.ExternalGrants;
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<ExternalCheck>> AllowedAsync(ExternalSubject subject, IReadOnlyCollection<ExternalCheck> checks, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subject);
        ArgumentNullException.ThrowIfNull(checks);
        // The checks are asked at once, so a cold permission computation waits for the slowest answer, not for their sum.
        var asked = checks.Distinct().ToList();
        var answers = await Task.WhenAll(asked.Select(check => AskAsync(subject, check, cancellationToken))).ConfigureAwait(false);
        return asked.Where((_, index) => answers[index]).ToHashSet();
    }

    private async Task<bool> AskAsync(ExternalSubject subject, ExternalCheck check, CancellationToken cancellationToken)
    {
        var uri = _options.CheckUri!
            .Replace("{issuer}", Uri.EscapeDataString(subject.Issuer), StringComparison.Ordinal)
            .Replace("{subject}", Uri.EscapeDataString(subject.Subject), StringComparison.Ordinal)
            .Replace("{tenant}", subject.TenantId?.ToString("D", CultureInfo.InvariantCulture) ?? string.Empty, StringComparison.Ordinal)
            .Replace("{resource}", Uri.EscapeDataString(check.Resource), StringComparison.Ordinal)
            .Replace("{verb}", Uri.EscapeDataString(check.Verb), StringComparison.Ordinal);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.Timeout);
        try
        {
            using var response = await _http.GetAsync(new Uri(uri), timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new ExternalGrantsUnavailableException($"The permission service answered {(int)response.StatusCode}.");
            }

            using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false), default, timeout.Token).ConfigureAwait(false);
            return At(body.RootElement, _options.AllowedPointer) is { ValueKind: JsonValueKind.True or JsonValueKind.False } allowed
                ? allowed.GetBoolean()
                : throw new ExternalGrantsUnavailableException("The answer of the permission service has no boolean at " + _options.AllowedPointer + ".");
        }
        catch (Exception failure) when (failure is HttpRequestException or JsonException or IOException or UriFormatException or InvalidOperationException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new ExternalGrantsUnavailableException("The permission service could not be asked.", failure);
        }
    }

    // The value at a JSON Pointer (RFC 6901), or null.
    private static JsonElement? At(JsonElement root, string pointer)
    {
        var current = root;
        foreach (var token in pointer.Split('/').Skip(1).Select(static t => t.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal)))
        {
            if (current.ValueKind == JsonValueKind.Object && current.TryGetProperty(token, out var child))
            {
                current = child;
            }
            else if (current.ValueKind == JsonValueKind.Array && int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < current.GetArrayLength())
            {
                current = current[index];
            }
            else
            {
                return null;
            }
        }

        return current;
    }
}

/// <summary>The startup check of <see cref="ExternalGrantOptions"/>, against the permissions the installed modules declare.</summary>
public static class ExternalGrantChecks
{
    /// <summary>The problems with the settings; empty when they are valid, or when the source is off and no mapping is set.</summary>
    public static IReadOnlyList<string> Problems(ExternalGrantOptions options, IPermissionCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(catalog);
        if (!options.Enabled)
        {
            // A mapping without a check URI (a typo in its key, say) would be ignored silently.
            return options.Mapping.Count > 0 ? ["Identity:ExternalGrants:Mapping is set but Identity:ExternalGrants:CheckUri is empty: the mapping has no effect."] : [];
        }

        const string Prefix = "Identity:ExternalGrants";
        var problems = new List<string>();
        if (!Uri.TryCreate(options.CheckUri!.Replace("{", string.Empty, StringComparison.Ordinal).Replace("}", string.Empty, StringComparison.Ordinal), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            problems.Add($"{Prefix}:CheckUri is an absolute http(s) URI.");
        }

        // The answer must depend on the person, and on the resource and the verb where the mapping has several of them.
        var template = options.CheckUri ?? string.Empty;
        if (!template.Contains("{subject}", StringComparison.Ordinal))
        {
            problems.Add($"{Prefix}:CheckUri has no {{subject}}: every person would get the same answer.");
        }

        if (options.Mapping.Select(static r => r.Resource).Distinct(StringComparer.Ordinal).Count() > 1 && !template.Contains("{resource}", StringComparison.Ordinal))
        {
            problems.Add($"{Prefix}:CheckUri has no {{resource}} for the mapping's several resources: they would get the same answer.");
        }

        if (options.Mapping.Select(static r => r.Verb).Distinct(StringComparer.Ordinal).Count() > 1 && !template.Contains("{verb}", StringComparison.Ordinal))
        {
            problems.Add($"{Prefix}:CheckUri has no {{verb}} for the mapping's several verbs: they would get the same answer.");
        }

        if (!options.AllowedPointer.StartsWith('/'))
        {
            problems.Add($"{Prefix}:AllowedPointer is a JSON Pointer.");
        }

        if (options.Timeout <= TimeSpan.Zero)
        {
            problems.Add($"{Prefix}:Timeout is positive.");
        }

        if (options.Mapping.Count == 0)
        {
            problems.Add($"{Prefix}:Mapping is empty: nobody would hold anything.");
        }

        for (var index = 0; index < options.Mapping.Count; index++)
        {
            var row = options.Mapping[index];
            var where = $"{Prefix}:Mapping:{index.ToString(CultureInfo.InvariantCulture)}";
            if (string.IsNullOrWhiteSpace(row.Resource) || string.IsNullOrWhiteSpace(row.Verb))
            {
                problems.Add($"{where} needs a Resource and a Verb.");
            }

            if (!row.IsHost && !string.Equals(row.Scope, "tenant", StringComparison.OrdinalIgnoreCase))
            {
                problems.Add($"{where}:Scope is tenant or host.");
            }

            foreach (var name in row.Grants)
            {
                var permission = catalog.FindPermission(name);
                var wanted = row.IsHost ? PermissionScope.Host : PermissionScope.Tenant;
                if (permission is null)
                {
                    problems.Add($"{where} grants \"{name}\", which no installed module declares.");
                }
                else if (permission.Scope != wanted)
                {
                    problems.Add($"{where} is a {(row.IsHost ? "host" : "tenant")} row but \"{name}\" is not a {(row.IsHost ? "host" : "tenant")} permission.");
                }
            }
        }

        return problems;
    }
}
