using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Outgoing;
using Eolent.Kernel.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Eolent.Kernel.Http;

/// <summary>
/// How a typed client authenticates its calls (hub plan <c>docs/plans/outgoing-client-auth.md</c>): the kernel reads the named settings for every request, in the tenant context of the call,
/// and adds the header only to requests to the client's own origin. A header the request already carries wins: the kernel then adds nothing under that name.
/// </summary>
public abstract record OutgoingAuthentication
{
    private protected OutgoingAuthentication()
    {
    }

    /// <summary>No credential (the default).</summary>
    public static OutgoingAuthentication None { get; } = new NoAuthentication();

    /// <summary>The value of the secret setting <paramref name="setting"/> as it is, in the header <paramref name="header"/>.</summary>
    public static OutgoingAuthentication ApiKeyHeader(string setting, string header = "X-Api-Key")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(setting);
        ArgumentException.ThrowIfNullOrWhiteSpace(header);
        return new ApiKeyHeaderAuthentication(header, setting);
    }

    /// <summary><c>Authorization: Bearer</c> with the value of the secret setting <paramref name="setting"/>.</summary>
    public static OutgoingAuthentication Bearer(string setting)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(setting);
        return new BearerAuthentication(setting);
    }

    /// <summary><c>Authorization: Basic</c> with the user of the setting <paramref name="userSetting"/> and the password of the secret setting <paramref name="passwordSetting"/>.</summary>
    public static OutgoingAuthentication Basic(string userSetting, string passwordSetting)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userSetting);
        ArgumentException.ThrowIfNullOrWhiteSpace(passwordSetting);
        return new BasicAuthentication(userSetting, passwordSetting);
    }

    /// <summary>The header this authentication sets, or null for <see cref="None"/>.</summary>
    internal abstract string? Header { get; }

    /// <summary>The settings it reads.</summary>
    internal abstract IReadOnlyList<string> Settings { get; }

    /// <summary>The header value made of the settings' values, in the order of <see cref="Settings"/>.</summary>
    internal abstract string Value(IReadOnlyList<string> values);

    private sealed record NoAuthentication : OutgoingAuthentication
    {
        internal override string? Header => null;

        internal override IReadOnlyList<string> Settings => [];

        internal override string Value(IReadOnlyList<string> values) => string.Empty;
    }

    private sealed record ApiKeyHeaderAuthentication(string HeaderName, string Setting) : OutgoingAuthentication
    {
        internal override string? Header => HeaderName;

        internal override IReadOnlyList<string> Settings => [Setting];

        internal override string Value(IReadOnlyList<string> values) => values[0];
    }

    private sealed record BearerAuthentication(string Setting) : OutgoingAuthentication
    {
        internal override string? Header => "Authorization";

        internal override IReadOnlyList<string> Settings => [Setting];

        internal override string Value(IReadOnlyList<string> values) => "Bearer " + values[0];
    }

    private sealed record BasicAuthentication(string UserSetting, string PasswordSetting) : OutgoingAuthentication
    {
        internal override string? Header => "Authorization";

        internal override IReadOnlyList<string> Settings => [UserSetting, PasswordSetting];

        internal override string Value(IReadOnlyList<string> values) => "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(values[0] + ":" + values[1]));
    }
}

/// <summary>
/// A setting that a client's authentication or one of its header settings names has no value: the call was not sent. An <see cref="OutgoingCallException"/> of the kind
/// <see cref="OutgoingCallFailureKind.NotConfigured"/>. The message names the setting, never a value.
/// </summary>
public sealed class OutgoingCredentialMissingException : OutgoingCallException
{
    /// <summary>Creates the exception for the client <paramref name="client"/> and the setting <paramref name="setting"/>.</summary>
    public OutgoingCredentialMissingException(string client, string setting)
        : this(client, setting, false)
    {
    }

    /// <summary>
    /// Creates the exception for the client <paramref name="client"/> and the setting <paramref name="setting"/>; <paramref name="tenantAddress"/> says that the tenant set the base
    /// address, so only the tenant's own value of the setting may go there (hub ADR 0022 decision 5).
    /// </summary>
    public OutgoingCredentialMissingException(string client, string setting, bool tenantAddress)
        : base(
            OutgoingCallFailureKind.NotConfigured,
            tenantAddress
                ? $"The base address of the client \"{client}\" is set by the tenant, so it gets only the tenant's own value of the setting \"{setting}\", and the tenant has none; the call was not sent."
                : $"The client \"{client}\" needs the setting \"{setting}\", which has no value; the call was not sent.",
            null,
            client)
    {
        Setting = setting;
    }

