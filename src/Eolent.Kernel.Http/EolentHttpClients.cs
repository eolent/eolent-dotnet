using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Outgoing;
using Eolent.Kernel.Settings;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly;

namespace Eolent.Kernel.Http;

/// <summary>How a typed client of an outside service behaves (docs/integrations.md).</summary>
public sealed class EolentHttpClientOptions
{
    /// <summary>The base address, when it is fixed. Prefer <see cref="BaseAddressSetting"/>, so a test or a staging deployment points the client elsewhere without a code change.</summary>
    public Uri? BaseAddress { get; set; }

    /// <summary>
    /// The name of a declared <c>string</c> setting that holds the base address; it is read for every request in the tenant context of the call. A request names a path relative to it.
    /// </summary>
    public string? BaseAddressSetting { get; set; }

    /// <summary>The time one attempt may take. Default 10 seconds.</summary>
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>The time a call may take with all its attempts and waits. Default 30 seconds.</summary>
    public TimeSpan TotalTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How many times a call that is safe to repeat is tried again after a transient failure (a timeout, a connection error, <c>408</c>, <c>429</c>, <c>5xx</c>). Only <c>GET</c>, <c>HEAD</c> and
    /// <c>OPTIONS</c> are repeated, and a request marked with <see cref="EolentHttpRequests.SetRetryable"/> (one that carries the service's own idempotency key). Default 2; zero turns retries off.
    /// </summary>
    public int MaxRetries { get; set; } = 2;

    /// <summary>The first wait before a retry; it doubles, with jitter. Default 500 ms.</summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>The ratio of failed calls in <see cref="BreakSampling"/> that opens the circuit, so a service that is down does not hold every caller for its whole timeout. Default 0.5.</summary>
    public double BreakFailureRatio { get; set; } = 0.5;

