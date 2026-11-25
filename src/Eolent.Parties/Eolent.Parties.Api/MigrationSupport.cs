using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Parties.Application;
using Microsoft.Extensions.Configuration;

namespace Eolent.Parties.Api;

/// <summary>Lets only a host principal that holds <c>Parties.Migration.Resolve</c> (a permission of scope <c>host</c>) use the migration lookup (PRD K3).</summary>
public sealed class CallerMigrationGuard : IMigrationGuard
{
    /// <summary>The permission of the migration side.</summary>
    public const string Permission = "Parties.Migration.Resolve";

    private readonly ICallerAccessor _caller;
    private readonly IPermissionChecker _permissions;

    /// <summary>Creates the guard; it lives as long as the request or the migration run.</summary>
    public CallerMigrationGuard(ICallerAccessor caller, IPermissionChecker permissions)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(permissions);
        _caller = caller;
        _permissions = permissions;
    }

    /// <inheritdoc />
    public async Task RequireAsync(CancellationToken cancellationToken)
    {
        var caller = _caller.Current ?? throw EolentException.Unauthenticated();
        if (!await _permissions.HasAsync(caller, Permission, cancellationToken).ConfigureAwait(false))
        {
            throw EolentException.Forbidden();
        }
    }
}

/// <summary>
/// The HMAC-SHA256 of a legacy key with the installation secret <c>Parties:TombstoneSecret</c> (PRD D3). A plain hash would not do: legacy keys are often sequential, so a plain hash could be reversed by trying
/// them all. The secret belongs to the installation and must not change while tombstones exist: a changed secret makes the old tombstones unrecognisable.
/// </summary>
public sealed class HmacLegacyKeyHasher : ILegacyKeyHasher
{
    private readonly byte[]? _secret;

    /// <summary>Creates the hasher from the configuration.</summary>
    public HmacLegacyKeyHasher(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var secret = configuration["Parties:TombstoneSecret"];
        _secret = string.IsNullOrEmpty(secret) ? null : Encoding.UTF8.GetBytes(secret);
    }

    /// <inheritdoc />
    public string Hash(string entityType, string legacyId)
    {
        ArgumentNullException.ThrowIfNull(entityType);
        ArgumentNullException.ThrowIfNull(legacyId);
        if (_secret is null || _secret.Length < 16)
        {
            throw new InvalidOperationException("Set Parties:TombstoneSecret (at least 16 characters, kept the same for the life of the installation): erasing a record that has a legacy identifier keeps a keyed hash of it.");
        }

        return Convert.ToHexStringLower(HMACSHA256.HashData(_secret, Encoding.UTF8.GetBytes(entityType + "\n" + legacyId)));
    }
}
