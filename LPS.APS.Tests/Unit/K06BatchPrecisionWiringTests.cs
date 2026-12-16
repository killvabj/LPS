using System;
using System.Collections.Generic;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **2026-12-16 逐批必要量「累计差分」接线反例（1号位 自建，不改他人测试）。**
///
/// <para>现场：Run 999622 失败边 `999745_24512 → 999745_769699`，父件净量 **201**（=3×67）、
/// 边必要量 **2**。原式 `R × attemptQty / N` **每批独立除法**，三批各自截断、误差不互相补偿，
/// 累加得 `1.9999999999999999999999999999`（shortfall 1E-28）⇒ P5 硬闸判违例 ⇒ 整域作废。</para>
///
/// <para>本类**调用真实生产 API** `TryApplySharedSupplyFloor`，按生产同口径逐批提交四账，
/// 钉住：三批合计**精确等于**必要量；单批与改前一致；部分落定**不补造**。</para>
///
/// <para>纯内存夹具，不连库、不跑 Solver、不落盘。</para>
/// </summary>
public sealed class K06BatchPrecisionWiringTests
{
    private static readonly DateTime Day = new(2027, 1, 10, 8, 0, 0);
    private const string P = "P";
    private const string C = "C";

    /// <summary>父件 P 净量 parentNet、边必要量 required；子件 C 有充足库存（排除供给不足干扰）。</summary>
    private static (DomainSolveRequest Req, ConstraintContext Ctx) Fixture(decimal parentNet, decimal required, bool twoSources = false)
    {
        var req = new DomainSolveRequest
        {
            PlanningStart = Day,
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new() { LogicalDemandKey = C, DemandKey = "ORDER_C", AllocationSequence = 10, MaterialId = 100, DemandSequence = 10, NetOutputQty = 1000m },
                new() { LogicalDemandKey = P, DemandKey = "ORDER_P", AllocationSequence = 11, MaterialId = 200, DemandSequence = 11, NetOutputQty = parentNet }
            },
            AllocationLineage = new List<AllocationLineage>
            {
                new() { AllocationSequence = 10, DemandKey = "ORDER_C", SupplyType = "INVENTORY", Quantity = twoSources ? 1m : 100000m, AvailableTime = null }
            }.Concat(twoSources
                ? new[] { new AllocationLineage { AllocationSequence = 10, DemandKey = "ORDER_C", SupplyType = "INVENTORY", Quantity = 100000m, AvailableTime = null } }
                : Array.Empty<AllocationLineage>()).ToList()
        };