    /// <summary>The window over which failures are counted. Default 60 seconds.</summary>
    public TimeSpan BreakSampling { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>The fewest calls in the window before the circuit can open. Default 10.</summary>
    public int BreakMinimumCalls { get; set; } = 10;

    /// <summary>How long an open circuit refuses calls at once. Default 30 seconds.</summary>
    public TimeSpan BreakDuration { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Whether the client has a circuit breaker. Default true. Off for a client that calls many unrelated targets (the deliveries of webhook subscriptions), where one failing target must not
    /// open the circuit for all the others; such a caller keeps its own record of each target's failures.
    /// </summary>
    public bool CircuitBreaker { get; set; } = true;

    /// <summary>
    /// For a client whose target a tenant or an operator can set: every connection goes through the <see cref="OutgoingAddressGuard"/> (no internal addresses, the checked address is the
    /// one connected to, <c>https</c> outside Development) and redirects are never followed. Such a client never uses an HTTP proxy, since a proxy would resolve the name itself; when one is
    /// configured for a target it calls, a warning says so once.
    /// </summary>
    public bool CheckAddresses { get; set; }

    /// <summary>
    /// Private networks this client may reach although <see cref="CheckAddresses"/> refuses internal addresses (hub ADR 0025), as CIDR ranges; added to those of configuration
    /// <c>Eolent:OutgoingAddresses:Clients:&lt;name&gt;:AllowedNetworks</c>. Which networks a deployment has is the operator's knowledge, so prefer configuration. In code, set only fixed values,
    /// never one from a setting, an entity or a request. Needs <see cref="CheckAddresses"/>; the host does not start with an entry that is not allowed.
    /// </summary>
    public IList<string> AllowedNetworks { get; } = [];

    /// <summary>
    /// How the client authenticates (hub plan <c>docs/plans/outgoing-client-auth.md</c>): <see cref="OutgoingAuthentication.ApiKeyHeader"/>, <see cref="OutgoingAuthentication.Bearer"/> or
    /// <see cref="OutgoingAuthentication.Basic"/>, with the names of the settings that hold the credential, read for every request in the tenant context of the call. The credential goes
    /// only to the origin of the base address, and outside Development only over <c>https</c>; a request that carries the header itself keeps its own value. Needs a base address.
    /// </summary>
    public OutgoingAuthentication Authentication { get; set; } = OutgoingAuthentication.None;

    /// <summary>Headers every request gets, with fixed values set in code (never a secret). A header the request already carries wins.</summary>
    public IDictionary<string, string> Headers { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Headers every request gets, each with the value of a setting read for the request (header name to setting name). Sent only where the credential is (the origin of the base address), whatever the setting's type; a header the
    /// request already carries wins; a setting without a value stops the call with <see cref="OutgoingCredentialMissingException"/>. A header the service accepts empty is in <see cref="OptionalHeaderSettings"/>.
    /// </summary>
    public IDictionary<string, string> HeaderSettings { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Like <see cref="HeaderSettings"/> (header name to setting name, read for every request, sent only to the origin of the base address), except that a setting without a value sends the header
    /// empty instead of stopping the call. On a base address the tenant set, only the tenant's own value is sent; without one the header is empty.
    /// </summary>
    public IDictionary<string, string> OptionalHeaderSettings { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Fixed headers that a <c>boolean</c> setting turns on: each is sent, with its fixed value, on a request for which its setting reads true (read for every request, in the tenant context of the
    /// call), for example <c>Octo-Env: test</c> while a test-mode setting is true. Like <see cref="Headers"/>, never a secret, and a header the request already carries wins.
    /// </summary>
    public IList<ConditionalHeader> ConditionalHeaders { get; } = [];
}

/// <summary>A fixed header that is sent only while the <c>boolean</c> setting <paramref name="WhenSetting"/> is true (<see cref="EolentHttpClientOptions.ConditionalHeaders"/>).</summary>
/// <param name="Header">The header's name.</param>
/// <param name="Value">Its fixed value; never a secret.</param>
/// <param name="WhenSetting">The name of a declared <c>boolean</c> setting that turns the header on.</param>
public sealed record ConditionalHeader(string Header, string Value, string WhenSetting);

/// <summary>Marks requests for the clients of <see cref="EolentHttpClientServiceCollectionExtensions.AddEolentHttpClient{TClient, TImplementation}"/>.</summary>
public static class EolentHttpRequests
{
    internal static readonly HttpRequestOptionsKey<bool> Retryable = new("Eolent.Retryable");
    internal static readonly HttpRequestOptionsKey<int> Attempt = new("Eolent.Attempt");
    internal static readonly HttpRequestOptionsKey<string> Client = new("Eolent.Client");

    /// <summary>
    /// Allows the request to be repeated after a transient failure although its method is not safe: only when the request carries the outside service's own idempotency key (or the service
    /// documents the call as idempotent), so a repeat cannot create something twice.
    /// </summary>
    public static HttpRequestMessage SetRetryable(this HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Options.Set(Retryable, true);
        return request;
    }

    internal static bool IsRetryable(HttpRequestMessage? request)
        => request is not null
            && (request.Method == HttpMethod.Get || request.Method == HttpMethod.Head || request.Method == HttpMethod.Options
                || (request.Options.TryGetValue(Retryable, out var marked) && marked));
}

/// <summary>Registers typed HTTP clients for outside services the Eolent way (docs/integrations.md).</summary>
public static class EolentHttpClientServiceCollectionExtensions
{
    // The address a client without a fixed base address is given, so that requests may name relative paths; SettingBaseAddressHandler replaces it before the request leaves.
    internal static readonly Uri Placeholder = new("http://base-address-from-setting.invalid/");

    /// <summary>
    /// Registers an outgoing client that is not an HTTP client (the mail module's SMTP relay, ADR 0027) under <paramref name="name"/>, so that <c>Eolent:OutgoingAddresses:Clients:&lt;name&gt;:AllowedNetworks</c>
    /// may name it and <see cref="OutgoingAddressGuard.ForClient"/> finds its list. The code that connects checks every address with that guard itself.
    /// </summary>
    public static IServiceCollection AddEolentOutgoingClient(this IServiceCollection services, string name)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        services.AddEolentOutgoingAddresses();
        services.Configure<OutgoingAddressOptions>(addresses => addresses.RegisteredClients[name] = true);
        return services;
    }

    /// <summary>
    /// Adds a typed client <typeparamref name="TClient"/> under <paramref name="name"/> (a name of the client in logs and metrics, such as <c>Rates.Cnb</c>): the resilience pipeline of
    /// <see cref="EolentHttpClientOptions"/> (a total timeout, retries of safe calls, a circuit breaker, a timeout per attempt), one structured log line per attempt with no headers, no query and no
    /// body, the base address from a setting, and with <see cref="EolentHttpClientOptions.CheckAddresses"/> the check of the target address. The span of each call comes from the HTTP client
    /// instrumentation of OpenTelemetry when the host turns it on.
    /// <para>
    /// A call that fails throws <see cref="OutgoingCallException"/> with its <see cref="OutgoingCallException.Kind"/> (not configured, circuit open, no answer); the library's exception is inside it.
    /// An answer that is not a success is returned, as <see cref="HttpClient"/> does: <see cref="OutgoingResponses.EnsureSuccessOrThrowAsync"/> makes it the kind <see cref="OutgoingCallFailureKind.Refused"/>.
    /// The caller's own cancellation stays an <see cref="OperationCanceledException"/>.
    /// </para>
    /// </summary>
    public static IHttpClientBuilder AddEolentHttpClient<TClient, TImplementation>(this IServiceCollection services, string name, Action<EolentHttpClientOptions>? configure = null)
        where TClient : class
        where TImplementation : class, TClient
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var options = new EolentHttpClientOptions();
        configure?.Invoke(options);
        Validate(name, options);

        // AddEolent registers the catalog before the modules' ConfigureServices, so a client registered there (or after AddEolent) is checked against the declared settings now.
        if (services.LastOrDefault(static d => d.ServiceType == typeof(IModuleCatalog))?.ImplementationInstance is IModuleCatalog catalog
            && ConditionalHeaderCheck.Problem(catalog, options.ConditionalHeaders) is { } problem)
        {
            throw new ArgumentException($"The client \"{name}\": {problem}", nameof(configure));
        }
        services.AddEolentOutgoingAddresses();
        services.Configure<OutgoingAddressOptions>(addresses =>
        {
            addresses.RegisteredClients[name] = options.CheckAddresses;
            if (options.AllowedNetworks.Count > 0)
            {
                if (!addresses.Clients.TryGetValue(name, out var listed))
                {
                    addresses.Clients[name] = listed = new OutgoingClientAddressOptions();
                }

                foreach (var network in options.AllowedNetworks)
                {
                    listed.AllowedNetworks.Add(network);
                }
            }
        });

        var builder = services.AddHttpClient<TClient, TImplementation>(name, client =>
        {
            client.BaseAddress = options.BaseAddress ?? Placeholder;

            // The pipeline's own timeouts decide; HttpClient's default of 100 seconds must not cut a call that the pipeline still allows.
            client.Timeout = System.Threading.Timeout.InfiniteTimeSpan;
        });

        // The factory's default loggers write the request headers: an Authorization header or an API key would end up in the log.
        builder.RemoveAllLoggers();

        // Handlers run in the order they are added. First the one that names the client on the request and refuses a relative path without a base address.
        builder.AddHttpMessageHandler(() => new OutgoingFailureHandler(name, options.BaseAddress is not null || options.BaseAddressSetting is not null));

        // Then the base address, so the check of the scheme sees the real target.
        if (options.BaseAddressSetting is { } setting)
        {
            builder.AddHttpMessageHandler(provider => new SettingBaseAddressHandler(name, setting, provider.GetRequiredService<IServiceScopeFactory>()));
        }

        var credentialHeaders = options.HeaderSettings.Keys.Concat(options.OptionalHeaderSettings.Keys).Append(options.Authentication.Header).OfType<string>().ToArray();
        if (credentialHeaders.Length > 0 || options.Headers.Count > 0 || options.ConditionalHeaders.Count > 0)
        {
            services.TryAddSingleton<OtherOriginWarning>();

            // Should a host turn the factory's logging on again, these headers are redacted there.
            builder.RedactLoggedHeaders(credentialHeaders);
            builder.AddHttpMessageHandler(provider => new OutgoingCredentialsHandler(
                name,
                options,
                provider.GetRequiredService<IServiceScopeFactory>(),
                provider.GetService<IHostEnvironment>()?.IsDevelopment() == true,
                provider.GetRequiredService<OtherOriginWarning>(),
                provider.GetRequiredService<ILoggerFactory>().CreateLogger("Eolent.Http")));
        }

        if (options.CheckAddresses)
        {
            builder.ConfigurePrimaryHttpMessageHandler(provider => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,

                // Through a proxy the callback would check the proxy's address, and the proxy would resolve the target again.
                UseProxy = false,
                ConnectCallback = provider.GetRequiredService<OutgoingAddressGuard>().ForClient(name).ConnectAsync,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            });
            builder.AddHttpMessageHandler(provider => new SchemeCheckHandler(provider.GetRequiredService<OutgoingAddressGuard>().ForClient(name), provider.GetRequiredService<IgnoredProxyWarning>(), name));
        }
        else
        {
            builder.ConfigurePrimaryHttpMessageHandler(static () => new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(2) });
        }

        // The failures of the pipeline and the connection become one of the kinds here, just outside the pipeline: the handlers above read settings, and their failures are not the call's.
        builder.AddHttpMessageHandler(() => new ConnectionFailureHandler(name));
        builder.AddResilienceHandler("eolent", pipeline =>
        {
            pipeline.AddTimeout(options.TotalTimeout);
            if (options.MaxRetries > 0)
            {
                pipeline.AddRetry(new HttpRetryStrategyOptions
                {
                    MaxRetryAttempts = options.MaxRetries,
                    Delay = options.RetryDelay,
                    BackoffType = DelayBackoffType.Exponential,
                    UseJitter = true,
                    // A refused target stays refused: it is never tried again.
                    ShouldHandle = static args => ValueTask.FromResult(!IsRefusedAddress(args.Outcome.Exception) && EolentHttpRequests.IsRetryable(args.Context.GetRequestMessage()) && HttpClientResiliencePredicates.IsTransient(args.Outcome)),

                    // The attempt before the next one reached the service: when the circuit refuses the next attempt, the call ends with this outcome, not with CircuitOpen (ConnectionFailureHandler).
                    OnRetry = options.CircuitBreaker ? args => PreviousAttempt.Keep(args, options.AttemptTimeout) : null,
                });
            }

            if (options.CircuitBreaker)
            {
                pipeline.AddCircuitBreaker(new HttpCircuitBreakerStrategyOptions
                {
                    FailureRatio = options.BreakFailureRatio,
                    SamplingDuration = options.BreakSampling,
                    MinimumThroughput = options.BreakMinimumCalls,
                    BreakDuration = options.BreakDuration,

                    // A refused target is a decision about that one address, not a sign that the service is down: it never counts towards opening the circuit.
                    ShouldHandle = static args => ValueTask.FromResult(!IsRefusedAddress(args.Outcome.Exception) && HttpClientResiliencePredicates.IsTransient(args.Outcome)),
                });
            }

            pipeline.AddTimeout(options.AttemptTimeout);
        });

        // Inside the pipeline, so each attempt is one line.
        builder.AddHttpMessageHandler(provider => new EolentHttpLoggingHandler(name, provider.GetRequiredService<ILoggerFactory>().CreateLogger("Eolent.Http")));
        return builder;
    }

    /// <summary>
    /// Registers the <see cref="OutgoingAddressGuard"/> with the settings of <paramref name="configuration"/> (section <c>Eolent:OutgoingAddresses</c>: <c>Exempt</c>, <c>AllowHttp</c>,
    /// <c>Clients:&lt;name&gt;:AllowedNetworks</c>), and the start-up check that refuses an exemption in Production and a list of networks that is not allowed. <c>AddEolentHttpClient</c> registers the guard with no exemption when this is not called.
    /// </summary>
    public static IServiceCollection AddEolentOutgoingAddresses(this IServiceCollection services, IConfiguration? configuration = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (configuration is not null)
        {
            services.Configure<OutgoingAddressOptions>(configuration.GetSection("Eolent:OutgoingAddresses"));
        }
        else
        {
            // Without a configuration given here, the host's own IConfiguration is bound, so an exemption in Eolent:OutgoingAddresses is always seen (and refused in Production).
            services.AddOptions<OutgoingAddressOptions>().Configure<IServiceProvider>(static (options, provider) =>
            {
                if (provider.GetService<IConfiguration>() is { } hostConfiguration)
                {
                    hostConfiguration.GetSection("Eolent:OutgoingAddresses").Bind(options);
                }
            });
        }

        services.TryAddSingleton<IHostAddressResolver, DnsHostAddressResolver>();
        services.TryAddSingleton<OutgoingAddressGuard>();
        services.TryAddSingleton<IgnoredProxyWarning>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, OutgoingAddressStartupCheck>());
        return services;
    }

    // Refused by the scheme check, or by the guard at connection time (the connection's exception then holds it).
    private static bool IsRefusedAddress(Exception? exception) => exception is OutgoingAddressRefusedException || exception?.InnerException is OutgoingAddressRefusedException;

    private static void Validate(string name, EolentHttpClientOptions options)
    {
        if (options.AttemptTimeout <= TimeSpan.Zero || options.TotalTimeout < options.AttemptTimeout)
        {
            throw new ArgumentException($"The client \"{name}\" needs an attempt timeout above zero and a total timeout at least as long.", nameof(options));
        }

        if (options.MaxRetries < 0)
        {
            throw new ArgumentException($"The client \"{name}\" cannot have a negative number of retries.", nameof(options));
        }

        if (options.BaseAddress is not null && options.BaseAddressSetting is not null)
        {
            throw new ArgumentException($"The client \"{name}\" names both a fixed base address and a setting for it; choose one.", nameof(options));
        }

        ArgumentNullException.ThrowIfNull(options.Authentication);
        var headers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in options.Headers.Keys.Concat(options.HeaderSettings.Keys).Concat(options.OptionalHeaderSettings.Keys).Concat(options.ConditionalHeaders.Select(static h => h?.Header!)))
        {
            if (string.IsNullOrWhiteSpace(header) || !headers.Add(header))
            {
                throw new ArgumentException($"The client \"{name}\" names the header \"{header}\" twice, or one without a name, in Headers, HeaderSettings, OptionalHeaderSettings and ConditionalHeaders.", nameof(options));
            }
        }

        foreach (var conditional in options.ConditionalHeaders)
        {
            if (conditional.Value is null || string.IsNullOrWhiteSpace(conditional.WhenSetting))
            {
                throw new ArgumentException($"The conditional header \"{conditional.Header}\" of the client \"{name}\" needs a value and the name of the boolean setting that turns it on.", nameof(options));
            }
        }

        if ((options.Authentication.Header is not null || options.HeaderSettings.Count > 0 || options.OptionalHeaderSettings.Count > 0) && options.BaseAddress is null && options.BaseAddressSetting is null)
        {
            throw new ArgumentException($"The client \"{name}\" sends a credential or header settings, so it needs a base address (fixed or from a setting): a credential goes only to that origin.", nameof(options));
        }
    }
}

