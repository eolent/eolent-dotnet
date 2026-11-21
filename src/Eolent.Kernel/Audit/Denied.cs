using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Events;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Outbox;
using Microsoft.Extensions.Logging;

namespace Eolent.Kernel.Audit;

/// <summary>Writes events to the outbox in a transaction of their own, apart from any unit of work: for audit entries that have no change to commit with.</summary>
public interface IOutboxWriter
{
    /// <summary>Saves <paramref name="envelopes"/> to the outbox so the dispatcher delivers them. Throws when they could not be saved.</summary>
    Task WriteAsync(IReadOnlyList<EventEnvelope> envelopes, CancellationToken cancellationToken);
}

/// <summary>A request that was refused for want of a permission or an enabled feature.</summary>
/// <param name="Caller">The caller.</param>
/// <param name="TenantId">The resolved tenant; null for an operation that has none.</param>
/// <param name="OperationId">The <c>operationId</c> of the endpoint, when it has one.</param>
/// <param name="HttpMethod">The HTTP method, which gives the kind of the attempted operation.</param>
/// <param name="Path">The request path, for recognising a custom action (<c>/actions/</c>).</param>
public sealed record DeniedAttempt(Caller Caller, Guid? TenantId, string? OperationId, string HttpMethod, string Path);

/// <summary>Records the denied attempts of spec/audit.md section 1. Best effort: it never throws, so recording never changes the response.</summary>
public interface IDeniedAuditRecorder
{
    /// <summary>Records the attempt, or counts it when the actor is over the rate limit.</summary>
    Task RecordAsync(DeniedAttempt attempt, CancellationToken cancellationToken);
}

/// <summary>
/// The rate limit of denied entries (spec/audit.md section 1): at most <see cref="AuditOptions.DeniedPerMinute"/> entries per actor per minute across all tenants; further attempts are
/// counted. When the window has ended, the actor's next denied attempt first gets one summary entry for the old window (the tenant, kind and operation of the last attempt that was not recorded,
/// and the number that were not), then starts a new window. There is no timer: a count that no later attempt closes is lost, which the specification allows.
/// </summary>
public sealed class DeniedAuditLimiter
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    // A window that nobody closed is forgotten after this long, so a one-off burst by many actors never keeps memory.
    private static readonly TimeSpan Forget = TimeSpan.FromMinutes(15);

    private readonly object _gate = new();
    private readonly Dictionary<Guid, State> _states = [];
    private readonly AuditOptions _options;
    private DateTimeOffset _nextSweep = DateTimeOffset.MinValue;

    /// <summary>Creates the limiter.</summary>
    public DeniedAuditLimiter(AuditOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    /// <summary>What to publish for an attempt: the summary of the window that ended, and whether this attempt gets its own entry.</summary>
    /// <param name="Record">True when the attempt is recorded; false when it is only counted.</param>
    /// <param name="Summary">The summary of a window that ended with attempts that were not recorded, or null.</param>
    public sealed record Decision(bool Record, Suppressed? Summary);

    /// <summary>The attempts of a window that were counted and not recorded.</summary>
    /// <param name="Caller">The actor.</param>
    /// <param name="Count">How many.</param>
    /// <param name="TenantId">The tenant of the last one.</param>
    /// <param name="Kind">The kind of the last one.</param>
    /// <param name="OperationId">The operation of the last one.</param>
    /// <param name="ResourceType">The entity of the last one's operation.</param>
    public sealed record Suppressed(Caller Caller, int Count, Guid? TenantId, AuditKind Kind, string? OperationId, string? ResourceType);

    /// <summary>Counts an attempt by <paramref name="caller"/> at <paramref name="now"/> and says what to publish.</summary>
    public Decision Admit(Caller caller, Guid? tenantId, AuditKind kind, string? operationId, string? resourceType, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(caller);
        lock (_gate)
        {
            SweepIfDue(now);
            Suppressed? summary = null;
            if (_states.TryGetValue(caller.Id, out var state) && now >= state.WindowStart + Window)
            {
                if (state.Count > 0)
                {
                    summary = new Suppressed(state.Caller, state.Count, state.TenantId, state.Kind, state.OperationId, state.ResourceType);
                }

                _states.Remove(caller.Id);
                state = null;
            }

            state ??= _states[caller.Id] = new State { WindowStart = now, Caller = caller };
            if (state.Recorded < _options.DeniedPerMinute)
            {
                state.Recorded++;
                return new Decision(true, summary);
            }

            state.Count++;
            (state.Caller, state.TenantId, state.Kind, state.OperationId, state.ResourceType) = (caller, tenantId, kind, operationId, resourceType);
            return new Decision(false, summary);
        }
    }

    private void SweepIfDue(DateTimeOffset now)
    {
        if (now < _nextSweep)
        {
            return;
        }

        _nextSweep = now + Window;
        foreach (var (actor, state) in _states.ToArray())
        {
            if (now >= state.WindowStart + Forget || (now >= state.WindowStart + Window && state.Count == 0))
            {
                _states.Remove(actor);
            }
        }
    }

    private sealed class State
    {
        public required DateTimeOffset WindowStart { get; init; }

        public int Recorded { get; set; }

        public int Count { get; set; }

        public required Caller Caller { get; set; }

        public Guid? TenantId { get; set; }

        public AuditKind Kind { get; set; }

        public string? OperationId { get; set; }

        public string? ResourceType { get; set; }
    }
}

