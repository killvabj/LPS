using LPS.APS.BusinessRules.Calculators;
using LPS.APS.Core.Dto;
using LPS.APS.Core.Enum;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LPS.APS.Tests.Position5.Calculators;

/// <summary>
/// 《PI Position与整工单A/B/C统一业务及联合执行函 v1.4》§0.4.1 W 反例族（D-5P/D-5E 固定输入证据）。
/// 与既有夹具去重（v1.4 §2E"映射到§6.1现有编号并补W反例，不重复造夹具"）：
///   W01≈F04l、W06≈U17/F06、W09≈F04c+F05、W10≈U17b+Form2_NoRouting、W11≈A1a_PathIdWithoutStageRows+Form2_* —— 不重建；
///   本文件新建 W02/W03/W04/W05/W07/W08/W12/W13 ＋ S4-1（PiInventories 非XC混入守卫）＋ S4-4（无设备号续作显式化）。
/// 纪律：人工/隔离夹具（SYNTHETIC），数字来自 v1.4 原文示例，不冒充真实切面；全部沿现有 _calculator 实际入口。
/// </summary>
[Collection("Position5")]
public class V14WFixtureTests
{
    private readonly ProductionInstructionPositionCalculator _calculator;

    public V14WFixtureTests()
    {
        _calculator = new ProductionInstructionPositionCalculator(
            NullLogger<ProductionInstructionPositionCalculator>.Instance);
    }

    // ── 通用构造：CN/CN_MACH 单Stage，路线 NC→研磨→外观（v1.4 §2 事实三的真实路由缩样）──
    private static RoutingOperationFact R(string code, string name, int seq) =>
        new() { OperationCode = code, OperationName = name, StageCode = "CN_MACH", RouteCode = "NC,研磨,外观", PathId = 1 };

    private static RoutingDependencyFact D(string from, string to) =>
        new() { FromOperationCode = from, ToOperationCode = to, RouteCode = "NC,研磨,外观" };

    private static readonly RoutingOperationFact[] Route3 =
        { R("J101", "NC", 1), R("J102", "研磨", 2), R("J103", "外观", 3) };
    private static readonly RoutingDependencyFact[] Deps3 = { D("J101", "J102"), D("J102", "J103") };

    private static OperationProgressFact Op(string code, string name, decimal planned, decimal good, decimal rem,
        string? resource = "2420", long? snap = null) =>
        new()
        {
            OperationCode = code, OperationName = name, StageCode = "CN_MACH",
            RouteCode = "NC,研磨,外观", MESWorkOrderNo = "WOFT0001",
            PlannedQty = planned, GoodQty = good, RemainingQty = rem,
            LastReportResourceCode = resource, SnapshotId = snap,
            OperationSequence = code == "J101" ? 1 : code == "J102" ? 2 : 3,
        };

