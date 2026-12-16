using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LPS.APS.Application.Models;
using LPS.APS.Application.Services;
using LPS.APS.BusinessRules.Calculators;
using LPS.APS.BusinessRules.Loaders;
using LPS.APS.BusinessRules.Repositories;
using LPS.APS.Core.Dto;
using LPS.APS.Core.Interfaces;
using LPS.APS.Engine.Configuration;
using LPS.APS.Engine.Data;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;
using Xunit.Abstractions;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **冲刺 v1.9 §6.1＋PI消费速查v1.2 §4 联合验收（2号位消费侧）**。
///
/// 5号位 r15068 三个现成 fixture（JSON 逐字转录自 fengjun《CylB20261215ZeroQtyGateTests》，
/// 源自 E2 原件 inputs.json）→ 跑 5号 计算器（r15078）→ 结果进我方**真实消费链**：
/// ApplyContinuityBucketing → FillPiStartStageCodesFromPositions → BuildPiStageQuantityBaselines
/// → ResolveStageBaseline(G/O) → BuildStates(策略键/态)。每案例输出联合表行并断言合同期望。
///
/// Q 口径（PI速查v1.2 §4）：原 Run 真实 Q 未取得 ⇒ **显式夹具 Q=R**（标注，不称原 Run 结果）。
/// MSDC/规则为夹具（部门取 fixture OperationProgress.ProductionDepartmentId；规则空＝明确 Missing）。
/// 15012898 净化例（PI-1）夹具待 5号 转交，本文件先覆盖三 fixture；r15069 反例见
/// FreeStartPostFillCounterexampleTests（同轮联合表引用）。不触库、不新 Run。
/// </summary>
public class PiConsumptionJointAcceptanceTests
{
    private readonly ITestOutputHelper _out;
    public PiConsumptionJointAcceptanceTests(ITestOutputHelper o) { _out = o; }

    private const string J16392780 = """
{"ProductionInstructionNo":"16392780","MaterialId":265259,"MaterialCode":"FINAL_FG-JCDQ32-25","FactoryId":2,"FactoryCode":"CN","ErpRemainingQty":20.0,"ErpReceivedQty":0.0,"StageProgress":[{"StageCode":"CN_ASSY","GoodCompletedQty":0.0,"PlannedQty":20.0,"RemainingQty":20.0,"StageSequence":10,"SnapshotId":null,"UpdatedAt":null}],"OperationProgress":[{"OperationCode":"组装","OperationName":"组装","StageCode":"CN_ASSY","RouteCode":"配品,组装1","TechProcessNum":null,"ResolvedPathId":null,"ProductionDepartmentId":1046,"MESWorkOrderNo":"016392780121524","PlannedQty":20.0,"GoodQty":0.0,"RemainingQty":20.0,"OperationSequence":0,"LastReportTime":null,"LastReportResourceCode":"763-3","SnapshotId":null,"UpdatedAt":"2026-12-15T08:27:13.8023145"}],"PiInventories":[],"XcFacts":[],"TransitFacts":[],"StagePath":[{"StageCode":"CN_ASSY","StageSequence":10,"IsStartStage":true,"IsEndStage":false},{"StageCode":"CN_FINAL","StageSequence":20,"IsStartStage":false,"IsEndStage":true}],"CrossFactoryEdges":[],"StrongFacts":[],"WorkOrders":[],"RoutingOperations":[{"OperationCode":"M201","OperationName":"端盖ASSY","StageCode":"CN_ASSY","RouteCode":"配品,(磁石ASSY,端盖ASSY),组装1,活塞挤压,捆包","PathId":2},{"OperationCode":"M202","OperationName":"磁石ASSY","StageCode":"CN_ASSY","RouteCode":"配品,(磁石ASSY,端盖ASSY),组装1,活塞挤压,捆包","PathId":2},{"OperationCode":"M301","OperationName":"组装1","StageCode":"CN_ASSY","RouteCode":"配品,(磁石ASSY,端盖ASSY),组装1,活塞挤压,捆包","PathId":2},{"OperationCode":"M401","OperationName":"活塞挤压","StageCode":"CN_ASSY","RouteCode":"配品,(磁石ASSY,端盖ASSY),组装1,活塞挤压,捆包","PathId":2},{"OperationCode":"M501","OperationName":"捆包","StageCode":"CN_ASSY","RouteCode":"配品,(磁石ASSY,端盖ASSY),组装1,活塞挤压,捆包","PathId":2},{"OperationCode":"M102","OperationName":"组装","StageCode":"CN_ASSY","RouteCode":"配品,组装1","PathId":1}],"RoutingDependencies":[{"FromOperationCode":"M201","ToOperationCode":"M301","DependencyType":"ES","RouteCode":"配品,(磁石ASSY,端盖ASSY),组装1,活塞挤压,捆包","PathId":2},{"FromOperationCode":"M202","ToOperationCode":"M301","DependencyType":"ES","RouteCode":"配品,(磁石ASSY,端盖ASSY),组装1,活塞挤压,捆包","PathId":2},{"FromOperationCode":"M301","ToOperationCode":"M401","DependencyType":"ES","RouteCode":"配品,(磁石ASSY,端盖ASSY),组装1,活塞挤压,捆包","PathId":2},{"FromOperationCode":"M401","ToOperationCode":"M501","DependencyType":"ES","RouteCode":"配品,(磁石ASSY,端盖ASSY),组装1,活塞挤压,捆包","PathId":2}],"FrozenParameterSnapshotId":null,"PiXcSourceUnavailable":false}
""";

