using System.Data.Common;
using Microsoft.Data.Sqlite;
using PalORM.Sqlite;

namespace PalORM.Core.Tests.TestSupport.FaultInjection;

/// <summary>P1（OrchesAdam/CrestCreates#197）重连守卫判别性锁定（审查 P1-1）。
/// <para><b>判别状态</b>：判死标记已置位、借入事务对象仍存活。PG 真库的后端终止会同时弄死
/// 事务对象——下一次命令先被 ITM-640（外部事务失效）拦截，永远走不到
/// <c>RebuildConnectionIfNeeded</c> 里的 <c>EnsureNotManaged("Reconnect")</c> 守卫；
/// 因此守卫需要独立构造「poison 存活 + 事务存活」的状态来锁定（本用例直接置位判死标记，
/// 内部面经 InternalsVisibleTo 可达；异常形状取 <see cref="SqliteProvider.IsConnectionFailure"/>
/// 的真实匹配片段，置位语义与线上执行路径一致）。</para>
/// <para><b>锁定的语义</b>：受管模式禁止重建连接——换新连接会让后续命令脱离调用方事务
/// 静默执行。直查入口（<c>CreateCommand</c> → <c>RebuildConnectionIfNeeded</c>）与 LINQ 入口
/// （<c>GetPrimaryConnectionForExecution</c> → 同一守卫）都必须以
/// <c>Reconnect is not supported on a managed session</c> 消息拒绝，与 ITM-640 的失败形态区分；
/// 判死标记不得被清除，租约身份不得漂移。</para></summary>
[Property("Category", "FaultInjection")]
public sealed class ManagedSessionReconnectGuardTests
{
    private static InvalidOperationException Poisoned()
        => new("ExecuteNonQuery can only be called when the connection is open.");

    [Test]
    public async Task PoisonedConnection_WithLiveBorrowedTransaction_ReconnectEntriesRejected()
    {
        string connectionString = $"Data Source=managed_guard_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var keeper = new SqliteConnection(connectionString);
        await keeper.OpenAsync();
        await using (SqliteCommand setup = keeper.CreateCommand())
        {
            setup.CommandText =
                "CREATE TABLE fault_row (Id INTEGER PRIMARY KEY AUTOINCREMENT, Name TEXT NOT NULL, Qty INTEGER NOT NULL)";
            await setup.ExecuteNonQueryAsync();
        }

        await using DbTransaction tran = await keeper.BeginTransactionAsync();
        await using DataSession<SqliteProvider> session = DataSession<SqliteProvider>.AttachManaged(
            keeper, tran, new DbOptions { ConnectionString = connectionString });

        // 借入之后、事务仍存活时置位判死标记：重连守卫必须拒绝，不得换新连接
        session.MarkConnectionPoisoned(Poisoned());

        // 直查入口：CreateCommand → RebuildConnectionIfNeeded → EnsureNotManaged
        InvalidOperationException? direct = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await session.ExecuteAsync($"SELECT 1"));
        await Assert.That(direct!.Message)
            .Contains("Reconnect is not supported on a managed session");

        // LINQ 入口：GetPrimaryConnectionForExecution → 同一守卫
        InvalidOperationException? linq = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await session.From<FaultRow>().ToListAsync());
        await Assert.That(linq!.Message)
            .Contains("Reconnect is not supported on a managed session");

        // 判死标记未被清除：每次调用都确定性失败（fail-closed），不是一次性响亮
        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await session.ExecuteAsync($"SELECT 1"));

        // 租约身份不漂移：仍是调用方借出的连接与事务
        await Assert.That(ReferenceEquals(session.ManagedLease!.Connection, keeper)).IsTrue();
        await Assert.That(ReferenceEquals(session.ManagedLease!.Transaction, tran)).IsTrue();
        await Assert.That(session.ManagedLease!.IsValid).IsTrue();
    }
}
