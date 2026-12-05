using System.Data.Common;

namespace PalORM;

/// <summary>受管会话租约（P1，OrchesAdam/CrestCreates#197）——调用方借出连接与已开启事务的实例身份。
/// <para><b>身份语义</b>：<see cref="Connection"/>/<see cref="Transaction"/> 是调用方传入的实例本身
/// （引用相等），会话不克隆、不替换、不重建；<see cref="LeaseId"/> 是本次借用的进程内本地标识。
/// <see cref="IsValid"/> 表达「未释放且事务对象仍存活」——不承诺反映「已提交未释放」的服务端结算态，
/// 该状态下的读写由执行路径以确定性异常 fail-closed（Npgsql "Transaction is already completed" /
/// ITM-640），不得依赖租约自检代替。</para>
/// <para><b>生命周期</b>：仅由 <see cref="DataSession{TProvider}.AttachManaged"/> 创建，
/// 会话释放时经 internal <see cref="Release"/> 标记；租约释放不代表借入资源被处置——
/// 连接的关闭与事务的提交/回滚始终归调用方。</para></summary>
public sealed class ManagedSessionLease
{
    private int _released;

    internal ManagedSessionLease(DbConnection connection, DbTransaction transaction)
    {
        Connection = connection;
        Transaction = transaction;
        LeaseId = Guid.NewGuid();
    }

    /// <summary>本次借用的进程内本地标识（不跨进程、不持久化）。</summary>
    public Guid LeaseId { get; }

    /// <summary>借入的连接实例（与调用方传入的引用相等）。</summary>
    public DbConnection Connection { get; }

    /// <summary>借入的已开启事务实例（与调用方传入的引用相等）。</summary>
    public DbTransaction Transaction { get; }

    /// <summary>租约是否已被会话释放。</summary>
    public bool IsReleased => Volatile.Read(ref _released) != 0;

    /// <summary>租约是否仍然有效：未释放且事务对象存活（Connection 非空/取值不抛）。
    /// 已提交未释放的事务仍是「存活」对象——该状态的服务端结算判定不在这里承诺。</summary>
    public bool IsValid => !IsReleased && SessionOperationState.IsTransactionAlive(Transaction);

    internal void Release() => Interlocked.Exchange(ref _released, 1);
}