    private const string J16557831 = """
{"ProductionInstructionNo":"16557831","MaterialId":307076,"MaterialCode":"FINAL_FG-MGPM32-100AZ-XC8","FactoryId":2,"FactoryCode":"CN","ErpRemainingQty":4.0,"ErpReceivedQty":2.0,"StageProgress":[{"StageCode":"CN_ASSY","GoodCompletedQty":0.0,"PlannedQty":6.0,"RemainingQty":4.0,"StageSequence":10,"SnapshotId":null,"UpdatedAt":null}],"OperationProgress":[{"OperationCode":"组装","OperationName":"组装","StageCode":"CN_ASSY","RouteCode":"配品,组装","TechProcessNum":null,"ResolvedPathId":null,"ProductionDepartmentId":1096,"MESWorkOrderNo":"016557831120659","PlannedQty":6.0,"GoodQty":0.0,"RemainingQty":6.0,"OperationSequence":0,"LastReportTime":null,"LastReportResourceCode":"759-2","SnapshotId":null,"UpdatedAt":"2026-12-06T07:50:12.4295399"}],"PiInventories":[],"XcFacts":[],"TransitFacts":[],"StagePath":[{"StageCode":"CN_ASSY","StageSequence":10,"IsStartStage":true,"IsEndStage":false},{"StageCode":"CN_FINAL","StageSequence":20,"IsStartStage":false,"IsEndStage":true}],"CrossFactoryEdges":[],"StrongFacts":[],"WorkOrders":[],"RoutingOperations":[{"OperationCode":"M102","OperationName":"组装","StageCode":"CN_ASSY","RouteCode":"配品,组装","PathId":1}],"RoutingDependencies":[],"FrozenParameterSnapshotId":null,"PiXcSourceUnavailable":false}
""";

