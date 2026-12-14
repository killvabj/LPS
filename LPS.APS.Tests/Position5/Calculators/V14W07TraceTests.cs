using System.Text;
using LPS.APS.BusinessRules.Calculators;
using LPS.APS.Core.Dto;
using LPS.APS.Core.Enum;
using Microsoft.Extensions.Logging;
using Xunit;
using Xunit.Abstractions;

namespace LPS.APS.Tests.Position5.Calculators;

/// <summary>
/// 07 操作数台账验证（v1.4 D-2S／0号位 12-10 回执§3）：六类 Position 场景各跑一次**实际计算器**，
/// 经 ListSink ILogger 捕获真实执行点的 [P7STEP] 中间量行（INIT/STAGE_RAW/STEP1~6/NEXT_SLICE/CLOSURE_*…），
/// 断言"每一份数量有进入/移出/保留与依据"而非仅最终闭合。
/// 环境变量 APS_STEP_DUMP_DIR 已设时把行落 TSV（默认关，零写盘）——用于生成 07_position_steps_fixtures.tsv。
/// 等级：SYNTHETIC/RECONSTRUCTED 夹具（与 V14WFixtureTests 同族），不冒充真实切面。
/// </summary>
[Collection("Position5")]
public class V14W07TraceTests
{
    private sealed class StepSink : ILogger<ProductionInstructionPositionCalculator>
    {
        public readonly List<string> Lines = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var s = formatter(state, exception);
            if (s.Contains("[P7STEP]")) Lines.Add(s);
        }
    }

    private static (ProductionInstructionPositionCalculator calc, StepSink sink) NewCalc()
    {
        var sink = new StepSink();
        return (new ProductionInstructionPositionCalculator(sink), sink);
    }

    // ── 场景夹具（与 V14WFixtureTests.BaseInput 同形状；此处内联保持文件独立） ──
    private static RoutingOperationFact RO(string code, string name, int seq) =>
        new() { OperationCode = code, OperationName = name, StageCode = "CN_MACH", RouteCode = "NC,研磨,外观", PathId = 1 };
    private static RoutingDependencyFact RD(string a, string b) =>
        new() { FromOperationCode = a, ToOperationCode = b, RouteCode = "NC,研磨,外观" };

    private static ProductionInstructionPositionInput Inp(
        decimal r, StagePathFact[] path, StageProgressFact[] sp, OperationProgressFact[] ops,
        XcFact[]? xc = null, InterplantTransitFact[]? tr = null, bool xcUnavailable = false,
        decimal? received = 0m, bool woSnapshot = true) =>   // v1.6 §0.2-5：D 显式；woSnapshot=false=S3 零事实裸态
        new()
        {
            ProductionInstructionNo = "T07_" + Guid.Empty.ToString("N")[..6],
            MaterialId = 9001, MaterialCode = "WIP-FT-T07", FactoryId = 1, FactoryCode = "CN",
            ErpRemainingQty = r,
            ErpReceivedQty = received,
            StagePath = path, StageProgress = sp, OperationProgress = ops,
            XcFacts = xc ?? Array.Empty<XcFact>(), TransitFacts = tr ?? Array.Empty<InterplantTransitFact>(),
            PiInventories = Array.Empty<PiInventoryFact>(),
            RoutingOperations = new[] { RO("J101", "NC", 1), RO("J102", "研磨", 2), RO("J103", "外观", 3) },
            RoutingDependencies = new[] { RD("J101", "J102"), RD("J102", "J103") },
            // v1.6函§2.2.1：默认带 WO-T07 IN_PROGRESS 快照（有报工行=现行装载形态）；S3 传 woSnapshot:false 保持零事实
            WorkOrders = woSnapshot ? new[]
            {
                new WorkOrderSnapshotFact { ProductionInstructionNo = "T07", MESWorkOrderNo = "WO-T07",
                    MaterialCode = "WIP-FT-T07", PlannedQty = 1000m, WorkOrderStatus = "IN_PROGRESS",
                    DataCutoffTime = new DateTime(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc) }
            } : Array.Empty<WorkOrderSnapshotFact>(),
            PiXcSourceUnavailable = xcUnavailable,
        };

    private static StagePathFact P(string s, int seq, bool start = false) =>
        new() { StageCode = s, StageSequence = seq, IsStartStage = start };
    private static StageProgressFact SP(string s, int seq, decimal planned, decimal good) =>
        new() { StageCode = s, StageSequence = seq, PlannedQty = planned, GoodCompletedQty = good, RemainingQty = planned - good };
    private static OperationProgressFact OP(string code, string name, string stage, decimal planned, decimal good, decimal rem) =>
        new() { OperationCode = code, OperationName = name, StageCode = stage, MESWorkOrderNo = "WO-T07", PlannedQty = planned, GoodQty = good, RemainingQty = rem };

    private async Task<(ProductionInstructionPositionResult res, List<string> lines)> Run(
        ProductionInstructionPositionInput input, string scenario)
    {
        var (calc, sink) = NewCalc();
        input = CloneWithPi(input, scenario);   // 每场景唯一PI号便于台账分列
        var r = (await calc.CalculateProductionInstructionPositionsAsync(
            new[] { input }, new FrozenFactParameters(), CancellationToken.None)).First();
        return (r, sink.Lines);
    }

    private static ProductionInstructionPositionInput CloneWithPi(ProductionInstructionPositionInput i, string scenario) =>
        new()
        {
            ProductionInstructionNo = scenario, MaterialId = i.MaterialId, MaterialCode = i.MaterialCode,
            FactoryId = i.FactoryId, FactoryCode = i.FactoryCode, ErpRemainingQty = i.ErpRemainingQty,
            ErpReceivedQty = i.ErpReceivedQty,   // v1.6：克隆必须带 D 载体（漏抄=D 未知→整片保留，S 族会误入保留态）
            StagePath = i.StagePath, StageProgress = i.StageProgress, OperationProgress = i.OperationProgress,
            XcFacts = i.XcFacts, TransitFacts = i.TransitFacts, PiInventories = i.PiInventories,
            RoutingOperations = i.RoutingOperations, RoutingDependencies = i.RoutingDependencies,
            WorkOrders = i.WorkOrders, PiXcSourceUnavailable = i.PiXcSourceUnavailable,
        };

    private void DumpIfEnabled(string scenario, List<string> lines)
    {
        var dir = Environment.GetEnvironmentVariable("APS_STEP_DUMP_DIR");
        if (string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        var sb = new StringBuilder($"pi\tstep\tsrc\tbefore\toperand\tafter\texcluded\treason\tissue\n");
        foreach (var l in lines)
        {
            var body = l.Substring(l.IndexOf("[P7STEP]", StringComparison.Ordinal) + 8).Trim();
            sb.AppendLine(body);
        }
        File.AppendAllText(Path.Combine(dir, "07_position_steps_fixtures.tsv"), sb.ToString());
    }

    private static void AssertLedger(List<string> lines, string pi, string[] mustContainSteps)
    {
        Assert.Contains(lines, l => l.Contains($"pi={pi}") && l.Contains("step=INIT"));
        foreach (var s in mustContainSteps)
            Assert.Contains(lines, l => l.Contains($"pi={pi}") && l.Contains($"step={s}"));
        Assert.Contains(lines, l => l.Contains($"pi={pi}") && l.Contains("step=STEP6_CLOSURE") && l.Contains("after=1000"));
    }

    // ══ 场景1（v1.6 §0.1 重释）：单Stage——409 动态累计**退出成位**，位置=单残差；
    //    台账改证"退出+PlanB 反推"两件事：STAGE_RAW 留读、PLANB_NODE/SUM 行在、无双段 ══
    [Fact]
    public async Task T07_S1_SingleStageAwaitingReceipt_LedgerProvesBothSegments()
    {
        var input = Inp(1000m, new[] { P("CN_MACH", 1, true) }, new[] { SP("CN_MACH", 1, 1000m, 409m) },
            new[] { OP("J101", "NC", "CN_MACH", 1000m, 600m, 400m) });
        var (r, lines) = await Run(input, "S1");

        Assert.Equal(1000m, r.Positions.Sum(p => p.Quantity));
        var pos = Assert.Single(r.Positions);
        Assert.Equal("FIRST_STAGE_RESIDUAL", pos.SourceKey);   // 不再有 409 累计段
        Assert.DoesNotContain(lines, l => l.Contains("pi=S1") && l.Contains("step=NEXT_SLICE") && l.Contains("operand=409"));
        AssertLedger(lines, "S1", new[] { "STAGE_RAW", "STEP5_5_RESIDUAL", "PLANB_NODE", "PLANB_SUM", "CLOSURE_OK" });
        Assert.Contains(lines, l => l.Contains("pi=S1") && l.Contains("step=STAGE_RAW") && l.Contains("operand=409")); // 409 只作进度留读
        Assert.Contains(lines, l => l.Contains("pi=S1") && l.Contains("step=NEXT_SLICE") && l.Contains("|NC") && l.Contains("operand=400"));
        Assert.Contains(lines, l => l.Contains("pi=S1") && l.Contains("step=NEXT_SLICE") && l.Contains("operand=600")); // 研磨@600（反推）
        DumpIfEnabled("S1", lines);
    }

    // ══ 场景2（v1.6 §0.1 重释）：多Stage MACH600/SURF300——差分产物退场（不再 after=600），
    //    两行只留 STAGE_RAW 台账；位置=单残差 min(Planned, R)=1000，工序起点由链上无行→B07 全量归链首 ══
    [Fact]
    public async Task T07_S2_MultiStage_DiffRowsPerInterval()
    {
        var input = Inp(1000m, new[] { P("CN_MACH", 1, true), P("CN_SURF", 2) },
            new[] { SP("CN_MACH", 1, 1000m, 600m), SP("CN_SURF", 2, 1000m, 300m) },
            Array.Empty<OperationProgressFact>());
        var (r, lines) = await Run(input, "S2");

        Assert.Equal(1000m, r.Positions.Sum(p => p.Quantity));
        Assert.Contains(lines, l => l.Contains("pi=S2") && l.Contains("step=STAGE_RAW") && l.Contains("src=CN_SURF") && l.Contains("operand=300"));
        Assert.Contains(lines, l => l.Contains("pi=S2") && l.Contains("step=STAGE_RAW") && l.Contains("src=CN_MACH") && l.Contains("operand=600"));
        Assert.DoesNotContain(lines, l => l.Contains("pi=S2") && l.Contains("step=STEP1_STAGE_DIFF") && l.Contains("after=600"));
        Assert.Contains(lines, l => l.Contains("pi=S2") && l.Contains("step=STEP5_5_RESIDUAL") && l.Contains("operand=1000")); // 规模=Planned（不再 1000−600）
        var pos = Assert.Single(r.Positions, p => p.SourceKey == "FIRST_STAGE_RESIDUAL");
        Assert.Equal("CN_MACH", pos.StageCode);
        DumpIfEnabled("S2", lines);
    }

    // ══ 场景3：无报工可信未开工（零事实+StagePath→FSP兜底，U17形） ══
    [Fact]
    public async Task T07_S3_TrustworthyNotStarted_FallbackRow()
    {
        var input = Inp(1000m, new[] { P("CN_MACH", 1, true) }, Array.Empty<StageProgressFact>(),
            Array.Empty<OperationProgressFact>(), woSnapshot: false);   // S3=零事实+无工单：§4.1 可信首段兜底本尊
        var (r, lines) = await Run(input, "S3");

        Assert.Equal(1000m, r.Positions.Sum(p => p.Quantity));
        Assert.Contains(r.Positions, p => p.PositionType == PositionType.FIRST_STAGE_PENDING && p.SourceKey == "FIRST_STAGE_FALLBACK");
        Assert.Contains(lines, l => l.Contains("pi=S3") && l.Contains("step=STEP4_5_FALLBACK") && l.Contains("operand=1000"));
        Assert.Contains(lines, l => l.Contains("pi=S3") && l.Contains("step=CLOSURE_OK"));
        DumpIfEnabled("S3", lines);
    }

    // ══ 场景4：部分报工阶梯（W13形：600/400/100→400/200/300+100） ══
    [Fact]
    public async Task T07_S4_OperationLadder_NextSlicesMatchLedger()
    {
        var input = Inp(1000m, new[] { P("CN_MACH", 1, true) }, new[] { SP("CN_MACH", 1, 1000m, 0m) },
            new[]
            {
                OP("J101", "NC", "CN_MACH", 1000m, 600m, 400m),
                OP("J102", "研磨", "CN_MACH", 600m, 400m, 200m),
                OP("J103", "外观", "CN_MACH", 400m, 100m, 300m),
            });
        var (r, lines) = await Run(input, "S4");

        Assert.Equal(1000m, r.Positions.Sum(p => p.Quantity));
        Assert.Contains(lines, l => l.Contains("pi=S4") && l.Contains("step=NEXT_SLICE") && l.Contains("operand=400") && l.Contains("|NC"));
        Assert.Contains(lines, l => l.Contains("pi=S4") && l.Contains("step=NEXT_SLICE") && l.Contains("operand=200") && l.Contains("|研磨"));
        Assert.Contains(lines, l => l.Contains("pi=S4") && l.Contains("step=NEXT_SLICE") && l.Contains("operand=300") && l.Contains("|外观"));
        Assert.Contains(lines, l => l.Contains("pi=S4") && l.Contains("step=STEP9_EXISTING"));
        DumpIfEnabled("S4", lines);
    }

    // ══ 场景5：XC/在途与Stage重叠（F04族形）：XC成位+DEDUP移出 ══
    [Fact]
    public async Task T07_S5_XcTransitOverlap_DedupRows()
    {
        var input = Inp(1000m, new[] { P("CN_MACH", 1, true) }, new[] { SP("CN_MACH", 1, 1000m, 300m) },
            Array.Empty<OperationProgressFact>(),
            xc: new[] { new XcFact { ProductionInstructionNo = "S5", XcWarehouseCode = "XC1", FactoryCode = "CN",
                MaterialCode = "WIP-FT-T07", Quantity = 200m, RelatedStageCode = "CN_MACH" } });
        var (r, lines) = await Run(input, "S5");

        Assert.Equal(1000m, r.Positions.Sum(p => p.Quantity));
        Assert.Contains(lines, l => l.Contains("pi=S5") && l.Contains("step=STEP2_XC") && l.Contains("operand=200"));
        // v1.6 §0.1：300 完成段不再存在——无"完成段被 XC 吸收"的 A 阶段扣减；
        //   互斥改由残差缺口封顶实现：残差= min(Planned 1000, R 1000 − XC 200)=800。
        Assert.Contains(lines, l => l.Contains("pi=S5") && l.Contains("step=STEP5_5_RESIDUAL") && l.Contains("operand=800"));
        Assert.DoesNotContain(lines, l => l.Contains("pi=S5") && l.Contains("step=DEDUP_XC"));
        Assert.Contains(r.Positions, p => p.PositionType == PositionType.XC && p.Quantity == 200m);
        Assert.Contains(r.Positions, p => p.SourceKey == "FIRST_STAGE_RESIDUAL" && p.Quantity == 800m);
        DumpIfEnabled("S5", lines);
    }

    // ══ 场景6：真正未知（XC源不可用闸门形，PiXcSourceUnavailable→UNLOCATED留痕） ══
    [Fact]
    public async Task T07_S6_TrueUnknown_ClosureGapRow()
    {
        var input = Inp(1000m, new[] { P("CN_MACH", 1, true) }, Array.Empty<StageProgressFact>(),
            Array.Empty<OperationProgressFact>(),
            xc: new[] { new XcFact { ProductionInstructionNo = null, XcWarehouseCode = "XC?", FactoryCode = "CN",
                MaterialCode = "WIP-FT-T07", Quantity = 300m } },
            xcUnavailable: true);
        var (r, lines) = await Run(input, "S6");

        Assert.True(Math.Abs(r.Positions.Sum(p => p.Quantity) - 1000m) < 0.0001m); // 闭合仍成立
        Assert.Contains(lines, l => l.Contains("pi=S6") && l.Contains("issue=PI_XC_SOURCE_UNAVAILABLE"));
        Assert.Contains(lines, l => l.Contains("pi=S6") && (l.Contains("step=CLOSURE_GAP") || l.Contains("step=CLOSURE_OK")));
        DumpIfEnabled("S6", lines);
    }

    [Fact]
    public async Task T07_Tooling_LogStepEmitsOnAnyRealRun()
    {
        // 工具自证：默认 NullLogger 场景行为不变（在 V14WFixture 全集中已回归）；此处证明注入即得台账
        var (calc, sink) = NewCalc();
        var input = Inp(100m, new[] { P("CN_MACH", 1, true) }, Array.Empty<StageProgressFact>(), Array.Empty<OperationProgressFact>());
        _ = await calc.CalculateProductionInstructionPositionsAsync(new[] { CloneWithPi(input, "T") }, new FrozenFactParameters(), CancellationToken.None);
        Assert.Contains(sink.Lines, l => l.Contains("pi=T") && l.Contains("step=INIT") && l.Contains("operand=100"));
    }
}
