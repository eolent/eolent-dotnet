using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Data;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Eolent.Settings.Application;
using Eolent.Settings.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eolent.Settings.Infrastructure;

/// <summary>
/// The <see cref="ISettingStore"/> over the application's database. A write is saved at once, through the unit of work of the scope (so the change and its audit entry are one transaction: anything else
/// the scope has changed is saved with it), and audited as an <c>update</c> of the setting with one change at <c>/value</c>, redacted for a secret (spec/settings.md section 3, ADR 0020).
/// Tenant and user values are read and written in the tenant they belong to, whatever the current tenant is.
/// </summary>
public sealed class EfSettingStore : ISettingStore
{
    private const string Module = "settings";
    private const string ValuePath = "/value";
    private readonly EolentDbContext _context;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IModuleCatalog _modules;
    private readonly IIdGenerator _ids;
    private readonly TimeProvider _time;
    private readonly IAuditTrail? _audit;

    /// <summary>Creates the store.</summary>
    public EfSettingStore(EolentDbContext context, IUnitOfWork unitOfWork, IModuleCatalog modules, IIdGenerator ids, TimeProvider time, IAuditTrail? audit = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(unitOfWork);
        ArgumentNullException.ThrowIfNull(modules);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(time);
        _context = context;
        _unitOfWork = unitOfWork;
        _modules = modules;
        _ids = ids;
        _time = time;
        _audit = audit;
    }

    /// <inheritdoc />
    public async Task<JsonElement?> GetAsync(string name, SettingLevel level, Guid? tenantId, Guid? userId, CancellationToken cancellationToken)
        => (await GetEntryAsync(name, level, tenantId, userId, cancellationToken).ConfigureAwait(false))?.Value;

    /// <inheritdoc />
    public async Task<SettingEntry?> GetEntryAsync(string name, SettingLevel level, Guid? tenantId, Guid? userId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (level == SettingLevel.Global)
        {
            var row = await _context.Set<HostSettingValue>().AsNoTracking().FirstOrDefaultAsync(v => v.Name == name, cancellationToken).ConfigureAwait(false);
            return row is null ? null : Entry(row.Value, row.UpdatedAt);
        }

        using (AmbientTenantContext.Use(Tenant(tenantId)))
        {
            var user = User(level, userId);
            var row = await _context.Set<SettingValue>().AsNoTracking().FirstOrDefaultAsync(v => v.Name == name && v.UserId == user, cancellationToken).ConfigureAwait(false);
            return row is null ? null : Entry(row.Value, row.UpdatedAt);
        }
    }

