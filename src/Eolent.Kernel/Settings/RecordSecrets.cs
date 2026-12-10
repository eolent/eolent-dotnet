using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Eolent.Kernel.Settings;

/// <summary>
/// A column that holds a protected secret of a record (spec/settings.md section 2a, ADR 0026). A module registers each with <see cref="RecordSecretServiceCollectionExtensions.AddEolentSecretColumn"/>;
/// the re-encryption jobs of the settings module rewrite the values whose key is old, so an old key of the key ring can be removed, and <see cref="RecordSecret"/> takes its purpose from it.
/// </summary>
/// <param name="Module">The module's name as in its manifest, for example <c>webhooks</c>.</param>
/// <param name="Entity">The entity's name as in the manifest.</param>
/// <param name="Property">The name of the property of the mapped class that holds the protected text. Its type is <see cref="string"/>.</param>
/// <param name="Table">The table the entity is mapped to.</param>
/// <param name="IdColumn">The column of the record's id, a <see cref="Guid"/>.</param>
/// <param name="TenantScoped">True for a tenant's rows (re-encrypted by the per-tenant job), false for host rows.</param>
/// <param name="LegacyPurposes">Purposes the column was written under before, tried in order when the record purpose cannot read a value; a value read under one is rewritten under the record purpose.</param>
public sealed record SecretColumn(string Module, string Entity, string Property, string Table, string IdColumn, bool TenantScoped, IReadOnlyList<string>? LegacyPurposes = null)
{
    /// <summary>The purpose of the value of the record <paramref name="id"/>.</summary>
    public string PurposeFor(Guid id) => SecretPurposes.Record(Module, Entity, Property, id);
}

/// <summary>What <see cref="RecordSecret.Read"/> found in a readable value.</summary>
/// <param name="Value">The secret. Never put it into a log, an exception message, an event or a response.</param>
/// <param name="Legacy">True when only a legacy purpose could read it.</param>
/// <param name="NeedsReencryption">True when it should be written again: a legacy purpose, or a key that is no longer the current one.</param>
public sealed record RecordSecretReading(string Value, bool Legacy, bool NeedsReencryption)
{
    /// <summary>Does not print the value.</summary>
    public override string ToString() => $"RecordSecretReading {{ Legacy = {Legacy}, NeedsReencryption = {NeedsReencryption} }}";
}

/// <summary>
/// Protects and reveals the secrets of records (spec/settings.md section 2a). The value of a row is stored under the purpose of that row, so a protected text copied to another row cannot be read
/// there. No member puts a value, plain or protected, into an exception message or a log line.
/// </summary>
public sealed partial class RecordSecret
{
    private readonly ISecretProtector _protector;
    private readonly ILogger<RecordSecret> _logger;

    /// <summary>Creates the helper.</summary>
    public RecordSecret(ISecretProtector protector, ILogger<RecordSecret> logger)
    {
        ArgumentNullException.ThrowIfNull(protector);
        ArgumentNullException.ThrowIfNull(logger);
        _protector = protector;
        _logger = logger;
    }

    /// <summary>The protected text to store in <paramref name="column"/> of the record <paramref name="id"/>. An empty value is refused: the API answers <c>400</c> before this.</summary>
    public string Protect(SecretColumn column, Guid id, string value)
    {
        ArgumentNullException.ThrowIfNull(column);
        if (string.IsNullOrEmpty(value))
        {
            throw new ArgumentException("A secret cannot be empty.", nameof(value));
        }

        return _protector.Protect(column.PurposeFor(id), value);
    }

    /// <summary>The secret of the record <paramref name="id"/>, or null when it cannot be read (its key is gone, or the text is damaged or belongs elsewhere); that is logged with the row's id and the property.</summary>
    public string? Reveal(SecretColumn column, Guid id, string protectedText)
    {
        var reading = Read(column, id, protectedText);
        if (reading is null)
        {
            LogUnreadable(column.Module, column.Entity, column.Property, id);
        }

        return reading?.Value;
    }

    /// <summary>Reads a value under the record purpose, then under each legacy purpose of the column; null when none can. It logs nothing.</summary>
    public RecordSecretReading? Read(SecretColumn column, Guid id, string protectedText)
    {
        ArgumentNullException.ThrowIfNull(column);
        ArgumentNullException.ThrowIfNull(protectedText);
        if (_protector.TryUnprotect(column.PurposeFor(id), protectedText, out var value, out var again))
        {
            return new RecordSecretReading(value, Legacy: false, again);
        }

        foreach (var purpose in column.LegacyPurposes ?? [])
        {
            if (_protector.TryUnprotect(purpose, protectedText, out value, out _))
            {
                return new RecordSecretReading(value, Legacy: true, NeedsReencryption: true);
            }
        }

        return null;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The secret {Module}.{Entity}.{Property} of record {RecordId} cannot be decrypted")]
    private partial void LogUnreadable(string module, string entity, string property, Guid recordId);
}

/// <summary>Registration of the secret columns of a module.</summary>
public static class RecordSecretServiceCollectionExtensions
{
    /// <summary>
    /// Registers a secret column: the module's secret storage (a Production host then keeps its key ring), the column for re-encryption, and <see cref="RecordSecret"/>.
    /// </summary>
    public static IServiceCollection AddEolentSecretColumn(this IServiceCollection services, SecretColumn column)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(column);
        // A column registered twice (the same table and property) is walked once.
        if (!services.Any(d => d.ServiceType == typeof(SecretColumn) && d.ImplementationInstance is SecretColumn known && known.Table == column.Table && known.Property == column.Property))
        {
            services.AddSingleton(new SecretStorage(column.Module));
            services.AddSingleton(column);
        }

        services.TryAddSingleton<RecordSecret>();
        return services;
    }
}
