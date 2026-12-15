using LPS.APS.BusinessRules.Calculators;
using LPS.APS.Core.Dto;
using LPS.APS.Core.Enum;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LPS.APS.Tests.Position5.Calculators;

/// <summary>
/// v1.2 §4 B01~B07：方案B（最大重叠）＋必经上游反推固定输入验收（5号位侧，实际 Calculator→Next）。
/// B01/B02=§3.4 例A/例B（六工序链，H=下游CN_SURF XC）；B03~B07=§4 表（三工序链 NC→研磨→精修，
/// 对应表内"400/0/500"等三列）。等级 SYNTHETIC（数字取函内例表，非真实切面）。
/// B08~B13 后续批（B08 需 D 载体=12-11 回0函§三缺口；B09~B13 与既有 F04/U/W 夹具去重后补）。
/// </summary>
[Collection("Position5")]
public class V12BPlanBTests
{
    private sealed class StepSink : ILogger<ProductionInstructionPositionCalculator>
    {
        public readonly List<string> Lines = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel lv) => true;
        public void Log<TState>(LogLevel lv, EventId ev, TState st, Exception? ex, Func<TState, Exception?, string> fmt)
        { var s = fmt(st, ex); if (s.Contains("[P7STEP]")) Lines.Add(s); }
    }
    private static (ProductionInstructionPositionCalculator calc, StepSink sink) NewCalc()
    { var s = new StepSink(); return (new ProductionInstructionPositionCalculator(s), s); }
    private static void Dump(string pi, List<string> lines)
    {
        var dir = Environment.GetEnvironmentVariable("APS_STEP_DUMP_DIR");
        if (string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        var sb = new System.Text.StringBuilder("pi\tstep\tsrc\tbefore\toperand\tafter\texcluded\treason\tissue\n");
        foreach (var l in lines) sb.AppendLine(l.Substring(l.IndexOf("[P7STEP]", StringComparison.Ordinal) + 8).Trim());
        File.AppendAllText(Path.Combine(dir, "07_position_steps_fixtures.tsv"), sb.ToString());
    }

    private static readonly (string Code, string Name)[] Chain6 =
    {
        ("J101", "NC"), ("J102", "研磨"), ("J103", "挤丝"), ("J104", "清洗"), ("J105", "外观检查"), ("J106", "出库")
    };
    private static readonly (string Code, string Name)[] Chain3 =
    {
        ("J101", "NC"), ("J102", "研磨"), ("J103", "精修")
    };

    private static ProductionInstructionPositionInput Inp(
        decimal n, decimal erpR, decimal?[] g, decimal downstreamXc, int chainLen = 6, string piTag = "PI-B", decimal? receivedD = 0m)   // v1.6 §0.2-5：D 显式——B 族默认"未收讫=0"；未知用例显式传 null（见 B18）
    {
        var chain = chainLen == 6 ? Chain6 : Chain3;
        var rc = chainLen == 6 ? "NC,研磨,挤丝,清洗,外观检查,出库" : "NC,研磨,精修";
        var ops = new List<OperationProgressFact>();
        for (int i = 0; i < chain.Length; i++)
        {
            if (g[i] == null) continue;                       // 无行（≠0）
            var gg = g[i]!.Value;
            ops.Add(new OperationProgressFact
            {
                OperationCode = chain[i].Code, OperationName = chain[i].Name,
                StageCode = "CN_MACH", RouteCode = rc,
                MESWorkOrderNo = "WO-B", PlannedQty = n, GoodQty = gg, RemainingQty = n - gg,
                OperationSequence = i + 1, ResolvedPathId = 1,
            });
        }
        var xcs = new List<XcFact>();
        if (downstreamXc > 0)
            xcs.Add(new XcFact
            {
                ProductionInstructionNo = piTag, XcWarehouseCode = "XC-SURF", FactoryCode = "CN",
                MaterialCode = "WIP-FT-B", Quantity = downstreamXc, RelatedStageCode = "CN_SURF",
            });
        return new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = piTag, MaterialId = 8001, MaterialCode = "WIP-FT-B",
            FactoryId = 1, FactoryCode = "CN", ErpRemainingQty = erpR, ErpReceivedQty = receivedD,
            StagePath = new[]
            {
                new StagePathFact { StageCode = "CN_MACH", StageSequence = 1, IsStartStage = true },
                new StagePathFact { StageCode = "CN_SURF", StageSequence = 2 },
            },
            // Mach 动态列不入 StageProgress（v1.2 §3.2/409三查）；Stage 行给规模供残差
            StageProgress = new[] { new StageProgressFact { StageCode = "CN_MACH", StageSequence = 1, PlannedQty = n, GoodCompletedQty = 0m, RemainingQty = n, SnapshotId = null } },
            OperationProgress = ops,
            XcFacts = xcs,
            TransitFacts = Array.Empty<InterplantTransitFact>(),
            PiInventories = Array.Empty<PiInventoryFact>(),
            RoutingOperations = chain.Select(c => new RoutingOperationFact
            { OperationCode = c.Code, OperationName = c.Name, StageCode = "CN_MACH", RouteCode = rc, PathId = 1 }).ToList(),
            RoutingDependencies = Enumerable.Range(0, chain.Length - 1)
                .Select(i => new RoutingDependencyFact { FromOperationCode = chain[i].Code, ToOperationCode = chain[i + 1].Code, RouteCode = rc, PathId = 1 }).ToList(),
            WorkOrders = new[] { new WorkOrderSnapshotFact { ProductionInstructionNo = piTag, MESWorkOrderNo = "WO-B", MaterialCode = "WIP-FT-B", PlannedQty = n, WorkOrderStatus = "IN_PROGRESS", DataCutoffTime = new DateTime(2026, 12, 11, 0, 0, 0, DateTimeKind.Utc) } },
        };
    }

    private static async Task<(ProductionInstructionPositionResult res, List<string> lines)> Run2(ProductionInstructionPositionInput i)
    {
        var (calc, sink) = NewCalc();
        var r = (await calc.CalculateProductionInstructionPositionsAsync(new[] { i }, new FrozenFactParameters(), CancellationToken.None)).First();
        return (r, sink.Lines);
    }
    private static async Task<ProductionInstructionPositionResult> Run(ProductionInstructionPositionInput i, string dumpPi = "")
    {
        var (r, lines) = await Run2(i);
        if (dumpPi != "") Dump(dumpPi, lines);
        return r;
    }

    private static void AssertSlices(ProductionInstructionPositionResult r, params (string Op, decimal Qty)[] expected)
    {
        foreach (var (op, qty) in expected)
            Assert.True(r.NextOperationContexts.Any(c => c.StartOperationCode == op && c.SliceQty == qty),
                $"缺 ({op},{qty})；实际 [" + string.Join(" ; ", r.NextOperationContexts.Select(c => $"{c.StartOperationCode ?? "NULL"}@{c.SliceQty}|{c.IssueCode}")) + "]");
        Assert.Equal(expected.Sum(x => x.Qty),
            r.NextOperationContexts.Where(c => !string.IsNullOrEmpty(c.StartOperationCode)).Sum(c => c.SliceQty));
    }

    private static void AssertTail(ProductionInstructionPositionResult r, decimal qty)
    {
        var tail = Assert.Single(r.NextOperationContexts.Where(c =>
            string.IsNullOrEmpty(c.StartOperationCode) && c.IssueCode == "NEXT_OPERATION_NO_SUCCESSOR"));
        Assert.Equal(qty, tail.SliceQty);
    }

    // B01 例A：g=500/无/300/无/200/无，X=100 → s=500/200/0/100/0/100
    [Fact]
    public async Task B01_ExampleA_LedgerSlices()
    {
        var r = await Run(Inp(1000m, 1000m, new decimal?[] { 500, null, 300, null, 200, null }, 100m, 6, "B01"), "B01");
        Assert.Equal(1000m, r.Positions.Sum(p => p.Quantity));
        AssertSlices(r, ("NC", 500m), ("研磨", 200m), ("清洗", 100m), ("出库", 100m));
        Assert.DoesNotContain(r.NextOperationContexts, c => c.StartOperationCode == "挤丝" || c.StartOperationCode == "外观检查");
    }

    // B02 例B：g=100/无/300/无/409/无，X=100 → NC 591 + 出库 309；409/309 不推 Stage
    [Fact]
    public async Task B02_ExampleB_BackInfer309_NotAdvancingStage()
    {
        var r = await Run(Inp(1000m, 1000m, new decimal?[] { 100, null, 300, null, 409, null }, 100m, 6, "B02"), "B02");
        Assert.Equal(1000m, r.Positions.Sum(p => p.Quantity));
        AssertSlices(r, ("NC", 591m), ("出库", 309m));
        Assert.Contains(r.Positions, p => p.PositionType == PositionType.XC && p.Quantity == 100m && p.StageCode == "CN_SURF");
        Assert.DoesNotContain(r.NextOperationContexts, c => c.StartStageCode == "CN_SURF");
    }

    // B03：g=600/600/100 → 起点 400/0/500（相邻相等零差跳过不停链）＋末节点100
    [Fact]
    public async Task B03_EqualAdjacent_ZeroDiffSkips_NotStoppingChain()
    {
        var r = await Run(Inp(1000m, 1000m, new decimal?[] { 600, 600, 100 }, 0m, 3, "B03"), "B03");
        AssertSlices(r, ("NC", 400m), ("精修", 500m));   // 研磨零差不产片；500 归第3列
        AssertTail(r, 100m);
    }

    // B04：g=600/400/100 → 起点 400/200/300 ＋末节点100
    [Fact]
    public async Task B04_StrictLadder_ThreeOriginsPlusTail()
    {
        var r = await Run(Inp(1000m, 1000m, new decimal?[] { 600, 400, 100 }, 0m, 3, "B04"), "B04");
        AssertSlices(r, ("NC", 400m), ("研磨", 200m), ("精修", 300m));
        AssertTail(r, 100m);
    }

    // B05：g=600/无/100 → 有效 600/100/100 → 起点 400/500/0（缺行不吃整包）
    [Fact]
    public async Task B05_MissingMiddleRow_BackInferNotWholePool()
    {
        var r = await Run(Inp(1000m, 1000m, new decimal?[] { 600, null, 100 }, 0m, 3, "B05"), "B05");
        AssertSlices(r, ("NC", 400m), ("研磨", 500m));
        AssertTail(r, 100m);
    }

    // B06：g=600/400/409（下游>上游=合法容错输入）→ 起点 400/191/0 ＋末节点409，不停止不判冲突
    [Fact]
    public async Task B06_DownstreamExceedsUpstream_ToleratedNotStopped()
    {
        var r = await Run(Inp(1000m, 1000m, new decimal?[] { 600, 400, 409 }, 0m, 3, "B06"), "B06");
        AssertSlices(r, ("NC", 400m), ("研磨", 191m));
        Assert.DoesNotContain(r.NextOperationContexts, c => c.IssueCode == "NEXT_OPERATION_AMBIGUOUS");
        AssertTail(r, 409m);   // 末节点有效完成≠Stage完工（null 起点承载）
    }

    // B07：全部无报工行＋X=100 → M=900 全量归链首起点；非"未开工证明"（FSP不产、仍由2查WO/锁/源）
    [Fact]
    public async Task B07_NoReports_AllToFirstOp_NotProvingNotStarted()
    {
        var r = await Run(Inp(1000m, 1000m, new decimal?[] { null, null, null }, 100m, 3, "B07"), "B07");
        Assert.Equal(1000m, r.Positions.Sum(p => p.Quantity));
        AssertSlices(r, ("NC", 900m));
    }

    // B08 例C/已净化对照——需 D（收讫）输入载体，当前契约无（12-11 回0函§三反例）；待 0 裁后启用。
    [Fact]
    public async Task B08_PurifiedEquivalence_DCarrierConsumed()
    {
        // v1.3 §11.1 例C：N1000 D100 R900 X100 → H=D∪X=200、M=R−X=800；挤丝 raw300→b=100
        var r = await Run(Inp(1000m, 900m, new decimal?[] { null, null, 300, null, null, null }, 100m, 6, "B08", 100m), "B08");
        Assert.Equal(900m, r.Positions.Sum(p => p.Quantity));
        AssertSlices(r, ("NC", 700m), ("清洗", 100m));   // 只扣一次；若二次扣D则 b=0、NC=800——本断言即反证
    }

    // B09a 同码多报工行=范围不清 ⇒ PlanB 不相容回退旧路（不猜、不合并），闭合保持
    [Fact]
    public async Task B09a_DuplicateOperationCodeRows_FallbackNotMerge()
    {
        var i = Inp(1000m, 1000m, new decimal?[] { 600, 400, 100 }, 0m, 3);
        var dup = i.OperationProgress.Concat(new[]
        {
            new OperationProgressFact { OperationCode = "J102", OperationName = "研磨", StageCode = "CN_MACH",
                RouteCode = "NC,研磨,精修", MESWorkOrderNo = "WO-C", PlannedQty = 1000m, GoodQty = 300m, RemainingQty = 700m, ResolvedPathId = 1 }
        }).ToList();
        var i2 = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = i.ProductionInstructionNo, MaterialId = i.MaterialId, MaterialCode = i.MaterialCode,
            FactoryId = i.FactoryId, FactoryCode = i.FactoryCode, ErpRemainingQty = i.ErpRemainingQty,
            StagePath = i.StagePath, StageProgress = i.StageProgress, OperationProgress = dup,
            XcFacts = i.XcFacts, TransitFacts = i.TransitFacts, PiInventories = i.PiInventories,
            RoutingOperations = i.RoutingOperations, RoutingDependencies = i.RoutingDependencies,
            WorkOrders = i.WorkOrders,
        };
        var r = await Run(i2);
        Assert.Equal(1000m, r.Positions.Sum(p => p.Quantity));   // 闭合不受影响
        Assert.NotEmpty(r.NextOperationContexts);                // 回退旧 rem 路径，无崩溃无伪零
    }

    // B10a 并行分支（NC→研磨A/研磨B 双后继）⇒ 不套串行式：起点 Stage 级 null，不猜
    [Fact]
    public async Task B10a_ParallelBranches_NoSerialFormula()
    {
        var chain = new[] { ("J101", "NC"), ("J102", "研磨A"), ("J103", "研磨B") };
        var i = Inp(1000m, 1000m, new decimal?[] { 600, 200, 100 }, 0m, 3);
        var routes = chain.Select(c => new RoutingOperationFact { OperationCode = c.Item1, OperationName = c.Item2, StageCode = "CN_MACH", RouteCode = "X", PathId = 1 }).ToList();
        var deps = new[] { new RoutingDependencyFact { FromOperationCode = "J101", ToOperationCode = "J102", RouteCode = "X", PathId = 1 },
                           new RoutingDependencyFact { FromOperationCode = "J101", ToOperationCode = "J103", RouteCode = "X", PathId = 1 } };
        var i2 = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = i.ProductionInstructionNo, MaterialId = i.MaterialId, MaterialCode = i.MaterialCode,
            FactoryId = i.FactoryId, FactoryCode = i.FactoryCode, ErpRemainingQty = i.ErpRemainingQty,
            StagePath = i.StagePath, StageProgress = i.StageProgress,
            OperationProgress = new[]
            {
                new OperationProgressFact { OperationCode = "J101", OperationName = "NC", StageCode = "CN_MACH", MESWorkOrderNo = "WO-B", PlannedQty = 1000m, GoodQty = 600m, RemainingQty = 400m, ResolvedPathId = 1 },
                new OperationProgressFact { OperationCode = "J102", OperationName = "研磨A", StageCode = "CN_MACH", MESWorkOrderNo = "WO-B", PlannedQty = 600m, GoodQty = 200m, RemainingQty = 400m, ResolvedPathId = 1 },
                new OperationProgressFact { OperationCode = "J103", OperationName = "研磨B", StageCode = "CN_MACH", MESWorkOrderNo = "WO-B", PlannedQty = 600m, GoodQty = 100m, RemainingQty = 500m, ResolvedPathId = 1 },
            },
            XcFacts = i.XcFacts, TransitFacts = i.TransitFacts, PiInventories = i.PiInventories,
            RoutingOperations = routes, RoutingDependencies = deps, WorkOrders = i.WorkOrders,
        };
        var r = await Run(i2);
        Assert.Equal(1000m, r.Positions.Sum(p => p.Quantity));
        Assert.DoesNotContain(r.NextOperationContexts, c => c.StartOperationCode == "研磨A" || c.StartOperationCode == "研磨B");
        Assert.Contains(r.NextOperationContexts, c => string.IsNullOrEmpty(c.StartOperationCode));
    }


    // B14（c04e9c9回函§2B 重定义，0号位2026-12-12明确）：PI级XC多余额行**一律累加**，
    //   不按同键/同量/异量消重、不判余额冲突。60+60=120、60+40=100。
    //   旧 v1.6"同键同量折叠/异量冲突"口径废止；H 消费位置层同一次聚合（X=Sum）。
    [Fact]
    public async Task B14_XcMultipleLegitimateRows_AlwaysSummed()
    {
        // ①同键同量两行（100+100）：§2B 累加 ⇒ X=200（旧折叠会吞成100，现禁止）
        var i = Inp(1000m, 1000m, new decimal?[] { 100, null, 300, null, 409, null }, 100m, 6, "B14a");
        var dup = i.XcFacts.Select(x => new XcFact { ProductionInstructionNo = x.ProductionInstructionNo,
            XcWarehouseCode = x.XcWarehouseCode, FactoryCode = x.FactoryCode, MaterialCode = x.MaterialCode,
            Quantity = x.Quantity, RelatedStageCode = x.RelatedStageCode, SourceDocument = "DOC-DUP" }).ToList();
        dup.Add(new XcFact { ProductionInstructionNo = i.ProductionInstructionNo, XcWarehouseCode = "XC-SURF",
            FactoryCode = "CN", MaterialCode = "WIP-FT-B", Quantity = 100m, RelatedStageCode = "CN_SURF", SourceDocument = "DOC-DUP" });
        var r1 = await Run(WithXc(i, dup), "B14a");
        // X=200：M=1000−200=800、H=200 → e=209 → s_NC=591、s_出库=209
        AssertSlices(r1, ("NC", 591m), ("出库", 209m));
        Assert.DoesNotContain(r1.Issues, q => q.IssueType == "PI_XC_BALANCE_CONFLICT");   // 不判冲突

        // ②同单据异仓（100+100）：同样累加 X=200
        var i2 = Inp(1000m, 1000m, new decimal?[] { 100, null, 300, null, 409, null }, 100m, 6, "B14b");
        var split = i2.XcFacts.Select(x => new XcFact { ProductionInstructionNo = x.ProductionInstructionNo,
            XcWarehouseCode = x.XcWarehouseCode, FactoryCode = x.FactoryCode, MaterialCode = x.MaterialCode,
            Quantity = x.Quantity, RelatedStageCode = x.RelatedStageCode, SourceDocument = "DOC-DUP" }).ToList();
        split.Add(new XcFact { ProductionInstructionNo = i2.ProductionInstructionNo, XcWarehouseCode = "XC-SURF-2",
            FactoryCode = "CN", MaterialCode = "WIP-FT-B", Quantity = 100m, RelatedStageCode = "CN_SURF", SourceDocument = "DOC-DUP" });
        var r2 = await Run(WithXc(i2, split), "B14b");
        AssertSlices(r2, ("NC", 591m), ("出库", 209m));

        // ③同仓异量（60+40）：累加 X=100（不判冲突、不隔离）→ M=900、H=100 → s_NC=591、s_出库=309
        var i3 = Inp(1000m, 1000m, new decimal?[] { 100, null, 300, null, 409, null }, 60m, 6, "B14c");
        var mix = i3.XcFacts.Select(x => new XcFact { ProductionInstructionNo = x.ProductionInstructionNo,
            XcWarehouseCode = x.XcWarehouseCode, FactoryCode = x.FactoryCode, MaterialCode = x.MaterialCode,
            Quantity = x.Quantity, RelatedStageCode = x.RelatedStageCode, SourceDocument = "DOC-MIX" }).ToList();
        mix.Add(new XcFact { ProductionInstructionNo = i3.ProductionInstructionNo, XcWarehouseCode = "XC-SURF",
            FactoryCode = "CN", MaterialCode = "WIP-FT-B", Quantity = 40m, RelatedStageCode = "CN_SURF", SourceDocument = "DOC-MIX" });
        var r3 = await Run(WithXc(i3, mix), "B14c");
        AssertSlices(r3, ("NC", 591m), ("出库", 309m));
        Assert.DoesNotContain(r3.Issues, q => q.IssueType == "PI_XC_BALANCE_CONFLICT");
    }
    private static ProductionInstructionPositionInput WithXc(ProductionInstructionPositionInput i, List<XcFact> xcs) =>
        new()
        {
            ProductionInstructionNo = i.ProductionInstructionNo, MaterialId = i.MaterialId, MaterialCode = i.MaterialCode,
            FactoryId = i.FactoryId, FactoryCode = i.FactoryCode, ErpRemainingQty = i.ErpRemainingQty, ErpReceivedQty = i.ErpReceivedQty,
            StagePath = i.StagePath, StageProgress = i.StageProgress, OperationProgress = i.OperationProgress,
            XcFacts = xcs, TransitFacts = i.TransitFacts, PiInventories = i.PiInventories,
            RoutingOperations = i.RoutingOperations, RoutingDependencies = i.RoutingDependencies, WorkOrders = i.WorkOrders,
        };

    // B15 阻断轨：D 载体在（=0 为有事实）仍不相容（g 越界 M）⇒ 不回退 rem，整份额 Stage级 null＋AMBIGUOUS
    [Fact]
    public async Task B15_IncompatWithD_BlockedNotFallback()
    {
        var r = await Run(Inp(1000m, 1000m, new decimal?[] { 1200, null, null }, 0m, 3, "B15", 0m));
        Assert.Equal(1000m, r.Positions.Sum(p => p.Quantity));
        var s = Assert.Single(r.NextOperationContexts);
        Assert.True(string.IsNullOrEmpty(s.StartOperationCode));
        Assert.Equal("NEXT_OPERATION_AMBIGUOUS", s.IssueCode);
        Assert.Contains(r.Issues, q => q.IssueType == "NEXT_OPERATION_AMBIGUOUS" && q.Description.Contains("E0_GT_M"));
    }

    // B16 Existing 与 Next 同轨（v1.3 §11.3.1）：D 在时 B08 输入下两边逐片同量
    [Fact]
    public async Task B16_ExistingSharesSameEngineAsNext()
    {
        var r = await Run(Inp(1000m, 900m, new decimal?[] { null, null, 300, null, null, null }, 100m, 6, "B16", 100m));
        var nextSum = r.NextOperationContexts.Where(c => !string.IsNullOrEmpty(c.StartOperationCode)).Sum(c => c.SliceQty);
        var ctx = Assert.Single(r.ExistingExecutionContexts);
        var exSum = ctx.Slices.Where(s => !string.IsNullOrEmpty(s.StartOperationCode)).Sum(s => s.SliceQty);
        Assert.Equal(nextSum, exSum);                      // 同范围同净化 ⇒ 加工份额合计一致
        Assert.Equal(800m, exSum);                          // NC700+清洗100（M=R−X=800）
        Assert.DoesNotContain(ctx.Slices, s => s.SliceQty == 900m);   // 不再出现旧口径把 XC 吞进 Existing 的形态
    }

    // B19（v1.4函§2.2 原反例自证）：部分建单——N范围200、唯一已建WO计划100、明确100未建单、
    //   D80已证属已建范围、R=M120、单OP g100。
    //   旧按净M分权重（WO 100/FREE 20、H 66.67/13.33）错误；正确=先划真实范围：
    //   已建组 M_group=min(120,100−80)=20（H 全归已建）、FREE=100 且不分摊历史 D/X。
    [Fact]
    public async Task B19_PartialDiscoveredScope_FreeNeverSharesHistoricalH()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "B19", MaterialId = 8001, MaterialCode = "WIP-FT-B",
            FactoryId = 1, FactoryCode = "CN",
            ErpRemainingQty = 120m, ErpReceivedQty = 80m,
            StagePath = new[]
            {
                new StagePathFact { StageCode = "CN_MACH", StageSequence = 1, IsStartStage = true },
                new StagePathFact { StageCode = "CN_SURF", StageSequence = 2 },
            },
            StageProgress = new[] { new StageProgressFact { StageCode = "CN_MACH", StageSequence = 1, PlannedQty = 200m, GoodCompletedQty = 0m, RemainingQty = 200m } },
            OperationProgress = new[]
            {
                new OperationProgressFact { OperationCode = "J101", OperationName = "NC", StageCode = "CN_MACH", RouteCode = "NC", MESWorkOrderNo = "WO-C1", PlannedQty = 100m, GoodQty = 100m, RemainingQty = 0m, ResolvedPathId = 1 },
            },
            XcFacts = Array.Empty<XcFact>(), TransitFacts = Array.Empty<InterplantTransitFact>(), PiInventories = Array.Empty<PiInventoryFact>(),
            RoutingOperations = new[] { new RoutingOperationFact { OperationCode = "J101", OperationName = "NC", StageCode = "CN_MACH", RouteCode = "NC", PathId = 1 } },
            RoutingDependencies = Array.Empty<RoutingDependencyFact>(),
            WorkOrders = new[] { new WorkOrderSnapshotFact { ProductionInstructionNo = "B19", MESWorkOrderNo = "WO-C1", MaterialCode = "WIP-FT-B", PlannedQty = 100m, WorkOrderStatus = "IN_PROGRESS", DataCutoffTime = new DateTime(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc) } },
        };
        var r = await Run(input, "B19");
        // 范围闭合：残差位=min(Planned200,R120)=120
        Assert.Equal(120m, r.Positions.Sum(p => p.Quantity));
        // 已建组：M20/H80 ⇒ b=20、e=20 ⇒ s=0（不再"尚需66.67"），末节点有效完成20（NO_SUCCESSOR，≠尚需）
        Assert.DoesNotContain(r.NextOperationContexts, c => c.StartOperationCode == "NC" && c.SliceQty == 66.6667m);
        var tailB19 = Assert.Single(r.NextOperationContexts, c => string.IsNullOrEmpty(c.StartOperationCode) && c.IssueCode == "NEXT_OPERATION_NO_SUCCESSOR");
        Assert.Equal(20m, tailB19.SliceQty);
        // FREE 桶：M100/H0 ⇒ v1.9函§3.2/§3.3——"B19原100件自由尚需量保持100，仅改为本大工艺级
        //   从头生产输出"：Stage级 null 起点、无 IssueCode、不指定 NC。
        Assert.Contains(r.NextOperationContexts, c =>
            string.IsNullOrEmpty(c.StartOperationCode) && c.SliceQty == 100m && c.IssueCode == null);
        Assert.DoesNotContain(r.NextOperationContexts, c => c.StartOperationCode == "NC" && c.SliceQty == 100m);
        // v1.11收口1：Tail出口统一——待交接20仅Next留痕，不入Existing；
        //   B19=自由100＋待交接20＋已有WO实际尚需0；零执行量WO身份上下文保留（Slices空）。
        Assert.Equal(120m, r.NextOperationContexts.Sum(c => c.SliceQty));
        var tail19 = Assert.Single(r.NextOperationContexts, c => string.IsNullOrEmpty(c.StartOperationCode) && c.IssueCode == "NEXT_OPERATION_NO_SUCCESSOR");
        Assert.Equal(20m, tail19.SliceQty);
        var ctx = Assert.Single(r.ExistingExecutionContexts);
        Assert.Empty(ctx.Slices);
        Assert.Equal(0m, ctx.DerivedRemainingQty);
    }

    // B21（v1.9函§2.1 反例自证）：历史A计划100/g100退出；当前B/C各计划100、g=80/20；D100、R=M200、X0，
    //   同一必经单OP三范围互斥。r15022合并均摊错发 B50/C50（B过排30、C少排30）；
    //   正确=各用自身OP行算尚需：B20/C80；净尾100归无主待交接（D归属两种假设下 s 不变）。
    [Fact]
    public async Task B21_PerWoProgressNotMergedAverage()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "B21", MaterialId = 8001, MaterialCode = "WIP-FT-B",
            FactoryId = 1, FactoryCode = "CN",
            ErpRemainingQty = 200m, ErpReceivedQty = 100m,
            StagePath = new[]
            {
                new StagePathFact { StageCode = "CN_MACH", StageSequence = 1, IsStartStage = true },
                new StagePathFact { StageCode = "CN_SURF", StageSequence = 2 },
            },
            StageProgress = new[] { new StageProgressFact { StageCode = "CN_MACH", StageSequence = 1, PlannedQty = 300m, GoodCompletedQty = 0m, RemainingQty = 300m } },
            OperationProgress = new[]
            {
                new OperationProgressFact { OperationCode = "J101", OperationName = "NC", StageCode = "CN_MACH", RouteCode = "NC", MESWorkOrderNo = "WO-A", PlannedQty = 100m, GoodQty = 100m, RemainingQty = 0m, ResolvedPathId = 1 },
                new OperationProgressFact { OperationCode = "J101", OperationName = "NC", StageCode = "CN_MACH", RouteCode = "NC", MESWorkOrderNo = "WO-B", PlannedQty = 100m, GoodQty = 80m, RemainingQty = 20m, ResolvedPathId = 1 },
                new OperationProgressFact { OperationCode = "J101", OperationName = "NC", StageCode = "CN_MACH", RouteCode = "NC", MESWorkOrderNo = "WO-C", PlannedQty = 100m, GoodQty = 20m, RemainingQty = 80m, ResolvedPathId = 1 },
            },
            XcFacts = Array.Empty<XcFact>(), TransitFacts = Array.Empty<InterplantTransitFact>(), PiInventories = Array.Empty<PiInventoryFact>(),
            RoutingOperations = new[] { new RoutingOperationFact { OperationCode = "J101", OperationName = "NC", StageCode = "CN_MACH", RouteCode = "NC", PathId = 1 } },
            RoutingDependencies = Array.Empty<RoutingDependencyFact>(),
            WorkOrders = new[]
            {
                new WorkOrderSnapshotFact { ProductionInstructionNo = "B21", MESWorkOrderNo = "WO-B", MaterialCode = "WIP-FT-B", PlannedQty = 100m, WorkOrderStatus = "IN_PROGRESS", DataCutoffTime = new DateTime(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc) },
                new WorkOrderSnapshotFact { ProductionInstructionNo = "B21", MESWorkOrderNo = "WO-C", MaterialCode = "WIP-FT-B", PlannedQty = 100m, WorkOrderStatus = "IN_PROGRESS", DataCutoffTime = new DateTime(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc) },
            },
        };
        var r = await Run(input, "B21");
        Assert.Equal(200m, r.Positions.Sum(p => p.Quantity));
        // 各WO自身尚需：NC@20（B）＋NC@80（C）——合并均摊的 50/50 被禁
        var ncSlices = r.NextOperationContexts.Where(c => c.StartOperationCode == "NC").Select(c => c.SliceQty).OrderBy(q => q).ToList();
        Assert.Equal(new decimal[] { 20m, 80m }, ncSlices);
        Assert.DoesNotContain(r.NextOperationContexts, c => c.SliceQty == 50m);
        // v1.9末轮§1：当前WO已产未收按**各自CompletedLast归属化**（B尾80、C尾20，不再混一"无主片"）——
        //   仍非ΣGood重复计量（每单尾=自身链末节点量），不入Existing、不作尚需；Σ闭合。
        var owners21 = r.NextOperationContexts
            .Where(c => string.IsNullOrEmpty(c.StartOperationCode) && c.IssueCode == "NEXT_OPERATION_NO_SUCCESSOR").ToList();
        Assert.Equal(2, owners21.Count);
        Assert.Equal(100m, owners21.Sum(c => c.SliceQty));
        Assert.Equal(200m, r.NextOperationContexts.Sum(c => c.SliceQty));
        // Existing：WO-B=20、WO-C=80——只含尚需加工份额，待交接尾不入
        var ctxs = r.ExistingExecutionContexts.OrderBy(c => c.MESWorkOrderNo).ToList();
        Assert.Equal(2, ctxs.Count);
        Assert.Equal(20m, ctxs[0].Slices.Sum(s => s.SliceQty));
        Assert.Equal(80m, ctxs[1].Slices.Sum(s => s.SliceQty));
        Assert.All(ctxs, c => Assert.DoesNotContain(c.Slices, s => s.IssueCode == "NEXT_OPERATION_NO_SUCCESSOR"));
    }

    // B23（v1.12指定算例自证）：历史完整加工100退场、当前WO计划100/末工序完成80、独立未建100——
    //   三组(M,H)=(200,100)/(180,120)/(240,60)必得 尚需20、待交接80/60/120、自由100。
    [Fact]
    public async Task B23_FreeCapFormulaDesignatedTriples()
    {
        foreach (var (m, hTotRecv, expTail, expFree) in new[] { (200m, 100m, 80m, 100m), (180m, 120m, 60m, 100m), (240m, 60m, 120m, 100m) })
        {
            var input = new ProductionInstructionPositionInput
            {
                ProductionInstructionNo = $"B23-{m}", MaterialId = 8001, MaterialCode = "WIP-FT-B",
                FactoryId = 1, FactoryCode = "CN",
                ErpRemainingQty = m, ErpReceivedQty = hTotRecv,
                StagePath = new[]
                {
                    new StagePathFact { StageCode = "CN_MACH", StageSequence = 1, IsStartStage = true },
                    new StagePathFact { StageCode = "CN_SURF", StageSequence = 2 },
                },
                StageProgress = new[] { new StageProgressFact { StageCode = "CN_MACH", StageSequence = 1, PlannedQty = 300m, GoodCompletedQty = 0m, RemainingQty = 300m } },
                OperationProgress = new[]
                {
                    new OperationProgressFact { OperationCode = "J101", OperationName = "NC", StageCode = "CN_MACH", RouteCode = "NC", MESWorkOrderNo = "WO-H", PlannedQty = 100m, GoodQty = 100m, RemainingQty = 0m, ResolvedPathId = 1 },
                    new OperationProgressFact { OperationCode = "J101", OperationName = "NC", StageCode = "CN_MACH", RouteCode = "NC", MESWorkOrderNo = "WO-CUR", PlannedQty = 100m, GoodQty = 80m, RemainingQty = 20m, ResolvedPathId = 1 },
                },
                XcFacts = Array.Empty<XcFact>(), TransitFacts = Array.Empty<InterplantTransitFact>(), PiInventories = Array.Empty<PiInventoryFact>(),
                RoutingOperations = new[] { new RoutingOperationFact { OperationCode = "J101", OperationName = "NC", StageCode = "CN_MACH", RouteCode = "NC", PathId = 1 } },
                RoutingDependencies = Array.Empty<RoutingDependencyFact>(),
                WorkOrders = new[] { new WorkOrderSnapshotFact { ProductionInstructionNo = "B23", MESWorkOrderNo = "WO-CUR", MaterialCode = "WIP-FT-B", PlannedQty = 100m, WorkOrderStatus = "IN_PROGRESS", DataCutoffTime = new DateTime(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc) } },
            };
            var r = await Run(input, "B23");
            var lbl = $"M={m},H={hTotRecv}";
            Assert.True(r.Positions.Sum(p => p.Quantity) == m, $"positions {lbl}");
            Assert.True(r.NextOperationContexts.Any(c => c.StartOperationCode == "NC" && c.SliceQty == 20m), $"尚需20 {lbl}");
            var tails = r.NextOperationContexts
                .Where(c => string.IsNullOrEmpty(c.StartOperationCode) && c.IssueCode == "NEXT_OPERATION_NO_SUCCESSOR").Sum(c => c.SliceQty);
            Assert.True(tails == expTail, $"待交接{expTail} {lbl} 实际{tails}");
            var free = r.NextOperationContexts
                .Where(c => string.IsNullOrEmpty(c.StartOperationCode) && c.IssueCode == null).Sum(c => c.SliceQty);
            Assert.True(free == expFree, $"自由{expFree} {lbl} 实际{free}");
            Assert.True(r.NextOperationContexts.Sum(c => c.SliceQty) == m, $"闭合 {lbl}");
            var ctx = Assert.Single(r.ExistingExecutionContexts);
            Assert.True(ctx.Slices.Sum(s => s.SliceQty) == 20m, $"Existing仅尚需 {lbl}");
        }
    }

    // B22（v1.9末轮§2 自证）：两条候选链首并存（路由两节点零依赖⇒head不唯一）时——
    //   当前WO桶无唯一链首→受控 null@100 AMBIGUOUS（只入受控账一次）；已证独立未建余量50
    //   **不再被链首歧义拖成异常**：直接 Stage级 null@50、无IssueCode、无Slices/Tail也不吞量。
    [Fact]
    public async Task B22_FreeBypassesUniqueHeadGate()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "B22", MaterialId = 8001, MaterialCode = "WIP-FT-B",
            FactoryId = 1, FactoryCode = "CN",
            ErpRemainingQty = 150m, ErpReceivedQty = 0m,
            StagePath = new[]
            {
                new StagePathFact { StageCode = "CN_MACH", StageSequence = 1, IsStartStage = true },
                new StagePathFact { StageCode = "CN_SURF", StageSequence = 2 },
            },
            StageProgress = new[] { new StageProgressFact { StageCode = "CN_MACH", StageSequence = 1, PlannedQty = 150m, GoodCompletedQty = 0m, RemainingQty = 150m } },
            OperationProgress = new[]
            {
                new OperationProgressFact { OperationCode = "J101", OperationName = "NC", StageCode = "CN_MACH", RouteCode = "NC", MESWorkOrderNo = "WO-K", PlannedQty = 100m, GoodQty = 50m, RemainingQty = 50m, ResolvedPathId = 1 },
            },
            XcFacts = Array.Empty<XcFact>(), TransitFacts = Array.Empty<InterplantTransitFact>(), PiInventories = Array.Empty<PiInventoryFact>(),
            RoutingOperations = new[]
            {
                new RoutingOperationFact { OperationCode = "J101", OperationName = "NC", StageCode = "CN_MACH", RouteCode = "NC", PathId = 1 },
                new RoutingOperationFact { OperationCode = "J199", OperationName = "备料", StageCode = "CN_MACH", RouteCode = "NC2", PathId = 1 },
            },
            RoutingDependencies = Array.Empty<RoutingDependencyFact>(),   // 零依赖两节点 ⇒ 链首不唯一
            WorkOrders = new[] { new WorkOrderSnapshotFact { ProductionInstructionNo = "B22", MESWorkOrderNo = "WO-K", MaterialCode = "WIP-FT-B", PlannedQty = 100m, WorkOrderStatus = "IN_PROGRESS", DataCutoffTime = new DateTime(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc) } },
        };
        var r = await Run(input, "B22");
        Assert.Equal(150m, r.Positions.Sum(p => p.Quantity));
        // 自由50：Stage级、无IssueCode（多条合法候选链首并存时仍成立）
        var free = Assert.Single(r.NextOperationContexts, c => c.SliceQty == 50m && string.IsNullOrEmpty(c.StartOperationCode) && c.IssueCode == null);
        Assert.Null(free.RoutingKey);
        // WO-K 受控100：AMBIGUOUS 留痕一次
        var mg = Assert.Single(r.NextOperationContexts, c => c.IssueCode == "NEXT_OPERATION_AMBIGUOUS");
        Assert.Equal(100m, mg.SliceQty);
        // 闭合 100+50=150；受控量未混入尾/自由；Existing 只有 WO-K 受控片、无自由份额
        Assert.Equal(150m, r.NextOperationContexts.Sum(c => c.SliceQty));
        var ctx = Assert.Single(r.ExistingExecutionContexts);
        Assert.Equal("WO-K", ctx.MESWorkOrderNo);
        Assert.Equal(100m, ctx.Slices.Sum(s => s.SliceQty));
    }

    // B20（v1.6函§2.3 反例自证）：A计划100已完成退出（无IN_PROGRESS快照=历史证据）、B计划100当前在制
    //   同一必经单OP、物理互斥；A累计100、B累计40、D100、R=M100、X0。
    //   合并净化：b=max(0,140−100)=40 ⇒ s_comb=60（尚需，归B）、tail_comb=40（**无主待交接**——
    //   D_A/D_B 两种归属下尚需恒60，尾片逐WO归属未证：不复活A、不伪造B尾部、不入Existing）。
    [Fact]
    public async Task B20_HistoricalEvidenceSeparated_CurrentStillNeededInvariant()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "B20", MaterialId = 8001, MaterialCode = "WIP-FT-B",
            FactoryId = 1, FactoryCode = "CN",
            ErpRemainingQty = 100m, ErpReceivedQty = 100m,
            StagePath = new[]
            {
                new StagePathFact { StageCode = "CN_MACH", StageSequence = 1, IsStartStage = true },
                new StagePathFact { StageCode = "CN_SURF", StageSequence = 2 },
            },
            StageProgress = new[] { new StageProgressFact { StageCode = "CN_MACH", StageSequence = 1, PlannedQty = 200m, GoodCompletedQty = 0m, RemainingQty = 200m } },
            OperationProgress = new[]
            {
                new OperationProgressFact { OperationCode = "J101", OperationName = "NC", StageCode = "CN_MACH", RouteCode = "NC", MESWorkOrderNo = "WO-A", PlannedQty = 100m, GoodQty = 100m, RemainingQty = 0m, ResolvedPathId = 1 },
                new OperationProgressFact { OperationCode = "J101", OperationName = "NC", StageCode = "CN_MACH", RouteCode = "NC", MESWorkOrderNo = "WO-B", PlannedQty = 100m, GoodQty = 40m, RemainingQty = 60m, ResolvedPathId = 1 },
            },
            XcFacts = Array.Empty<XcFact>(), TransitFacts = Array.Empty<InterplantTransitFact>(), PiInventories = Array.Empty<PiInventoryFact>(),
            RoutingOperations = new[] { new RoutingOperationFact { OperationCode = "J101", OperationName = "NC", StageCode = "CN_MACH", RouteCode = "NC", PathId = 1 } },
            RoutingDependencies = Array.Empty<RoutingDependencyFact>(),
            WorkOrders = new[] { new WorkOrderSnapshotFact { ProductionInstructionNo = "B20", MESWorkOrderNo = "WO-B", MaterialCode = "WIP-FT-B", PlannedQty = 100m, WorkOrderStatus = "IN_PROGRESS", DataCutoffTime = new DateTime(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc) } },
        };
        var r = await Run(input, "B20");
        Assert.Equal(100m, r.Positions.Sum(p => p.Quantity));
        // 当前组 B：尚需 60（两归属假设下不变量）；不出现 A 复活
        Assert.Contains(r.NextOperationContexts, c => c.StartOperationCode == "NC" && c.SliceQty == 60m);
        // 净尾 40：无主 NO_SUCCESSOR 待交接片
        var tail = Assert.Single(r.NextOperationContexts, c => string.IsNullOrEmpty(c.StartOperationCode));
        Assert.Equal(40m, tail.SliceQty);
        Assert.Equal("NEXT_OPERATION_NO_SUCCESSOR", tail.IssueCode);
        // 历史行留痕 Issue（不判完成、不机械分摊）
        Assert.Contains(r.Issues, i => i.IssueType == "NEXT_OPERATION_AMBIGUOUS" && i.Description.Contains("非当前工单"));
        // Existing 仅当前 WO-B，且只有尚需60、无伪造尾部；A 不产 Existing
        var ctx = Assert.Single(r.ExistingExecutionContexts);
        Assert.Equal("WO-B", ctx.MESWorkOrderNo);
        Assert.DoesNotContain(ctx.Slices, s => s.IssueCode == "NEXT_OPERATION_NO_SUCCESSOR");
        Assert.Equal(60m, ctx.Slices.Sum(s => s.SliceQty));
    }

    // B18（v1.6 §0.2-2/§0.2-5）：D 未知（NULL=源缺失≠0）且路由在 ⇒ 不套公式、不回退 rem——整片受控保留
    [Fact]
    public async Task B18_ReceivedUnknown_HoldsSlice_NoFallback()
    {
        // 与 B01 同输入但 receivedD=null：旧实现会静默按 D=0 走 H=X 或直接 rem 差分——v1.6 一律禁止
        var r = await Run(Inp(1000m, 1000m, new decimal?[] { 500, null, 300, null, 200, null }, 100m, 6, "B18", receivedD: null), "B18");
        Assert.Equal(1000m, r.Positions.Sum(p => p.Quantity));   // XC 100 成位 + 残差 900 闭合
        var s = Assert.Single(r.NextOperationContexts);
        Assert.True(string.IsNullOrEmpty(s.StartOperationCode));
        Assert.Equal(900m, s.SliceQty);                     // 残差份额整片保留（量不隐身；XC 片另有位置）
        Assert.Equal("NEXT_OPERATION_AMBIGUOUS", s.IssueCode);
        Assert.Contains(r.Issues, q => q.IssueType == "NEXT_OPERATION_AMBIGUOUS" && q.Description.Contains("D 未知"));
    }


}
