using System.Text.Json;
using LPS.APS.BusinessRules.Calculators;
using LPS.APS.Core.Dto;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LPS.APS.Tests.Position5.Calculators;

/// <summary>
/// 12-16《PI最后一个最小净化案例执行函 v1.0》：PI 15012898（N927/D925/R2，BJ_MACH，
/// 历史精修312、无当前WO/XC/在途）。修前(E2历史输出)＝null@2 AMBIGUOUS(HIST_RESIDUAL_UNPROVEN)；
/// 本判据修正(histPartial=节点正量超H解释力，非链洞落差)后应＝BJ_MACH Stage级自由2、OP空、Issue空。
/// 负例＝同一正量存在H解释不了的第二路径证据 ⇒ 维持受控（既有护栏不放宽）。
/// </summary>
[Collection("Position5")]
public class Pi15012898PurificationTests
{
    private static readonly JsonSerializerOptions Opts = new() { PropertyNameCaseInsensitive = true };
    private static ProductionInstructionPositionCalculator Calc() =>
        new(NullLogger<ProductionInstructionPositionCalculator>.Instance);

    private const string FIX_POS = """
{"ProductionInstructionNo":"15012898","MaterialId":835556,"MaterialCode":"WIP-C2Q63A-AL132-125","FactoryId":2,"FactoryCode":"CN","ErpRemainingQty":2.0,"ErpReceivedQty":925.0,"StageProgress":[{"StageCode":"BJ_MACH","GoodCompletedQty":0.0,"PlannedQty":927.0,"RemainingQty":2.0,"StageSequence":10,"SnapshotId":null,"UpdatedAt":null}],"OperationProgress":[{"OperationCode":"精修","OperationName":"精修","StageCode":"BJ_MACH","RouteCode":"切断,NC,清洗,精修","TechProcessNum":"J101,J102,J103,J104","ResolvedPathId":1,"ProductionDepartmentId":933,"MESWorkOrderNo":"15012898102033","PlannedQty":927.0,"GoodQty":312.0,"RemainingQty":615.0,"OperationSequence":0,"LastReportTime":"2026-07-23T11:10:45.0000000","LastReportResourceCode":null,"SnapshotId":null,"UpdatedAt":"2026-07-23T16:33:52.7671673"}],"PiInventories":[],"XcFacts":[],"TransitFacts":[],"StagePath":[{"StageCode":"BJ_MACH","StageSequence":10,"IsStartStage":true,"IsEndStage":false},{"StageCode":"BJ_SURF","StageSequence":20,"IsStartStage":false,"IsEndStage":true}],"CrossFactoryEdges":[],"StrongFacts":[],"WorkOrders":[],"RoutingOperations":[{"OperationCode":"J101","OperationName":"切断","StageCode":"BJ_MACH","RouteCode":"切断,NC,清洗,精修","PathId":1},{"OperationCode":"J102","OperationName":"NC","StageCode":"BJ_MACH","RouteCode":"切断,NC,清洗,精修","PathId":1},{"OperationCode":"J103","OperationName":"清洗","StageCode":"BJ_MACH","RouteCode":"切断,NC,清洗,精修","PathId":1},{"OperationCode":"J104","OperationName":"精修","StageCode":"BJ_MACH","RouteCode":"切断,NC,清洗,精修","PathId":1},{"OperationCode":"J201","OperationName":"切断","StageCode":"BJ_MACH","RouteCode":"切断,NC,清洗,精修","PathId":2},{"OperationCode":"J202","OperationName":"NC","StageCode":"BJ_MACH","RouteCode":"切断,NC,清洗,精修","PathId":2},{"OperationCode":"J203","OperationName":"清洗","StageCode":"BJ_MACH","RouteCode":"切断,NC,清洗,精修","PathId":2},{"OperationCode":"J204","OperationName":"精修","StageCode":"BJ_MACH","RouteCode":"切断,NC,清洗,精修","PathId":2},{"OperationCode":"J301","OperationName":"切断","StageCode":"BJ_MACH","RouteCode":"切断,NC,清洗,精修","PathId":3},{"OperationCode":"J302","OperationName":"NC","StageCode":"BJ_MACH","RouteCode":"切断,NC,清洗,精修","PathId":3},{"OperationCode":"J303","OperationName":"清洗","StageCode":"BJ_MACH","RouteCode":"切断,NC,清洗,精修","PathId":3},{"OperationCode":"J304","OperationName":"精修","StageCode":"BJ_MACH","RouteCode":"切断,NC,清洗,精修","PathId":3}],"RoutingDependencies":[{"FromOperationCode":"J101","ToOperationCode":"J102","DependencyType":"ES","RouteCode":"切断,NC,清洗,精修","PathId":1},{"FromOperationCode":"J102","ToOperationCode":"J103","DependencyType":"ES","RouteCode":"切断,NC,清洗,精修","PathId":1},{"FromOperationCode":"J103","ToOperationCode":"J104","DependencyType":"ES","RouteCode":"切断,NC,清洗,精修","PathId":1},{"FromOperationCode":"J201","ToOperationCode":"J202","DependencyType":"ES","RouteCode":"切断,NC,清洗,精修","PathId":2},{"FromOperationCode":"J202","ToOperationCode":"J203","DependencyType":"ES","RouteCode":"切断,NC,清洗,精修","PathId":2},{"FromOperationCode":"J203","ToOperationCode":"J204","DependencyType":"ES","RouteCode":"切断,NC,清洗,精修","PathId":2},{"FromOperationCode":"J301","ToOperationCode":"J302","DependencyType":"ES","RouteCode":"切断,NC,清洗,精修","PathId":3},{"FromOperationCode":"J302","ToOperationCode":"J303","DependencyType":"ES","RouteCode":"切断,NC,清洗,精修","PathId":3},{"FromOperationCode":"J303","ToOperationCode":"J304","DependencyType":"ES","RouteCode":"切断,NC,清洗,精修","PathId":3}],"FrozenParameterSnapshotId":null,"PiXcSourceUnavailable":false}
""";
    private const string FIX_NEG = """
{"ProductionInstructionNo":"15012898","MaterialId":835556,"MaterialCode":"WIP-C2Q63A-AL132-125","FactoryId":2,"FactoryCode":"CN","ErpRemainingQty":2.0,"ErpReceivedQty":925.0,"StageProgress":[{"StageCode":"BJ_MACH","GoodCompletedQty":0.0,"PlannedQty":927.0,"RemainingQty":2.0,"StageSequence":10,"SnapshotId":null,"UpdatedAt":null}],"OperationProgress":[{"OperationCode":"精修","OperationName":"精修","StageCode":"BJ_MACH","RouteCode":"切断,NC,清洗,精修","TechProcessNum":"J101,J102,J103,J104","ResolvedPathId":1,"ProductionDepartmentId":933,"MESWorkOrderNo":"15012898102033","PlannedQty":927.0,"GoodQty":312.0,"RemainingQty":615.0,"OperationSequence":0,"LastReportTime":"2026-07-23T11:10:45.0000000","LastReportResourceCode":null,"SnapshotId":null,"UpdatedAt":"2026-07-23T16:33:52.7671673"},{"OperationCode":"精修","OperationName":"精修","StageCode":"BJ_MACH","RouteCode":"切断,NC,清洗,精修","TechProcessNum":"J101,J102,J103,J104","ResolvedPathId":101,"ProductionDepartmentId":933,"MESWorkOrderNo":"015012898099999","PlannedQty":927.0,"GoodQty":312.0,"RemainingQty":615.0,"OperationSequence":0,"LastReportTime":"2026-07-23T11:10:45.0000000","LastReportResourceCode":null,"SnapshotId":null,"UpdatedAt":"2026-07-23T16:33:52.7671673"}],"PiInventories":[],"XcFacts":[],"TransitFacts":[],"StagePath":[{"StageCode":"BJ_MACH","StageSequence":10,"IsStartStage":true,"IsEndStage":false},{"StageCode":"BJ_SURF","StageSequence":20,"IsStartStage":false,"IsEndStage":true}],"CrossFactoryEdges":[],"StrongFacts":[],"WorkOrders":[],"RoutingOperations":[{"OperationCode":"J101","OperationName":"切断","StageCode":"BJ_MACH","RouteCode":"切断,NC,清洗,精修","PathId":1},{"OperationCode":"J102","OperationName":"NC","StageCode":"BJ_MACH","RouteCode":"切断,NC,清洗,精修","PathId":1},{"OperationCode":"J103","OperationName":"清洗","StageCode":"BJ_MACH","RouteCode":"切断,NC,清洗,精修","PathId":1},{"OperationCode":"J104","OperationName":"精修","StageCode":"BJ_MACH","RouteCode":"切断,NC,清洗,精修","PathId":1},{"OperationCode":"J201","OperationName":"切断","StageCode":"BJ_MACH","RouteCode":"切断,NC,清洗,精修","PathId":2},{"OperationCode":"J202","OperationName":"NC","StageCode":"BJ_MACH","RouteCode":"切断,NC,清洗,精修","PathId":2},{"OperationCode":"J203","OperationName":"清洗","StageCode":"BJ_MACH","RouteCode":"切断,NC,清洗,精修","PathId":2},{"OperationCode":"J204","OperationName":"精修","StageCode":"BJ_MACH","RouteCode":"切断,NC,清洗,精修","PathId":2},{"OperationCode":"J301","OperationName":"切断","StageCode":"BJ_MACH","RouteCode":"切断,NC,清洗,精修","PathId":3},{"OperationCode":"J302","OperationName":"NC","StageCode":"BJ_MACH","RouteCode":"切断,NC,清洗,精修","PathId":3},{"OperationCode":"J303","OperationName":"清洗","StageCode":"BJ_MACH","RouteCode":"切断,NC,清洗,精修","PathId":3},{"OperationCode":"J304","OperationName":"精修","StageCode":"BJ_MACH","RouteCode":"切断,NC,清洗,精修","PathId":3}],"RoutingDependencies":[{"FromOperationCode":"J101","ToOperationCode":"J102","DependencyType":"ES","RouteCode":"切断,NC,清洗,精修","PathId":1},{"FromOperationCode":"J102","ToOperationCode":"J103","DependencyType":"ES","RouteCode":"切断,NC,清洗,精修","PathId":1},{"FromOperationCode":"J103","ToOperationCode":"J104","DependencyType":"ES","RouteCode":"切断,NC,清洗,精修","PathId":1},{"FromOperationCode":"J201","ToOperationCode":"J202","DependencyType":"ES","RouteCode":"切断,NC,清洗,精修","PathId":2},{"FromOperationCode":"J202","ToOperationCode":"J203","DependencyType":"ES","RouteCode":"切断,NC,清洗,精修","PathId":2},{"FromOperationCode":"J203","ToOperationCode":"J204","DependencyType":"ES","RouteCode":"切断,NC,清洗,精修","PathId":2},{"FromOperationCode":"J301","ToOperationCode":"J302","DependencyType":"ES","RouteCode":"切断,NC,清洗,精修","PathId":3},{"FromOperationCode":"J302","ToOperationCode":"J303","DependencyType":"ES","RouteCode":"切断,NC,清洗,精修","PathId":3},{"FromOperationCode":"J303","ToOperationCode":"J304","DependencyType":"ES","RouteCode":"切断,NC,清洗,精修","PathId":3}],"FrozenParameterSnapshotId":null,"PiXcSourceUnavailable":false}
""";

