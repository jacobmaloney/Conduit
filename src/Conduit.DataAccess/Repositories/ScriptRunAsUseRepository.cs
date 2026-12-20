using System;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

namespace Conduit.DataAccess.Repositories;

/// <summary>
/// RUN-AS-REPLAY-01: the sealed script-step accounts this job server has opened, one row each, so none is opened twice.
/// A row is kept until a day after its command stopped being waited for; by then the sealed value is refused for being
/// late anyway. Written only by the script executor's ledger (Conduit.Web ScriptRunAsLedger).
/// <para>Two clocks: rows are purged by the SQL server's clock, while "late" is judged by this job server's clock. A row
/// could go while its sealed value is still on time only if the SQL server's clock ran more than a day ahead of this
/// job server's. The script key and this table live in the same database, so job servers that share a key share the
/// ledger too.</para>
/// </summary>
public class ScriptRunAsUseRepository : BaseRepository
{
    public ScriptRunAsUseRepository(DatabaseConfig config) : base(config) { }

    /// <summary>
    /// Records the first use of <paramref name="sealId"/> and answers true; answers false when it was used before. One
    /// statement under a key-range lock, so two job-server threads given the same value cannot both be told "first".
    /// </summary>
    public async Task<bool> TryRecordFirstUseAsync(string sealId, Guid commandId, DateTime notAfterUtc)
    {
        try
        {
            var inserted = await ExecuteScalarAsync<int>(@"
                DELETE FROM [dbo].[ScriptRunAsUses] WHERE [NotAfterUtc] < DATEADD(DAY, -1, SYSUTCDATETIME());
                INSERT INTO [dbo].[ScriptRunAsUses] ([SealId], [CommandId], [NotAfterUtc])
                SELECT @SealId, @CommandId, @NotAfterUtc
                 WHERE NOT EXISTS (SELECT 1 FROM [dbo].[ScriptRunAsUses] WITH (UPDLOCK, HOLDLOCK) WHERE [SealId] = @SealId);
                SELECT @@ROWCOUNT;",
                new { SealId = sealId, CommandId = commandId, NotAfterUtc = notAfterUtc });
            return inserted == 1;
        }
        catch (SqlException ex) when (ex.Number is 2627 or 2601)
        {
            return false;   // another thread recorded it between the check and the insert: it is used
        }
    }
}
