using System.Data;
#pragma warning disable CS0618 // IQueryInterceptor/DbOptions.Interceptors 自 7.2.0 标 Obsolete（v9 删除）；受管会话与 CreateAsync 同口径构造，保留旧拦截器覆盖面
using System.Data.Common;
using Microsoft.Extensions.Logging;

namespace PalORM;

/// <summary>受管会话（P1，OrchesAdam/CrestCreates#197）——会话作为调用方持有连接 + 已开启事务的借入视图。
/// <para><b>契约</b>：①借入——绑定调用方的连接与事务实例，不自建第二连接；②租约与身份——经
/// <see cref="ManagedLease"/> 暴露实例与本地标识，释放/过期会话读写确定性失败（fail-closed）；
/// ③禁降级——受管模式关闭重连、读路由、并行读独立连接、自治事务入口与隐式回填重放，重试入口
/// 退化为单次执行；④清理——会话释放只释放自身，不处置借入的连接/事务；⑤结算——提交权在调用方，
/// 会话不自治 commit/rollback，提交三分类（Committed/KnownRollback/Unknown）由调用方观察。</para>
/// <para><b>连接状态</b>：Attach 不执行 Provider 初始化钩子与会话级 SQL——借入连接的初始化状态
/// 由调用方负责；<see cref="DbOptions.ConnectionString"/> 仅承载池/超时等会话参数。</para></summary>
public sealed partial class DataSession<TProvider>
    where TProvider : IDbProvider
{
    private ManagedSessionLease? _managedLease;

    /// <summary>是否受管会话（由 <see cref="AttachManaged"/> 创建；普通 CreateAsync 会话恒 false）。</summary>
    public bool IsManagedSession => _managedLease is not null;

    /// <summary>受管租约（普通会话为 null）——释放后引用保留，租约自身标记 <see cref="ManagedSessionLease.IsReleased"/>。</summary>
    public ManagedSessionLease? ManagedLease => _managedLease;

    /// <summary>构造受管会话：绑定调用方持有的已打开连接与其已开启事务。
    /// <para><b>校验顺序</b>：空参 → 连接 Open → options.Validate() → 拒绝读路由/SessionSetupSql →
    /// 事务存活 → 事务归属该连接。任一项不满足即抛出，不产生半绑定会话。</para>
    /// <para><b>不做的事</b>：不打开/关闭连接、不调用 Provider 初始化、不执行 SessionSetupSql、
    /// 不自开事务、不做迁移——这些都属于调用方或普通会话的职责。</para></summary>
    /// <exception cref="ArgumentNullException">任一参数为 null。</exception>
    /// <exception cref="ArgumentException">连接未打开、事务已释放/不属于该连接、
    /// options 配置了读路由（<see cref="DbOptions.ReadConnectionString"/>）或会话级 SQL
    /// （<see cref="DbOptions.SessionSetupSql"/>）。</exception>
    public static DataSession<TProvider> AttachManaged(
        DbConnection connection, DbTransaction transaction, DbOptions options)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(options);

        if (connection.State != ConnectionState.Open)
            throw new ArgumentException(
                "The borrowed connection must be open (call OpenAsync before AttachManaged).",
                nameof(connection));
        options.Validate();
        if (options.ResolveReadConnectionString() is not null)
            throw new ArgumentException(
                "Managed sessions do not support read routing: reads must participate in the " +
                "borrowed transaction, but ReadConnectionString would open a second connection.",
                nameof(options));
        if (!string.IsNullOrWhiteSpace(options.SessionSetupSql))
            throw new ArgumentException(
                "Managed sessions do not execute SessionSetupSql: the borrowed connection's " +
                "session state is owned by the caller.",
                nameof(options));
        if (!SessionOperationState.IsTransactionAlive(transaction))
            throw new ArgumentException(
                "The borrowed transaction has been disposed (its Connection is null).",
                nameof(transaction));
        if (!ReferenceEquals(transaction.Connection, connection))
            throw new ArgumentException(
                "The borrowed transaction must belong to the borrowed connection.",
                nameof(transaction));

        var interceptors = options.Interceptors?.ToList() ?? [];
        ILogger? logger = options.LoggerFactory?.CreateLogger(LogCategory);
        var session = new DataSession<TProvider>(connection, options, interceptors, logger, ownsConnection: false);
        // UseTransaction 设入外部事务：失效时执行路径按 ITM-640 响亮失败，而不是静默自动提交
        session._operationState.UseTransaction(transaction);
        // 放行「活动事务未完结」的会话释放守卫——借入事务的完成权在调用方
        session._operationState.MarkManagedBorrowedTransaction();
        session._managedLease = new ManagedSessionLease(connection, transaction);
        return session;
    }

    /// <summary>受管模式守卫：借入之后不允许任何改变事务/连接拓扑的入口。</summary>
    private void EnsureNotManaged(string operation)
    {
        if (_managedLease is not null)
            throw new InvalidOperationException(
                $"{operation} is not supported on a managed session: the connection and the " +
                "transaction are borrowed from the caller and must not be replaced, cleared, " +
                "nested, or rebound.");
    }
}
