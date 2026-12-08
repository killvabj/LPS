using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;
using Xunit.Abstractions;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **0号位 v2.23 §2.3：来源账查询必须是「一次建索引、按 child 查」，不能每个 child 扫全字典。**
///
/// <para>要求原文：「先用 Run 内按 child/source/parent 索引、候选稀疏覆盖，禁止每候选全域复制/全域扫描。
/// 给同一合成输入递增规模的小基准（如 100/1000/10000 真实事件、父边及候选），
/// 耗时/分配内存/实际访问次数与结果一致性；不要求整域重跑，不承诺当前已满足 15min。」</para>
///
/// <para>口径：
/// <list type="bullet">
///   <item>**正确性**：索引路径的结果必须与「朴素逐父扫描」参照实现逐键相同；</item>
///   <item>**规模**：100 / 1,000 / 10,000 笔供给事件 × 10 个父件，记录耗时与分配（输出到测试日志）；</item>
///   <item>不设紧时间断言（避免机器噪声误红），只用宽松上限兜住真正的二次爆炸。</item>
/// </list></para>
/// <para>纯内存、合成夹具，不连库。</para>
/// </summary>
public sealed class K06LedgerIndexScaleTests
{
    private readonly ITestOutputHelper _output;

    public K06LedgerIndexScaleTests(ITestOutputHelper output) => _output = output;

    private static readonly DateTime D0 = new(2026, 12, 20, 8, 0, 0);
    private const string Stage = "STAGE1";
    private const int ParentCount = 10;
    private const decimal PerSourceQty = 10m;
    private const decimal EdgeRequiredQty = 50m;   // 每父 5 个来源

    [Theory]
    [InlineData(100)]
    [InlineData(1000)]
    [InlineData(10000)]
    public void 索引路径与朴素扫描结果一致_规模递增且不爆炸(int sourceCount)
    {
        var (request, constraints, parents) = Build(sourceCount);

        var sw = Stopwatch.StartNew();
        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        var ready = PhaseFiveCompression.ComputeLedgerReadyTimesForTest(request, new List<FinalTaskDraft>(), constraints);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
        sw.Stop();

        _output.WriteLine($"sources={sourceCount:N0} parents={ParentCount} elapsed={sw.ElapsedMilliseconds}ms "
                          + $"allocated={allocated:N0}B readyKeys={ready.Count}");

        // ── 结果一致性：与「朴素逐父扫描」参照实现逐键对比 ──
        var timeline = SharedSupplyLedger.BuildTimelineForDemand(request, null, "C");
        foreach (var parent in parents)
        {
            var expectedAvailable = SharedSupplyLedger.AvailableAfterOthers(
                constraints, "C", parent, timeline, parents);
            var expectedReadyAt = SharedSupplyLedger.EarliestReach(expectedAvailable, EdgeRequiredQty);

            if (expectedReadyAt is null)
            {
                Assert.False(ready.ContainsKey((parent, "C")), $"{parent} 参照判不可达，索引路径不得注记");
                continue;
            }

            Assert.True(ready.ContainsKey((parent, "C")), $"{parent} 参照可达，索引路径缺少注记");
            Assert.Equal(expectedReadyAt.Value, ready[(parent, "C")]);
        }

        // 宽松上限：真出现二次复杂度时这里会先红。
        Assert.True(sw.ElapsedMilliseconds < 5000,
            $"{sourceCount} 笔事件耗时 {sw.ElapsedMilliseconds}ms，超过宽松上限");
    }

    /// <summary>
    /// 每笔供给一个来源；第 i 个来源归属父件 `i % ParentCount`。
    /// 每个父件因此拿到 `sourceCount / ParentCount` 个来源，逐父边提交量与此一致，四账自洽。
    /// </summary>
    private static (DomainSolveRequest Request, ConstraintContext Constraints, List<string> Parents) Build(int sourceCount)
    {
        var lineage = new List<AllocationLineage>(sourceCount);
        for (var i = 0; i < sourceCount; i++)
        {
            lineage.Add(new AllocationLineage
            {
                AllocationSequence = i + 1,
                DemandKey = "C",
                MaterialId = 901,
                SupplyType = "INVENTORY",
                SupplyKey = "S" + (i + 1),
                Quantity = PerSourceQty,
                AvailableTime = D0.AddHours(i)
            });
        }

        var parents = Enumerable.Range(0, ParentCount).Select(p => "P" + p).ToList();

        var request = new DomainSolveRequest
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = D0,
            PlanningEnd = D0.AddDays(400),
            AllocationLineage = lineage,
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new()
                {
                    LogicalDemandKey = "C", DemandKey = "C", AllocationSequence = 1, MaterialId = 901,
                    FactoryId = 1, StartStageCode = Stage, NetOutputQty = sourceCount * PerSourceQty,
                    PlannedProcessQty = sourceCount * PerSourceQty, DemandSequence = 1,
                    RequiredAvailableTime = D0.AddDays(400), QuantityAuthority = QuantityAuthorityValues.None
                }
            }
        };

        var constraints = new ConstraintContext();
        var perParent = new Dictionary<string, decimal>(StringComparer.Ordinal);

        for (var i = 0; i < sourceCount; i++)
        {
            var parent = parents[i % ParentCount];
            var sourceId = "LINEAGE:" + (i + 1);
            constraints.SharedSupplyConsumedBySource[("C", sourceId)] =
                constraints.SharedSupplyConsumedBySource.GetValueOrDefault(("C", sourceId)) + PerSourceQty;
            constraints.SharedSupplyCommittedByParentSource[(parent, "C", sourceId)] =
                constraints.SharedSupplyCommittedByParentSource.GetValueOrDefault((parent, "C", sourceId)) + PerSourceQty;
            perParent[parent] = perParent.GetValueOrDefault(parent) + PerSourceQty;
        }

        foreach (var parent in parents)
        {
            var committed = perParent.GetValueOrDefault(parent);
            constraints.CrossMaterialEdges[(parent, "C")] = new List<ConstraintContext.CrossMaterialEdge>
            {
                new() { ParentKey = parent, ChildKey = "C", RequiredQty = EdgeRequiredQty, LagMinutes = 0m }
            };
            constraints.SharedSupplyCommittedByEdge[(parent, "C")] = committed;
        }

        var total = 0m;
        foreach (var v in perParent.Values) total += v;
        constraints.SharedSupplyConsumedQty["C"] = total;

        return (request, constraints, parents);
    }
}