    [Fact]
    public async Task P1_HistoryFullyCoveredByReceived_StageLevelFree()
    {
        var input = JsonSerializer.Deserialize<ProductionInstructionPositionInput>(FIX_POS, Opts)!;
        var r = (await Calc().CalculateProductionInstructionPositionsAsync(new[] { input }, new FrozenFactParameters(), CancellationToken.None)).First();
        Assert.Equal(2m, r.Positions.Sum(p => p.Quantity));                     // R闭合
        var free = Assert.Single(r.NextOperationContexts);
        Assert.True(string.IsNullOrEmpty(free.StartOperationCode));             // OP空
        Assert.Null(free.IssueCode);                                            // Issue空——不再是HIST_RESIDUAL_UNPROVEN
        Assert.Equal(2m, free.SliceQty);
        Assert.Equal("BJ_MACH", free.StartStageCode);                           // Stage级自由
        Assert.Empty(r.ExistingExecutionContexts);                              // 无当前WO不产A/B
    }

    [Fact]
    public async Task P2_HistoryBeyondReceived_StillControlled()
    {
        var input = JsonSerializer.Deserialize<ProductionInstructionPositionInput>(FIX_NEG, Opts)!;
        var r = (await Calc().CalculateProductionInstructionPositionsAsync(new[] { input }, new FrozenFactParameters(), CancellationToken.None)).First();
        var blocked = Assert.Single(r.NextOperationContexts);
        Assert.Equal("NEXT_OPERATION_AMBIGUOUS", blocked.IssueCode);            // 跨路径/超解释力正量⇒仍受控
        Assert.Equal(2m, blocked.SliceQty);
    }
}
