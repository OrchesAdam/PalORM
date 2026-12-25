using Npgsql;
using PalORM.PostgreSql;
using PalORM.Testing;

namespace PalORM.Integration.Tests.FaultInjection;

/// <summary>P1（OrchesAdam/CrestCreates#197）：受管会话的 PostgreSQL 故障切点。
/// <para>锁定三类「借入之后出问题」的确定性行为：①借入连接的物理后端被外部终止——会话不得
/// 重建第二连接，读写确定性失败（fail-closed）；②借入事务在调用方 COMMIT 时被服务端拒绝——
/// 会话随后读写确定性失败，不得静默落到自动提交；③自持会话 COMMIT 基础设施超时——结算未知
/// （Unknown）必须以带 <c>PalORM.InfrastructureTimeout</c> 标记的 <see cref="TimeoutException"/>
/// 上抛，不得标成成功或已知回滚（结算三分类的观察面）。</para></summary>
[Property("Category", "ExternalDatabase")]
[Property("Category", "FaultInjection")]
[NotInParallel("FaultInjectionPgConnectionReset")]
public sealed class ManagedSessionPostgreSqlFaultTests
{
    private static DbOptions PgOptions() => new()
    {
        ConnectionString = TestEnvironment.ResolvePostgreSqlConnectionString(),
    };

