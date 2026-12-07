using System.Data;
using System.IO;
using Npgsql;
using PalORM.PostgreSql;
using PalORM.Testing;

namespace PalORM.Integration.Tests;

/// <summary>P1（OrchesAdam/CrestCreates#197）：受管会话契约——调用方持有连接与事务，会话只是借入视图。
/// <para><b>契约先行</b>：本夹具由消费者（Crest 内核）侧期望行为定义，先于 fork 实现落地；
/// 锁定的语义：①借入——会话绑定调用方持有的 <see cref="NpgsqlConnection"/> + 已开启事务，
/// 不自建第二连接；②租约与身份——<see cref="ManagedSessionLease"/> 暴露连接/事务实例与本地
/// 租约标识，释放后失效；③禁降级——受管模式关闭重连、读路由、并行读独立连接、自治
/// 事务入口与隐式回填重放；④清理——会话释放只释放自身，不处置借入的连接/事务；
/// ⑤过期会话读写确定性失败（fail-closed），不得静默自动提交。</para>
/// <para><b>为什么无 MigrateAsync</b>：只建本套件私有表，不触发全实体迁移——
/// 避免与并行建表用例的 pg_type/pg_class 目录竞态（B63 记载）。</para></summary>
[NotInParallel("ExtBulkTable")]
[Property("Category", "ExternalDatabase")]
public sealed class ManagedSessionContractTests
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

    private static async Task<long> CountRowsAsync(long id)
    {
        await using var fresh = await DataSession<PostgreSqlProvider>.CreateAsync(PgOptions());
        return await fresh.ScalarAsync<long>(
            $"SELECT COUNT(*) FROM managed_session_rows WHERE id = {id}");
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    [NotInParallel("ExtBulkTable")]
    public async Task AttachManaged_ParticipatesInBorrowedTransaction()
    {
        NpgsqlConnection owner = await OpenOwnerAsync();
        try
        {
            await ExecuteOnAsync(owner, null,
                $"DROP TABLE IF EXISTS managed_session_rows; CREATE TABLE managed_session_rows (id BIGINT PRIMARY KEY, name TEXT NOT NULL)");

            // 回滚对照：会话写入在调用方回滚后不可见——证明走的是同一事务，而非会话自建连接。
            NpgsqlTransaction rollbackTran = await owner.BeginTransactionAsync();
            await using (DataSession<PostgreSqlProvider> session =
                DataSession<PostgreSqlProvider>.AttachManaged(owner, rollbackTran, PgOptions()))
            {
                await Assert.That(session.IsManagedSession).IsTrue();
                ManagedSessionLease lease = session.ManagedLease!;
                await Assert.That(lease.IsValid).IsTrue();
                await Assert.That(ReferenceEquals(lease.Connection, owner)).IsTrue();
                await Assert.That(ReferenceEquals(lease.Transaction, rollbackTran)).IsTrue();
                await Assert.That(lease.LeaseId).IsNotEqualTo(Guid.Empty);

                await session.ExecuteAsync(
                    $"INSERT INTO managed_session_rows (id, name) VALUES ({1L}, {"borrowed"})");
                // LINQ 读同样落在借入事务上（同连接可见未提交行）
                List<ManagedSessionRow> rows = await session.From<ManagedSessionRow>().ToListAsync();
                await Assert.That(rows.Count).IsEqualTo(1);
            }
            await rollbackTran.RollbackAsync();
            await rollbackTran.DisposeAsync();
            await Assert.That(await CountRowsAsync(1)).IsEqualTo(0L);

            // 提交对照：会话写入随调用方提交对外可见
            NpgsqlTransaction commitTran = await owner.BeginTransactionAsync();
            await using (DataSession<PostgreSqlProvider> session =
                DataSession<PostgreSqlProvider>.AttachManaged(owner, commitTran, PgOptions()))
            {
                await session.ExecuteAsync(
                    $"INSERT INTO managed_session_rows (id, name) VALUES ({2L}, {"borrowed"})");
            }
            await commitTran.CommitAsync();
            await commitTran.DisposeAsync();
            await Assert.That(await CountRowsAsync(2)).IsEqualTo(1L);
        }
        finally
        {
            await using var cleanup = await DataSession<PostgreSqlProvider>.CreateAsync(PgOptions());
            await cleanup.ExecuteAsync($"DROP TABLE IF EXISTS managed_session_rows");
            await owner.DisposeAsync();
        }
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    [NotInParallel("ExtBulkTable")]
    public async Task AttachManaged_Dispose_ReleasesLeaseAndKeepsBorrowedResources()
    {
        NpgsqlConnection owner = await OpenOwnerAsync();
        try
        {
            await ExecuteOnAsync(owner, null,
                $"DROP TABLE IF EXISTS managed_session_rows; CREATE TABLE managed_session_rows (id BIGINT PRIMARY KEY, name TEXT NOT NULL)");

            NpgsqlTransaction tran = await owner.BeginTransactionAsync();
            DataSession<PostgreSqlProvider> session =
                DataSession<PostgreSqlProvider>.AttachManaged(owner, tran, PgOptions());
            ManagedSessionLease lease = session.ManagedLease!;
            await session.ExecuteAsync(
                $"INSERT INTO managed_session_rows (id, name) VALUES ({10L}, {"dispose"})");

            // 事务仍在活动态时释放会话——清理只释放会话自身，不处置借入资源（当前实现会在
            // 「活动事务未完结」处拒绝，本用例锁定受管模式必须放行）。
            await session.DisposeAsync();
            await Assert.That(lease.IsReleased).IsTrue();
            await Assert.That(lease.IsValid).IsFalse();
            await Assert.That(owner.State).IsEqualTo(ConnectionState.Open);

            // 借入事务仍可提交，提交后写入可见
            await tran.CommitAsync();
            await Assert.That(await CountRowsAsync(10)).IsEqualTo(1L);
            await tran.DisposeAsync();

            // 释放后的读写确定性失败（fail-closed），不是静默自动提交
            await Assert.That(async () => await session.ExecuteAsync($"SELECT 1"))
                .Throws<ObjectDisposedException>();
        }
        finally
        {
            await using var cleanup = await DataSession<PostgreSqlProvider>.CreateAsync(PgOptions());
            await cleanup.ExecuteAsync($"DROP TABLE IF EXISTS managed_session_rows");
            await owner.DisposeAsync();
        }
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    [NotInParallel("ExtBulkTable")]
    public async Task AttachManaged_CompletedTransaction_FailsClosed()
    {
        NpgsqlConnection owner = await OpenOwnerAsync();
        try
        {
            await ExecuteOnAsync(owner, null,
                $"DROP TABLE IF EXISTS managed_session_rows; CREATE TABLE managed_session_rows (id BIGINT PRIMARY KEY, name TEXT NOT NULL)");

            // 提交（未 Dispose）后：会话读写必须确定性失败，且不得静默落在自动提交上
            NpgsqlTransaction commitTran = await owner.BeginTransactionAsync();
            await using (DataSession<PostgreSqlProvider> session =
                DataSession<PostgreSqlProvider>.AttachManaged(owner, commitTran, PgOptions()))
            {
                await session.ExecuteAsync(
                    $"INSERT INTO managed_session_rows (id, name) VALUES ({20L}, {"done"})");
                await commitTran.CommitAsync();

                await Assert.That(async () =>
                        await session.ExecuteAsync($"INSERT INTO managed_session_rows (id, name) VALUES ({21L}, {"late"})"))
                    .Throws<InvalidOperationException>();
                // 第二次仍抛（失效状态不得在首次失败后被静默清除）
                await Assert.That(async () =>
                        await session.ExecuteAsync($"INSERT INTO managed_session_rows (id, name) VALUES ({21L}, {"late"})"))
                    .Throws<InvalidOperationException>();
            }
            await commitTran.DisposeAsync();
            await Assert.That(await CountRowsAsync(20)).IsEqualTo(1L);
            await Assert.That(await CountRowsAsync(21)).IsEqualTo(0L);

            // 回滚（未 Dispose）变体：同样 fail-closed
            NpgsqlTransaction rollbackTran = await owner.BeginTransactionAsync();
            await using (DataSession<PostgreSqlProvider> session =
                DataSession<PostgreSqlProvider>.AttachManaged(owner, rollbackTran, PgOptions()))
            {
                await session.ExecuteAsync(
                    $"INSERT INTO managed_session_rows (id, name) VALUES ({22L}, {"gone"})");
                await rollbackTran.RollbackAsync();
                await Assert.That(async () =>
                        await session.ExecuteAsync($"INSERT INTO managed_session_rows (id, name) VALUES ({23L}, {"late"})"))
                    .Throws<InvalidOperationException>();
            }
            await rollbackTran.DisposeAsync();
            await Assert.That(await CountRowsAsync(22)).IsEqualTo(0L);
            await Assert.That(await CountRowsAsync(23)).IsEqualTo(0L);
        }
        finally
        {
            await using var cleanup = await DataSession<PostgreSqlProvider>.CreateAsync(PgOptions());
            await cleanup.ExecuteAsync($"DROP TABLE IF EXISTS managed_session_rows");
            await owner.DisposeAsync();
        }
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    [NotInParallel("ExtBulkTable")]
    public async Task AttachManaged_DisposedTransaction_FailsClosed()
    {
        NpgsqlConnection owner = await OpenOwnerAsync();
        try
        {
            await ExecuteOnAsync(owner, null,
                $"DROP TABLE IF EXISTS managed_session_rows; CREATE TABLE managed_session_rows (id BIGINT PRIMARY KEY, name TEXT NOT NULL)");

            NpgsqlTransaction tran = await owner.BeginTransactionAsync();
            await using DataSession<PostgreSqlProvider> session =
                DataSession<PostgreSqlProvider>.AttachManaged(owner, tran, PgOptions());
            ManagedSessionLease lease = session.ManagedLease!;
            await session.ExecuteAsync(
                $"INSERT INTO managed_session_rows (id, name) VALUES ({30L}, {"disposed"})");

            // 调用方直接 Dispose 事务（隐式回滚）——会话读写在每次调用都确定性失败（ITM-640 语义）
            await tran.DisposeAsync();
            await Assert.That(lease.IsValid).IsFalse();
            await Assert.That(async () => await session.ExecuteAsync($"SELECT 1"))
                .Throws<InvalidOperationException>();
            await Assert.That(async () => await session.ExecuteAsync($"SELECT 1"))
                .Throws<InvalidOperationException>();
            await Assert.That(await CountRowsAsync(30)).IsEqualTo(0L);
        }
        finally
        {
            await using var cleanup = await DataSession<PostgreSqlProvider>.CreateAsync(PgOptions());
            await cleanup.ExecuteAsync($"DROP TABLE IF EXISTS managed_session_rows");
            await owner.DisposeAsync();
        }
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    [NotInParallel("ExtBulkTable")]
    public async Task AttachManaged_PreCompletedTransaction_NeverSilentlyAutocommits()
    {
        NpgsqlConnection owner = await OpenOwnerAsync();
        try
        {
            await ExecuteOnAsync(owner, null,
                $"DROP TABLE IF EXISTS managed_session_rows; CREATE TABLE managed_session_rows (id BIGINT PRIMARY KEY, name TEXT NOT NULL)");

            // 已完成（提交后未 Dispose）的事务：Attach 契约只校验「事务对象存活」。两种驱动
            // 形态都必须是 fail-closed，任何一条都不得静默落到自动提交（docs/API参考.md
            // 「受管会话」已把该边界显式声明；审查 P1-3 采用「文档声明 + 用例」口径）。
            NpgsqlTransaction completed = await owner.BeginTransactionAsync();
            await completed.CommitAsync();

            if (completed.Connection is null)
            {
                // 形态 B：驱动把完成态事务报告为已失效——Attach 以 ArgumentException 拒绝
                await Assert.That(() =>
                        DataSession<PostgreSqlProvider>.AttachManaged(owner, completed, PgOptions()))
                    .Throws<ArgumentException>();
            }
            else
            {
                // 形态 A（Npgsql 当前行为）：Attach 接受，之后每条命令确定性失败
                await using DataSession<PostgreSqlProvider> session =
                    DataSession<PostgreSqlProvider>.AttachManaged(owner, completed, PgOptions());
                await Assert.That(session.IsManagedSession).IsTrue();
                await Assert.That(async () =>
                        await session.ExecuteAsync(
                            $"INSERT INTO managed_session_rows (id, name) VALUES ({50L}, {"pre-completed"})"))
                    .Throws<InvalidOperationException>();
                await Assert.That(async () => await session.ExecuteAsync($"SELECT 1"))
                    .Throws<InvalidOperationException>();
            }

            await completed.DisposeAsync();
            // 无论哪种形态，写入都不得发生（自动提交逃生路径不存在）
            await Assert.That(await CountRowsAsync(50)).IsEqualTo(0L);
        }
        finally
        {
            await using var cleanup = await DataSession<PostgreSqlProvider>.CreateAsync(PgOptions());
            await cleanup.ExecuteAsync($"DROP TABLE IF EXISTS managed_session_rows");
            await owner.DisposeAsync();
        }
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    [NotInParallel("ExtBulkTable")]
    public async Task AttachManaged_RejectsInvalidBorrowInputs()
    {
        await using var owner = await OpenOwnerAsync();
        await using var other = await OpenOwnerAsync();

        await Assert.That(() => DataSession<PostgreSqlProvider>.AttachManaged(null!, null!, PgOptions()))
            .Throws<ArgumentNullException>();
        await Assert.That(() => DataSession<PostgreSqlProvider>.AttachManaged(owner, null!, PgOptions()))
            .Throws<ArgumentNullException>();
        await Assert.That(() => DataSession<PostgreSqlProvider>.AttachManaged(owner, null!, null!))
            .Throws<ArgumentNullException>();

        // 已释放的事务（在 owner 开启长期事务前验证，避免同连接双事务）
        NpgsqlTransaction disposed = await owner.BeginTransactionAsync();
        await disposed.DisposeAsync();
        await Assert.That(() => DataSession<PostgreSqlProvider>.AttachManaged(owner, disposed, PgOptions()))
            .Throws<ArgumentException>();

        await using NpgsqlTransaction own = await owner.BeginTransactionAsync();
        await using NpgsqlTransaction foreign = await other.BeginTransactionAsync();

        // 未打开的连接
        await using var closed = new NpgsqlConnection(TestEnvironment.ResolvePostgreSqlConnectionString());
        await Assert.That(() => DataSession<PostgreSqlProvider>.AttachManaged(closed, own, PgOptions()))
            .Throws<ArgumentException>();

        // 事务属于另一条连接
        await Assert.That(() => DataSession<PostgreSqlProvider>.AttachManaged(owner, foreign, PgOptions()))
            .Throws<ArgumentException>();
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    [NotInParallel("ExtBulkTable")]
    public async Task AttachManaged_RejectsReadRoutingAndSessionSetup()
    {
        await using var owner = await OpenOwnerAsync();
        await using NpgsqlTransaction tran = await owner.BeginTransactionAsync();
        string cs = TestEnvironment.ResolvePostgreSqlConnectionString();

        // 读路由：受管模式必须关闭独立读连接（否则读会逃逸借入事务）
        DbOptions readRouted = PgOptions() with { ReadConnectionString = cs };
        await Assert.That(() => DataSession<PostgreSqlProvider>.AttachManaged(owner, tran, readRouted))
            .Throws<ArgumentException>();

        DbOptions readSetup = PgOptions() with
        {
            ReadConnectionString = cs,
            ReadSessionSetupSql = "SET TIME ZONE 'UTC'",
        };
        await Assert.That(() => DataSession<PostgreSqlProvider>.AttachManaged(owner, tran, readSetup))
            .Throws<ArgumentException>();

        // 会话级 SQL：不得在借入连接上执行任何启动脚本（会变更调用方连接状态）
        DbOptions sessionSetup = PgOptions() with { SessionSetupSql = "SET TIME ZONE 'UTC'" };
        await Assert.That(() => DataSession<PostgreSqlProvider>.AttachManaged(owner, tran, sessionSetup))
            .Throws<ArgumentException>();
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    [NotInParallel("ExtBulkTable")]
    public async Task Managed_AutonomousTransactionEntries_Rejected()
    {
        await using var owner = await OpenOwnerAsync();
        await using NpgsqlTransaction tran = await owner.BeginTransactionAsync();
        await using DataSession<PostgreSqlProvider> session =
            DataSession<PostgreSqlProvider>.AttachManaged(owner, tran, PgOptions());

        // 自治事务入口全部拒绝：提交权归调用方，会话不得自开/嵌套事务
        await Assert.That(async () => await session.BeginTransactionAsync())
            .Throws<InvalidOperationException>();
        await Assert.That(async () => await session.BeginTransactionAsync(IsolationLevel.Serializable))
            .Throws<InvalidOperationException>();
        await Assert.That(async () => await session.WithTransaction(static async ct => await Task.CompletedTask))
            .Throws<InvalidOperationException>();
        await Assert.That(async () => await session.WithTransactionRetry(static async ct => await Task.CompletedTask))
            .Throws<InvalidOperationException>();
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    [NotInParallel("ExtBulkTable")]
    public async Task Managed_UseTransactionRebinding_Rejected()
    {
        await using var owner = await OpenOwnerAsync();
        await using NpgsqlTransaction tran = await owner.BeginTransactionAsync();
        await using DataSession<PostgreSqlProvider> session =
            DataSession<PostgreSqlProvider>.AttachManaged(owner, tran, PgOptions());

        // 重绑与其他事务的设入同样拒绝；UseTransaction(null) 也不例外——
        // 清场会让后续写在借入连接上静默自动提交
        await Assert.That(() => session.UseTransaction(tran)).Throws<InvalidOperationException>();
        await Assert.That(() => session.UseTransaction(null)).Throws<InvalidOperationException>();
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    [NotInParallel("ExtBulkTable")]
    public async Task Managed_ForParallelReads_Rejected()
    {
        await using var owner = await OpenOwnerAsync();
        await using NpgsqlTransaction tran = await owner.BeginTransactionAsync();
        await using DataSession<PostgreSqlProvider> session =
            DataSession<PostgreSqlProvider>.AttachManaged(owner, tran, PgOptions());

        // 并行读作用域会从连接串自建独立连接——在受管模式逃逸借入事务
        await Assert.That(() => session.ForParallelReads()).Throws<InvalidOperationException>();
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    [NotInParallel("ExtBulkTable")]
    public async Task Managed_ExecuteWithResilience_SingleAttempt()
    {
        await using var owner = await OpenOwnerAsync();
        await using NpgsqlTransaction tran = await owner.BeginTransactionAsync();
        await using DataSession<PostgreSqlProvider> session =
            DataSession<PostgreSqlProvider>.AttachManaged(owner, tran, PgOptions());

        // 瞬时异常形状（NpgsqlException + IOException 内层）在普通会话会触发 3 次重试；
        // 受管模式的借入事务不能安全重放语句——必须单次执行、失败立即透传。
        int attempts = 0;
        NpgsqlException? thrown = await Assert.ThrowsAsync<NpgsqlException>(async () =>
            await session.ExecuteWithResilience<int>(_ =>
            {
                attempts++;
                throw new NpgsqlException("transient lookalike", new IOException("socket"));
            }));
        await Assert.That(thrown).IsNotNull();
        await Assert.That(attempts).IsEqualTo(1);
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    [NotInParallel("ExtBulkTable")]
    public async Task Managed_ExecuteWithResilience_NonGeneric_SingleAttempt()
    {
        await using var owner = await OpenOwnerAsync();
        await using NpgsqlTransaction tran = await owner.BeginTransactionAsync();
        await using DataSession<PostgreSqlProvider> session =
            DataSession<PostgreSqlProvider>.AttachManaged(owner, tran, PgOptions());

        // 非泛型重载的受管分支同样单次执行（审查 P1-4：此前只有泛型重载被覆盖）——
        // 借入事务内的部分执行不可安全重放，瞬时形状也不得进入重试。
        int attempts = 0;
        NpgsqlException? thrown = await Assert.ThrowsAsync<NpgsqlException>(async () =>
            await session.ExecuteWithResilience(_ =>
            {
                attempts++;
                throw new NpgsqlException("transient lookalike", new IOException("socket"));
            }));
        await Assert.That(thrown).IsNotNull();
        await Assert.That(attempts).IsEqualTo(1);
    }

    [Test]
    [Property("Category", "ExternalDatabase")]
    [NotInParallel("ExtBulkTable")]
    public async Task OwnedSession_Standalone_Regression()
    {
        await using var session = await DataSession<PostgreSqlProvider>.CreateAsync(PgOptions());
        try
        {
            await Assert.That(session.IsManagedSession).IsFalse();
            await Assert.That(session.ManagedLease).IsNull();

            await session.ExecuteAsync(
                $"DROP TABLE IF EXISTS managed_session_rows; CREATE TABLE managed_session_rows (id BIGINT PRIMARY KEY, name TEXT NOT NULL)");

            // 提交路径
            await session.WithTransaction(async ct =>
                await session.ExecuteAsync(
                    $"INSERT INTO managed_session_rows (id, name) VALUES ({40L}, {"owned"})", ct));
            await Assert.That(await CountRowsAsync(40)).IsEqualTo(1L);

            // 回滚路径（action 抛出 → 自动回滚并重抛主异常）
            await Assert.That(async () => await session.WithTransaction<int>(async ct =>
                {
                    await session.ExecuteAsync(
                        $"INSERT INTO managed_session_rows (id, name) VALUES ({41L}, {"owned"})", ct);
                    throw new InvalidOperationException("rollback control");
                }))
                .Throws<InvalidOperationException>();
            await Assert.That(await CountRowsAsync(41)).IsEqualTo(0L);
        }
        finally
        {
            await session.ExecuteAsync($"DROP TABLE IF EXISTS managed_session_rows");
        }
    }
}

[Table("managed_session_rows")]
public partial class ManagedSessionRow
{
    [Key(AutoIncrement = false)] [Column("id")] public long Id { get; set; }
    [Column("name")] public string Name { get; set; } = "";
}