    private static ProductionInstructionPositionInput BaseInput(
        decimal erpRemaining,
        StageProgressFact[]? stageProgress = null,
        OperationProgressFact[]? ops = null,
        XcFact[]? xc = null,
        PiInventoryFact[]? inv = null,
        StagePathFact[]? stagePath = null,
        bool noRouting = false,
        decimal? received = 0m) =>   // v1.6 §0.2-5：D 显式——W 族默认"未收讫"是夹具事实声明；null=D 未知
        new()
        {
            ProductionInstructionNo = "FT_W",
            MaterialId = 7001,
            MaterialCode = "WIP-FT-W",
            FactoryId = 1,
            FactoryCode = "CN",
            ErpRemainingQty = erpRemaining,
            ErpReceivedQty = received,
            StagePath = stagePath ?? new StagePathFact[] { new StagePathFact { StageCode = "CN_MACH", StageSequence = 1, IsStartStage = true } },
            StageProgress = stageProgress ?? Array.Empty<StageProgressFact>(),
            OperationProgress = ops ?? Array.Empty<OperationProgressFact>(),
            XcFacts = xc ?? Array.Empty<XcFact>(),
            PiInventories = inv ?? Array.Empty<PiInventoryFact>(),
            RoutingOperations = noRouting ? Array.Empty<RoutingOperationFact>() : Route3,
            RoutingDependencies = noRouting ? Array.Empty<RoutingDependencyFact>() : Deps3,
            WorkOrders = new[]
            {
                new WorkOrderSnapshotFact
                {
                    ProductionInstructionNo = "FT_W", MESWorkOrderNo = "WOFT0001",
                    MaterialCode = "WIP-FT-W", PlannedQty = 1000m,
                    WorkOrderStatus = "IN_PROGRESS", DataCutoffTime = new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc),
                }
            },
        };

    private static StageProgressFact Sp(decimal planned, decimal good, int seq = 1, string stage = "CN_MACH", long? snap = null) =>
        new() { StageCode = stage, StageSequence = seq, PlannedQty = planned, GoodCompletedQty = good, RemainingQty = planned - good, SnapshotId = snap };

    private async Task<ProductionInstructionPositionResult> Run(ProductionInstructionPositionInput input) =>
        (await _calculator.CalculateProductionInstructionPositionsAsync(
            new[] { input }, new FrozenFactParameters(), CancellationToken.None)).First();

    // ══ W02：单MACH，NC完成195、整个Stage真实完成0 ⇒ 1000 全部仍需完成该Stage；
    //    195 不得从NC重做（经唯一DAG后继派生研磨起点），Stage归属≠OP起点。v1.4 §0.4.1。
    [Fact]
    public async Task W02_StageZeroComplete_Nc195_ShouldKeepAllInMach_AndSplit195ToGrinding()
    {
        var r = await Run(BaseInput(
            erpRemaining: 1000m,
            stageProgress: new[] { Sp(1000m, 0m) },   // Stage 真实完成=0（快照未物化形态由 W 夹具显式给0）
            ops: new[] { Op("J101", "NC", 1000m, 195m, 805m) }));

        Assert.True(r.IsSuccess);
        Assert.Equal(1000m, r.Positions.Sum(p => p.Quantity));                      // R 全在 CN_MACH 范围
        Assert.All(r.Positions, p => Assert.Equal("CN_MACH", p.StageCode));
        Assert.Contains(r.Positions, p => p.PositionType == PositionType.STAGE_WAITING); // 已开工未完≠FSP（10-12 §4.1）
        // Next：805@NC 前沿 + 195 派生研磨（唯一后继），195 不回 NC
        Assert.Contains(r.NextOperationContexts, c => c.StartOperationCode == "NC" && c.SliceQty == 805m);
        Assert.Contains(r.NextOperationContexts, c => c.StartOperationCode == "研磨" && c.SliceQty == 195m);
        Assert.DoesNotContain(r.NextOperationContexts, c => c.StartOperationCode == "NC" && c.SliceQty > 805m);
    }

    // ══ W03（v1.6 §0.1 重释）：末 Stage 行 good=409 是动态累计量——**退出位置供给**，
    //    不再产 409 已完段、也不再"从 1000 里剔 409"（v1.4 原双段口径废止）。
    //    范围规模=Planned 1000；OP 行 NC good 600 为可信报工事实 → PlanB 串行反推。
    [Fact]
    public async Task W03_FinalStageComplete409_ShouldClose1000_AndExclude409FromOperationStart()
    {
        var r = await Run(BaseInput(
            erpRemaining: 1000m,
            stageProgress: new[] { Sp(1000m, 409m) },  // 仅 STAGE_RAW 留读，不再成位
            ops: new[] { Op("J101", "NC", 1000m, 600m, 400m) }));

        // 位置单片=残差规模 1000（"不因 UNPROVEN 丢 409、也不造 409 段"两头都不发生）
        var pos = Assert.Single(r.Positions);
        Assert.Equal("FIRST_STAGE_RESIDUAL", pos.SourceKey);
        Assert.Equal(1000m, pos.Quantity);
        Assert.Equal(1000m, r.Positions.Sum(p => p.Quantity));

        // PlanB：H=0（D=0、无下游XC）；b_NC=600 → e=(600,0,0) → s_NC=400＋s_研磨=600；
        //   409 动态量既不进起点、也不从范围扣减——Stage 完工与否由收讫/§11.2.4 正证据另判
        Assert.Contains(r.NextOperationContexts, c => c.StartOperationCode == "NC" && c.SliceQty == 400m);
        Assert.Contains(r.NextOperationContexts, c => c.StartOperationCode == "研磨" && c.SliceQty == 600m);
        Assert.DoesNotContain(r.NextOperationContexts, c => c.SliceQty == 409m);
        Assert.Equal(1000m, r.NextOperationContexts.Sum(c => c.SliceQty));
    }

    // ══ W04（v1.6 §0.1 重释）：Stage 行"完成1000"退出供给——起点改由 **OP 行事实**（NC good 1000）
    //    经必经链反推给出：全量已过 NC ⇒ 起点=研磨@1000；"G/O/F=0"改由收讫/§11.2.4 正证据另判。
    [Fact]
    public async Task W04_FullStageComplete1000_ShouldProduceNoOperationStart()
    {
        var r = await Run(BaseInput(
            erpRemaining: 1000m,
            stageProgress: new[] { Sp(1000m, 1000m) },
            ops: new[] { Op("J101", "NC", 1000m, 1000m, 0m) }));

        Assert.Equal(1000m, r.Positions.Sum(p => p.Quantity));
        var pos = Assert.Single(r.Positions);   // 不再有任何"累计切片"
        Assert.Equal("FIRST_STAGE_RESIDUAL", pos.SourceKey);

        // b_NC=1000、研磨/外观无行=0 ⇒ e=(1000,0,0)：s_NC=0（零差不产片不停链）、s_研磨=1000
        var next = Assert.Single(r.NextOperationContexts);
        Assert.Equal("研磨", next.StartOperationCode);
        Assert.Equal(1000m, next.SliceQty);
    }

    // ══ W05（v1.6 §0.1/§11.2.5 重释）：净累计 309 不再成位；D=100 经 **H 去重叠一次**——
    //    R=900 由 2号位装载权威给出（N−D），5 侧禁再扣；OP NC good 600 与 H=100 重叠部分不重复推。
    [Fact]
    public async Task W05_NetPurifiedCumulative309_ShouldClose900_WithoutDoubleDeduct()
    {
        var r = await Run(BaseInput(
            erpRemaining: 900m,                                   // 2号位传入权威净剩余 R=N−D
            stageProgress: new[] { Sp(1000m, 309m) },             // 仅留读，不成位
            ops: new[] { Op("J101", "NC", 1000m, 600m, 400m) },
            received: 100m));                                     // D 显式（不再从净累计反推）

        Assert.Equal(900m, r.Positions.Sum(p => p.Quantity));
        var res = Assert.Single(r.Positions);                     // 无累计片——单残差
        Assert.Equal("FIRST_STAGE_RESIDUAL", res.SourceKey);
        Assert.Equal(900m, res.Quantity);                         // min(Planned 1000, R 900)

        // H=100 → overlap_NC=100、b_NC=500 → e=(500,0,0) → s_NC=400＋s_研磨=500；Σ=900 一次扣、无双扣
        Assert.Contains(r.NextOperationContexts, c => c.StartOperationCode == "NC" && c.SliceQty == 400m);
        Assert.Contains(r.NextOperationContexts, c => c.StartOperationCode == "研磨" && c.SliceQty == 500m);
        Assert.Equal(900m, r.NextOperationContexts.Sum(c => c.SliceQty));
    }

    // ══ W07（v1.6 §0.1 重释）：两 Stage 行 MACH 600/SURF 300 均为动态累计——**全部退出位置供给**，
    //    "三段互斥"失去规模依据不再强造；范围量=Planned 1000 单残差成位，工序起点由 OP 行经链给出。
    //    SURF 侧的 300 若将来有 §11.2.4 正证据，走 XC/收讫通道成位——不由本 Stage 行冒充。
    [Fact]
    public async Task W07_TwoStageChain_ShouldProduceThreeClosedSegments()
    {
        var r = await Run(BaseInput(
            erpRemaining: 1000m,
            stageProgress: new[] { Sp(1000m, 600m, seq: 1), Sp(1000m, 300m, seq: 2, stage: "CN_SURF") },
            ops: new[] { Op("J101", "NC", 1000m, 600m, 400m) },
            stagePath: new[]
            {
                new StagePathFact { StageCode = "CN_MACH", StageSequence = 1, IsStartStage = true },
                new StagePathFact { StageCode = "CN_SURF", StageSequence = 2 }
            }));

        Assert.Equal(1000m, r.Positions.Sum(p => p.Quantity));
        // 不再有 SURF@300 / MACH 差分@300——位置=单残差@CN_MACH 1000
        var pos = Assert.Single(r.Positions);
        Assert.Equal("CN_MACH", pos.StageCode);
        Assert.Equal("FIRST_STAGE_RESIDUAL", pos.SourceKey);
        Assert.DoesNotContain(r.Positions, p => p.StageCode == "CN_SURF");

        // PlanB：NC 600 已过 → s_NC=400、s_研磨=600；Σ=1000 隐身为零
        Assert.Contains(r.NextOperationContexts, c => c.StartOperationCode == "NC" && c.SliceQty == 400m);
        Assert.Contains(r.NextOperationContexts, c => c.StartOperationCode == "研磨" && c.SliceQty == 600m);
        Assert.Equal(1000m, r.NextOperationContexts.Sum(c => c.SliceQty));
    }

