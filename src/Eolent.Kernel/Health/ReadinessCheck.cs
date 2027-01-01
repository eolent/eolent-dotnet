using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Kernel.Health;

/// <summary>
/// The reasons a host reports when it is not ready to serve (<c>GET /health/ready</c>). The list is closed: the endpoint never shows anything else, so the body carries no names, versions, connection strings or exception text; the cause is in the log.
/// </summary>
public static class ReadinessReasons
{
    /// <summary>The database does not answer, or it answers but its migration history cannot be read (a missing permission, say): the log of the host says which.</summary>
    public const string DatabaseUnreachable = "database_unreachable";

    /// <summary>The database answers but the application's schema is behind its migrations (run the host with <c>--migrate</c>).</summary>
    public const string MigrationsPending = "migrations_pending";

    /// <summary>MongoDB, when the application uses it (<c>Eolent.MongoDb</c>), does not answer.</summary>
    public const string MongoDbUnreachable = "mongodb_unreachable";

    /// <summary>A check failed in a way that is not one of the reasons above (it is logged).</summary>
    public const string NotReady = "not_ready";

    /// <summary>Every reason the endpoint may report.</summary>
    public static IReadOnlyCollection<string> All { get; } = [DatabaseUnreachable, MigrationsPending, MongoDbUnreachable, NotReady];
}

/// <summary>One thing the host needs before it can serve: a registered check is run by <c>GET /health/ready</c>. Registered by the data layer for the database; an application may add its own.</summary>
public interface IReadinessCheck
{
    /// <summary>Null when this check is satisfied, otherwise one of <see cref="ReadinessReasons"/>. Log the cause here: the endpoint does not show it.</summary>
    Task<string?> CheckAsync(CancellationToken cancellationToken);
}