    private const string J17363735 = """
{"ProductionInstructionNo":"17363735","MaterialId":928612,"MaterialCode":"WIP-MB-32CAC1247-050","FactoryId":6,"FactoryCode":"TJ","ErpRemainingQty":4334.0,"ErpReceivedQty":0.0,"StageProgress":[{"StageCode":"TJ_MACH","GoodCompletedQty":276.0,"PlannedQty":8668.0,"RemainingQty":8392.0,"StageSequence":10,"SnapshotId":null,"UpdatedAt":null}],"OperationProgress":[{"OperationCode":"NC","OperationName":"NC","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","TechProcessNum":"J301,J302,J303,J304,J305","ResolvedPathId":3,"ProductionDepartmentId":893,"MESWorkOrderNo":"17363735121082","PlannedQty":4334.0,"GoodQty":0.0,"RemainingQty":4334.0,"OperationSequence":0,"LastReportTime":"2026-12-10T17:23:00.0000000","LastReportResourceCode":"2507","SnapshotId":null,"UpdatedAt":"2026-12-14T08:08:00.1530000"},{"OperationCode":"NC","OperationName":"NC","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","TechProcessNum":"J101,J102,J103,J104,J105","ResolvedPathId":1,"ProductionDepartmentId":893,"MESWorkOrderNo":"17363735121498","PlannedQty":4334.0,"GoodQty":276.0,"RemainingQty":4058.0,"OperationSequence":0,"LastReportTime":"2026-12-14T09:20:00.0000000","LastReportResourceCode":"2459","SnapshotId":null,"UpdatedAt":"2026-12-14T13:34:41.8322472"}],"PiInventories":[],"XcFacts":[],"TransitFacts":[],"StagePath":[{"StageCode":"TJ_MACH","StageSequence":10,"IsStartStage":true,"IsEndStage":true}],"CrossFactoryEdges":[],"StrongFacts":[],"WorkOrders":[{"PI":"17363735","MESWorkOrderNo":"17363735121498","MaterialCode":"WIP-MB-32CAC1247-050","PlannedQty":4334.0,"WorkOrderStatus":"IN_PROGRESS","DataCutoffTime":"2026-12-15T09:15:13.1766667"}],"RoutingOperations":[{"OperationCode":"J101","OperationName":"NC","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":1},{"OperationCode":"J102","OperationName":"挤丝","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":1},{"OperationCode":"J103","OperationName":"清洗","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":1},{"OperationCode":"J104","OperationName":"外观检查","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":1},{"OperationCode":"J105","OperationName":"出库","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":1},{"OperationCode":"J201","OperationName":"NC","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":2},{"OperationCode":"J202","OperationName":"挤丝","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":2},{"OperationCode":"J203","OperationName":"清洗","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":2},{"OperationCode":"J204","OperationName":"外观检查","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":2},{"OperationCode":"J205","OperationName":"出库","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":2},{"OperationCode":"J301","OperationName":"NC","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":3},{"OperationCode":"J302","OperationName":"挤丝","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":3},{"OperationCode":"J303","OperationName":"清洗","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":3},{"OperationCode":"J304","OperationName":"外观检查","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":3},{"OperationCode":"J305","OperationName":"出库","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":3},{"OperationCode":"J601","OperationName":"NC","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":6},{"OperationCode":"J602","OperationName":"挤丝","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":6},{"OperationCode":"J603","OperationName":"清洗","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":6},{"OperationCode":"J604","OperationName":"外观检查","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":6},{"OperationCode":"J605","OperationName":"出库","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":6}],"RoutingDependencies":[{"FromOperationCode":"J101","ToOperationCode":"J102","DependencyType":"ES","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":1},{"FromOperationCode":"J102","ToOperationCode":"J103","DependencyType":"ES","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":1},{"FromOperationCode":"J103","ToOperationCode":"J104","DependencyType":"ES","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":1},{"FromOperationCode":"J104","ToOperationCode":"J105","DependencyType":"ES","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":1},{"FromOperationCode":"J201","ToOperationCode":"J202","DependencyType":"ES","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":2},{"FromOperationCode":"J202","ToOperationCode":"J203","DependencyType":"ES","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":2},{"FromOperationCode":"J203","ToOperationCode":"J204","DependencyType":"ES","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":2},{"FromOperationCode":"J204","ToOperationCode":"J205","DependencyType":"ES","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":2},{"FromOperationCode":"J301","ToOperationCode":"J302","DependencyType":"ES","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":3},{"FromOperationCode":"J302","ToOperationCode":"J303","DependencyType":"ES","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":3},{"FromOperationCode":"J303","ToOperationCode":"J304","DependencyType":"ES","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":3},{"FromOperationCode":"J304","ToOperationCode":"J305","DependencyType":"ES","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":3},{"FromOperationCode":"J601","ToOperationCode":"J602","DependencyType":"ES","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":6},{"FromOperationCode":"J602","ToOperationCode":"J603","DependencyType":"ES","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":6},{"FromOperationCode":"J603","ToOperationCode":"J604","DependencyType":"ES","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":6},{"FromOperationCode":"J604","ToOperationCode":"J605","DependencyType":"ES","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":6}],"FrozenParameterSnapshotId":null,"PiXcSourceUnavailable":false}
""";