/// <summary>
/// Stops a Production host that exempts addresses from the check of outgoing addresses (spec/events.md section 9: a production deployment must not configure one), and any host whose lists of
/// private networks are not allowed (hub ADR 0025); logs each client that has a list.
/// </summary>
internal sealed partial class OutgoingAddressStartupCheck(IOptions<OutgoingAddressOptions> options, IHostEnvironment environment, ILoggerFactory? loggers = null) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (environment.IsProduction() && options.Value.Exempt.Count > 0)
        {
            throw new InvalidOperationException("Eolent:OutgoingAddresses:Exempt is for tests and development: a Production host does not start with an exempted address.");
        }

        var lists = OutgoingNetworks.Parse(options.Value);
        var logger = loggers?.CreateLogger("Eolent.Http");
        foreach (var (client, networks) in lists)
        {
            if (!options.Value.RegisteredClients.TryGetValue(client, out var checksAddresses))
            {
                throw new InvalidOperationException($"Eolent:OutgoingAddresses:Clients names \"{client}\" with AllowedNetworks, but no client of that name is registered with AddEolentHttpClient.");
            }

            if (!checksAddresses)
            {
                throw new InvalidOperationException($"The client \"{client}\" has AllowedNetworks but does not check addresses: set CheckAddresses, or remove the list.");
            }

            if (logger is not null)
            {
                LogAllowedNetworks(logger, client, string.Join(", ", networks));
            }
        }

        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Outgoing client {Client} may reach the private networks {Networks}")]
    private static partial void LogAllowedNetworks(ILogger logger, string client, string networks);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>Refuses an <c>http</c> target outside Development before any connection is made (the guard checks the addresses at connection time).</summary>
