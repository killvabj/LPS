using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using LPS.APS.Application.Services;
using LPS.APS.BusinessRules.Loaders;
using LPS.APS.BusinessRules.Repositories;
using LPS.APS.Core.Dto;
using LPS.APS.Core.Enum;
using LPS.APS.Core.Interfaces;
using LPS.APS.Engine.Configuration;
using LPS.APS.Engine.Data;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **冲刺 v1.1 §3.2 唯一入口固定反例**（0号位《致2号位_CYL上线冲刺执行函_v1.1》，2026-12-15）。
///
/// 走真实顺序：ApplyContinuityBucketing（含 C Stage 级绑定）→ FillPiStartStageCodesFromPositions
/// （后置通用回填）→ 断言最终 LPD 起点。
///
/// 反例：真实 PI **仅具名 Next**（StartOperationCode 非空、无 Issue）、无合法 Stage 级自由 C
///   ⇒ C 前置留空后，后置通用 Fill **不得**把具名 Next 的 Stage 借给 C 当加工起点
///   （12-14 合同 §2.2.1/§3.3：具名 Next＝「该工序还有活」属 A/B 真实片，不是「本 Stage 从头做」；
///    440 在制只可能证明对应真实 A/B 片，不得借给 C）。
/// 正例：合法 Stage 级自由保持 Stage；A/B 真 Slice 用自己片的起点；XC-only 按已裁物理定位补本段；
///   受控/多 Stage 歧义留空；无 PI 需求不受影响。
///
/// 全程不触库：编排器 Mock 构造，分桶/回填均为内存纯计算。
/// </summary>
public class FreeStartPostFillCounterexampleTests
{
    private const string Pi = "PI1";
    private const string Wo = "017337508120445";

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
            .Returns(System.Threading.Tasks.Task.CompletedTask);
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

    private static LogicalProductionDemand Demand(decimal qty, string key = "D1", string? pi = Pi) => new()
    {
        LogicalDemandKey = key,
        PlanVersionId = 999,
        DomainKey = "D",
        AllocationSequence = 1,
        DemandKey = "D1",
        MaterialId = 1001,
        FactoryId = 2,
        FactoryCode = "CN",
        StartStageCode = "",
        NetOutputQty = qty,
        PlannedProcessQty = qty,
        ProductionInstructionNo = pi,
        IsContinuation = false
    };

    private static NextOperationContextDto Next(string stage, string? op, decimal qty, string? issue = null) => new()
    {
        ProductionInstructionNo = Pi,
        StartStageCode = stage,
        StartOperationCode = op,
        SliceQty = qty,
        IssueCode = issue,
        IsUnlocated = false
    };

    private static ProductionInstructionPositionResult Pos(
        IReadOnlyList<PositionSlice>? positions = null,
        IReadOnlyList<NextOperationContextDto>? next = null,
        IReadOnlyList<ExistingExecutionContextDto>? existing = null) => new()
    {
        IsSuccess = true,
        Positions = positions ?? Array.Empty<PositionSlice>(),
        NextOperationContexts = next ?? Array.Empty<NextOperationContextDto>(),
        ExistingExecutionContexts = existing ?? Array.Empty<ExistingExecutionContextDto>()
    };

    private static ExistingExecutionContextDto WoCtx(decimal qty) => new()
    {
        ProductionInstructionNo = Pi,
        MESWorkOrderNo = Wo,
        WorkOrderStatus = "IN_PROGRESS",
        StartStageCode = "CN_ASSY",
        StartOperationCode = "M104",
        RouteCode = "R01",
        PathId = 1,
        DerivedRemainingQty = qty,
        Slices = new List<ExistingExecutionSliceDto>
        {
            new() { StartStageCode = "CN_ASSY", StartOperationCode = "M104", StartOperationName = "组装", SliceQty = qty }
        }
    };

    private static PeggingOrchestrator.ContinuityFacts Facts(
        ProductionInstructionPositionResult pos, decimal remaining)
    {
        var resolver = new PeggingOrchestrator.PiOperationCodeResolver(
            new Dictionary<string, IReadOnlyList<RoutingOperationFact>>(StringComparer.Ordinal)
            {
                [Pi] = new[] { new RoutingOperationFact { OperationCode = "M104", OperationName = "组装", RouteCode = "R01" } }
            });
        return new PeggingOrchestrator.ContinuityFacts(
            Array.Empty<PeggingOrchestrator.WipStageLoadRow>(),
            new Dictionary<string, ProductionInstructionPositionResult>(StringComparer.Ordinal) { [Pi] = pos },
            new Dictionary<string, decimal>(StringComparer.Ordinal) { [Pi] = remaining },
            resolver,
            Array.Empty<PiRemainingFact>());
    }

