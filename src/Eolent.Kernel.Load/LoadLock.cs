using System;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Data;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Kernel.Load;

// One run works on a tenant at a time (spec/load.md section 2): a lock of the database session, which the database gives up by itself when the process is killed.
internal sealed class LoadLock : IAsyncDisposable
{
    private readonly EolentDbContext _context;
    private readonly string _name;
    private readonly bool _sqlServer;

    private LoadLock(EolentDbContext context, string name, bool sqlServer) => (_context, _name, _sqlServer) = (context, name, sqlServer);

    public static async Task<LoadLock> TakeAsync(EolentDbContext context, Guid tenantId, CancellationToken cancellationToken)
    {
        var provider = context.Database.ProviderName ?? string.Empty;
        var sqlServer = provider.Contains("SqlServer", StringComparison.Ordinal);
        if (!sqlServer && !provider.Contains("PostgreSQL", StringComparison.Ordinal))
        {
            throw new LoadRefusedException("A load writes into PostgreSQL or SQL Server.");
        }

        var name = "eolent-load:" + tenantId.ToString("D");
        await context.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var taken = sqlServer
            ? (await context.Database.SqlQuery<int>($"DECLARE @r int; EXEC @r = sp_getapplock @Resource = {name}, @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0; SELECT @r AS [Value]")
                .ToListAsync(cancellationToken).ConfigureAwait(false)).Single() >= 0
            : (await context.Database.SqlQuery<bool>($"SELECT pg_try_advisory_lock(hashtextextended({name}, 0)) AS \"Value\"").ToListAsync(cancellationToken).ConfigureAwait(false)).Single();
        return taken ? new LoadLock(context, name, sqlServer) : throw new LoadRefusedException("Another run of a load works on this tenant.");
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            _ = _sqlServer
                ? await _context.Database.ExecuteSqlAsync($"EXEC sp_releaseapplock @Resource = {_name}, @LockOwner = 'Session'").ConfigureAwait(false)
                : await _context.Database.ExecuteSqlAsync($"SELECT pg_advisory_unlock(hashtextextended({_name}, 0))").ConfigureAwait(false);
        }
        catch (DbException)
        {
            // The connection is gone, and the lock with it.
        }
        finally
        {
            // Whatever the release met: an open connection would keep the lock, and refuse the next run on this tenant.
            await _context.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }
}