    /// <inheritdoc />
    public async Task SetAsync(string name, SettingLevel level, Guid? tenantId, Guid? userId, JsonElement value, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        var text = value.GetRawText();
        var now = _time.GetUtcNow();
        if (level == SettingLevel.Global)
        {
            var row = await _context.Set<HostSettingValue>().FirstOrDefaultAsync(v => v.Name == name, cancellationToken).ConfigureAwait(false);
            var old = row?.Value;
            if (row is null)
            {
                _context.Set<HostSettingValue>().Add(new HostSettingValue { Id = _ids.NewId(), Name = name, Value = text, UpdatedAt = now });
            }
            else
            {
                row.Value = text;
                row.UpdatedAt = now;
            }

            Audit("HostSettingValue", name, old, text);
            await _unitOfWork.CommitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        using (AmbientTenantContext.Use(Tenant(tenantId)))
        {
            var user = User(level, userId);
            var row = await _context.Set<SettingValue>().FirstOrDefaultAsync(v => v.Name == name && v.UserId == user, cancellationToken).ConfigureAwait(false);
            var old = row?.Value;
            if (row is null)
            {
                _context.Set<SettingValue>().Add(new SettingValue { Id = _ids.NewId(), Name = name, UserId = user, Value = text, UpdatedAt = now });
            }
            else
            {
                row.Value = text;
                row.UpdatedAt = now;
            }

            Audit("SettingValue", name, old, text);
            await _unitOfWork.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task RemoveAsync(string name, SettingLevel level, Guid? tenantId, Guid? userId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (level == SettingLevel.Global)
        {
            var row = await _context.Set<HostSettingValue>().FirstOrDefaultAsync(v => v.Name == name, cancellationToken).ConfigureAwait(false);
            if (row is null)
            {
                return;
            }

            _context.Set<HostSettingValue>().Remove(row);
            Audit("HostSettingValue", name, row.Value, null);
            await _unitOfWork.CommitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        using (AmbientTenantContext.Use(Tenant(tenantId)))
        {
            var user = User(level, userId);
            var row = await _context.Set<SettingValue>().FirstOrDefaultAsync(v => v.Name == name && v.UserId == user, cancellationToken).ConfigureAwait(false);
            if (row is null)
            {
                return;
            }

            _context.Set<SettingValue>().Remove(row);
            Audit("SettingValue", name, row.Value, null);
            await _unitOfWork.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static SettingEntry Entry(string text, DateTimeOffset updatedAt)
    {
        using var document = JsonDocument.Parse(text);
        return new SettingEntry(document.RootElement.Clone(), updatedAt);
    }

    private static Guid Tenant(Guid? tenantId) => tenantId ?? throw new TenantRequiredException("A tenant or user setting value needs the tenant it belongs to.");

    private static Guid User(SettingLevel level, Guid? userId)
        => level == SettingLevel.User ? userId ?? throw new ArgumentNullException(nameof(userId), "A user's setting value needs the user it belongs to.") : Guid.Empty;

    // One change at /value: redacted for a secret, whatever the setting is called (ADR 0020 decision 4); for any other setting the old and the new value.
    private void Audit(string entity, string name, string? before, string? after)
    {
        if (_audit is null)
        {
            return;
        }

        var secret = _modules.Manifests.SelectMany(static m => m.Settings).Any(s => s.Name == name && s.ValueType == ManifestValueType.Secret);
        AuditChange change;
        if (secret)
        {
            change = AuditChange.Secret(ValuePath);
        }
        else if (before is null)
        {
            change = AuditChange.Created(ValuePath, JsonNode.Parse(after!));
        }
        else if (after is null)
        {
            change = AuditChange.Removed(ValuePath, JsonNode.Parse(before));
        }
        else
        {
            change = AuditChange.Changed(ValuePath, JsonNode.Parse(before), JsonNode.Parse(after));
        }

        _audit.RecordUpdate(Module, entity, name, [change]);
    }
}

/// <summary>Re-encrypts stored secret values whose key is no longer the current one (<see cref="ReencryptSecretsJob"/>).</summary>
public sealed class EfSecretReencryption : ISecretReencryption
{
    private readonly EolentDbContext _context;
    private readonly IModuleCatalog _modules;
    private readonly ISecretProtector? _protector;
    private readonly IReadOnlyList<SecretColumn> _columns;
    private readonly RecordSecret? _records;
    private readonly ILogger<SecretColumnRows>? _logger;

    /// <summary>Creates the service.</summary>
    public EfSecretReencryption(EolentDbContext context, IModuleCatalog modules, ISecretProtector? protector = null, IEnumerable<SecretColumn>? columns = null, RecordSecret? records = null, ILogger<SecretColumnRows>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(modules);
        _context = context;
        _modules = modules;
        _protector = protector;
        _columns = [.. columns ?? []];
        _records = records;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<ReencryptionResult> ReencryptColumnsAsync(bool host, int batchSize, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        var columns = _columns.Where(c => c.TenantScoped != host).ToList();
        if (columns.Count == 0 || _records is null)
        {
            return new ReencryptionResult(0, 0, false);
        }

        var rows = new SecretColumnRows(_context, _records, _logger ?? NullLogger<SecretColumnRows>.Instance);
        var rewritten = 0;
        var unreadable = 0;
        var failed = new List<(SecretColumn Column, Exception Exception)>();
        foreach (var column in columns)
        {
            try
            {
                var result = await rows.ReencryptAsync(column, batchSize, cancellationToken).ConfigureAwait(false);
                rewritten += result.Rewritten;
                unreadable += result.Unreadable;
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                // One column that cannot be walked (a registration that disagrees with the model, a table that is missing) must not keep the others on their old key; the run still fails below.
                failed.Add((column, exception));
                _context.ChangeTracker.Clear();
            }
        }

        if (failed.Count > 0)
        {
            throw new InvalidOperationException(
                "Secret columns could not be re-encrypted: " + string.Join(", ", failed.Select(static f => $"{f.Column.Module}.{f.Column.Entity}.{f.Column.Property}")) + ".",
                new AggregateException(failed.Select(static f => f.Exception)));
        }

        return new ReencryptionResult(rewritten, unreadable, false);
    }

    /// <inheritdoc />
    public async Task<ReencryptionResult> ReencryptAsync(bool host, int batchSize, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        var secrets = _modules.Manifests.SelectMany(static m => m.Settings).Where(static s => s.ValueType == ManifestValueType.Secret).Select(static s => s.Name).ToList();
        if (secrets.Count == 0 || _protector is null)
        {
            return new ReencryptionResult(0, 0, false);
        }

        // The rows are read in id order and only rewritten, never added or removed, so a round that stops at the batch size goes on after the last id next time. A row is not audited: the value is the same.
        var rewritten = 0;
        var unreadable = 0;
        if (host)
        {
            foreach (var row in await _context.Set<HostSettingValue>().Where(v => secrets.Contains(v.Name)).OrderBy(static v => v.Id).ToListAsync(cancellationToken).ConfigureAwait(false))
            {
                (row.Value, var changed, var bad) = Again(row.Name, row.Value);
                rewritten += changed ? 1 : 0;
                unreadable += bad ? 1 : 0;
                if (rewritten >= batchSize)
                {
                    break;
                }
            }
        }
        else
        {
            foreach (var row in await _context.Set<SettingValue>().Where(v => secrets.Contains(v.Name)).OrderBy(static v => v.Id).ToListAsync(cancellationToken).ConfigureAwait(false))
            {
                (row.Value, var changed, var bad) = Again(row.Name, row.Value);
                rewritten += changed ? 1 : 0;
                unreadable += bad ? 1 : 0;
                if (rewritten >= batchSize)
                {
                    break;
                }
            }
        }

        if (rewritten > 0)
        {
            await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        return new ReencryptionResult(rewritten, unreadable, rewritten >= batchSize);
    }

    private (string Value, bool Changed, bool Unreadable) Again(string name, string stored)
    {
        using var document = JsonDocument.Parse(stored);
        if (document.RootElement.ValueKind != JsonValueKind.String || document.RootElement.GetString() is not { } text)
        {
            return (stored, false, true);
        }

        var purpose = SecretPurposes.Setting(name);
        if (!_protector!.TryUnprotect(purpose, text, out var plain, out var again))
        {
            return (stored, false, true);
        }

        return again ? (JsonSerializer.Serialize(_protector.Protect(purpose, plain)), true, false) : (stored, false, false);
    }
}
