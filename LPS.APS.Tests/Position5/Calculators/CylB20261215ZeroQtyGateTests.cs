using System.Text.Json;
using LPS.APS.BusinessRules.Calculators;
using LPS.APS.Core.Dto;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Xunit.Abstractions;

namespace LPS.APS.Tests.Position5.Calculators;

/// <summary>
/// CYL-B-20261215-01（0号位 12-16 批准的最小修）：历史门禁正量触发门槛——
/// 全零量历史行不再误入 HIST 归属门禁；三个固定输入样本取自 E2 原件 inputs.json
/// （16392780/16557831＝618支代表；17363735＝第619条，当前WO正量路径须保留原WO/路径/真实切片）。
/// before 对照（outputs.json，误触发现状）：三者均整片 null@R NEXT_OPERATION_AMBIGUOUS。
/// </summary>
[Collection("Position5")]
public class CylB20261215ZeroQtyGateTests
{
    private readonly ITestOutputHelper _out;
    public CylB20261215ZeroQtyGateTests(ITestOutputHelper o) { _out = o; }

    private static ProductionInstructionPositionInput Parse(string json) =>
        JsonSerializer.Deserialize<ProductionInstructionPositionInput>(json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    private const string J16392780 = """
{"ProductionInstructionNo":"16392780","MaterialId":265259,"MaterialCode":"FINAL_FG-JCDQ32-25","FactoryId":2,"FactoryCode":"CN","ErpRemainingQty":20.0,"ErpReceivedQty":0.0,"StageProgress":[{"StageCode":"CN_ASSY","GoodCompletedQty":0.0,"PlannedQty":20.0,"RemainingQty":20.0,"StageSequence":10,"SnapshotId":null,"UpdatedAt":null}],"OperationProgress":[{"OperationCode":"组装","OperationName":"组装","StageCode":"CN_ASSY","RouteCode":"配品,组装1","TechProcessNum":null,"ResolvedPathId":null,"ProductionDepartmentId":1046,"MESWorkOrderNo":"016392780121524","PlannedQty":20.0,"GoodQty":0.0,"RemainingQty":20.0,"OperationSequence":0,"LastReportTime":null,"LastReportResourceCode":"763-3","SnapshotId":null,"UpdatedAt":"2026-12-15T08:27:13.8023145"}],"PiInventories":[],"XcFacts":[],"TransitFacts":[],"StagePath":[{"StageCode":"CN_ASSY","StageSequence":10,"IsStartStage":true,"IsEndStage":false},{"StageCode":"CN_FINAL","StageSequence":20,"IsStartStage":false,"IsEndStage":true}],"CrossFactoryEdges":[],"StrongFacts":[],"WorkOrders":[],"RoutingOperations":[{"OperationCode":"M201","OperationName":"端盖ASSY","StageCode":"CN_ASSY","RouteCode":"配品,(磁石ASSY,端盖ASSY),组装1,活塞挤压,捆包","PathId":2},{"OperationCode":"M202","OperationName":"磁石ASSY","StageCode":"CN_ASSY","RouteCode":"配品,(磁石ASSY,端盖ASSY),组装1,活塞挤压,捆包","PathId":2},{"OperationCode":"M301","OperationName":"组装1","StageCode":"CN_ASSY","RouteCode":"配品,(磁石ASSY,端盖ASSY),组装1,活塞挤压,捆包","PathId":2},{"OperationCode":"M401","OperationName":"活塞挤压","StageCode":"CN_ASSY","RouteCode":"配品,(磁石ASSY,端盖ASSY),组装1,活塞挤压,捆包","PathId":2},{"OperationCode":"M501","OperationName":"捆包","StageCode":"CN_ASSY","RouteCode":"配品,(磁石ASSY,端盖ASSY),组装1,活塞挤压,捆包","PathId":2},{"OperationCode":"M102","OperationName":"组装","StageCode":"CN_ASSY","RouteCode":"配品,组装1","PathId":1}],"RoutingDependencies":[{"FromOperationCode":"M201","ToOperationCode":"M301","DependencyType":"ES","RouteCode":"配品,(磁石ASSY,端盖ASSY),组装1,活塞挤压,捆包","PathId":2},{"FromOperationCode":"M202","ToOperationCode":"M301","DependencyType":"ES","RouteCode":"配品,(磁石ASSY,端盖ASSY),组装1,活塞挤压,捆包","PathId":2},{"FromOperationCode":"M301","ToOperationCode":"M401","DependencyType":"ES","RouteCode":"配品,(磁石ASSY,端盖ASSY),组装1,活塞挤压,捆包","PathId":2},{"FromOperationCode":"M401","ToOperationCode":"M501","DependencyType":"ES","RouteCode":"配品,(磁石ASSY,端盖ASSY),组装1,活塞挤压,捆包","PathId":2}],"FrozenParameterSnapshotId":null,"PiXcSourceUnavailable":false}
""";
    private const string J16557831 = """
{"ProductionInstructionNo":"16557831","MaterialId":307076,"MaterialCode":"FINAL_FG-MGPM32-100AZ-XC8","FactoryId":2,"FactoryCode":"CN","ErpRemainingQty":4.0,"ErpReceivedQty":2.0,"StageProgress":[{"StageCode":"CN_ASSY","GoodCompletedQty":0.0,"PlannedQty":6.0,"RemainingQty":4.0,"StageSequence":10,"SnapshotId":null,"UpdatedAt":null}],"OperationProgress":[{"OperationCode":"组装","OperationName":"组装","StageCode":"CN_ASSY","RouteCode":"配品,组装","TechProcessNum":null,"ResolvedPathId":null,"ProductionDepartmentId":1096,"MESWorkOrderNo":"016557831120659","PlannedQty":6.0,"GoodQty":0.0,"RemainingQty":6.0,"OperationSequence":0,"LastReportTime":null,"LastReportResourceCode":"759-2","SnapshotId":null,"UpdatedAt":"2026-12-06T07:50:12.4295399"}],"PiInventories":[],"XcFacts":[],"TransitFacts":[],"StagePath":[{"StageCode":"CN_ASSY","StageSequence":10,"IsStartStage":true,"IsEndStage":false},{"StageCode":"CN_FINAL","StageSequence":20,"IsStartStage":false,"IsEndStage":true}],"CrossFactoryEdges":[],"StrongFacts":[],"WorkOrders":[],"RoutingOperations":[{"OperationCode":"M102","OperationName":"组装","StageCode":"CN_ASSY","RouteCode":"配品,组装","PathId":1}],"RoutingDependencies":[],"FrozenParameterSnapshotId":null,"PiXcSourceUnavailable":false}
""";
    private const string J17363735 = """
{"ProductionInstructionNo":"17363735","MaterialId":928612,"MaterialCode":"WIP-MB-32CAC1247-050","FactoryId":6,"FactoryCode":"TJ","ErpRemainingQty":4334.0,"ErpReceivedQty":0.0,"StageProgress":[{"StageCode":"TJ_MACH","GoodCompletedQty":276.0,"PlannedQty":8668.0,"RemainingQty":8392.0,"StageSequence":10,"SnapshotId":null,"UpdatedAt":null}],"OperationProgress":[{"OperationCode":"NC","OperationName":"NC","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","TechProcessNum":"J301,J302,J303,J304,J305","ResolvedPathId":3,"ProductionDepartmentId":893,"MESWorkOrderNo":"17363735121082","PlannedQty":4334.0,"GoodQty":0.0,"RemainingQty":4334.0,"OperationSequence":0,"LastReportTime":"2026-12-10T17:23:00.0000000","LastReportResourceCode":"2507","SnapshotId":null,"UpdatedAt":"2026-12-14T08:08:00.1530000"},{"OperationCode":"NC","OperationName":"NC","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","TechProcessNum":"J101,J102,J103,J104,J105","ResolvedPathId":1,"ProductionDepartmentId":893,"MESWorkOrderNo":"17363735121498","PlannedQty":4334.0,"GoodQty":276.0,"RemainingQty":4058.0,"OperationSequence":0,"LastReportTime":"2026-12-14T09:20:00.0000000","LastReportResourceCode":"2459","SnapshotId":null,"UpdatedAt":"2026-12-14T13:34:41.8322472"}],"PiInventories":[],"XcFacts":[],"TransitFacts":[],"StagePath":[{"StageCode":"TJ_MACH","StageSequence":10,"IsStartStage":true,"IsEndStage":true}],"CrossFactoryEdges":[],"StrongFacts":[],"WorkOrders":[{"PI":"17363735","MESWorkOrderNo":"17363735121498","MaterialCode":"WIP-MB-32CAC1247-050","PlannedQty":4334.0,"WorkOrderStatus":"IN_PROGRESS","DataCutoffTime":"2026-12-15T09:15:13.1766667"}],"RoutingOperations":[{"OperationCode":"J101","OperationName":"NC","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":1},{"OperationCode":"J102","OperationName":"挤丝","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":1},{"OperationCode":"J103","OperationName":"清洗","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":1},{"OperationCode":"J104","OperationName":"外观检查","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":1},{"OperationCode":"J105","OperationName":"出库","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":1},{"OperationCode":"J201","OperationName":"NC","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":2},{"OperationCode":"J202","OperationName":"挤丝","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":2},{"OperationCode":"J203","OperationName":"清洗","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":2},{"OperationCode":"J204","OperationName":"外观检查","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":2},{"OperationCode":"J205","OperationName":"出库","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":2},{"OperationCode":"J301","OperationName":"NC","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":3},{"OperationCode":"J302","OperationName":"挤丝","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":3},{"OperationCode":"J303","OperationName":"清洗","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":3},{"OperationCode":"J304","OperationName":"外观检查","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":3},{"OperationCode":"J305","OperationName":"出库","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":3},{"OperationCode":"J601","OperationName":"NC","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":6},{"OperationCode":"J602","OperationName":"挤丝","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":6},{"OperationCode":"J603","OperationName":"清洗","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":6},{"OperationCode":"J604","OperationName":"外观检查","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":6},{"OperationCode":"J605","OperationName":"出库","StageCode":"TJ_MACH","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":6}],"RoutingDependencies":[{"FromOperationCode":"J101","ToOperationCode":"J102","DependencyType":"ES","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":1},{"FromOperationCode":"J102","ToOperationCode":"J103","DependencyType":"ES","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":1},{"FromOperationCode":"J103","ToOperationCode":"J104","DependencyType":"ES","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":1},{"FromOperationCode":"J104","ToOperationCode":"J105","DependencyType":"ES","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":1},{"FromOperationCode":"J201","ToOperationCode":"J202","DependencyType":"ES","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":2},{"FromOperationCode":"J202","ToOperationCode":"J203","DependencyType":"ES","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":2},{"FromOperationCode":"J203","ToOperationCode":"J204","DependencyType":"ES","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":2},{"FromOperationCode":"J204","ToOperationCode":"J205","DependencyType":"ES","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":2},{"FromOperationCode":"J301","ToOperationCode":"J302","DependencyType":"ES","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":3},{"FromOperationCode":"J302","ToOperationCode":"J303","DependencyType":"ES","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":3},{"FromOperationCode":"J303","ToOperationCode":"J304","DependencyType":"ES","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":3},{"FromOperationCode":"J304","ToOperationCode":"J305","DependencyType":"ES","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":3},{"FromOperationCode":"J601","ToOperationCode":"J602","DependencyType":"ES","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":6},{"FromOperationCode":"J602","ToOperationCode":"J603","DependencyType":"ES","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":6},{"FromOperationCode":"J603","ToOperationCode":"J604","DependencyType":"ES","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":6},{"FromOperationCode":"J604","ToOperationCode":"J605","DependencyType":"ES","RouteCode":"NC,挤丝,清洗,外观检查,出库","PathId":6}],"FrozenParameterSnapshotId":null,"PiXcSourceUnavailable":false}
""";

    private static ProductionInstructionPositionCalculator Calc() =>
        new(NullLogger<ProductionInstructionPositionCalculator>.Instance);

    private static string Dump(ProductionInstructionPositionResult r) =>
        "NEXT=" + string.Join(" | ", r.NextOperationContexts.Select(c =>
            (string.IsNullOrEmpty(c.StartOperationCode) ? "NULL" : c.StartOperationCode) + "@" + c.SliceQty + "|" + (c.IssueCode ?? "-")))
        + "; POS=" + string.Join("/", r.Positions.Select(p => p.PositionType + "@" + p.Quantity))
        + "; EXTS=" + r.ExistingExecutionContexts.Count
        + "; EXSL=" + string.Join("/", r.ExistingExecutionContexts.SelectMany(e => e.Slices).Select(s =>
            (string.IsNullOrEmpty(s.StartOperationCode) ? (s.StartOperationName ?? "NULL") : s.StartOperationCode) + "@" + s.SliceQty + "|" + (s.IssueCode ?? "-")));

    private async Task<ProductionInstructionPositionResult> Run(string json) =>
        (await Calc().CalculateProductionInstructionPositionsAsync(new[] { Parse(json) }, new FrozenFactParameters(), CancellationToken.None)).First();

    [Fact]
    public async Task B24a_ZeroQtyHistoryOnly_FallsBackToStageLevelFree()
    {
        var r = await Run(J16392780);
        _out.WriteLine("AFTER 16392780: " + Dump(r));
        var free = Assert.Single(r.NextOperationContexts);
        Assert.True(string.IsNullOrEmpty(free.StartOperationCode));
        Assert.Null(free.IssueCode);                 // 不再是 HIST/AMBIGUOUS——合法Stage级自由出口
        Assert.Equal(20m, free.SliceQty);
        Assert.Equal(20m, r.Positions.Sum(p => p.Quantity));
        Assert.Empty(r.ExistingExecutionContexts);   // 无当前WO：不产A/B
    }

    [Fact]
    public async Task B24b_ZeroQtyHistoryWithD2_StillStageLevelFreePerR()
    {
        var r = await Run(J16557831);
        _out.WriteLine("AFTER 16557831: " + Dump(r));
        var free = Assert.Single(r.NextOperationContexts);
        Assert.Null(free.IssueCode);
        Assert.Equal(4m, free.SliceQty);             // R=4；D=2 不自动证明自由量——资格归2按合同核
        Assert.Empty(r.ExistingExecutionContexts);
    }

    [Fact]
    public async Task B24c_619_CurrentWoPositivePathPreserved_NotBlanketBlocked()
    {
        var r = await Run(J17363735);
        _out.WriteLine("AFTER 17363735: " + Dump(r));
        // 不再整片 null@4334 AMBIGUOUS；当前WO(…121498)身份/路径/真实切片保留
        Assert.DoesNotContain(r.NextOperationContexts, c => c.IssueCode == "NEXT_OPERATION_AMBIGUOUS" && c.SliceQty == 4334m);
        Assert.Equal(4334m, r.NextOperationContexts.Sum(c => c.SliceQty));
        var ctx = Assert.Single(r.ExistingExecutionContexts);
        Assert.Equal("17363735121498", ctx.MESWorkOrderNo);   // 原WO保留
        Assert.Contains(ctx.Slices, s => !string.IsNullOrEmpty(s.StartOperationCode) || s.IssueCode != null);
    }
}