        var ctx = new ConstraintContext();
        ctx.CrossMaterialParentToChildren[P] = new List<string> { C };
        ctx.CrossMaterialEdges[(P, C)] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = P, ChildKey = C, RequiredQty = required, LagMinutes = 0m }
        };
        return (req, ctx);
    }

    /// <summary>
    /// 按生产同口径跑若干批：每批传本批净量与**已落定批累计**，
    /// 成功后把预留与逐来源明细叠进只读覆盖层并写四账，返回各批必要量之和。
    /// </summary>
    private static decimal RunBatches(decimal parentNet, decimal required, decimal[] batchQtys, bool passAccumulated, bool twoSources = false, HashSet<string>? sourceSink = null)
    {
        var (req, ctx) = Fixture(parentNet, required, twoSources);
        var accChild = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var accSource = new Dictionary<(string ChildKey, string SourceId), decimal>();
        var reported = new HashSet<string>(StringComparer.Ordinal);
        var landed = 0m;
        var total = 0m;

        foreach (var q in batchQtys)
        {
            var pending = new Dictionary<string, decimal>(StringComparer.Ordinal);
            var floor = Day;
            var status = PhaseTwoInitialScheduler.TryApplySharedSupplyFloor(
                req, new List<FinalTaskDraft>(), P, ctx, pending, reported, ref floor,
                out var details,
                attemptQty: q,
                parentNetOutputQty: parentNet,
                extraConsumedByChild: accChild,
                extraConsumedBySource: accSource,
                attemptedQtyBefore: passAccumulated ? landed : 0m);

            Assert.Equal(PhaseTwoInitialScheduler.SharedSupplyFloorStatus.Ok, status);

            var need = pending.GetValueOrDefault(C);
            total += need;

            // 生产语义：批循环内**只叠只读覆盖层**，全局四账要到方案提交点才写。
            // 若此处同时写全局四账，own 会被双计 ⇒ remaining 归零（夹具错，非代码错）。
            foreach (var d in details)
            {
                var sk = (d.Key.ChildKey, d.Key.SourceId);
                accSource[sk] = accSource.GetValueOrDefault(sk) + d.Value;
                sourceSink?.Add(d.Key.SourceId);
            }
            accChild[C] = accChild.GetValueOrDefault(C) + need;
            landed += q;
        }

        return total;
    }

    /// <summary>
    /// **核心反例**：201 / 三批 67 —— 改前每批独立除法合计 1.9999999999999999999999999999，
    /// 改后累计差分合计**精确 2**。
    /// </summary>
    [Fact]
    public void 三批非整除_累计差分合计精确等于必要量()
    {
        var total = RunBatches(201m, 2m, new[] { 67m, 67m, 67m }, passAccumulated: true);

        Assert.Equal(2m, total);
        Assert.Equal(0, decimal.Compare(total, 2m));
    }

    /// <summary>
    /// **反证**：不传累计（等价改前行为）时，同样三批合计**不等于** 2 ——
    /// 证明本反例真能抓住该缺陷，而不是恒真断言。
    /// </summary>
    [Fact]
    public void 不传累计_同样三批合计偏离整值_证明反例有效()
    {
        // 用必要量 1（而非 2）：2 的情形下 remaining 闸门会把末批削掉残差、反而凑成整值，
        // 掩盖缺陷；1 的情形末批不被削，独立除法的累积残差如实暴露。
        var total = RunBatches(201m, 1m, new[] { 67m, 67m, 67m }, passAccumulated: false);

        Assert.NotEqual(1m, total);
        Assert.True(Math.Abs(total - 1m) < 1e-20m, $"应是极小精度残差，实际差 {1m - total}");
    }

    /// <summary>同一「必要量 1 / 三批 67」情形，传累计后必须精确等于 1。</summary>
    [Fact]
    public void 必要量1三批非整除_传累计后精确()
    {
        var total = RunBatches(201m, 1m, new[] { 67m, 67m, 67m }, passAccumulated: true);
        Assert.Equal(1m, total);
    }

    /// <summary>单批（首批）与改前逐字相同：attemptedQtyBefore 默认 0。</summary>
    [Fact]
    public void 单批整量_与改前一致()
    {
        var total = RunBatches(201m, 2m, new[] { 201m }, passAccumulated: true);
        Assert.Equal(2m, total);
    }

    /// <summary>两批 100/101 本就无残差，改后仍精确。</summary>
    [Fact]
    public void 两批可凑整_合计仍精确()
    {
        var total = RunBatches(201m, 2m, new[] { 100m, 101m }, passAccumulated: true);
        Assert.Equal(2m, total);
    }

    /// <summary>
    /// **部分落定不补造**：只落两批（134 / 201），合计按实际落定量折算，
    /// **严格小于**必要量 2，差额是真实未排，不得凑整。
    /// </summary>
    [Fact]
    public void 部分落定_合计按实际量折算_不凑成必要量()
    {
        var total = RunBatches(201m, 2m, new[] { 67m, 67m }, passAccumulated: true);

        Assert.True(total < 2m, $"部分落定应小于必要量，实际 {total}");
        Assert.Equal(2m * 134m / 201m, total);
    }

    /// <summary>**0号位 v1.9 点名的真实序列**：51+50+50+50 = 201 ⇒ 合计精确 2。</summary>
    [Fact]
    public void 真实序列51_50_50_50_合计精确等于必要量()
    {
        var total = RunBatches(201m, 2m, new[] { 51m, 50m, 50m, 50m }, passAccumulated: true);
        Assert.Equal(2m, total);
    }

    /// <summary>0号位 v1.9 点名的合成序列：100+50+51 = 201 ⇒ 合计精确 2。</summary>
    [Fact]
    public void 合成序列100_50_51_合计精确等于必要量()
    {
        var total = RunBatches(201m, 2m, new[] { 100m, 50m, 51m }, passAccumulated: true);
        Assert.Equal(2m, total);
    }

    /// <summary>
    /// **非末序成功**（0号位 v1.9：仅累计完整 Q 的成功批，非候选列表最后，不给失败批补量）：
    /// 候选 51/50/50/50 中**中间一批失败**，只落第 1、3、4 批（51+50+50=151）。
    /// 合计必须等于按 151 折算的量，**严格小于 2**，不得把失败批的量补进来。
    /// </summary>
    [Fact]
    public void 非末序成功_失败批不补量_合计按实际落定折算()
    {
        var total = RunBatches(201m, 2m, new[] { 51m, 50m, 50m }, passAccumulated: true);
        Assert.Equal(2m * 151m / 201m, total);
        Assert.True(total < 2m, $"非全量落定不得凑成必要量，实际 {total}");
    }

    /// <summary>
    /// **超量**（0号位 v1.9）：候选合计 268 > 父净量 201。
    /// 必要量受本边剩余量上限约束，**合计不得超过必要量 2**（不得超发）。
    /// </summary>
    [Fact]
    public void 候选超量_合计不得超过必要量()
    {
        var total = RunBatches(201m, 2m, new[] { 67m, 67m, 67m, 67m }, passAccumulated: true);
        Assert.True(total <= 2m, $"超量候选不得使必要量超过边需求，实际 {total}");
    }

    /// <summary>
    /// **跨源**（0号位 v1.9）：子件供给来自两条独立库存分片（两个 SourceId）。
    /// 逐批必要量仍须合计精确等于必要量，且**逐来源明细确实跨两个来源**，
    /// 不得因换源而丢量或重复计量。
    /// </summary>
    [Fact]
    public void 跨源供给_合计仍精确且明细跨两源()
    {
        var sources = new HashSet<string>(StringComparer.Ordinal);
        var total = RunBatches(201m, 2m, new[] { 51m, 50m, 50m, 50m },
            passAccumulated: true, twoSources: true, sourceSink: sources);

        Assert.Equal(2m, total);
        Assert.True(sources.Count >= 2, $"应跨至少两个来源，实际 {string.Join(",", sources)}");
    }
}