    private static async Task<NpgsqlConnection> OpenOwnerAsync()
    {
        var connection = new NpgsqlConnection(TestEnvironment.ResolvePostgreSqlConnectionString());
        await connection.OpenAsync();
        return connection;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100",
        Justification = "测试夹具：CommandText 由测试内常量拼装，不接收外部输入")]
    private static async Task ExecuteOnAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql)
    {
        await using NpgsqlCommand command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        await command.ExecuteNonQueryAsync();
    }

    [Test]
    public async Task Managed_BackendTerminated_FailsClosedWithoutReconnect()
    {
        NpgsqlConnection owner = await OpenOwnerAsync();
        try
        {
            await ExecuteOnAsync(owner, null,
                $"DROP TABLE IF EXISTS managed_fault_rows; CREATE TABLE managed_fault_rows (id BIGINT PRIMARY KEY, name TEXT NOT NULL)");

            await using NpgsqlTransaction tran = await owner.BeginTransactionAsync();
            await using DataSession<PostgreSqlProvider> session =
                DataSession<PostgreSqlProvider>.AttachManaged(owner, tran, PgOptions());
            ManagedSessionLease lease = session.ManagedLease!;
            long backendPid = await session.ScalarAsync<long>($"SELECT pg_backend_pid()");

            await using (var killer = await DataSession<PostgreSqlProvider>.CreateAsync(PgOptions()))
            {
                await killer.ExecuteAsync($"SELECT pg_terminate_backend(({backendPid})::int)");
            }

            // 在途失败可见（异常形态由驱动决定：57P01 / IOE 均合法）
            Exception? first = null;
            try
            {
                await session.ExecuteAsync(
                    $"INSERT INTO managed_fault_rows (id, name) VALUES ({1L}, {"after-kill"})");
            }
            catch (Exception exception)
            {
                first = exception;
            }
            await Assert.That(first).IsNotNull();

            // 租约身份不漂移：仍是调用方借出的连接实例（受管模式禁止重建第二连接）
            await Assert.That(ReferenceEquals(lease.Connection, owner)).IsTrue();
            await Assert.That(lease.IsValid).IsFalse();

            // 后续读写确定性失败（fail-closed）——不得在重建连接后静默成功
            await Assert.That(async () => await session.ExecuteAsync($"SELECT 1"))
                .Throws<InvalidOperationException>();
            await Assert.That(async () => await session.ExecuteAsync($"SELECT 1"))
                .Throws<InvalidOperationException>();
        }
        finally
        {
            await using var cleanup = await DataSession<PostgreSqlProvider>.CreateAsync(PgOptions());
            await cleanup.ExecuteAsync($"DROP TABLE IF EXISTS managed_fault_rows");
            await owner.DisposeAsync();
        }
    }

    [Test]
    public async Task BorrowedTransaction_CommitRejected_FailsClosedAfterwards()
    {
        NpgsqlConnection owner = await OpenOwnerAsync();
        try
        {
            // 延迟唯一约束：两次同键插入在事务内成功，冲突只在 COMMIT（调用方持有提交权）时爆发
            await ExecuteOnAsync(owner, null,
                $"DROP TABLE IF EXISTS managed_fault_rows; " +
                "CREATE TABLE managed_fault_rows (id BIGINT PRIMARY KEY, k INT NOT NULL, " +
                "CONSTRAINT uq_managed_fault UNIQUE (k) DEFERRABLE INITIALLY DEFERRED)");

            NpgsqlTransaction tran = await owner.BeginTransactionAsync();
            PostgresException? rejected;
            await using (DataSession<PostgreSqlProvider> session =
                DataSession<PostgreSqlProvider>.AttachManaged(owner, tran, PgOptions()))
            {
                await session.ExecuteAsync($"INSERT INTO managed_fault_rows (id, k) VALUES ({1L}, {7})");
                await session.ExecuteAsync($"INSERT INTO managed_fault_rows (id, k) VALUES ({2L}, {7})");

                rejected = await Assert.ThrowsAsync<PostgresException>(
                    async () => await tran.CommitAsync());
                await Assert.That(rejected!.SqlState).IsEqualTo("23505");

                // 服务端已回滚该事务：会话读写确定性失败，不得静默自动提交
                await Assert.That(async () => await session.ExecuteAsync($"SELECT 1"))
                    .Throws<InvalidOperationException>();
                await Assert.That(async () =>
                        await session.ExecuteAsync($"INSERT INTO managed_fault_rows (id, k) VALUES ({3L}, {8})"))
                    .Throws<InvalidOperationException>();
            }
            await tran.DisposeAsync();

            await using (var fresh = await DataSession<PostgreSqlProvider>.CreateAsync(PgOptions()))
            {
                await Assert.That(await fresh.ScalarAsync<long>(
                    $"SELECT COUNT(*) FROM managed_fault_rows WHERE id = {1L}")).IsEqualTo(0L);
                await Assert.That(await fresh.ScalarAsync<long>(
                    $"SELECT COUNT(*) FROM managed_fault_rows WHERE id = {3L}")).IsEqualTo(0L);
            }
        }
        finally
        {
            await ExecuteOnAsync(owner, null, $"DROP TABLE IF EXISTS managed_fault_rows");
            await owner.DisposeAsync();
        }
    }

    [Test]
    public async Task OwnedCommit_InfrastructureTimeout_ReportedAsUnknown()
    {
        await using (var setup = await DataSession<PostgreSqlProvider>.CreateAsync(PgOptions()))
        {
            await setup.ExecuteAsync($"DROP TABLE IF EXISTS managed_unknown_rows");
            await setup.ExecuteAsync(
                $"CREATE TABLE managed_unknown_rows (id BIGINT PRIMARY KEY, name TEXT NOT NULL)");
            await setup.ExecuteAsync(
                $"CREATE OR REPLACE FUNCTION managed_slow_commit() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN PERFORM pg_sleep(3); RETURN NULL; END $$");
            await setup.ExecuteAsync(
                $"DROP TRIGGER IF EXISTS trg_managed_slow_commit ON managed_unknown_rows");
            await setup.ExecuteAsync(
                $"""
                CREATE CONSTRAINT TRIGGER trg_managed_slow_commit AFTER INSERT ON managed_unknown_rows
                DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION managed_slow_commit()
                """);
        }

        try
        {
            // COMMIT 的服务端工作（延迟触发器睡眠 3s）超过 1s 命令超时——客户端在提交窗口内超时，
            // 服务端可能已提交也可能未提交：结算必须报 Unknown。
            var options = PgOptions() with
            {
                CommandTimeout = TimeSpan.FromSeconds(1),
                MaxRetries = 0,
            };
            await using var session = await DataSession<PostgreSqlProvider>.CreateAsync(options);

            TimeoutException? unknown = await Assert.ThrowsAsync<TimeoutException>(async () =>
                await session.WithTransaction(async ct =>
                    await session.ExecuteAsync(
                        $"INSERT INTO managed_unknown_rows (id, name) VALUES ({1L}, {"unknown"})", ct)));

            await Assert.That(unknown).IsNotNull();
            await Assert.That(unknown!.Data["PalORM.InfrastructureTimeout"] is true).IsTrue();
            // Unknown 不得被标成「已知回滚」（RollbackSkipped 是服务端拒绝提交的形状）
            await Assert.That(unknown.Data.Contains("PalORM.RollbackSkipped")).IsFalse();
        }
        finally
        {
            // 触发器在 COMMIT 内睡眠；取消后的服务端事务收尾可能仍在进行，DROP 会等待表锁释放
            await using var cleanup = await DataSession<PostgreSqlProvider>.CreateAsync(PgOptions());
            await cleanup.ExecuteAsync($"DROP TABLE IF EXISTS managed_unknown_rows");
            await cleanup.ExecuteAsync($"DROP FUNCTION IF EXISTS managed_slow_commit()");
        }
    }
}