// ══ W08：真实XC位于末Stage线边、尚待加工 ⇒ 仍需本Stage，**不是完工待入库**；
    //    XC独立成位、不因"末段"放行新批或改判收讫。
    [Fact]
    public async Task W08_XcAtFinalStageLineside_ShouldRemainThisStageNotAwaitingReceipt()
    {
        var r = await Run(BaseInput(
            erpRemaining: 1000m,
            stageProgress: new[] { Sp(1000m, 0m) },
            ops: new[] { Op("J101", "NC", 1000m, 300m, 700m) },
            xc: new[]
            {
                new XcFact { ProductionInstructionNo = "FT_W", XcWarehouseCode = "XC-EDGE", FactoryCode = "CN",
                    MaterialCode = "WIP-FT-W", Quantity = 300m, RelatedStageCode = "CN_MACH" }
            }));

        Assert.Equal(1000m, r.Positions.Sum(p => p.Quantity));
        var xcPos = Assert.Single(r.Positions.Where(p => p.PositionType == PositionType.XC));
        Assert.Equal(300m, xcPos.Quantity);
        Assert.Equal("CN_MACH", xcPos.StageCode);
        // XC段不得被累计/待入库吞噬：其余700走残差路径并可给工序起点
        Assert.Contains(r.Positions, p => p.PositionType != PositionType.XC && p.Quantity == 700m);
    }

    // ══ W12（v1.6 §0.1 反转重述）：旧题"同码两段可辨（591残差+409累计）"——409 累计段已整体退出。
    //    本用例现钉死**虚假累计段不再出现**：位置单片、无 SK 空段、无 UNPROVEN Context；
    //    三分可辨（B17）随之收敛为"工序片 / 无数据片 / 末节点片"三态。
    [Fact]
    public async Task W12_SameCodeTwoSegments_ShouldBeDistinguishableBySourceKey()
    {
        var r = await Run(BaseInput(
            erpRemaining: 1000m,
            stageProgress: new[] { Sp(1000m, 409m) },
            ops: new[] { Op("J101", "NC", 1000m, 600m, 400m) }));

        var pos = Assert.Single(r.Positions);
        Assert.Equal(PositionType.STAGE_WAITING, pos.PositionType);
        Assert.Equal("FIRST_STAGE_RESIDUAL", pos.SourceKey);
        Assert.DoesNotContain(r.Positions, p => string.IsNullOrEmpty(p.SourceKey) && p.PositionType == PositionType.STAGE_WAITING);
        Assert.DoesNotContain(r.NextOperationContexts, c => c.IssueCode == "STAGE_CUMULATIVE_UNPROVEN");
        Assert.Equal(1000m, r.Positions.Sum(p => p.Quantity));
    }

    // ══ W13：同工单后续小工序部分报工，阶梯 NC600/研磨400/外观(末)100（§3A）
    //    ⇒ 续作切片 400@NC + 200@研磨 + 300@外观 ＋ 末段完成100待入库；不强制后续零；
    //    同WO全部续作同一身份（5只出事实，不判A/B）。
    [Fact]
    public async Task W13_OperationLadder_ShouldSplit400_200_300_Plus100AwaitingReceipt()
    {
        // v1.2 §10.5 形变：Mach 视图列=当时最深已报工序量（409三查定性），**不再入 StageProgress 当累计**；
        // 外观100 只在 OP 行——PlanB：s=400/200/300 ＋ 末节点有效完成100（Stage级 null 片，NO_SUCCESSOR 留痕）。
        var r = await Run(BaseInput(
            erpRemaining: 1000m,
            stageProgress: new[] { Sp(1000m, 0m) },
            ops: new[]
            {
                Op("J101", "NC", 1000m, 600m, 400m),
                Op("J102", "研磨", 600m, 400m, 200m),
                Op("J103", "外观", 400m, 100m, 300m),
            }));

        Assert.Equal(1000m, r.Positions.Sum(p => p.Quantity));
        // 残差900 的工序阶梯：期望 400@NC＋200@研磨＋300@外观（§3A/0.4.1 W13 明确三段）
        var byOp = r.NextOperationContexts
            .Where(c => c.SliceQty is 400m or 200m or 300m && !string.IsNullOrEmpty(c.StartOperationCode))
            .Select(c => (code: c.StartOperationCode!, qty: c.SliceQty)).OrderBy(x => x.code).ToList();
        Assert.Contains(("NC", 400m), byOp.Select(x => (x.code, x.qty)));
        Assert.Contains(("研磨", 200m), byOp.Select(x => (x.code, x.qty)));
        Assert.Contains(("外观", 300m), byOp.Select(x => (x.code, x.qty)));
        // Existing 同口径：同WO续作片 J101:400 / J102:200 / J103:300（§3A 互斥阶梯）
        var ctx = Assert.Single(r.ExistingExecutionContexts);
        Assert.Contains(ctx.Slices, s => s.StartOperationCode == "J101" && s.SliceQty == 400m);
        Assert.Contains(ctx.Slices, s => s.StartOperationCode == "J102" && s.SliceQty == 200m);
        Assert.Contains(ctx.Slices, s => s.StartOperationCode == "J103" && s.SliceQty == 300m);
        // 阶梯三段合计=900；末节点有效完成100=null起点片（不产工序起点、不推Stage）；Σ全片=1000
        Assert.Equal(900m, r.NextOperationContexts.Where(c => !string.IsNullOrEmpty(c.StartOperationCode)).Sum(c => c.SliceQty));
        var tailW = Assert.Single(r.NextOperationContexts.Where(c =>
            string.IsNullOrEmpty(c.StartOperationCode) && c.IssueCode == "NEXT_OPERATION_NO_SUCCESSOR"));
        Assert.Equal(100m, tailW.SliceQty);
        Assert.Equal(1000m, r.NextOperationContexts.Sum(c => c.SliceQty));
    }

    // ══ S4-1：PiInventories 注入非XC普通库行（历史"67式"混入形态）⇒ 计算器不得据此成位，
    //    ΣPosition 仍=R 闭合、位置不受污染（装载层恒空由2号位保证；此为计算器侧守卫=位置事实）。
    [Fact]
    public async Task S4_1_NonXcInventoryInjection_ShouldNotCreatePosition()
    {
        var r = await Run(BaseInput(
            erpRemaining: 1000m,
            stageProgress: new[] { Sp(1000m, 0m) },
            ops: new[] { Op("J101", "NC", 1000m, 195m, 805m) },
            inv: new[]
            {
                new PiInventoryFact { WarehouseCode = "M-510498", Quantity = 67m, RelatedStageCode = "CN_MACH", LocationCategory = null },
                new PiInventoryFact { WarehouseCode = "M-510498", Quantity = 33m, RelatedStageCode = "CN_MACH", LocationCategory = "UNKNOWN" },
            }));

        Assert.Equal(1000m, r.Positions.Sum(p => p.Quantity));   // 67/33 不占量、不吞量
        Assert.DoesNotContain(r.Positions, p => p.SourceKey != null && p.SourceKey.Contains("510498"));
    }

    // ══ S4-4：末段续作无设备码（r14911撤法后口径）——LastReportResourceCode=null 不取消合法
    //    派生后继；起点仍由工序事实+唯一DAG证明（r14939 认收点位的夹具化）。
    [Fact]
    public async Task S4_4_NoResourceCode_ShouldKeepDerivedSuccessorSlice()
    {
        var r = await Run(BaseInput(
            erpRemaining: 1000m,
            stageProgress: new[] { Sp(1000m, 0m) },
            ops: new[] { Op("J101", "NC", 1000m, 195m, 805m, resource: null) }));

        Assert.Contains(r.NextOperationContexts, c => c.StartOperationCode == "研磨" && c.SliceQty == 195m);
        Assert.Contains(r.NextOperationContexts, c => c.StartOperationCode == "NC" && c.SliceQty == 805m);
        var ctx = Assert.Single(r.ExistingExecutionContexts);
        Assert.Equal("WOFT0001", ctx.MESWorkOrderNo);
        Assert.Contains(ctx.Slices, s => s.SliceQty == 195m);
    }

    // ══ S4-7（v1.4 §6.1/§2A"混合XC/FSP无Context"）：XC 份额＋首段待产份额共存，且待产份额
    //    **无可信 NextOperationContext**（无工序报工、无路由后继）⇒ 不得借 XC 的位置/起点填空，
    //    不得按"XC-only 现行合同"把混合场景整体放行；待产片按 Stage 级 null 呈现，两份额互不侵占。
    //    等级 SYNTHETIC。2号位跑 A31 正式入口时以本夹具构造的 result 为输入对。
    [Fact]
    public async Task S4_7_MixedXcAndFspWithoutContext_XcMustNotLoanOriginToFsp()
    {
        var input = BaseInput(
            erpRemaining: 300m,
            stageProgress: new[] { Sp(300m, 0m) },          // Stage 零完工 ⇒ 无累计段，残差100（200被XC占）
            ops: Array.Empty<OperationProgressFact>(),      // 无任何工序报工 ⇒ FSP片无可派生起点
            xc: new[]
            {
                new XcFact { ProductionInstructionNo = "FT_W", XcWarehouseCode = "XC-S47", FactoryCode = "CN",
                    MaterialCode = "WIP-FT-W", Quantity = 200m, RelatedStageCode = "CN_MACH" }
            },
            noRouting: true);   // S4-7 语义=无可信 Context/路由 ⇒ 起点必须 Stage级 null（v1.2 §10.6；有路由场景归 B07 链首估算）
        var r = await Run(input);

        Assert.Equal(300m, r.Positions.Sum(x => x.Quantity));
        var xc = Assert.Single(r.Positions.Where(x => x.PositionType == PositionType.XC));
        Assert.Equal(200m, xc.Quantity);
        // 待产/在制片存在且与 XC 分立（数量不被 XC 吞噬或合并）
        var fsp = Assert.Single(r.Positions.Where(x => x.PositionType != PositionType.XC));
        Assert.Equal(100m, fsp.Quantity);
        // NextContext：XC 片不得成起点；非XC片无报工无后继 ⇒ Stage级 null，不猜码、不借XC的Stage上下文外扩
        Assert.DoesNotContain(r.NextOperationContexts, c => c.SliceQty == 200m);
        var fspNext = r.NextOperationContexts.Where(c => c.SliceQty == 100m).ToList();
        Assert.All(fspNext, c => Assert.True(string.IsNullOrEmpty(c.StartOperationCode)));
        Assert.All(fspNext, c => Assert.Equal("CN_MACH", c.StartStageCode));
    }


    // ══ B17（v1.3 缺口1 甲方案；**v1.6 §0.1 更新**：形态①生产不再产生——Stage 累计行退出供给，
    //    STAGE_CUMULATIVE_UNPROVEN 仅剩"旧数据/诊断留痕"通道；新三态=工序片/无数据片(null)/末节点片）══
    [Fact]
    public async Task B17_ThreeNullForms_Distinguishable()
    {
        // ① v1.6：W03 形（Stage 行 409 + NC 行 600）⇒ **不再产 UNPROVEN 片**，起点全由 OP 行经 PlanB：
        //    断言反向钉死退出——无 UNPROVEN Context、位置单残差
        var r1 = await Run(BaseInput(
            erpRemaining: 1000m,
            stageProgress: new[] { Sp(1000m, 409m) },
            ops: new[] { Op("J101", "NC", 1000m, 600m, 400m) }));
        Assert.DoesNotContain(r1.NextOperationContexts, c => c.IssueCode == "STAGE_CUMULATIVE_UNPROVEN");
        Assert.DoesNotContain(r1.Positions, p => string.IsNullOrEmpty(p.SourceKey));
        Assert.Contains(r1.NextOperationContexts, c => c.StartOperationCode == "研磨" && c.SliceQty == 600m);

        // ② S4-7 形：FSP 整片无报工无路由 → null 起点 + IssueCode 保持 null（与①可辨）
        var r2 = await Run(BaseInput(
            erpRemaining: 300m,
            stageProgress: new[] { Sp(300m, 0m) },
            ops: Array.Empty<OperationProgressFact>(),
            xc: new[]
            {
                new XcFact { ProductionInstructionNo = "FT_W", XcWarehouseCode = "XC-S47", FactoryCode = "CN",
                    MaterialCode = "WIP-FT-W", Quantity = 200m, RelatedStageCode = "CN_MACH" }
            },
            noRouting: true));
        Assert.All(r2.NextOperationContexts, c => Assert.Null(c.IssueCode));
        Assert.Contains(r2.NextOperationContexts, c => string.IsNullOrEmpty(c.StartOperationCode) && c.SliceQty == 100m);
    }

}