    /// <summary>反例：仅具名 Next（无合法 C）⇒ C 前置留空，后置通用回填不得借具名 Next 给 C 加工起点。</summary>
    [Fact(DisplayName = "反例：仅具名Next无合法C ⇒ 后置回填不得给C加工起点（440不得借给C）")]
    public void NamedNextOnly_FreeC_MustNotGainStartFromPostFill()
    {
        var pos = Pos(
            positions: new[] { new PositionSlice { PositionType = PositionType.STAGE_WAITING, StageCode = "CN_ASSY", Quantity = 220m } },
            next: new[] { Next("CN_ASSY", "M104", 220m) },          // 具名合法 Next（5号 17337508 形态）
            existing: new[] { WoCtx(220m) });
        var facts = Facts(pos, 300m);
        var orch = BuildOrchestrator();

        var (bucketed, _) = orch.ApplyContinuityBucketing(new List<LogicalProductionDemand> { Demand(300m) }, facts);

        var free = bucketed.Single(d => !d.IsContinuation);
        free.NetOutputQty.Should().Be(80m, "Free = Q300 − E220");
        free.StartStageCode.Should().BeEmpty("C 闸：无 Stage 级自由 Next ⇒ Fail Closed 留空");

        // 后置通用回填（真实顺序的下一步）
        PeggingOrchestrator.FillPiStartStageCodesFromPositions(bucketed, facts.PiPositions);

        free.StartStageCode.Should().BeEmpty(
            "具名 Next 属 A/B 真实片（该工序还有活），不是「本 Stage 从头做」；不得借给 C 当加工起点" +
            "（12-14 合同 §2.2.1/§3.3；冲刺 v1.1 §3.2；否则策略键由 (M,null) 变 (M,Dept)、1号位 获得非法自由起点）");
        free.StartOperationCode.Should().BeNull();

        // A/B 真 Slice 不受影响：用自己片的起点
        var cont = bucketed.Single(d => d.IsContinuation);
        cont.StartStageCode.Should().Be("CN_ASSY");
        cont.StartOperationCode.Should().Be("M104");
    }

    /// <summary>正例：合法 Stage 级自由（OP 空、无 Issue、正量）⇒ C 绑定保持，后置不覆盖。</summary>
    [Fact(DisplayName = "正例：合法Stage级自由 ⇒ C绑定Stage保持")]
    public void LegalStageLevelFree_KeepsStage()
    {
        var pos = Pos(
            positions: new[] { new PositionSlice { PositionType = PositionType.FIRST_STAGE_PENDING, StageCode = "CN_ASSY", Quantity = 80m } },
            next: new[] { Next("CN_ASSY", null, 80m) });
        var facts = Facts(pos, 80m);
        var orch = BuildOrchestrator();

        var (bucketed, _) = orch.ApplyContinuityBucketing(new List<LogicalProductionDemand> { Demand(80m) }, facts);
        PeggingOrchestrator.FillPiStartStageCodesFromPositions(bucketed, facts.PiPositions);

        var free = bucketed.Single(d => !d.IsContinuation);
        free.StartStageCode.Should().Be("CN_ASSY");
        free.StartOperationCode.Should().BeNull("C 只到 Stage 级");
    }

    /// <summary>正例：XC-only（已裁物理定位）⇒ 后置补 XC 本段，唯一 Stage 才补。</summary>
    [Fact(DisplayName = "正例：XC-only已裁定位 ⇒ 补XC本段")]
    public void XcOnly_FillsXcStage()
    {
        var pos = Pos(positions: new[] { new PositionSlice { PositionType = PositionType.XC, StageCode = "CN_SURF", Quantity = 100m } });
        var facts = Facts(pos, 100m);
        var orch = BuildOrchestrator();

        var (bucketed, _) = orch.ApplyContinuityBucketing(new List<LogicalProductionDemand> { Demand(100m) }, facts);
        var free = bucketed.Single(d => !d.IsContinuation);
        free.StartStageCode.Should().BeEmpty("XC 不产 Next ⇒ C 闸留空");

        PeggingOrchestrator.FillPiStartStageCodesFromPositions(bucketed, facts.PiPositions);
        free.StartStageCode.Should().Be("CN_SURF", "PM v1.5：XC-only 唯一 Stage 补本段（物理定位，非自动加工资格）");
    }

    /// <summary>正例：受控 Next（Issue 非空）⇒ 前后都留空。</summary>
    [Fact(DisplayName = "正例：受控Next ⇒ 留空不回填")]
    public void ControlledNext_StaysEmpty()
    {
        var pos = Pos(next: new[] { Next("CN_ASSY", null, 80m, "NEXT_OPERATION_AMBIGUOUS") });
        var facts = Facts(pos, 80m);
        var orch = BuildOrchestrator();

        var (bucketed, _) = orch.ApplyContinuityBucketing(new List<LogicalProductionDemand> { Demand(80m) }, facts);
        PeggingOrchestrator.FillPiStartStageCodesFromPositions(bucketed, facts.PiPositions);

        bucketed.Single(d => !d.IsContinuation).StartStageCode.Should().BeEmpty();
    }

    /// <summary>正例：多 Stage 级歧义 ⇒ 不猜，前后都留空。</summary>
    [Fact(DisplayName = "正例：多Stage歧义 ⇒ 留空不猜")]
    public void MultiStageAmbiguous_StaysEmpty()
    {
        var pos = Pos(next: new[] { Next("CN_ASSY", null, 40m), Next("CN_SURF", null, 40m) });
        var facts = Facts(pos, 80m);
        var orch = BuildOrchestrator();

        var (bucketed, _) = orch.ApplyContinuityBucketing(new List<LogicalProductionDemand> { Demand(80m) }, facts);
        PeggingOrchestrator.FillPiStartStageCodesFromPositions(bucketed, facts.PiPositions);

        bucketed.Single(d => !d.IsContinuation).StartStageCode.Should().BeEmpty();
    }

    /// <summary>正例：无 PI 需求（纯 LT 等）⇒ 两步都不触碰。</summary>
    [Fact(DisplayName = "正例：无PI需求不受影响")]
    public void NoPi_Unaffected()
    {
        var pos = Pos(next: new[] { Next("CN_ASSY", null, 80m) });
        var facts = Facts(pos, 80m);
        var orch = BuildOrchestrator();

        var (bucketed, _) = orch.ApplyContinuityBucketing(new List<LogicalProductionDemand> { Demand(80m, pi: null) }, facts);
        PeggingOrchestrator.FillPiStartStageCodesFromPositions(bucketed, facts.PiPositions);

        bucketed.Single().StartStageCode.Should().BeEmpty();
    }
}