internal sealed class SchemeCheckHandler(OutgoingAddressGuard guard, IgnoredProxyWarning proxy, string client) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var check = await guard.CheckAsync(request.RequestUri!, cancellationToken).ConfigureAwait(false);
        if (!check.Allowed)
        {
            throw new OutgoingAddressRefusedException(check.Reason!);
        }

        proxy.Check(client, request.RequestUri!);
        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// Says once per client that the proxy of the process (<c>HTTP_PROXY</c>, <c>HTTPS_PROXY</c>, the system's settings) applies to a target but is not used, so an operator who expects it sees why
/// the call does not arrive. The proxy's address is not logged: it can hold a password.
/// </summary>
internal sealed partial class IgnoredProxyWarning(ILoggerFactory? loggers = null)
{
    private readonly ConcurrentDictionary<string, bool> _warned = new(StringComparer.Ordinal);

    public void Check(string client, Uri target)
    {
        var proxy = HttpClient.DefaultProxy;
        if (loggers is not null && !proxy.IsBypassed(target) && proxy.GetProxy(target) is { } via && via != target && _warned.TryAdd(client, true))
        {
            LogIgnored(loggers.CreateLogger("Eolent.Http"), client);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Outgoing client {Client} checks addresses, so it connects directly and does not use the configured HTTP proxy")]
    private static partial void LogIgnored(ILogger logger, string client);
}

/// <summary>Puts the base address of a setting in front of the request's relative path, read in the tenant context of the call.</summary>
internal sealed class SettingBaseAddressHandler(string client, string setting, IServiceScopeFactory scopes) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri is { } uri && uri.IsAbsoluteUri && uri.Host == EolentHttpClientServiceCollectionExtensions.Placeholder.Host)
        {
            string value;
            await using (var scope = scopes.CreateAsyncScope())
            {
                value = await scope.ServiceProvider.GetRequiredService<ISettings>().GetAsync<string>(setting, null, cancellationToken).ConfigureAwait(false);
            }