    /// <summary>Creates the exception with a message.</summary>
    public OutgoingCredentialMissingException(string message)
        : base(OutgoingCallFailureKind.NotConfigured, message)
    {
        Setting = string.Empty;
    }

    /// <summary>Creates the exception with a message and its cause.</summary>
    public OutgoingCredentialMissingException(string message, Exception innerException)
        : base(OutgoingCallFailureKind.NotConfigured, message, innerException)
    {
        Setting = string.Empty;
    }

    /// <summary>Creates the exception.</summary>
    public OutgoingCredentialMissingException()
        : this("A setting that an outgoing client needs has no value; the call was not sent.")
    {
    }

    /// <summary>The setting without a value.</summary>
    public string Setting { get; }
}

/// <summary>
/// Adds the client's authentication, fixed and conditional headers and header settings to a request (hub plan <c>docs/plans/outgoing-client-auth.md</c>): a header the request already carries wins; the
/// credential and the header settings go only to the origin (scheme, host and port) of the client's base address, and outside Development only over <c>https</c>.
/// </summary>
internal sealed partial class OutgoingCredentialsHandler(string client, EolentHttpClientOptions options, IServiceScopeFactory scopes, bool development, OtherOriginWarning warned, ILogger logger) : DelegatingHandler
{

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        foreach (var (name, value) in options.Headers)
        {
            if (!request.Headers.Contains(name))
            {
                request.Headers.TryAddWithoutValidation(name, value);
            }
        }

