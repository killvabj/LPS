namespace LPS.APS.Core.Dto;

/// <summary>
/// **DEMAND_PROTECTION 锁草案**（纯数据，进程内传递，不直接落库）。
///
/// <para>来源 = `PeggingOrchestrator.BuildDemandSupplyLockDrafts`：只收「受保护根需求
/// （`BomLevel==0`、`ProtectionStatus=PROTECTED`）**真实分到**的份额」，按
/// `(SupplyKey, DemandKey)` 合并后交给落库段，在同一事务内写
/// `DemandSupplyHardLock`（`LockType='DEMAND_PROTECTION'`）。</para>
///
/// <para><b>为什么要一个中立类型</b>：草案由 `LPS.APS.Application` 计算、随
/// `PeggingResultVoucher`（`LPS.APS.Core`）从 Pegging 回路流到持久化方法；
/// Application 内嵌类型不能被 Core 的下行依赖引用，故上移到 Core 作纯 DTO。</para>
///
/// <para><b>不是需求量、不是供给总量</b>：`LockedQty` 恒等于该需求在该供给上的
/// 实际分配额之和（0号位 T03「不得全部数量无条件排前」的构造保证）。</para>
/// </summary>
public sealed record DemandProtectionLockDraft(
    string SupplyKey,
    string DemandKey,
    string DemandType,
    long OrderId,
    decimal LockedQty,
    string LockType,
    string SupplyType,
    long? SourceAllocationSequence);