            if (string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(value.EndsWith('/') ? value : value + "/", UriKind.Absolute, out var root))
            {
                throw new OutgoingCallException(OutgoingCallFailureKind.NotConfigured, $"The setting \"{setting}\" does not hold an absolute address; the call was not sent.", null, client);
            }

            request.RequestUri = new Uri(root, uri.PathAndQuery.TrimStart('/'));
        }

        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>One structured line per attempt: the client, the method, the path without its query, the status or the failure, the duration and the attempt. Never a header or a body.</summary>
internal sealed partial class EolentHttpLoggingHandler(string client, ILogger logger) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var attempt = request.Options.TryGetValue(EolentHttpRequests.Attempt, out var previous) ? previous + 1 : 1;
        request.Options.Set(EolentHttpRequests.Attempt, attempt);
        var path = request.RequestUri is { IsAbsoluteUri: true } uri ? uri.AbsolutePath : request.RequestUri?.OriginalString.Split('?')[0] ?? string.Empty;
        var started = Stopwatch.GetTimestamp();
        try
        {
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            LogCall(logger, client, request.Method.Method, path, (int)response.StatusCode, elapsed, attempt);
            return response;
        }
        catch (Exception exception)
        {
            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var failure = exception.GetType().Name;
            LogFailure(logger, client, request.Method.Method, path, failure, elapsed, attempt);
            throw;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Outgoing call {Client} {Method} {Path} answered {Status} in {DurationMs} ms (attempt {Attempt})")]
    private static partial void LogCall(ILogger logger, string client, string method, string path, int status, double durationMs, int attempt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Outgoing call {Client} {Method} {Path} failed with {Failure} after {DurationMs} ms (attempt {Attempt})")]
    private static partial void LogFailure(ILogger logger, string client, string method, string path, string failure, double durationMs, int attempt);
}

/// <summary>A conditional header names a setting that must be a declared <c>boolean</c>.</summary>
internal static class ConditionalHeaderCheck
{
    /// <summary>What is wrong with the settings of <paramref name="headers"/>, naming the setting; null when they are all declared booleans.</summary>
    public static string? Problem(IModuleCatalog catalog, IEnumerable<ConditionalHeader> headers)
    {
        foreach (var header in headers)
        {
            var setting = catalog.Manifests.SelectMany(static m => m.Settings).FirstOrDefault(s => s.Name == header.WhenSetting);
            if (setting is null)
            {
                return $"the conditional header \"{header.Header}\" names the setting \"{header.WhenSetting}\", which no installed module declares.";
            }

            if (setting.ValueType != ManifestValueType.Boolean)
            {
                return $"the conditional header \"{header.Header}\" names the setting \"{header.WhenSetting}\", which is not a boolean setting.";
            }
        }

        return null;
    }
}