    private static ProductionInstructionPositionInput Parse(string json) =>
        JsonSerializer.Deserialize<ProductionInstructionPositionInput>(json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    private static PeggingOrchestrator BuildOrchestrator()
    {
        var options = Options.Create(new DatabaseOptions
        {
            APS = new DatabaseConnectionOptions { ConnectionString = "Server=(local);Database=APS" },
            ODS = new DatabaseConnectionOptions { ConnectionString = "Server=(local);Database=ODS" },
            Auth = new DatabaseConnectionOptions { ConnectionString = "Server=(local);Database=Auth" }
        });
        var guard = new Mock<IDepartmentScopeGuard>();
        guard.Setup(g => g.EnsureAsync(It.IsAny<long?>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        return new PeggingOrchestrator(
            Mock.Of<IDemandSupplyHardLockRepository>(),
            new DatabaseConnectionManager(options),
            NullLogger<PeggingOrchestrator>.Instance,
            Mock.Of<IFiniteCapacityScheduler>(),
            Mock.Of<IDemandPriorityExecutor>(),
            Mock.Of<IDemandPriorityConfigProvider>(),
            Mock.Of<IFrozenStrategySnapshotProvider>(),
            Mock.Of<ITimedSupplyFactLoader>(),
            Mock.Of<IProcurementManualEtaRepository>(),
            Mock.Of<IProductionInstructionPositionCalculator>(),
            Mock.Of<IProductionInstructionPositionSnapshotRepository>(),
            guard.Object);
    }

    private sealed record JointResult(
        ProductionInstructionPositionResult Calc,
        List<LogicalProductionDemand> Bucketed,
        IReadOnlyList<PiStageQuantityBaseline> Baselines,
        List<BatchPolicyStateSnapshot> States);

    private async Task<JointResult> RunJoint(string json, decimal fixtureQ, int fixtureDept)
    {
        var input = Parse(json);
        var pi = input.ProductionInstructionNo;
        var calc = new ProductionInstructionPositionCalculator(NullLogger<ProductionInstructionPositionCalculator>.Instance);
        var result = (await calc.CalculateProductionInstructionPositionsAsync(
            new[] { input }, new FrozenFactParameters(), CancellationToken.None)).First();

        var demand = new LogicalProductionDemand
        {
            LogicalDemandKey = $"ORDER_999_{input.MaterialCode}_{input.FactoryId}",
            PlanVersionId = 999,
            DomainKey = "FAMILY_CYL",
            AllocationSequence = 1,
            DemandKey = "J1",
            MaterialId = input.MaterialId,
            FactoryId = input.FactoryId,
            FactoryCode = input.FactoryCode,
            StartStageCode = "",
            NetOutputQty = fixtureQ,
            PlannedProcessQty = fixtureQ,
            ProductionInstructionNo = pi,
            IsContinuation = false
        };
        var resolver = new PeggingOrchestrator.PiOperationCodeResolver(
            new Dictionary<string, IReadOnlyList<RoutingOperationFact>>(StringComparer.Ordinal)
            {
                [pi] = input.RoutingOperations.Select(o => new RoutingOperationFact
                {
                    OperationCode = o.OperationCode,
                    OperationName = o.OperationName,
                    RouteCode = o.RouteCode
                }).ToList()
            });
        var facts = new PeggingOrchestrator.ContinuityFacts(
            Array.Empty<PeggingOrchestrator.WipStageLoadRow>(),
            new Dictionary<string, ProductionInstructionPositionResult>(StringComparer.Ordinal) { [pi] = result },
            new Dictionary<string, decimal>(StringComparer.Ordinal) { [pi] = input.ErpRemainingQty },
            resolver,
            new[]
            {
                new PiRemainingFact
                {
                    ProductionInstructionNo = pi,
                    MaterialId = input.MaterialId,
                    FactoryId = input.FactoryId,
                    PiQuantity = input.ErpRemainingQty + (input.ErpReceivedQty ?? 0m),
                    PiReceivedQty = input.ErpReceivedQty,
                    PiRemainingQty = input.ErpRemainingQty
                }
            });

        var orch = BuildOrchestrator();
        var (bucketed, _) = orch.ApplyContinuityBucketing(new List<LogicalProductionDemand> { demand }, facts);
        PeggingOrchestrator.FillPiStartStageCodesFromPositions(bucketed, facts.PiPositions);
        var baselines = orch.BuildPiStageQuantityBaselines(bucketed, facts);

        // 策略键：有起点的需求按夹具 MSDC（部门＝fixture 工序行部门）；空起点键 (M,null) 如实入键域
        var keys = bucketed
            .Select(d => (d.MaterialId, string.IsNullOrEmpty(d.StartStageCode) ? (int?)null : fixtureDept))
            .Distinct().ToList();
        var states = TaskSplitRuleConfigProjector.BuildStates(
            Array.Empty<BatchPolicyRuleSnapshot>(), keys, new DateTime(2026, 12, 16));

        _out.WriteLine($"[联合表] PI={pi} 夹具Q={fixtureQ} R={input.ErpRemainingQty} D={input.ErpReceivedQty}");
        _out.WriteLine("  Calc.NEXT=" + string.Join(" | ", result.NextOperationContexts.Select(c =>
            (string.IsNullOrEmpty(c.StartOperationCode) ? "NULL" : c.StartOperationCode) + "@" + c.SliceQty + "|" + (c.IssueCode ?? "-"))));
        _out.WriteLine("  Calc.POS=" + string.Join("/", result.Positions.Select(p => p.PositionType + "@" + p.Quantity)));
        _out.WriteLine("  Calc.EXTS=" + string.Join("/", result.ExistingExecutionContexts.Select(e =>
            e.MESWorkOrderNo + "[" + string.Join(",", e.Slices.Select(s => (s.StartOperationCode ?? s.StartOperationName) + "@" + s.SliceQty)) + "]")));
        foreach (var d in bucketed)
            _out.WriteLine($"  LPD {d.LogicalDemandKey}: Cont={d.IsContinuation} Q={d.NetOutputQty} Start={d.StartStageCode}/{d.StartOperationCode ?? "null"} CKey={d.ContinuationKey ?? "-"} Route={d.RouteCode ?? "-"}/Path={d.PathId?.ToString() ?? "-"}");
        foreach (var b in baselines)
            _out.WriteLine($"  Baseline {b.ProductionInstructionNo}×{b.StageCode}: Free={b.StageFreeEligibleQty} Committed={b.AlreadyCommittedQty}");
        foreach (var s in states)
            _out.WriteLine($"  PolicyState M={s.MaterialId} Dept={s.ProductionDepartmentId?.ToString() ?? "null"} State={s.State} MatchSource={s.MatchSource}");
        return new JointResult(result, bucketed, baselines, states);
    }

    [Fact(DisplayName = "16392780：零量历史→Stage级自由20 ⇒ C=20绑CN_ASSY、OP空、G20/O0、明确Missing")]
    public async Task Case_16392780_StageLevelFree_FormsC()
    {
        var r = await RunJoint(J16392780, fixtureQ: 20m, fixtureDept: 1046);

        var free = r.Bucketed.Should().ContainSingle(d => !d.IsContinuation).Subject;
        free.NetOutputQty.Should().Be(20m);
        free.StartStageCode.Should().Be("CN_ASSY", "合法 Stage 级自由 ⇒ C 绑定该 Stage");
        free.StartOperationCode.Should().BeNull("C 只到 Stage 级，不预选小工序");
        r.Bucketed.Should().NotContain(d => d.IsContinuation, "无当前 WO ⇒ 不产 A/B");

        var b = r.Baselines.Should().ContainSingle().Subject;
        b.StageCode.Should().Be("CN_ASSY");
        b.StageFreeEligibleQty.Should().Be(20m);
        b.AlreadyCommittedQty.Should().Be(0m);

        var (g, o, blocked, _) = PeggingOrchestrator.ResolveStageBaseline(
            r.Calc.NextOperationContexts, r.Calc.ExistingExecutionContexts,
            "FINAL_FG-JCDQ32-25", 265259, "CN_ASSY");
        g.Should().Be(20m);
        o.Should().Be(0m);
        blocked.Should().BeFalse();

        var st = r.States.Should().ContainSingle(s => s.MaterialId == 265259 && s.ProductionDepartmentId == 1046).Subject;
        st.State.Should().Be(BatchPolicyState.Missing, "完整合法键＋无规则＝明确 Missing（B-010 软 Preferred 可用）");
    }

    [Fact(DisplayName = "16557831：R4/D2 零量历史→Stage级自由4 ⇒ C=4、Received不重复扣")]
    public async Task Case_16557831_R4D2_FreePerR()
    {
        var r = await RunJoint(J16557831, fixtureQ: 4m, fixtureDept: 1096);

        var free = r.Bucketed.Should().ContainSingle(d => !d.IsContinuation).Subject;
        free.NetOutputQty.Should().Be(4m, "夹具 Q=R=4；D=2 已在 R 中扣过，不得重复扣");
        free.StartStageCode.Should().Be("CN_ASSY");
        free.StartOperationCode.Should().BeNull();

        var b = r.Baselines.Should().ContainSingle().Subject;
        b.StageFreeEligibleQty.Should().Be(4m);
        b.AlreadyCommittedQty.Should().Be(0m);

        var (g, o, blocked, _) = PeggingOrchestrator.ResolveStageBaseline(
            r.Calc.NextOperationContexts, r.Calc.ExistingExecutionContexts,
            "FINAL_FG-MGPM32-100AZ-XC8", 307076, "CN_ASSY");
        g.Should().Be(4m);
        o.Should().Be(0m);
        blocked.Should().BeFalse();
    }

    [Fact(DisplayName = "17363735：当前WO正量 ⇒ E=4334逐片A/B、同ContinuationKey、C=0、具名Next不借C")]
    public async Task Case_17363735_CurrentWo_ContinuationPreserved()
    {
        var r = await RunJoint(J17363735, fixtureQ: 4334m, fixtureDept: 893);

        var cont = r.Bucketed.Where(d => d.IsContinuation).ToList();
        cont.Should().NotBeEmpty("真实 IN_PROGRESS WO ⇒ A/B 续作片");
        cont.Sum(d => d.NetOutputQty).Should().Be(4334m, "E=J101@4058+J102@276=4334，原片一次消费");
        cont.Should().OnlyContain(d => d.LogicalDemandKey.Contains("/WO:17363735121498"), "原 WO 身份保留");
        cont.Select(d => d.ContinuationKey).Distinct().Should().HaveCount(1, "同 WO 一个 ContinuationKey");
        cont.Should().OnlyContain(d => d.RouteCode == "NC,挤丝,清洗,外观检查,出库" && d.PathId == 1, "真实工单路径固定");

        var free = r.Bucketed.Where(d => !d.IsContinuation).ToList();
        free.Should().BeEmpty("Q=E=4334 ⇒ 无自由需求；具名 Next 不得借给 C（r15069 口径）");

        r.Baselines.Should().BeEmpty("A/B 连续份额不参加新增 Stage 执行批基线");

        var (g, o, blocked, _) = PeggingOrchestrator.ResolveStageBaseline(
            r.Calc.NextOperationContexts, r.Calc.ExistingExecutionContexts,
            "WIP-MB-32CAC1247-050", 928612, "TJ_MACH");
        g.Should().Be(4334m, "G=具名 Next NC@4058+挤丝@276（无 Issue、同 Stage）");
        o.Should().Be(4334m, "O=G 内真实执行占用＝Existing J101@4058+J102@276");
        blocked.Should().BeFalse();
    }
}