/// <summary>The tenant a refused host principal named: by id (header) or by the label of the host name.</summary>
/// <param name="TenantId">The id from the header, when given.</param>
/// <param name="Slug">The slug from the host name, when given.</param>
public sealed record NamedTenant(Guid? TenantId, string? Slug);

/// <summary>Records tenant switches of host principals (spec/audit.md section 1).</summary>
public interface ITenantSwitchAuditor
{
    /// <summary>
    /// Records an accepted switch durably, in a transaction of its own, and returns only when it is saved. Throws when it cannot be saved: the request must then fail with <c>503 Eolent.Unavailable</c>,
    /// because operator access to a tenant is never allowed to go unrecorded.
    /// </summary>
    Task RecordAcceptedAsync(Caller host, Guid tenantId, string? operationId, CancellationToken cancellationToken);

    /// <summary>
    /// Records a refused switch (a host principal named a tenant without the switching permission). Best effort and never throws. It looks the named tenant up, so call it after the response has been
    /// sent: the entry's tenant is the named tenant when it exists and none when it does not, and the response must not depend on which.
    /// </summary>
    Task RecordRefusedAsync(Caller host, NamedTenant named, string? operationId, CancellationToken cancellationToken);
}

/// <inheritdoc />
public sealed partial class TenantSwitchAuditor : ITenantSwitchAuditor
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(3);

    private readonly AuditEntryFactory _factory;
    private readonly IOutboxWriter _writer;
    private readonly DeniedAuditLimiter _limiter;
    private readonly Tenants.ITenantDirectory _directory;
    private readonly TimeProvider _time;
    private readonly ILogger<TenantSwitchAuditor> _logger;

    /// <summary>Creates the auditor.</summary>
    public TenantSwitchAuditor(AuditEntryFactory factory, IOutboxWriter writer, DeniedAuditLimiter limiter, Tenants.ITenantDirectory directory, TimeProvider time, ILogger<TenantSwitchAuditor> logger)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(limiter);
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _factory = factory;
        _writer = writer;
        _limiter = limiter;
        _directory = directory;
        _time = time;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task RecordAcceptedAsync(Caller host, Guid tenantId, string? operationId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(host);
        await _writer.WriteAsync([_factory.CreateTenantSwitch(host, tenantId, operationId)], cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task RecordRefusedAsync(Caller host, NamedTenant named, string? operationId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(named);
        try
        {
            using var budget = new CancellationTokenSource(Budget);

            // The entry belongs to the tenant that was named, if there is one: its administrators see that a host principal tried to enter and was refused. A name that matches no tenant is a host entry,
            // so the entry reveals nothing about a tenant that does not exist.
            var found = named.TenantId is { } id
                ? await _directory.FindByIdAsync(id, budget.Token).ConfigureAwait(false)
                : named.Slug is { } slug ? await _directory.FindBySlugAsync(slug, budget.Token).ConfigureAwait(false) : null;
            var decision = _limiter.Admit(host, found?.Id, AuditKind.TenantSwitch, operationId, null, _time.GetUtcNow());
            var envelopes = new List<EventEnvelope>(2);
            if (decision.Summary is { } summary)
            {
                envelopes.Add(_factory.CreateDenied(summary.Caller, summary.TenantId, summary.Kind, summary.OperationId, null, summary.Count));
            }

            if (decision.Record)
            {
                envelopes.Add(_factory.CreateDenied(host, found?.Id, AuditKind.TenantSwitch, operationId, null));
            }

            if (envelopes.Count > 0)
            {
                await _writer.WriteAsync(envelopes, budget.Token).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            LogLost(exception);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The audit entry of a refused tenant switch could not be recorded")]
    private partial void LogLost(Exception exception);
}

/// <inheritdoc />
public sealed partial class DeniedAuditRecorder : IDeniedAuditRecorder
{
    // A refusal is answered at once: the audit write gets this long.
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(3);

    private readonly IModuleCatalog _catalog;
    private readonly AuditEntryFactory _factory;
    private readonly DeniedAuditLimiter _limiter;
    private readonly IOutboxWriter _writer;
    private readonly TimeProvider _time;
    private readonly ILogger<DeniedAuditRecorder> _logger;

    /// <summary>Creates the recorder.</summary>
    public DeniedAuditRecorder(IModuleCatalog catalog, AuditEntryFactory factory, DeniedAuditLimiter limiter, IOutboxWriter writer, TimeProvider time, ILogger<DeniedAuditRecorder> logger)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(limiter);
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _catalog = catalog;
        _factory = factory;
        _limiter = limiter;
        _writer = writer;
        _time = time;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task RecordAsync(DeniedAttempt attempt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        try
        {
            var kind = KindOf(attempt.HttpMethod, attempt.Path);
            var resourceType = ResourceTypeOf(attempt.OperationId);
            var decision = _limiter.Admit(attempt.Caller, attempt.TenantId, kind, attempt.OperationId, resourceType, _time.GetUtcNow());
            var envelopes = new List<EventEnvelope>(2);
            if (decision.Summary is { } summary)
            {
                envelopes.Add(_factory.CreateDenied(summary.Caller, summary.TenantId, summary.Kind, summary.OperationId, null, summary.Count));
            }

            if (decision.Record)
            {
                envelopes.Add(_factory.CreateDenied(attempt.Caller, attempt.TenantId, kind, attempt.OperationId, resourceType));
            }

            if (envelopes.Count > 0)
            {
                // The request may already be aborted by the client; the entry of the refusal is still written, within its own budget.
                using var budget = new CancellationTokenSource(Budget);
                await _writer.WriteAsync(envelopes, budget.Token).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Best effort (spec/audit.md section 1): a refusal is answered as it would be without auditing, and a lost entry is logged.
            LogLost(exception, attempt.OperationId ?? attempt.Path);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The audit entry of a denied attempt on {Operation} could not be recorded")]
    private partial void LogLost(Exception exception, string operation);

    private static AuditKind KindOf(string method, string path) => method.ToUpperInvariant() switch
    {
        "GET" or "HEAD" => AuditKind.Read,
        "POST" when path.Contains("/actions/", StringComparison.Ordinal) => AuditKind.Action,
        "POST" => AuditKind.Create,
        "PUT" or "PATCH" => AuditKind.Update,
        "DELETE" => AuditKind.Delete,
        _ => AuditKind.Action,
    };

    // The entity the operation names, as module.Entity; nothing for an operation that names none. Looked up in a table built once, because a refused request can be repeated in a loop.
    private string? ResourceTypeOf(string? operationId)
        => operationId is not null && ResourceTypes(_catalog).TryGetValue(operationId, out var type) ? type : null;

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IModuleCatalog, Dictionary<string, string?>> Tables = [];

    private static Dictionary<string, string?> ResourceTypes(IModuleCatalog catalog)
        => Tables.GetValue(catalog, static c => c.Manifests
            .SelectMany(static m => m.Operations.Select(o => (o.OperationId, Type: o.Entity is { } e ? Manifests.ManifestNaming.PascalModule(m.Name) + "." + e : null)))
            .GroupBy(static p => p.OperationId, StringComparer.Ordinal)
            .ToDictionary(static g => g.Key, static g => g.First().Type, StringComparer.Ordinal));
}

/// <summary>
/// Records the actions of spec/audit.md section 1: a custom action, or another mutating operation that changes no field of the entity itself, on an entity whose manifest has <c>auditing</c>. The entry
/// has <c>kind</c> <c>action</c> and the <c>action</c> name, and it is added to the outbox of the current unit of work, so it is committed with the changes of the action or not at all: an action that fails
/// before its commit leaves no entry.
/// </summary>
public interface IAuditTrail
{
    /// <summary>
    /// Adds the entry of <paramref name="action"/> on the entity <paramref name="entity"/> of <paramref name="moduleName"/>; nothing when the entity's manifest turns auditing off. <paramref name="action"/> is the
    /// action name as in its path (<c>deactivate</c>), or the <c>operationId</c> of another mutating operation. The entry is saved when the unit of work commits.
    /// </summary>
    /// <exception cref="ArgumentException">The module or entity is not declared, or the action name is not a name.</exception>
    void RecordAction(string moduleName, string entity, string? resourceId, string action);
}

/// <inheritdoc />
public sealed class AuditTrail : IAuditTrail
{
    private readonly IModuleCatalog _catalog;
    private readonly AuditEntryFactory _factory;
    private readonly IOutbox _outbox;
    private readonly Tenants.ITenantContext _tenant;

    /// <summary>Creates the trail.</summary>
    public AuditTrail(IModuleCatalog catalog, AuditEntryFactory factory, IOutbox outbox, Tenants.ITenantContext tenant)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(tenant);
        _catalog = catalog;
        _factory = factory;
        _outbox = outbox;
        _tenant = tenant;
    }

    /// <inheritdoc />
    public void RecordAction(string moduleName, string entity, string? resourceId, string action)
    {
        ArgumentException.ThrowIfNullOrEmpty(moduleName);
        ArgumentException.ThrowIfNullOrEmpty(entity);
        ArgumentException.ThrowIfNullOrEmpty(action);
        if (action.Length > 100 || !action.All(static c => char.IsAsciiLetterOrDigit(c) || c == '-'))
        {
            throw new ArgumentException($"\"{action}\" is not an action name: letters, digits and hyphens, at most 100 characters.", nameof(action));
        }

        var manifest = _catalog.Find(moduleName) ?? throw new ArgumentException($"The module \"{moduleName}\" is not installed.", nameof(moduleName));
        var declared = manifest.Entities.FirstOrDefault(e => e.Name == entity) ?? throw new ArgumentException($"The module \"{moduleName}\" declares no entity \"{entity}\".", nameof(entity));
        if (!declared.Auditing)
        {
            return;
        }

        if (resourceId is { Length: > AuditLimits.ResourceId })
        {
            resourceId = null;
        }

        var tenantId = declared.Tenancy == Manifests.Tenancy.TenantScoped ? _tenant.RequireTenantId() : (Guid?)null;
        _outbox.Add(_factory.CreateChange(AuditKind.Action, Manifests.ManifestNaming.PascalModule(manifest.Name) + "." + entity, resourceId, tenantId, [], action));
    }
}