        var authHeader = options.Authentication.Header is { } header && !request.Headers.Contains(header) ? header : null;
        var settingHeaders = options.HeaderSettings.Select(static h => (Name: h.Key, Setting: h.Value, Optional: false))
            .Concat(options.OptionalHeaderSettings.Select(static h => (Name: h.Key, Setting: h.Value, Optional: true)))
            .Where(h => !request.Headers.Contains(h.Name))
            .ToList();
        var conditional = options.ConditionalHeaders.Where(h => !request.Headers.Contains(h.Header)).ToList();
        if (authHeader is null && settingHeaders.Count == 0 && conditional.Count == 0)
        {
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        await using var scope = scopes.CreateAsyncScope();
        var settings = scope.ServiceProvider.GetRequiredService<ISettings>();

        // A fixed value, like Headers: sent to any target, while its setting reads true for this call. A client registered before AddEolent was not checked at registration: here
        // a setting that is not a declared boolean stops the call as not configured, naming the setting.
        if (conditional.Count > 0 && scope.ServiceProvider.GetService<IModuleCatalog>() is { } catalog && ConditionalHeaderCheck.Problem(catalog, conditional) is { } problem)
        {
            throw new OutgoingCallException(OutgoingCallFailureKind.NotConfigured, $"The client \"{client}\": {problem} The call was not sent.", null, client);
        }

        foreach (var turnedOn in conditional)
        {
            if (await settings.GetAsync<bool>(turnedOn.WhenSetting, null, cancellationToken).ConfigureAwait(false))
            {
                request.Headers.TryAddWithoutValidation(turnedOn.Header, turnedOn.Value);
            }
        }

        if (authHeader is null && settingHeaders.Count == 0)
        {
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        var target = request.RequestUri!;
        var ownOrigin = await IsOwnOriginAsync(target, settings, cancellationToken).ConfigureAwait(false);
        if (!ownOrigin && (authHeader is not null || settingHeaders.Count > 0) && warned.First(client))
        {
            LogOtherOrigin(logger, client);
        }

        // A tenant that set the base address gets only its own credential there, never the deployment's (hub ADR 0022 decision 5).
        var tenantAddress = ownOrigin && await SetByTenantAsync(settings, options.BaseAddressSetting, cancellationToken).ConfigureAwait(false);
        var carriesCredential = false;
        // A header setting may hold a token whatever its declared type, so it is a credential: only to the base address's origin, the tenant's own value
        // on an address the tenant set, and outside Development only over https. A value every call needs that is not a credential belongs in Headers.
        // An optional one without a value (on a tenant's address: without the tenant's own value) is sent empty.
        foreach (var (name, setting, optional) in ownOrigin ? settingHeaders : [])
        {
            string value;
            if (optional)
            {
                value = tenantAddress && !await HasTenantsOwnAsync(settings, setting, cancellationToken).ConfigureAwait(false)
                    ? string.Empty
                    : await settings.GetAsync<string>(setting, null, cancellationToken).ConfigureAwait(false) ?? string.Empty;
            }
            else
            {
                if (tenantAddress)
                {
                    await RequireTenantsOwnAsync(settings, setting, cancellationToken).ConfigureAwait(false);
                }

                value = await RequireAsync(settings, setting, cancellationToken).ConfigureAwait(false);
            }

            request.Headers.TryAddWithoutValidation(name, value);
            carriesCredential |= value.Length > 0;
        }

        if (authHeader is not null && ownOrigin)
        {
            var values = new List<string>();
            foreach (var setting in options.Authentication.Settings)
            {
                // Every setting of the authentication is a credential, whatever its declared type (Basic's user is a plain string).
                if (tenantAddress)
                {
                    await RequireTenantsOwnAsync(settings, setting, cancellationToken).ConfigureAwait(false);
                }

                values.Add(await RequireAsync(settings, setting, cancellationToken).ConfigureAwait(false));
            }

            request.Headers.TryAddWithoutValidation(authHeader, options.Authentication.Value(values));
            carriesCredential = true;
        }

        if (carriesCredential && !development && !string.Equals(target.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new OutgoingAddressRefusedException($"The client \"{client}\" sends a credential only over https outside Development.");
        }

        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> IsOwnOriginAsync(Uri target, ISettings settings, CancellationToken cancellationToken)
    {
        Uri? root = options.BaseAddress;
        if (root is null && options.BaseAddressSetting is { } setting)
        {
            var value = await settings.GetAsync<string>(setting, null, cancellationToken).ConfigureAwait(false);
            Uri.TryCreate(value, UriKind.Absolute, out root);
        }

        return root is not null && target.IsAbsoluteUri && Uri.Compare(root, target, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;
    }

    // True when the tenant (or a user in it) set the base address setting, rather than the deployment.
    private static async Task<bool> SetByTenantAsync(ISettings settings, string? setting, CancellationToken cancellationToken)
    {
        if (setting is null)
        {
            return false;
        }

        foreach (var level in new[] { SettingLevel.User, SettingLevel.Tenant })
        {
            if (!string.IsNullOrWhiteSpace(await settings.GetStringAtLevelAsync(setting, level, null, cancellationToken).ConfigureAwait(false)))
            {
                return true;
            }
        }

        return false;
    }

    private async Task RequireTenantsOwnAsync(ISettings settings, string setting, CancellationToken cancellationToken)
    {
        if (!await HasTenantsOwnAsync(settings, setting, cancellationToken).ConfigureAwait(false))
        {
            throw new OutgoingCredentialMissingException(client, setting, true);
        }
    }

    private static async Task<bool> HasTenantsOwnAsync(ISettings settings, string setting, CancellationToken cancellationToken)
    {
        foreach (var level in new[] { SettingLevel.User, SettingLevel.Tenant })
        {
            if (!string.IsNullOrWhiteSpace(await settings.GetStringAtLevelAsync(setting, level, null, cancellationToken).ConfigureAwait(false)))
            {
                return true;
            }
        }

        return false;
    }

    private async Task<string> RequireAsync(ISettings settings, string setting, CancellationToken cancellationToken)
    {
        var value = await settings.GetAsync<string>(setting, null, cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(value) ? throw new OutgoingCredentialMissingException(client, setting) : value;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Outgoing client {Client} called an address outside its base address: its credential was not sent there")]
    private static partial void LogOtherOrigin(ILogger logger, string client);
}

/// <summary>Remembers which clients were already warned that a request went outside their base address.</summary>
internal sealed class OtherOriginWarning
{
    private readonly ConcurrentDictionary<string, bool> _warned = new(StringComparer.Ordinal);

    public bool First(string client) => _warned.TryAdd(client, true);
}
