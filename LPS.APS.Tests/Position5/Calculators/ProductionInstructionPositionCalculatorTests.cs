using LPS.APS.BusinessRules.Calculators;
using LPS.APS.Core.Dto;
using LPS.APS.Core.Enum;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LPS.APS.Tests.Position5.Calculators;

/// <summary>
/// PI Position Calculator 测试
/// 验证文档中定义的F01-F08场景
/// </summary>
[Collection("Position5")]
public class ProductionInstructionPositionCalculatorTests
{
    private readonly ProductionInstructionPositionCalculator _calculator;

    public ProductionInstructionPositionCalculatorTests()
    {
        _calculator = new ProductionInstructionPositionCalculator(NullLogger<ProductionInstructionPositionCalculator>.Instance);
    }

    [Fact]
    public async Task F01_NormalStageProgress_ShouldCloseTo100()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-F01-001",
            MaterialId = 1001,
            FactoryId = 1,
            ErpRemainingQty = 100m,
            StageProgress = new[]
            {
                new StageProgressFact
                {
                    StageCode = "S10",
                    StageSequence = 1,
                    GoodCompletedQty = 80m,
                    SnapshotId = 1
                },
                new StageProgressFact
                {
                    StageCode = "S20",
                    StageSequence = 2,
                    GoodCompletedQty = 50m,
                    SnapshotId = 2
                },
                new StageProgressFact
                {
                    StageCode = "S30",
                    StageSequence = 3,
                    GoodCompletedQty = 20m,
                    SnapshotId = 3
                }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(new[] { input }, new FrozenFactParameters(), CancellationToken.None);
        var result = results.First();

        // v1.6 §0.1：三级"完工累计 80/50/20"不再产位置段——无计划规模、无报工工单行 ⇒
        //   整量受控保留 UNLOCATED@100（数量不隐身、来源不冒充）。旧"差分 30/30/20+缺口20"退场。
        Assert.True(result.IsSuccess);
        Assert.Equal(100m, result.Positions.Sum(p => p.Quantity));
        var single = Assert.Single(result.Positions);
        Assert.Equal(PositionType.UNLOCATED, single.PositionType);
        Assert.Equal(100m, single.Quantity);
        Assert.True(result.Issues.Any(i => i.IssueType == "UNLOCATED_GAP"));
    }

    [Fact]
    public async Task F02_DownstreamGreaterThanUpstream_ShouldCorrectConservatively()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-F02-001",
            MaterialId = 1002,
            FactoryId = 1,
            ErpRemainingQty = 100m,
            StageProgress = new[]
            {
                new StageProgressFact
                {
                    StageCode = "S10",
                    StageSequence = 1,
                    GoodCompletedQty = 60m,
                    SnapshotId = 1
                },
                new StageProgressFact
                {
                    StageCode = "S20",
                    StageSequence = 2,
                    GoodCompletedQty = 80m,
                    SnapshotId = 2
                }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(new[] { input }, new FrozenFactParameters(), CancellationToken.None);
        var result = results.First();

        // v1.6 §0.1：反向累计（下游>上游）留 DOWNSTREAM_GT_UPSTREAM 诊断，但两侧都不再产位置——
        //   整量 UNLOCATED@100 受控保留（旧"保守纠偏 S20=60"以动态量为规模依据，已随范式退场）。
        Assert.True(result.IsSuccess);
        Assert.True(result.Issues.Any(i => i.IssueType == "DOWNSTREAM_GT_UPSTREAM"));

        var s20Position = result.Positions.FirstOrDefault(p => p.StageCode == "S20");
        Assert.Null(s20Position);
        var unloc = Assert.Single(result.Positions);
        Assert.Equal(PositionType.UNLOCATED, unloc.PositionType);
        Assert.Equal(100m, unloc.Quantity);
    }

    [Fact]
    public async Task F03_MissingMiddleStage_ShouldUseDownstreamMinimum()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-F03-001",
            MaterialId = 1003,
            FactoryId = 1,
            ErpRemainingQty = 100m,
            StageProgress = new[]
            {
                new StageProgressFact
                {
                    StageCode = "S10",
                    StageSequence = 1,
                    GoodCompletedQty = 80m,
                    SnapshotId = 1
                },
                new StageProgressFact
                {
                    StageCode = "S30",
                    StageSequence = 3,
                    GoodCompletedQty = 30m,
                    SnapshotId = 3
                }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(new[] { input }, new FrozenFactParameters(), CancellationToken.None);
        var result = results.First();

        // v1.6 §0.1：缺中段"下游最小"纠偏以动态完工量为规模——退场。无计划规模 ⇒ UNLOCATED@100 保留；
        //   Stage 行仍作进度参考可回读（Issues 诊断保持）。
        Assert.True(result.IsSuccess);
        Assert.Equal(100m, result.Positions.Sum(p => p.Quantity));

        Assert.DoesNotContain(result.Positions, p => p.StageCode == "S10");
        Assert.DoesNotContain(result.Positions, p => p.StageCode == "S30");
        var unloc = Assert.Single(result.Positions);
        Assert.Equal(PositionType.UNLOCATED, unloc.PositionType);
    }

    [Fact]
    public async Task F04_XcOverlapsStage_ShouldDeduplicate()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-F04-001",
            MaterialId = 1004,
            FactoryId = 1,
            ErpRemainingQty = 100m,
            StageProgress = new[]
            {
                new StageProgressFact
                {
                    StageCode = "S10",
                    StageSequence = 1,
                    GoodCompletedQty = 80m,
                    SnapshotId = 1
                },
                new StageProgressFact
                {
                    StageCode = "S20",
                    StageSequence = 2,
                    GoodCompletedQty = 30m,
                    SnapshotId = 2
                }
            },
            XcFacts = new[]
            {
                new XcFact
                {
                    XcWarehouseCode = "XC-WAREHOUSE-01",
                    RelatedStageCode = "S10",
                    Quantity = 20m,
                    AvailableTime = DateTime.Now,
                    SourceDocument = "XC-DOC-001"
                }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(new[] { input }, new FrozenFactParameters(), CancellationToken.None);
        var result = results.First();

        // v1.6 §0.1：Stage 差分片（旧 80−20−30=30@S10 等）退场——XC 20 是真实仓存照记；
        //   其余 80 无计划/报工规模事实 ⇒ UNLOCATED 受控保留。旧"Stage 重叠扣减后 30"不再生成。
        Assert.True(result.IsSuccess);
        Assert.Equal(100m, result.Positions.Sum(p => p.Quantity));

        Assert.DoesNotContain(result.Positions, p => p.PositionType == PositionType.STAGE_WAITING);

        var xcPosition = result.Positions.First(p => p.PositionType == PositionType.XC);
        Assert.Equal(20m, xcPosition.Quantity);
        var unloc = result.Positions.First(p => p.PositionType == PositionType.UNLOCATED);
        Assert.Equal(80m, unloc.Quantity);
    }

    [Fact]
    public async Task F04b_XcSameStageMultipleSlices_DeductsOnceAcrossGroup()
    {
        // 回归 R03-A②：同一 Stage 有两个 STAGE_WAITING 切片（MES 进度派生 S10 + PiInventories 派生 S10），
        // XC 只应把该 Stage 总量扣一次（池化），不得对每个切片各扣同一份 XC 总量（否则过度扣减→Stage 被吞进 UNLOCATED）。
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-F04B-001",
            MaterialId = 1004,
            FactoryId = 1,
            ErpRemainingQty = 100m,
            StagePath = new[]
            {
                new StagePathFact { StageCode = "S10", StageSequence = 1, IsStartStage = true }
            },
            // MES 进度：S10 已完成 40，差分得 STAGE_WAITING 40（ErpRemaining=100 → 末Stage qty=40）
            StageProgress = new[]
            {
                new StageProgressFact { StageCode = "S10", StageSequence = 1, GoodCompletedQty = 40m, SnapshotId = 1 }
            },
            // PiInventories：同 S10 再切一片 30 → 同 Stage 两切片(40+30=70)
            PiInventories = new[]
            {
                new PiInventoryFact { WarehouseCode = "WH-A", RelatedStageCode = "S10", Quantity = 30m, LocationCategory = "STAGE_INVENTORY" }
            },
            // 同 Stage 只有 20 的 XC
            XcFacts = new[]
            {
                new XcFact { XcWarehouseCode = "XC-01", RelatedStageCode = "S10", Quantity = 20m, SourceDocument = "D" }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(new[] { input }, new FrozenFactParameters(), CancellationToken.None);
        var result = results.First();

        Assert.True(result.IsSuccess);

        // v1.6 §0.1：MES 进度派生片（40）退场，池只剩库存派生 30——池化只扣一次的规则本身保留
        //   （R03-A② 教训仍有效），只是同池行数变化：S10 合计 = 30 − 20 = 10；XC 20 照记；余 70 UNLOCATED。
        var s10Total = result.Positions
            .Where(p => p.PositionType == PositionType.STAGE_WAITING && p.StageCode == "S10")
            .Sum(p => p.Quantity);
        Assert.Equal(10m, s10Total);

        Assert.Equal(100m, result.Positions.Sum(p => p.Quantity));
        // 不得误触发 XC_EXCEEDS_STAGE（池虽缩小，A2 在纯残差/库存池下已跳过，不虚报）
        Assert.False(result.Issues.Any(i => i.IssueType == "XC_EXCEEDS_STAGE"));
    }

    /// <summary>
    /// F04c（0号位 2026-10-27《R03-27-04》）：跨厂 XC（库存实际厂 ≠ PI 所属厂）
    /// —— 位置照记（物理事实），并登记 XC_CROSS_FACTORY（WARN）；
    /// 位置成立 ≠ 该厂可开工 ⇒ 不产 NextOperationContext；Σ 仍闭合到 ERP Remaining。
    /// </summary>
    [Fact]
    public async Task F04c_CrossFactoryXc_ShouldCreatePositionAndWarnIssue()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-F04C-001",
            MaterialId = 1040,
            MaterialCode = "MAT-F04C",
            FactoryId = 1,
            FactoryCode = "CN",
            ErpRemainingQty = 100m,
            XcFacts = new[]
            {
                new XcFact
                {
                    ProductionInstructionNo = "PI-F04C-001",
                    FactoryCode = "BJ",                    // 库存实际厂=BJ，PI 归属厂=CN ⇒ 跨厂
                    XcWarehouseCode = "010699",
                    Quantity = 100m,
                    SnapshotTime = new DateTime(2026, 10, 26, 22, 6, 0)
                }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(new[] { input }, new FrozenFactParameters(), CancellationToken.None);
        var result = results.First();

        // 位置照记：跨厂不剔除、不降级
        var xc = result.Positions.Single(p => p.PositionType == PositionType.XC);
        Assert.Equal(100m, xc.Quantity);
        Assert.Equal("010699", xc.LocationKey);

        // 跨厂留痕：恰好一条 XC_CROSS_FACTORY，携带量
        var crossIssues = result.Issues.Where(i => i.IssueType == "XC_CROSS_FACTORY").ToList();
        Assert.Equal(1, crossIssues.Count);
        Assert.Equal(PositionIssueLevel.WARN, crossIssues[0].Level);
        Assert.Equal(100m, crossIssues[0].AffectedQuantity);

        // 位置成立 ≠ 开工起点：XC 不进 NextOperationContext（同厂也如此，跨厂不得新增）
        Assert.Empty(result.NextOperationContexts);

        // 总量闭合不破
        Assert.Equal(100m, result.Positions.Sum(p => p.Quantity));
        Assert.True(result.IsSuccess);
    }

    /// <summary>
    /// F04f（R03-27-04 §二.5 类④/⑤复合例）：同 PI 同厂＋异厂两行 —— 两位置片都在、
    /// 仅异厂行出一条 Issue、Σ 守恒（不因跨厂输入增加任何总量）。
    /// </summary>
    [Fact]
    public async Task F04f_MixedFactoryXc_EachCrossRowOwnsIssue_ClosurePreserved()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-F04F-001",
            MaterialId = 1046,
            MaterialCode = "MAT-F04F",
            FactoryId = 1,
            FactoryCode = "CN",
            ErpRemainingQty = 100m,
            XcFacts = new[]
            {
                new XcFact
                {
                    ProductionInstructionNo = "PI-F04F-001",
                    FactoryCode = "CN",                    // 同厂
                    XcWarehouseCode = "510699",
                    Quantity = 30m
                },
                new XcFact
                {
                    ProductionInstructionNo = "PI-F04F-001",
                    FactoryCode = "BJ",                    // 异厂
                    XcWarehouseCode = "010699",
                    Quantity = 70m
                }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(new[] { input }, new FrozenFactParameters(), CancellationToken.None);
        var result = results.First();

        Assert.Equal(2, result.Positions.Count(p => p.PositionType == PositionType.XC));

        var crossIssues = result.Issues.Where(i => i.IssueType == "XC_CROSS_FACTORY").ToList();
        Assert.Equal(1, crossIssues.Count); // 仅异厂行出 Issue，同厂行不得出
        Assert.Equal(70m, crossIssues[0].AffectedQuantity);

        Assert.Equal(100m, result.Positions.Sum(p => p.Quantity));
        Assert.True(result.IsSuccess);
    }

    /// <summary>
    /// F04g 护栏：同厂 XC 不得出 XC_CROSS_FACTORY（误报=污染 Issue 台账）。
    /// </summary>
    [Fact]
    public async Task F04g_SameFactoryXc_ShouldNotRaiseCrossFactoryIssue()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-F04G-001",
            MaterialId = 1047,
            FactoryCode = "CN",
            ErpRemainingQty = 50m,
            XcFacts = new[]
            {
                new XcFact
                {
                    ProductionInstructionNo = "PI-F04G-001",
                    FactoryCode = "CN",
                    XcWarehouseCode = "510699",
                    Quantity = 50m
                }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(new[] { input }, new FrozenFactParameters(), CancellationToken.None);
        var result = results.First();

        Assert.Equal(1, result.Positions.Count(p => p.PositionType == PositionType.XC));
        Assert.False(result.Issues.Any(i => i.IssueType == "XC_CROSS_FACTORY"));
    }

    /// <summary>
    /// F04h 护栏：厂不明（XcFact.FactoryCode=null 或 input.FactoryCode 空）不参与判定、
    /// 不出 Issue——订阅方构造的非 PI 级行/旧样本保持既有行为（R03-27-04 §二.2 只裁"有真实厂事实"的行）。
    /// </summary>
    [Fact]
    public async Task F04h_UnknownFactoryXc_ShouldNotRaiseCrossFactoryIssue()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-F04H-001",
            MaterialId = 1048,
            FactoryCode = "CN",
            ErpRemainingQty = 50m,
            XcFacts = new[]
            {
                new XcFact
                {
                    ProductionInstructionNo = "PI-F04H-001",
                    FactoryCode = null,                    // 厂不明
                    XcWarehouseCode = "XC-01",
                    Quantity = 50m
                }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(new[] { input }, new FrozenFactParameters(), CancellationToken.None);
        var result = results.First();

        Assert.Equal(1, result.Positions.Count(p => p.PositionType == PositionType.XC));
        Assert.False(result.Issues.Any(i => i.IssueType == "XC_CROSS_FACTORY"));
    }

    /// <summary>
    /// F04i（0号位 2026-10-28《R03-27-04 新DTO最小联测》件2·轨迹2）：PI 号合法但 XC 源物料与
    /// PI 物料不符（r13926 起该事实照入池、取舍归 5号位）——
    /// 不得计为有效 XC 位置；差额经既有闭合落 UNLOCATED（复用优先）；
    /// 另出一条可追溯 WARN（哪个仓、源物料 vs PI 物料、量），因既有 Issue 均不携带错配原因，
    /// 属"实际不适配⇒最小自举"的新增码 XC_MATERIAL_MISMATCH。
    /// </summary>
    [Fact]
    public async Task F04i_SamePiForeignMaterialXc_ShouldNotCountAsValidXc()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-F04I-001",
            MaterialId = 1049,
            MaterialCode = "MAT-F04I",
            FactoryId = 1,
            FactoryCode = "CN",
            ErpRemainingQty = 100m,
            XcFacts = new[]
            {
                new XcFact
                {
                    ProductionInstructionNo = "PI-F04I-001",
                    MaterialCode = "MAT-F04I",             // 物料相符
                    FactoryCode = "CN",
                    XcWarehouseCode = "510699",
                    Quantity = 30m
                },
                new XcFact
                {
                    ProductionInstructionNo = "PI-F04I-001",
                    MaterialCode = "MAT-OTHER-PI",         // PI号合法、源物料不符 ⇒ 不得计有效XC
                    FactoryCode = "CN",
                    XcWarehouseCode = "010699",
                    Quantity = 40m
                }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(new[] { input }, new FrozenFactParameters(), CancellationToken.None);
        var result = results.First();

        // 有效 XC 位置只有一条（30），错配 40 不得成位
        var xcPositions = result.Positions.Where(p => p.PositionType == PositionType.XC).ToList();
        Assert.Equal(1, xcPositions.Count);
        Assert.Equal("510699", xcPositions[0].LocationKey);
        Assert.Equal(30m, xcPositions[0].Quantity);

        // 可追溯异常：一条 XC_MATERIAL_MISMATCH（WARN），带源物料/PI物料/仓/量
        var mismatches = result.Issues.Where(i => i.IssueType == "XC_MATERIAL_MISMATCH").ToList();
        Assert.Equal(1, mismatches.Count);
        Assert.Equal(PositionIssueLevel.WARN, mismatches[0].Level);
        Assert.Equal(40m, mismatches[0].AffectedQuantity);

        // 闭合复用 UNLOCATED：错配份额落 UNLOCATED=70（100−30），Σ 仍等于 ERP Remaining
        var unloc = result.Positions.Single(p => p.PositionType == PositionType.UNLOCATED);
        Assert.Equal(70m, unloc.Quantity);
        Assert.Equal(100m, result.Positions.Sum(p => p.Quantity));
        Assert.True(result.IsSuccess);
    }

    /// <summary>
    /// F04j 护栏：源物料不明（XcFact.MaterialCode=null，订阅方旧构造/非PI级行）不参与比较、
    /// 行为与 r13923 完全一致（位置保留、不出错配 Issue）——null=不明，不猜。
    /// </summary>
    [Fact]
    public async Task F04j_UnknownSourceMaterialXc_ShouldKeepLegacyBehavior()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-F04J-001",
            MaterialId = 1050,
            MaterialCode = "MAT-F04J",
            FactoryId = 1,
            FactoryCode = "CN",
            ErpRemainingQty = 50m,
            XcFacts = new[]
            {
                new XcFact
                {
                    ProductionInstructionNo = "PI-F04J-001",
                    MaterialCode = null,                   // 源物料不明
                    FactoryCode = "CN",
                    XcWarehouseCode = "510699",
                    Quantity = 50m
                }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(new[] { input }, new FrozenFactParameters(), CancellationToken.None);
        var result = results.First();

        Assert.Equal(1, result.Positions.Count(p => p.PositionType == PositionType.XC));
        Assert.False(result.Issues.Any(i => i.IssueType == "XC_MATERIAL_MISMATCH"));
    }

    [Fact]
    public async Task F04k_FirstStageInProgressNotCompleted_ShouldProduceStageWaitingPosition()
    {
        // 2号位 10-31《Stage 部分完工态落 UNLOCATED》§3.4 样例 PI=17145065：
        // Stage 层 GoodCompletedQty=0（整 Stage 未完工），但 4 道工步中 3 道已完工 30。
        // 冻结《Pegging供需承接》§9.2「MACH未完成100」⇒ Stage 未完工量本身就是一个位置。
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "17145065",
            MaterialId = 2001,
            MaterialCode = "FINAL_FG-25A-MHZ2-10D",
            FactoryId = 2,
            ErpRemainingQty = 30m,
            StageProgress = new[]
            {
                new StageProgressFact
                {
                    StageCode = "CN_ASSY", StageSequence = 10,
                    PlannedQty = 30m, GoodCompletedQty = 0m, RemainingQty = 30m, SnapshotId = 1
                }
            },
            StagePath = new[]
            {
                new StagePathFact { StageCode = "CN_ASSY", StageSequence = 10, IsStartStage = true }
            },
            OperationProgress = new[]
            {
                new OperationProgressFact
                {
                    OperationCode = "OP-1", OperationName = "滑台组装", StageCode = "CN_ASSY",
                    MESWorkOrderNo = "WO-1", PlannedQty = 30m, GoodQty = 0m, RemainingQty = 30m
                },
                new OperationProgressFact
                {
                    OperationCode = "OP-2", OperationName = "前盖ASSY", StageCode = "CN_ASSY",
                    MESWorkOrderNo = "WO-1", PlannedQty = 30m, GoodQty = 30m, RemainingQty = 0m
                },
                new OperationProgressFact
                {
                    OperationCode = "OP-3", OperationName = "主体Assy", StageCode = "CN_ASSY",
                    MESWorkOrderNo = "WO-1", PlannedQty = 30m, GoodQty = 30m, RemainingQty = 0m
                },
                new OperationProgressFact
                {
                    OperationCode = "OP-4", OperationName = "组装", StageCode = "CN_ASSY",
                    MESWorkOrderNo = "WO-1", PlannedQty = 30m, GoodQty = 30m, RemainingQty = 0m
                }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(
            new[] { input }, new FrozenFactParameters(), CancellationToken.None);
        var result = results.First();

        Assert.True(result.IsSuccess);
        Assert.False(result.Positions.Any(p => p.PositionType == PositionType.UNLOCATED)); // Stage 已开工未完工的存量不得落 UNLOCATED

        var stageWaiting = result.Positions.Single(p => p.PositionType == PositionType.STAGE_WAITING);
        Assert.Equal("CN_ASSY", stageWaiting.StageCode);
        Assert.Equal(30m, stageWaiting.Quantity);
    }

    [Fact]
    public async Task F04l_FirstStageNotStarted_ShouldStayFirstStagePending()
    {
        // 无任何工步完工 ⇒ 仍是"首Stage待生产"，不得因残差项改判为 STAGE_WAITING
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-F04L-001",
            MaterialId = 1051,
            FactoryId = 2,
            ErpRemainingQty = 30m,
            StageProgress = new[]
            {
                new StageProgressFact
                {
                    StageCode = "CN_ASSY", StageSequence = 10,
                    PlannedQty = 30m, GoodCompletedQty = 0m, RemainingQty = 30m, SnapshotId = 1
                }
            },
            StagePath = new[]
            {
                new StagePathFact { StageCode = "CN_ASSY", StageSequence = 10, IsStartStage = true }
            },
            OperationProgress = new[]
            {
                new OperationProgressFact
                {
                    OperationCode = "OP-1", OperationName = "滑台组装", StageCode = "CN_ASSY",
                    MESWorkOrderNo = "WO-1", PlannedQty = 30m, GoodQty = 0m, RemainingQty = 30m
                }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(
            new[] { input }, new FrozenFactParameters(), CancellationToken.None);
        var result = results.First();

        Assert.True(result.IsSuccess);
        Assert.False(result.Positions.Any(p => p.PositionType == PositionType.UNLOCATED));
        var pending = result.Positions.Single(p => p.PositionType == PositionType.FIRST_STAGE_PENDING);
        Assert.Equal("CN_ASSY", pending.StageCode);
        Assert.Equal(30m, pending.Quantity);
        Assert.False(result.Positions.Any(p => p.PositionType == PositionType.STAGE_WAITING));
    }

    [Fact]
    public async Task F04m_FirstStageResidualExceedsRemaining_ShouldCapAndWarn()
    {
        // Stage 计划量(100) > PI 剩余量(60)：残差不得放大位置总量 ⇒ 封顶到 60 + WARN
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-F04M-001",
            MaterialId = 1052,
            FactoryId = 2,
            ErpRemainingQty = 60m,
            StageProgress = new[]
            {
                new StageProgressFact
                {
                    StageCode = "CN_ASSY", StageSequence = 10,
                    PlannedQty = 100m, GoodCompletedQty = 0m, RemainingQty = 100m, SnapshotId = 1
                }
            },
            StagePath = new[]
            {
                new StagePathFact { StageCode = "CN_ASSY", StageSequence = 10, IsStartStage = true }
            },
            OperationProgress = new[]
            {
                new OperationProgressFact
                {
                    OperationCode = "OP-1", OperationName = "滑台组装", StageCode = "CN_ASSY",
                    MESWorkOrderNo = "WO-1", PlannedQty = 100m, GoodQty = 20m, RemainingQty = 80m
                }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(
            new[] { input }, new FrozenFactParameters(), CancellationToken.None);
        var result = results.First();

        Assert.True(result.IsSuccess);
        Assert.Equal(60m, result.Positions.Sum(p => p.Quantity));
        Assert.False(result.Issues.Any(i => i.IssueType == "QUANTITY_OVERFLOW"));
        var stageWaiting = result.Positions.Single(p => p.PositionType == PositionType.STAGE_WAITING);
        Assert.Equal(60m, stageWaiting.Quantity);
        Assert.True(result.Issues.Any(i => i.IssueType == "FIRST_STAGE_RESIDUAL_CAPPED"));
    }

    [Fact]
    public async Task F04n_FirstStageResidualWithXc_ShouldNotDoubleDeduct()
    {
        // 残差是"未完成"量、XC 是"已完成"量的另一位置：互不扣减，总量按闭合缺口分配
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-F04N-001",
            MaterialId = 1053,
            MaterialCode = "MAT-F04N",
            FactoryId = 2,
            FactoryCode = "CN",
            ErpRemainingQty = 30m,
            StageProgress = new[]
            {
                new StageProgressFact
                {
                    StageCode = "CN_ASSY", StageSequence = 10,
                    PlannedQty = 30m, GoodCompletedQty = 0m, RemainingQty = 30m, SnapshotId = 1
                }
            },
            StagePath = new[]
            {
                new StagePathFact { StageCode = "CN_ASSY", StageSequence = 10, IsStartStage = true }
            },
            OperationProgress = new[]
            {
                new OperationProgressFact
                {
                    OperationCode = "OP-1", OperationName = "滑台组装", StageCode = "CN_ASSY",
                    MESWorkOrderNo = "WO-1", PlannedQty = 30m, GoodQty = 10m, RemainingQty = 20m
                }
            },
            XcFacts = new[]
            {
                new XcFact
                {
                    ProductionInstructionNo = "PI-F04N-001",
                    MaterialCode = "MAT-F04N",
                    FactoryCode = "CN",
                    XcWarehouseCode = "010699",
                    Quantity = 10m,
                    RelatedStageCode = "CN_ASSY"
                }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(
            new[] { input }, new FrozenFactParameters(), CancellationToken.None);
        var result = results.First();

        Assert.True(result.IsSuccess);
        Assert.Equal(30m, result.Positions.Sum(p => p.Quantity));
        Assert.Equal(10m, result.Positions.Single(p => p.PositionType == PositionType.XC).Quantity);
        Assert.Equal(20m, result.Positions.Single(p => p.PositionType == PositionType.STAGE_WAITING).Quantity);
        Assert.False(result.Positions.Any(p => p.PositionType == PositionType.UNLOCATED));
    }

    [Fact]
    public async Task F05_TransitIndependent_ShouldNotOverlapStage()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-F05-001",
            MaterialId = 1005,
            FactoryId = 1,
            ErpRemainingQty = 100m,
            StageProgress = new[]
            {
                new StageProgressFact
                {
                    StageCode = "S10",
                    StageSequence = 1,
                    GoodCompletedQty = 60m,
                    SnapshotId = 1
                }
            },
            TransitFacts = new[]
            {
                new InterplantTransitFact
                {
                    SourceFactoryCode = "CN",
                    TargetFactoryCode = "BJ",
                    Quantity = 25m,
                    EstimatedArrivalTime = DateTime.Now.AddDays(2),
                    TransitDocumentNo = "TRANSIT-001"
                }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(new[] { input }, new FrozenFactParameters(), CancellationToken.None);
        var result = results.First();

        Assert.True(result.IsSuccess);
        Assert.Equal(100m, result.Positions.Sum(p => p.Quantity));

        var transitPosition = result.Positions.First(p => p.PositionType == PositionType.INTERPLANT_TRANSIT);
        Assert.Equal(25m, transitPosition.Quantity);

        // v1.6 §0.1：Stage 累计 60 退出位置供给——"60−25=35"的池化扣减对象已不存在；
        //   Transit 25 真实照记，其余 75 UNLOCATED 受控保留（互斥规则本身不变，只是无 Stage 片可扣）。
        Assert.DoesNotContain(result.Positions, p => p.PositionType == PositionType.STAGE_WAITING);

        var unlocatedPosition = result.Positions.First(p => p.PositionType == PositionType.UNLOCATED);
        Assert.Equal(75m, unlocatedPosition.Quantity);
    }

    [Fact]
    public async Task F06_UnlocatedGap_ShouldFillWithUnlocated()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-F06-001",
            MaterialId = 1006,
            FactoryId = 1,
            ErpRemainingQty = 100m,
            StageProgress = new[]
            {
                new StageProgressFact
                {
                    StageCode = "S10",
                    StageSequence = 1,
                    GoodCompletedQty = 85m,
                    SnapshotId = 1
                }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(new[] { input }, new FrozenFactParameters(), CancellationToken.None);
        var result = results.First();

        Assert.True(result.IsSuccess);
        Assert.Equal(100m, result.Positions.Sum(p => p.Quantity));

        // v1.6 §0.1：累计 85 不再供位置 ⇒ 全量 100 UNLOCATED 受控保留（旧 15 缺口口径失去规模依据）
        var unlocatedPosition = result.Positions.First(p => p.PositionType == PositionType.UNLOCATED);
        Assert.Equal(100m, unlocatedPosition.Quantity);
        Assert.True(unlocatedPosition.IsUnlocated);

        Assert.True(result.Issues.Any(i => i.IssueType == "UNLOCATED_GAP"));
    }

    [Fact]
    public async Task F07_StrongFactCorrection_ShouldAdjustPosition()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-F07-001",
            MaterialId = 1007,
            FactoryId = 1,
            ErpRemainingQty = 100m,
            StageProgress = new[]
            {
                new StageProgressFact
                {
                    StageCode = "S10",
                    StageSequence = 1,
                    GoodCompletedQty = 80m,
                    SnapshotId = 1
                },
                new StageProgressFact
                {
                    StageCode = "S20",
                    StageSequence = 2,
                    GoodCompletedQty = 40m,
                    SnapshotId = 2
                }
            },
            StrongFacts = new[]
            {
                new ReceivedFact
                {
                    RelatedStageCode = "S10",
                    Quantity = 30m,
                    ReceivedAt = DateTime.Now,
                    DocumentNo = "PI-F07-001",
                    DocumentType = "PI"
                }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(new[] { input }, new FrozenFactParameters(), CancellationToken.None);
        var result = results.First();

        Assert.True(result.IsSuccess);
        Assert.Equal(100m, result.Positions.Sum(p => p.Quantity));

        var s10Position = result.Positions.FirstOrDefault(p => p.PositionType == PositionType.STAGE_WAITING && p.StageCode == "S10");
        if (s10Position != null)
        {
            Assert.Equal(10m, s10Position.Quantity);
        }
    }

    [Fact]
    public async Task F08_MultiplePiSameMaterial_ShouldReturnSeparateResults()
    {
        var inputs = new[]
        {
            new ProductionInstructionPositionInput
            {
                ProductionInstructionNo = "PI-F08-001",
                MaterialId = 1008,
                FactoryId = 1,
                ErpRemainingQty = 100m,
                StageProgress = new[]
                {
                    new StageProgressFact
                    {
                        StageCode = "S10",
                        StageSequence = 1,
                        GoodCompletedQty = 80m,
                        SnapshotId = 1
                    }
                }
            },
            new ProductionInstructionPositionInput
            {
                ProductionInstructionNo = "PI-F08-002",
                MaterialId = 1008,
                FactoryId = 1,
                ErpRemainingQty = 50m,
                StageProgress = new[]
                {
                    new StageProgressFact
                    {
                        StageCode = "S10",
                        StageSequence = 1,
                        GoodCompletedQty = 30m,
                        SnapshotId = 2
                    }
                }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(inputs, new FrozenFactParameters(), CancellationToken.None);

        Assert.Equal(2, results.Count);

        var result1 = results.First(r => r.ProductionInstructionNo == "PI-F08-001");
        Assert.True(result1.IsSuccess);
        Assert.Equal(100m, result1.Positions.Sum(p => p.Quantity));

        var result2 = results.First(r => r.ProductionInstructionNo == "PI-F08-002");
        Assert.True(result2.IsSuccess);
        Assert.Equal(50m, result2.Positions.Sum(p => p.Quantity));
    }

    // ============================================================================
    // P0-11警告：以下F09-F12测试属于跨厂订单链（INTER_FACTORY_ORDER），不属于PI Position Calculator
    //
    // 根据APS_V1_5号位代码第一轮综合符合性审核报告_冻结基线核对版_v1.0_20260820：
    // - F09-F12涉及SH（出荷指示）Transit和Received的同单号扣减逻辑
    // - SH内部Transit/Received不属于PI Position Calculator职责
    // - 这些测试需要迁移到独立的跨厂订单链测试类中
    // - 当前ProductionInstructionPositionCalculator已移除F10-F12逻辑
    //
    // 整改要求：
    // 1. 创建新测试类 InterFactoryOrderCalculatorTests 或类似名称
    // 2. 迁移F09-F12测试到该新类中
    // 3. 按跨厂订单链的正确业务语义重新设计测试
    // 4. 不新增2↔5接口字段
    // ============================================================================

    [Fact]
    public async Task F09_StageHandoff_ShouldReturnPITransitWithoutShippingTask()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-F09-001",
            MaterialId = 3001,
            FactoryId = 1,
            ErpRemainingQty = 100m,
            StageProgress = new[]
            {
                new StageProgressFact
                {
                    StageCode = "S10",
                    StageSequence = 1,
                    GoodCompletedQty = 50m,
                    SnapshotId = 1
                }
            },
            TransitFacts = new[]
            {
                new InterplantTransitFact
                {
                    TransitDocumentNo = "TRANSIT-001",
                    SourceFactoryCode = "CN",
                    TargetFactoryCode = "TJ",
                    Quantity = 50m,
                    SourceDocument = "SH-20260819-001",
                    ShippedAt = DateTime.Now.AddDays(-1)
                }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(new[] { input }, new FrozenFactParameters(), CancellationToken.None);
        var result = results.First();

        Assert.True(result.IsSuccess);
        Assert.Equal(100m, result.Positions.Sum(p => p.Quantity));

        var transitPosition = result.Positions.FirstOrDefault(p => p.PositionType == PositionType.INTERPLANT_TRANSIT);
        Assert.NotNull(transitPosition);
        Assert.Equal(50m, transitPosition.Quantity);

        // Transit(50) 与 Stage(50) 去重后，Stage 被完全扣除
        var stagePosition = result.Positions.FirstOrDefault(p => p.StageCode == "S10");
        Assert.Null(stagePosition); // Stage fully consumed by Transit deduction should be removed

        // 剩余50进入UNLOCATED
        var unlocatedPosition = result.Positions.FirstOrDefault(p => p.PositionType == PositionType.UNLOCATED);
        Assert.NotNull(unlocatedPosition);
        Assert.Equal(50m, unlocatedPosition.Quantity);
    }

    [Fact]
    public async Task F10_SameSHReceived_ShouldMatchCorrectly()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-F10-001",
            MaterialId = 3002,
            FactoryId = 2,
            ErpRemainingQty = 100m,
            TransitFacts = new[]
            {
                new InterplantTransitFact
                {
                    TransitDocumentNo = "TRANSIT-002",
                    SourceFactoryCode = "CN",
                    TargetFactoryCode = "TJ",
                    Quantity = 60m,
                    SourceDocument = "SH-20260819-002",
                    ShippedAt = DateTime.Now.AddDays(-2)
                }
            },
            StrongFacts = new[]
            {
                new ReceivedFact
                {
                    DocumentNo = "SH-20260819-002",
                    DocumentType = "SH",
                    Quantity = 30m,
                    ReceivedAt = DateTime.Now,
                    WarehouseCode = "TJ-WH01",
                    RelatedStageCode = "S10"
                }
            },
            StageProgress = new[]
            {
                new StageProgressFact
                {
                    StageCode = "S10",
                    StageSequence = 1,
                    GoodCompletedQty = 30m,
                    SnapshotId = 1
                }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(new[] { input }, new FrozenFactParameters(), CancellationToken.None);
        var result = results.First();

        Assert.True(result.IsSuccess);
        Assert.Equal(100m, result.Positions.Sum(p => p.Quantity));

        // SH DocumentType 被 PI Position Calculator 拒绝（RECEIVED_SHIPPING_IN_PI_POSITION）
        // Transit(60) 完整保留，Stage(30) 被 Transit 完全扣除
        var transitPosition = result.Positions.FirstOrDefault(p => p.PositionType == PositionType.INTERPLANT_TRANSIT);
        Assert.NotNull(transitPosition);
        Assert.Equal(60m, transitPosition.Quantity); // Transit preserved - SH Received rejected by PI Position Calculator

        // Stage(30) 被 Transit 完全扣除移除
        var stagePosition = result.Positions.FirstOrDefault(p => p.StageCode == "S10");
        Assert.Null(stagePosition); // Stage fully consumed by Transit deduction

        // 差额40进入UNLOCATED（Stage 30被Transit 60完全扣除，100-60=40）
        var unlocatedPosition = result.Positions.FirstOrDefault(p => p.PositionType == PositionType.UNLOCATED);
        Assert.NotNull(unlocatedPosition);
        Assert.Equal(40m, unlocatedPosition.Quantity);

        // 验证 RECEIVED_SHIPPING_IN_PI_POSITION Issue 已生成
        Assert.True(result.Issues.Any(i => i.IssueType == "RECEIVED_SHIPPING_IN_PI_POSITION"));
    }

    [Fact]
    public async Task F11_DifferentSHSameMaterial_ShouldNotMix()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-F11-001",
            MaterialId = 3003,
            FactoryId = 2,
            ErpRemainingQty = 100m,
            TransitFacts = new[]
            {
                new InterplantTransitFact
                {
                    TransitDocumentNo = "TRANSIT-003A",
                    SourceFactoryCode = "CN",
                    TargetFactoryCode = "TJ",
                    Quantity = 40m,
                    SourceDocument = "SH-20260819-003A",
                    ShippedAt = DateTime.Now.AddDays(-2)
                },
                new InterplantTransitFact
                {
                    TransitDocumentNo = "TRANSIT-003B",
                    SourceFactoryCode = "CN",
                    TargetFactoryCode = "TJ",
                    Quantity = 60m,
                    SourceDocument = "SH-20260819-003B",
                    ShippedAt = DateTime.Now.AddDays(-1)
                }
            },
            StrongFacts = new[]
            {
                new ReceivedFact
                {
                    DocumentNo = "SH-20260819-003A",
                    DocumentType = "SH",
                    Quantity = 40m,
                    ReceivedAt = DateTime.Now,
                    WarehouseCode = "TJ-WH01",
                    RelatedStageCode = "S10"
                }
            },
            StageProgress = new[]
            {
                new StageProgressFact
                {
                    StageCode = "S10",
                    StageSequence = 1,
                    GoodCompletedQty = 40m,
                    SnapshotId = 1
                }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(new[] { input }, new FrozenFactParameters(), CancellationToken.None);
        var result = results.First();

        Assert.True(result.IsSuccess);
        Assert.Equal(100m, result.Positions.Sum(p => p.Quantity));

        // SH DocumentType 被 PI Position Calculator 拒绝
        // 两笔 Transit(40+60=100) 完整保留，Stage(40) 被 Transit 去重完全扣除
        var transitPositions = result.Positions.Where(p => p.PositionType == PositionType.INTERPLANT_TRANSIT).ToList();
        Assert.Equal(2, transitPositions.Count); // Both Transit facts preserved
        Assert.Equal(100m, transitPositions.Sum(t => t.Quantity));

        // Stage(40) 被 Transit 去重完全扣除
        var stagePosition = result.Positions.FirstOrDefault(p => p.StageCode == "S10");
        Assert.Null(stagePosition); // Stage fully consumed by Transit deduction

        // 验证 RECEIVED_SHIPPING_IN_PI_POSITION Issue
        Assert.True(result.Issues.Any(i => i.IssueType == "RECEIVED_SHIPPING_IN_PI_POSITION"));
    }

    [Fact]
    public async Task F12_TransitAlreadyReceived_ShouldNotDuplicate()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-F12-001",
            MaterialId = 3004,
            FactoryId = 2,
            ErpRemainingQty = 100m,
            TransitFacts = new[]
            {
                new InterplantTransitFact
                {
                    TransitDocumentNo = "TRANSIT-004",
                    SourceFactoryCode = "CN",
                    TargetFactoryCode = "TJ",
                    Quantity = 50m,
                    SourceDocument = "SH-20260819-004",
                    ShippedAt = DateTime.Now.AddDays(-3)
                }
            },
            StrongFacts = new[]
            {
                new ReceivedFact
                {
                    DocumentNo = "SH-20260819-004",
                    DocumentType = "SH",
                    Quantity = 50m,
                    ReceivedAt = DateTime.Now,
                    WarehouseCode = "TJ-WH01",
                    RelatedStageCode = "S10"
                }
            },
            StageProgress = new[]
            {
                new StageProgressFact
                {
                    StageCode = "S10",
                    StageSequence = 1,
                    GoodCompletedQty = 50m,
                    SnapshotId = 1
                }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(new[] { input }, new FrozenFactParameters(), CancellationToken.None);
        var result = results.First();

        Assert.True(result.IsSuccess);
        Assert.Equal(100m, result.Positions.Sum(p => p.Quantity));

        // SH DocumentType 被 PI Position Calculator 拒绝（RECEIVED_SHIPPING_IN_PI_POSITION）
        // Transit(50) 完整保留，Stage(50) 被 Transit 去重完全扣除
        var transitPosition = result.Positions.FirstOrDefault(p => p.PositionType == PositionType.INTERPLANT_TRANSIT);
        Assert.NotNull(transitPosition); // Transit preserved - SH Received rejected
        Assert.Equal(50m, transitPosition.Quantity);

        // Stage(50) 被 Transit 去重完全扣除
        var stagePosition = result.Positions.FirstOrDefault(p => p.StageCode == "S10");
        Assert.Null(stagePosition); // Stage fully consumed by Transit deduction

        // 差额50进入UNLOCATED
        var unlocatedPosition = result.Positions.FirstOrDefault(p => p.PositionType == PositionType.UNLOCATED);
        Assert.NotNull(unlocatedPosition);
        Assert.Equal(50m, unlocatedPosition.Quantity);

        // 验证 RECEIVED_SHIPPING_IN_PI_POSITION Issue
        Assert.True(result.Issues.Any(i => i.IssueType == "RECEIVED_SHIPPING_IN_PI_POSITION"));
    }

    /// <summary>
    /// U03（TECH-03 §八）：PI 剩余 600，各互斥 Position 合计 550 ⇒ 额外 UNLOCATED 50，最终合计 600。
    /// 互斥位置由 Stage 累计差分得出：S10(累计550) − S20(累计300) = S10 250；S20 = 300；合计 550。
    /// </summary>
    [Fact]
    public async Task U03_MutuallyExclusivePositions550_UnlocatedFills50_TotalCloses600()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-U03-001",
            MaterialId = 1003,
            FactoryId = 1,
            ErpRemainingQty = 600m,
            StageProgress = new[]
            {
                new StageProgressFact { StageCode = "S10", StageSequence = 1, GoodCompletedQty = 550m, SnapshotId = 1 },
                new StageProgressFact { StageCode = "S20", StageSequence = 2, GoodCompletedQty = 300m, SnapshotId = 2 }
            },
            StagePath = new[]
            {
                new StagePathFact { StageCode = "S10", StageSequence = 1, IsStartStage = true },
                new StagePathFact { StageCode = "S20", StageSequence = 2 }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(new[] { input }, new FrozenFactParameters(), CancellationToken.None);
        var result = results.First();

        // v1.6 §0.1＋c04e9c9函5-01：TECH-03"550 差分"随累计退出；Stage 行（含 Good）不进兜底判据——
        //   无计划/仓/在途/工单/OP 事实 ⇒ §4.1 可信首段兜底 FIRST_STAGE_PENDING@600（非 UNLOCATED，
        //   "首段缺行不自动为未知"；动态 Good 既不供量也不否决兜底）。
        var located = result.Positions.Where(p => p.PositionType != PositionType.UNLOCATED).ToList();
        Assert.Equal(600m, located.Sum(p => p.Quantity));
        var pend = Assert.Single(result.Positions);
        Assert.Equal(PositionType.FIRST_STAGE_PENDING, pend.PositionType);
        Assert.Equal("FIRST_STAGE_FALLBACK", pend.SourceKey);
        Assert.Equal(600m, result.Positions.Sum(p => p.Quantity));
        Assert.True(result.IsSuccess);
    }

    /// <summary>
    /// U05（TECH-03 §八）：PI 剩余 600，两个 Stage 原始累计各 500、指向同一批重叠数量。
    /// 断言：不得直接 MAX/SUM 当 PI 总量；Stage 差分消重后互斥位置合计 ≤ 600（本例 = 500，非 SUM=1000）。
    /// </summary>
    [Fact]
    public async Task U05_OverlappingMultiStageRawValues_DedupedByDiff_NotSummed()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-U05-001",
            MaterialId = 1005,
            FactoryId = 1,
            ErpRemainingQty = 600m,
            StageProgress = new[]
            {
                // 两个 Stage 原始累计各 500：S20 是最后一段，S10 = 500 − 500 = 0（重叠，不记录）
                new StageProgressFact { StageCode = "S10", StageSequence = 1, GoodCompletedQty = 500m, SnapshotId = 1 },
                new StageProgressFact { StageCode = "S20", StageSequence = 2, GoodCompletedQty = 500m, SnapshotId = 2 }
            },
            StagePath = new[]
            {
                new StagePathFact { StageCode = "S10", StageSequence = 1, IsStartStage = true },
                new StagePathFact { StageCode = "S20", StageSequence = 2 }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(new[] { input }, new FrozenFactParameters(), CancellationToken.None);
        var result = results.First();

        // v1.6 §0.1＋函5-01：两 Stage 行仅 STAGE_RAW 留读；虚超（SUM 1000）结构性不可能——
        //   无任何正式规模事实 ⇒ §4.1 兜底 FIRST_STAGE_PENDING@600 一条，闭合恒等。
        var located = result.Positions.Where(p => p.PositionType != PositionType.UNLOCATED).ToList();
        Assert.Equal(600m, located.Sum(p => p.Quantity));
        var pend = Assert.Single(result.Positions);
        Assert.Equal(PositionType.FIRST_STAGE_PENDING, pend.PositionType);
        Assert.Equal(600m, result.Positions.Sum(p => p.Quantity));
        Assert.True(result.IsSuccess);
    }

    /// <summary>
    /// U04（TECH-03 §八）：PI 剩余 600，但互斥位置算出 650（Stage S10=600 ＋ 异 Stage 的 XC=50 未被扣）。
    /// 断言（冻结 Pegging v1.6 §9.7／§18.1／§24 + TECH-03 U04「Issue/UNLOCATED 或冻结允许的保守降级」）：
    /// 不扩大 PI 至 650；**该 PI 剩余整体降级为 UNLOCATED（=600）**；
    /// QUANTITY_OVERFLOW 登记（超出量 50，错误不静默）；总量闭合 ⇒ IsSuccess=true，Domain 继续。
    /// </summary>
    [Fact]
    public async Task U04_ExclusivePositionsExceedErp_ShouldDowngradeWholePiToUnlocated()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-U04-001",
            MaterialId = 1004,
            FactoryId = 1,
            ErpRemainingQty = 600m,
            StageProgress = new[]
            {
                new StageProgressFact { StageCode = "S10", StageSequence = 1, GoodCompletedQty = 600m, SnapshotId = 1 }
            },
            // XC 关联 S20（无 S20 的 Stage 位置），故不被 Stage 去重扣除 ⇒ 互斥位置合计 = 600 + 50 = 650
            XcFacts = new[]
            {
                new XcFact
                {
                    XcWarehouseCode = "XC-WAREHOUSE-01",
                    RelatedStageCode = "S20",
                    Quantity = 50m,
                    AvailableTime = DateTime.Now,
                    SourceDocument = "XC-DOC-U04"
                }
            },
            StagePath = new[]
            {
                new StagePathFact { StageCode = "S10", StageSequence = 1, IsStartStage = true }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(new[] { input }, new FrozenFactParameters(), CancellationToken.None);
        var result = results.First();

        // v1.6 §0.1：虚超源头（完工累计 600 成位）已退出——不再有 600+50=650 的膨胀，
        //   §9.7 整体降级路径在本场景无从触发。XC 50 真实照记，余 550 UNLOCATED 受控保留。
        var xc = Assert.Single(result.Positions, p => p.PositionType == PositionType.XC);
        Assert.Equal(50m, xc.Quantity);
        Assert.DoesNotContain(result.Positions, p => p.PositionType == PositionType.STAGE_WAITING);
        var unloc = Assert.Single(result.Positions, p => p.PositionType == PositionType.UNLOCATED);
        Assert.Equal(550m, unloc.Quantity);
        Assert.DoesNotContain(result.Issues, i => i.IssueType == "QUANTITY_OVERFLOW");

        // 总量闭合（Σ=入参 600）⇒ Domain 继续
        Assert.Equal(600m, result.Positions.Sum(p => p.Quantity));
        Assert.True(result.IsSuccess);
    }

    /// <summary>
    /// U14（TECH-03 §八）：同 PI 一个 MES WO 多个 Slice —— 多个 Slice 保持同一 WO 身份；
    /// Position / NextOperation 数量**不重叠扩张**（Σ 均为 PI 总量，不因多 Slice 翻倍）。
    /// </summary>
    [Fact]
    public async Task U14_SameWorkOrderMultiSlice_PositionAndNextOpNotOverlapExpanded()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-U14-001",
            MaterialId = 1014,
            MaterialCode = "MAT-U14",
            FactoryId = 1,
            FactoryCode = "CN",
            ErpRemainingQty = 500m,
            StageProgress = new[]
            {
                new StageProgressFact { StageCode = "CN_ASSY", StageSequence = 1, GoodCompletedQty = 500m, SnapshotId = 1 }
            },
            // 同一 WO 两道平行工序各有剩余 → 中间态多 Slice
            OperationProgress = new[]
            {
                new OperationProgressFact
                {
                    OperationCode = "OP-A", OperationName = "挤丝", StageCode = "CN_ASSY",
                    MESWorkOrderNo = "WO-001", PlannedQty = 500m, GoodQty = 200m, RemainingQty = 300m
                },
                new OperationProgressFact
                {
                    OperationCode = "OP-B", OperationName = "磨削", StageCode = "CN_ASSY",
                    MESWorkOrderNo = "WO-001", PlannedQty = 500m, GoodQty = 300m, RemainingQty = 200m
                }
            },
            WorkOrders = new[]
            {
                new WorkOrderSnapshotFact
                {
                    ProductionInstructionNo = "PI-U14-001", MESWorkOrderNo = "WO-001",
                    MaterialCode = "MAT-U14", PlannedQty = 500m,
                    WorkOrderStatus = "IN_PROGRESS", DataCutoffTime = DateTime.UtcNow
                }
            },
            StagePath = new[]
            {
                new StagePathFact { StageCode = "CN_ASSY", StageSequence = 1, IsStartStage = true }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(new[] { input }, new FrozenFactParameters(), CancellationToken.None);
        var result = results.First();

        // Position 侧：总量闭合（不因多 Slice 扩张）
        Assert.Equal(500m, result.Positions.Sum(p => p.Quantity));

        // 同一 WO 的多 Slice：结构正确、Σ 不重叠扩张（=500，非 2×500）
        var ctx = result.ExistingExecutionContexts.Single();
        Assert.Equal("WO-001", ctx.MESWorkOrderNo);
        Assert.Equal(2, ctx.Slices.Count);
        Assert.Equal(500m, ctx.Slices.Sum(s => s.SliceQty));
        Assert.True(ctx.Slices.All(s => s.StartStageCode == "CN_ASSY"));

        // NextOperation 侧：Σ SliceQty = Position 总量（不重叠扩张）
        Assert.Equal(500m, result.NextOperationContexts.Sum(c => c.SliceQty));
    }

    // ── A/B 路径身份 PathId（2026-10-22，2号位《上级日历真实事实与A-B片路径身份》§二）──────

    private static ProductionInstructionPositionInput BuildPathIdInput(
        string woRouteCode, RoutingOperationFact[] routing) => new()
    {
        ProductionInstructionNo = "PI-PATHID-001",
        MaterialId = 1090,
        MaterialCode = "MAT-PATHID",
        FactoryId = 1,
        FactoryCode = "CN",
        ErpRemainingQty = 500m,
        StageProgress = new[]
        {
            new StageProgressFact { StageCode = "CN_ASSY", StageSequence = 1, GoodCompletedQty = 500m, SnapshotId = 1 }
        },
        OperationProgress = new[]
        {
            new OperationProgressFact
            {
                OperationCode = "OP-A", OperationName = "挤丝", StageCode = "CN_ASSY",
                MESWorkOrderNo = "WO-001", PlannedQty = 500m, GoodQty = 200m, RemainingQty = 300m,
                RouteCode = woRouteCode
            }
        },
        WorkOrders = new[]
        {
            new WorkOrderSnapshotFact
            {
                ProductionInstructionNo = "PI-PATHID-001", MESWorkOrderNo = "WO-001",
                MaterialCode = "MAT-PATHID", PlannedQty = 500m,
                WorkOrderStatus = "IN_PROGRESS", DataCutoffTime = DateTime.UtcNow
            }
        },
        StagePath = new[]
        {
            new StagePathFact { StageCode = "CN_ASSY", StageSequence = 1, IsStartStage = true }
        },
        RoutingOperations = routing
    };

    [Fact]
    public async Task AbPathId_UniqueRouteTextMatch_ShouldDeliverRealPathId()
    {
        var input = BuildPathIdInput("挤丝,磨削,组装", new[]
        {
            new RoutingOperationFact { OperationCode = "J1", OperationName = "挤丝", StageCode = "CN_ASSY", RouteCode = "挤丝,磨削,组装", PathId = 7 },
            new RoutingOperationFact { OperationCode = "J2", OperationName = "磨削", StageCode = "CN_ASSY", RouteCode = "挤丝,磨削,组装", PathId = 7 }
        });

        var result = (await _calculator.CalculateProductionInstructionPositionsAsync(
            new[] { input }, new FrozenFactParameters(), CancellationToken.None)).First();

        var ctx = result.ExistingExecutionContexts.Single();
        Assert.Equal("挤丝,磨削,组装", ctx.RouteCode);
        Assert.Equal(7, ctx.PathId); // 文本唯一命中（多工序同行号）⇒ 交付真实 PathId
        Assert.False(result.Issues.Any(i => i.IssueType.StartsWith("AB_PATH_ID")));
    }

    [Fact]
    public async Task AbPathId_AmbiguousRouteText_ShouldStayNullWithErrorAndNotPickOne()
    {
        var input = BuildPathIdInput("挤丝,磨削,组装", new[]
        {
            new RoutingOperationFact { OperationCode = "J1", OperationName = "挤丝", StageCode = "CN_ASSY", RouteCode = "挤丝,磨削,组装", PathId = 7 },
            new RoutingOperationFact { OperationCode = "J1b", OperationName = "挤丝", StageCode = "CN_ASSY", RouteCode = "挤丝,磨削,组装", PathId = 9 }
        });

        var result = (await _calculator.CalculateProductionInstructionPositionsAsync(
            new[] { input }, new FrozenFactParameters(), CancellationToken.None)).First();

        var ctx = result.ExistingExecutionContexts.Single();
        Assert.Equal("挤丝,磨削,组装", ctx.RouteCode); // RouteCode 真值照常交付
        Assert.Null(ctx.PathId); // 同文本多 PathId（C桶假歧义）⇒ 留 null，绝不择一（Q-3）
        Assert.True(result.Issues.Any(i => i.IssueType == "AB_PATH_ID_AMBIGUOUS"));
    }

    [Fact]
    public async Task AbPathId_NoRouteTextMatch_ShouldStayNullWithWarn()
    {
        var input = BuildPathIdInput("挤丝,未知工序X", new[]
        {
            new RoutingOperationFact { OperationCode = "J1", OperationName = "挤丝", StageCode = "CN_ASSY", RouteCode = "挤丝,磨削,组装", PathId = 7 }
        });

        var result = (await _calculator.CalculateProductionInstructionPositionsAsync(
            new[] { input }, new FrozenFactParameters(), CancellationToken.None)).First();

        var ctx = result.ExistingExecutionContexts.Single();
        Assert.Null(ctx.PathId); // 无匹配路径 ⇒ 留 null，1号位 Fail Closed 为预期
        Assert.True(result.Issues.Any(i => i.IssueType == "AB_PATH_ID_NOT_RESOLVED"));
    }

    // ── PI 级 XC 源不可用（2026-10-25，2号位《PI级XC缺源时Position侧表达位询问》）──────

    private static ProductionInstructionPositionInput BuildPiXcUnavailableInput(bool unavailable) => new()
    {
        ProductionInstructionNo = "PI-XCUNAVAIL-001",
        MaterialId = 1091,
        MaterialCode = "MAT-XCU",
        FactoryId = 1,
        FactoryCode = "CN",
        ErpRemainingQty = 500m,
        StageProgress = Array.Empty<StageProgressFact>(),
        OperationProgress = Array.Empty<OperationProgressFact>(),
        WorkOrders = new[]
        {
            new WorkOrderSnapshotFact
            {
                ProductionInstructionNo = "PI-XCUNAVAIL-001", MESWorkOrderNo = "WO-X1",
                MaterialCode = "MAT-XCU", PlannedQty = 500m,
                WorkOrderStatus = "IN_PROGRESS", DataCutoffTime = DateTime.UtcNow
            }
        },
        StagePath = new[] { new StagePathFact { StageCode = "CN_ASSY", StageSequence = 1, IsStartStage = true } },
        PiXcSourceUnavailable = unavailable
    };

    /// <summary>
    /// 缺源时：①闭合不破（份额落 UNLOCATED）；②产 PI_XC_SOURCE_UNAVAILABLE Issue；
    /// ③**抑制 ERP 兜底**（DerivedRemainingQty 0 vs 关闭时 500），防止未知 XC 份额流入 A/B 片造成过排；
    /// ④ UNLOCATED 不再产 NextOperationContext。关闭标记时行为与既有完全一致。
    /// </summary>
    [Fact]
    public async Task PiXcSourceUnavailable_ShouldIssueAndSuppressFallback_KeepClosure()
    {
        var on = (await _calculator.CalculateProductionInstructionPositionsAsync(
            new[] { BuildPiXcUnavailableInput(true) }, new FrozenFactParameters(), CancellationToken.None)).First();
        var off = (await _calculator.CalculateProductionInstructionPositionsAsync(
            new[] { BuildPiXcUnavailableInput(false) }, new FrozenFactParameters(), CancellationToken.None)).First();

        // ① 闭合不破：两态 ΣPosition 都等于 ERP Remaining
        Assert.Equal(500m, on.Positions.Sum(p => p.Quantity));
        Assert.Equal(500m, off.Positions.Sum(p => p.Quantity));
        Assert.True(on.Positions.Any(p => p.PositionType == PositionType.UNLOCATED));

        // ② Issue 留痕（仅开启时）
        Assert.True(on.Issues.Any(i => i.IssueType == "PI_XC_SOURCE_UNAVAILABLE"));
        Assert.False(off.Issues.Any(i => i.IssueType == "PI_XC_SOURCE_UNAVAILABLE"));

        // ③ 兜底抑制：开启=0（不过排）；关闭=500（既有行为）
        Assert.Equal(0m, on.ExistingExecutionContexts.Single().DerivedRemainingQty);
        Assert.Equal(500m, off.ExistingExecutionContexts.Single().DerivedRemainingQty);

        // ④ 函5-01/5-05：开启=量经 UNLOCATED 保留且（闸门下）不产起点上下文；
        //    关闭=WO 原计划残差成位 FIRST_STAGE_PENDING@500——不再存在 UNLOCATED 起点片（旧期望废止）。
        Assert.False(on.NextOperationContexts.Any(c => c.IsUnlocated));
        Assert.False(off.NextOperationContexts.Any(c => c.IsUnlocated));
        var offPos = Assert.Single(off.Positions);
        Assert.Equal(PositionType.FIRST_STAGE_PENDING, offPos.PositionType);
        Assert.Equal("FIRST_STAGE_RESIDUAL", offPos.SourceKey);
    }

    /// <summary>
    /// U17（TECH-03 §八，按 0号位 2026-10-12《业务口径两问统一回复》§4.1 更新期望）：
    /// PI 总量可信、无任何 MES 位置事实、**无活跃工单**、但有 StagePath ⇒
    /// **不得视为 Stage 剩余为零/全量 UNLOCATED**，未生产剩余归入真实首Stage待生产位置（FIRST_STAGE_PENDING）。
    /// 真正无法定位（连 StagePath 都没有）才进 UNLOCATED/Issue。
    /// </summary>
    [Fact]
    public async Task U17_NoMesFactsWithStagePath_FirstStagePendingNotUnlocated()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-U17-001",
            MaterialId = 1017,
            MaterialCode = "MAT-U17",
            FactoryId = 1,
            FactoryCode = "CN",
            ErpRemainingQty = 600m,
            StageProgress = Array.Empty<StageProgressFact>(),
            OperationProgress = Array.Empty<OperationProgressFact>(),
            WorkOrders = Array.Empty<WorkOrderSnapshotFact>(),
            StagePath = new[]
            {
                new StagePathFact { StageCode = "CN_ASSY", StageSequence = 1, IsStartStage = true }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(new[] { input }, new FrozenFactParameters(), CancellationToken.None);
        var result = results.First();

        // 0号位 §4.1：可信首Stage待生产位置，不再是全量 UNLOCATED
        Assert.Equal(1, result.Positions.Count);
        var firstStage = result.Positions.Single();
        Assert.Equal(PositionType.FIRST_STAGE_PENDING, firstStage.PositionType);
        Assert.Equal("CN_ASSY", firstStage.StageCode);
        Assert.Equal(600m, firstStage.Quantity);
        Assert.True(result.IsSuccess);
        Assert.False(result.Positions.Any(p => p.PositionType == PositionType.UNLOCATED));

        // NextOperation：起点=首Stage、非 UNLOCATED（1号位 可正常消费排程）
        var nextOp = result.NextOperationContexts.Single();
        Assert.False(nextOp.IsUnlocated);
        Assert.Equal("CN_ASSY", nextOp.StartStageCode);
        Assert.Equal(600m, nextOp.SliceQty);
    }

    /// <summary>
    /// U17 变体：真正无法定位（无事实 **且** 无 StagePath）⇒ 才走 UNLOCATED 降级 + NO_STAGE_PATH Issue，
    /// 总量仍闭合、批次不阻断（§9.7）。
    /// </summary>
    [Fact]
    public async Task U17b_NoFactsNoStagePath_UnlocatedFallbackWithIssue()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-U17B-001",
            MaterialId = 1017,
            MaterialCode = "MAT-U17B",
            FactoryId = 1,
            FactoryCode = "CN",
            ErpRemainingQty = 600m,
            StageProgress = Array.Empty<StageProgressFact>(),
            OperationProgress = Array.Empty<OperationProgressFact>(),
            WorkOrders = Array.Empty<WorkOrderSnapshotFact>(),
            StagePath = Array.Empty<StagePathFact>()
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(new[] { input }, new FrozenFactParameters(), CancellationToken.None);
        var result = results.First();

        var unlocated = result.Positions.Single();
        Assert.Equal(PositionType.UNLOCATED, unlocated.PositionType);
        Assert.Equal(600m, unlocated.Quantity);
        Assert.True(result.IsSuccess);
        Assert.True(result.Issues.Any(i => i.IssueType == "NO_STAGE_PATH"));
    }

    /// <summary>
    /// 首Stage兜底的门禁：**存在 IN_PROGRESS 工单时零事实 FALLBACK 不触发**（10-12 §4.1 原意保留）。
    /// c04e9c9函5-01 重释：数量不再悬空 UNLOCATED——首段无 Stage 行时以**工单原计划**为可信范围证据
    ///   （residual=min(ΣP,R)，SK=FIRST_STAGE_RESIDUAL）；E 侧同范围×计划权重（旧 erpFallback 让位）。
    /// </summary>
    [Fact]
    public async Task FirstStageFallback_NotTriggered_WhenInProgressWorkOrderExists()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-GUARD-001",
            MaterialId = 1032,
            MaterialCode = "MAT-GUARD",
            FactoryId = 1,
            FactoryCode = "CN",
            ErpRemainingQty = 600m,
            StageProgress = Array.Empty<StageProgressFact>(),
            OperationProgress = Array.Empty<OperationProgressFact>(),
            WorkOrders = new[]
            {
                new WorkOrderSnapshotFact
                {
                    ProductionInstructionNo = "PI-GUARD-001", MESWorkOrderNo = "WO-G1",
                    MaterialCode = "MAT-GUARD", PlannedQty = 600m,
                    WorkOrderStatus = "IN_PROGRESS", DataCutoffTime = DateTime.UtcNow
                }
            },
            StagePath = new[]
            {
                new StagePathFact { StageCode = "CN_ASSY", StageSequence = 1, IsStartStage = true }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(new[] { input }, new FrozenFactParameters(), CancellationToken.None);
        var result = results.First();

        // Position 侧：FALLBACK 未触发（门禁仍有效）——量经 WO 计划残差成位，不再 UNLOCATED
        var pos = result.Positions.Single();
        Assert.Equal(PositionType.FIRST_STAGE_PENDING, pos.PositionType);
        Assert.Equal("FIRST_STAGE_RESIDUAL", pos.SourceKey);
        Assert.Equal(600m, pos.Quantity);

        // E 侧：范围位 600 × 计划权重（单WO=全额），有范围无链 ⇒ STAGE_ONLY
        var ctx = result.ExistingExecutionContexts.Single();
        Assert.Equal(600m, ctx.DerivedRemainingQty);
        Assert.Equal("STAGE_ONLY", ctx.Slices.Single().IssueCode);
    }

    /// <summary>
    /// 诉求1 恢复（2026-10-10）形态的**函5-04 升级版**：有 Routing、前道完工后道未完工——
    /// 旧输出 null码+名（反查交2）；统一引擎现在直接给**真实码** M102＋名＋量27（"已有合法码直接提供"），
    /// 2 侧免反查。PI 14946237：活塞挤压(M103) 已完工、组装(M102) Good=0/Rem=27。
    /// </summary>
    [Fact]
    public async Task DagFrontierEmpty_ShouldEmitStartOperationName()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "14946237",
            MaterialId = 163118,
            MaterialCode = "FINAL_FG-CDM3B20-50",
            FactoryId = 1,
            FactoryCode = "CN",
            ErpRemainingQty = 27m,
            ErpReceivedQty = 0m,   // 函5-02：D 显式（27 件未收讫为事实）——缺 D 时 Existing 不得回退自身行
            StageProgress = new[]
            {
                new StageProgressFact { StageCode = "CN_ASSY", StageSequence = 1, GoodCompletedQty = 27m, SnapshotId = 1 }
            },
            OperationProgress = new[]
            {
                // 活塞挤压：已完工（RemainingQty=0）
                new OperationProgressFact
                {
                    OperationCode = "M103", OperationName = "活塞挤压", StageCode = "CN_ASSY",
                    MESWorkOrderNo = "014946237092989", PlannedQty = 27m, GoodQty = 27m, RemainingQty = 0m
                },
                // 组装：未开工（GoodQty=0、RemainingQty>0）⇒ 不构成 DAG 前沿候选
                new OperationProgressFact
                {
                    OperationCode = "M102", OperationName = "组装", StageCode = "CN_ASSY",
                    MESWorkOrderNo = "014946237092989", PlannedQty = 27m, GoodQty = 0m, RemainingQty = 27m
                }
            },
            RoutingOperations = new[]
            {
                new RoutingOperationFact { OperationCode = "M103", OperationName = "活塞挤压", StageCode = "CN_ASSY", RouteCode = "配品,活塞挤压,组装" },
                new RoutingOperationFact { OperationCode = "M102", OperationName = "组装", StageCode = "CN_ASSY", RouteCode = "配品,活塞挤压,组装" }
            },
            RoutingDependencies = new[]
            {
                new RoutingDependencyFact { FromOperationCode = "M103", ToOperationCode = "M102", RouteCode = "配品,活塞挤压,组装" }
            },
            WorkOrders = new[]
            {
                new WorkOrderSnapshotFact
                {
                    ProductionInstructionNo = "14946237", MESWorkOrderNo = "014946237092989",
                    MaterialCode = "FINAL_FG-CDM3B20-50", PlannedQty = 27m,
                    WorkOrderStatus = "IN_PROGRESS", DataCutoffTime = DateTime.UtcNow
                }
            },
            StagePath = new[]
            {
                new StagePathFact { StageCode = "CN_ASSY", StageSequence = 1, IsStartStage = true }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(new[] { input }, new FrozenFactParameters(), CancellationToken.None);
        var result = results.First();

        var ctx = result.ExistingExecutionContexts.Single();

        // 统一引擎（函5-03/5-04）：完整必经链 M103→M102 纯拓扑遍历，g=(27,0) → s_M102=27，真实码直给
        Assert.Equal("M102", ctx.StartOperationCode);
        Assert.Equal("组装", ctx.StartOperationName);

        var slice = ctx.Slices.Single();
        Assert.Equal("M102", slice.StartOperationCode);
        Assert.Equal("组装", slice.StartOperationName);
        Assert.Equal(27m, slice.SliceQty);
        Assert.Equal("CN_ASSY", slice.StartStageCode);
    }

    /// <summary>
    /// 诉求1 范围界定：**无 Routing**（RoutingDependencies==0）= 无 APS 路由可反查的 StageLeadTimeParam 降级域，
    /// 即使中间态选出了工序（前道完工、后道未开工），也**不吐 StartOperationName**（保持原样），码同样为 null。
    /// </summary>
    [Fact]
    public async Task NoRouting_ShouldNotEmitStartOperationName()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-NOROUTE-001",
            MaterialId = 1020,
            MaterialCode = "MAT-NOROUTE",
            FactoryId = 1,
            FactoryCode = "CN",
            ErpRemainingQty = 27m,
            StageProgress = new[]
            {
                new StageProgressFact { StageCode = "CN_ASSY", StageSequence = 1, GoodCompletedQty = 27m, SnapshotId = 1 }
            },
            OperationProgress = new[]
            {
                // 与"有 Routing、前沿为空"完全相同的中间态，唯一差别是**没有 Routing 数据**
                new OperationProgressFact
                {
                    OperationCode = "OP-A", OperationName = "活塞挤压", StageCode = "CN_ASSY",
                    MESWorkOrderNo = "WO-001", PlannedQty = 27m, GoodQty = 27m, RemainingQty = 0m
                },
                new OperationProgressFact
                {
                    OperationCode = "OP-B", OperationName = "组装", StageCode = "CN_ASSY",
                    MESWorkOrderNo = "WO-001", PlannedQty = 27m, GoodQty = 0m, RemainingQty = 27m
                }
            },
            // 无 RoutingOperations / RoutingDependencies
            WorkOrders = new[]
            {
                new WorkOrderSnapshotFact
                {
                    ProductionInstructionNo = "PI-NOROUTE-001", MESWorkOrderNo = "WO-001",
                    MaterialCode = "MAT-NOROUTE", PlannedQty = 27m,
                    WorkOrderStatus = "IN_PROGRESS", DataCutoffTime = DateTime.UtcNow
                }
            },
            StagePath = new[]
            {
                new StagePathFact { StageCode = "CN_ASSY", StageSequence = 1, IsStartStage = true }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(new[] { input }, new FrozenFactParameters(), CancellationToken.None);
        var result = results.First();

        var ctx = result.ExistingExecutionContexts.Single();
        Assert.Null(ctx.StartOperationCode);
        Assert.Null(ctx.StartOperationName); // 无 Routing 不吐名（保持原样）

        var slice = ctx.Slices.Single();
        Assert.Null(slice.StartOperationCode);
        Assert.Null(slice.StartOperationName);
    }

    /// <summary>
    /// 形态②（2026-10-10 用户定：由 5号位 从 Routing DAG 推）：后道工序在 MES 快照**无行**时，
    /// 从 Routing DAG 推「前驱全部完工的未完工工序」⇒ 唯一后继直接填码 + 名。
    /// 形态：活塞挤压(M103) 已完工、组装(M102) **无行**；M103→M102。
    /// </summary>
    [Fact]
    public async Task Form2_NoBackOpRow_ResolvesFromRoutingDag()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "14946237",
            MaterialId = 163118,
            MaterialCode = "FINAL_FG-CDM3B20-50",
            FactoryId = 1,
            FactoryCode = "CN",
            ErpRemainingQty = 27m,
            ErpReceivedQty = 0m,   // 函5-02：D 显式（27 件未收讫为事实）——缺 D 时 Existing 不得回退自身行
            StageProgress = new[]
            {
                new StageProgressFact { StageCode = "CN_ASSY", StageSequence = 1, GoodCompletedQty = 27m, RemainingQty = 27m, SnapshotId = 1 }
            },
            OperationProgress = new[]
            {
                // 只有前道有行（已完工）；组装 **无行**
                new OperationProgressFact
                {
                    OperationCode = "M103", OperationName = "活塞挤压", StageCode = "CN_ASSY",
                    MESWorkOrderNo = "014946237092989", PlannedQty = 27m, GoodQty = 27m, RemainingQty = 0m
                }
            },
            RoutingOperations = new[]
            {
                new RoutingOperationFact { OperationCode = "M103", OperationName = "活塞挤压", StageCode = "CN_ASSY", RouteCode = "配品,活塞挤压,组装" },
                new RoutingOperationFact { OperationCode = "M102", OperationName = "组装", StageCode = "CN_ASSY", RouteCode = "配品,活塞挤压,组装" }
            },
            RoutingDependencies = new[]
            {
                new RoutingDependencyFact { FromOperationCode = "M103", ToOperationCode = "M102", RouteCode = "配品,活塞挤压,组装" }
            },
            WorkOrders = new[]
            {
                new WorkOrderSnapshotFact
                {
                    ProductionInstructionNo = "14946237", MESWorkOrderNo = "014946237092989",
                    MaterialCode = "FINAL_FG-CDM3B20-50", PlannedQty = 27m,
                    WorkOrderStatus = "IN_PROGRESS", DataCutoffTime = DateTime.UtcNow
                }
            },
            StagePath = new[]
            {
                new StagePathFact { StageCode = "CN_ASSY", StageSequence = 1, IsStartStage = true }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(new[] { input }, new FrozenFactParameters(), CancellationToken.None);
        var result = results.First();

        var ctx = result.ExistingExecutionContexts.Single();
        Assert.Equal("M102", ctx.StartOperationCode); // 从 Routing DAG 推出的码
        Assert.Equal("组装", ctx.StartOperationName);
        var slice = ctx.Slices.Single();
        Assert.Equal("M102", slice.StartOperationCode);
        Assert.Equal("组装", slice.StartOperationName);
    }

    /// <summary>
    /// 形态② + 路由后继**多个并行分支** ⇒ AMBIGUOUS，不得静默取首条。
    /// </summary>
    [Fact]
    public async Task Form2_MultipleRoutingSuccessors_Ambiguous()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-AMB-001",
            MaterialId = 1030,
            MaterialCode = "MAT-AMB",
            FactoryId = 1,
            FactoryCode = "CN",
            ErpRemainingQty = 10m,
            StageProgress = new[]
            {
                new StageProgressFact { StageCode = "CN_ASSY", StageSequence = 1, GoodCompletedQty = 10m, RemainingQty = 10m, SnapshotId = 1 }
            },
            OperationProgress = new[]
            {
                new OperationProgressFact
                {
                    OperationCode = "M101", OperationName = "配品", StageCode = "CN_ASSY",
                    MESWorkOrderNo = "WO-AMB", PlannedQty = 10m, GoodQty = 10m, RemainingQty = 0m
                }
            },
            RoutingOperations = new[]
            {
                new RoutingOperationFact { OperationCode = "M101", OperationName = "配品", StageCode = "CN_ASSY", RouteCode = "配品,并行A,并行B" },
                new RoutingOperationFact { OperationCode = "M102A", OperationName = "并行A", StageCode = "CN_ASSY", RouteCode = "配品,并行A,并行B" },
                new RoutingOperationFact { OperationCode = "M102B", OperationName = "并行B", StageCode = "CN_ASSY", RouteCode = "配品,并行A,并行B" }
            },
            RoutingDependencies = new[]
            {
                new RoutingDependencyFact { FromOperationCode = "M101", ToOperationCode = "M102A" },
                new RoutingDependencyFact { FromOperationCode = "M101", ToOperationCode = "M102B" }
            },
            WorkOrders = new[]
            {
                new WorkOrderSnapshotFact
                {
                    ProductionInstructionNo = "PI-AMB-001", MESWorkOrderNo = "WO-AMB",
                    MaterialCode = "MAT-AMB", PlannedQty = 10m,
                    WorkOrderStatus = "IN_PROGRESS", DataCutoffTime = DateTime.UtcNow
                }
            },
            StagePath = new[]
            {
                new StagePathFact { StageCode = "CN_ASSY", StageSequence = 1, IsStartStage = true }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(new[] { input }, new FrozenFactParameters(), CancellationToken.None);
        var result = results.First();

        var ctx = result.ExistingExecutionContexts.Single();
        Assert.Null(ctx.StartOperationCode);
        Assert.Null(ctx.StartOperationName);
        Assert.Equal("NEXT_OPERATION_AMBIGUOUS", ctx.Slices.Single().IssueCode);
    }

    /// <summary>
    /// 形态② 但**无 Routing** ⇒ 不推（保持原样），码/名均 null。
    /// </summary>
    [Fact]
    public async Task Form2_NoRouting_StaysNull()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-F2NR-001",
            MaterialId = 1031,
            MaterialCode = "MAT-F2NR",
            FactoryId = 1,
            FactoryCode = "CN",
            ErpRemainingQty = 27m,
            StageProgress = new[]
            {
                new StageProgressFact { StageCode = "CN_ASSY", StageSequence = 1, GoodCompletedQty = 27m, RemainingQty = 27m, SnapshotId = 1 }
            },
            OperationProgress = new[]
            {
                // 前道完工、后道无行；且**无 Routing**
                new OperationProgressFact
                {
                    OperationCode = "OP-A", OperationName = "活塞挤压", StageCode = "CN_ASSY",
                    MESWorkOrderNo = "WO-F2NR", PlannedQty = 27m, GoodQty = 27m, RemainingQty = 0m
                }
            },
            WorkOrders = new[]
            {
                new WorkOrderSnapshotFact
                {
                    ProductionInstructionNo = "PI-F2NR-001", MESWorkOrderNo = "WO-F2NR",
                    MaterialCode = "MAT-F2NR", PlannedQty = 27m,
                    WorkOrderStatus = "IN_PROGRESS", DataCutoffTime = DateTime.UtcNow
                }
            },
            StagePath = new[]
            {
                new StagePathFact { StageCode = "CN_ASSY", StageSequence = 1, IsStartStage = true }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(new[] { input }, new FrozenFactParameters(), CancellationToken.None);
        var result = results.First();

        var ctx = result.ExistingExecutionContexts.Single();
        Assert.Null(ctx.StartOperationCode);
        Assert.Null(ctx.StartOperationName);
    }

    // ═══════════════════════════════════════════════════════════════════════
    // 2026-11-18 XC跨Stage差分（04走查 PI-XC-03／Pegging §9.3；实案 PI 17106349）
    // ═══════════════════════════════════════════════════════════════════════

    private static ProductionInstructionPositionInput Xcs17106349Shape(bool withStagePath)
    {
        // 实案 PI 17106349 同构：欠1212；BJ_MACH完工1070/未完142；XC 816 @ BJ_SURF
        return new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-XCS-17106349",
            MaterialId = 7001,
            MaterialCode = "WIP-C2J10-03AAH220",
            FactoryId = 1,
            ErpRemainingQty = 1212m,
            StagePath = withStagePath
                ? new[]
                {
                    new StagePathFact { StageCode = "BJ_MACH", StageSequence = 1, IsStartStage = true },
                    new StagePathFact { StageCode = "BJ_SURF", StageSequence = 2 }
                }
                : Array.Empty<StagePathFact>(),
            StageProgress = new[]
            {
                new StageProgressFact
                {
                    StageCode = "BJ_MACH", StageSequence = 1,
                    GoodCompletedQty = 1070m, PlannedQty = 1212m, RemainingQty = 142m, SnapshotId = 473
                }
            },
            XcFacts = new[]
            {
                new XcFact
                {
                    XcWarehouseCode = "010699", MaterialCode = "WIP-C2J10-03AAH220",
                    RelatedStageCode = "BJ_SURF", Quantity = 816m, SourceDocument = "PIXC-XCS"
                }
            }
        };
    }

    [Fact]
    public async Task XcCrossStage_Repro17106349_ClosesWithoutUnlocated()
    {
        var result = (await _calculator.CalculateProductionInstructionPositionsAsync(
            new[] { Xcs17106349Shape(withStagePath: true) }, new FrozenFactParameters(), CancellationToken.None)).First();

        Assert.True(result.IsSuccess);
        Assert.Equal(1212m, result.Positions.Sum(p => p.Quantity));
        Assert.DoesNotContain(result.Positions, p => p.PositionType == PositionType.UNLOCATED);

        var xc = Assert.Single(result.Positions, p => p.PositionType == PositionType.XC);
        Assert.Equal(816m, xc.Quantity);
        Assert.Equal("BJ_SURF", xc.StageCode);

        // v1.6 §0.1：@BJ_MACH 合计 396 数值不变，但**构成变了**——不再是"完工视图 254+残差 142"差分产物，
        //   而是唯一残差片 = min(planned 1212, R 1212 − 已定位 XC 816)＝缺口封顶结构性互斥（11-27 虚超病根消失）。
        var machSlices = result.Positions.Where(p => p.PositionType != PositionType.XC).ToList();
        Assert.Equal(396m, machSlices.Sum(p => p.Quantity));
        Assert.All(machSlices, p =>
        {
            Assert.Equal("BJ_MACH", p.StageCode);
            Assert.Equal("FIRST_STAGE_RESIDUAL", p.SourceKey);
        });

        Assert.DoesNotContain(result.Issues, i => i.IssueType == "XC_CROSS_STAGE_DEDUCTED");   // A2 已跳过
        Assert.DoesNotContain(result.Issues, i => i.IssueType == "XC_EXCEEDS_STAGE");
        Assert.DoesNotContain(result.Issues, i => i.IssueType == "QUANTITY_OVERFLOW");
    }

    [Fact]
    public async Task XcCrossStage_UnknownOrder_KeepsLegacyOverflowDowngrade()
    {
        // v1.6 §0.1：顺序未知的"保守降级"分支服务的是完工视图池的跨扣判断——池退场后无从触发。
        //   XC 816 照记；残差 396=min(1212, 1212−816) 由缺口封顶保证闭合（与 StagePath 是否在无关）；
        //   不再产 XC_EXCEEDS_STAGE/OVERFLOW_DOWNGRADE——整批误降级正是 11-18 实案要治的病，现在结构上不存在。
        var result = (await _calculator.CalculateProductionInstructionPositionsAsync(
            new[] { Xcs17106349Shape(withStagePath: false) }, new FrozenFactParameters(), CancellationToken.None)).First();

        Assert.DoesNotContain(result.Issues, i => i.IssueType == "XC_EXCEEDS_STAGE");
        Assert.DoesNotContain(result.Issues, i => i.IssueType == "XC_CROSS_STAGE_DEDUCTED");
        Assert.DoesNotContain(result.Positions, p => p.SourceKey == "OVERFLOW_DOWNGRADE");
        var xc = Assert.Single(result.Positions, p => p.PositionType == PositionType.XC);
        Assert.Equal(816m, xc.Quantity);
        Assert.Equal(1212m, result.Positions.Sum(p => p.Quantity));
        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task XcCrossStage_NearestUpstreamFirst()
    {
        // 链 SA(1)→SB(2)→SC(3)；完工累计 SA=1100、SB=500 ⇒ 切片 SA=600、SB=500
        // XC@SC 800（本Stage推导量0）⇒ 先扣最近上游SB(500整片吸收)，再扣SA(300)，SA余300
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-XCS-NEAREST",
            MaterialId = 7002,
            MaterialCode = "WIP-XCS-2",
            FactoryId = 1,
            ErpRemainingQty = 1100m,
            StagePath = new[]
            {
                new StagePathFact { StageCode = "SA", StageSequence = 1, IsStartStage = true },
                new StagePathFact { StageCode = "SB", StageSequence = 2 },
                new StagePathFact { StageCode = "SC", StageSequence = 3 }
            },
            StageProgress = new[]
            {
                new StageProgressFact { StageCode = "SA", StageSequence = 1, GoodCompletedQty = 1100m, PlannedQty = 1100m, RemainingQty = 0m, SnapshotId = 1 },
                new StageProgressFact { StageCode = "SB", StageSequence = 2, GoodCompletedQty = 500m, PlannedQty = 1100m, RemainingQty = 0m, SnapshotId = 1 }
            },
            XcFacts = new[]
            {
                new XcFact { XcWarehouseCode = "020699", MaterialCode = "WIP-XCS-2", RelatedStageCode = "SC", Quantity = 800m, SourceDocument = "PIXC-N" }
            }
        };

        var result = (await _calculator.CalculateProductionInstructionPositionsAsync(
            new[] { input }, new FrozenFactParameters(), CancellationToken.None)).First();

        var sa = Assert.Single(result.Positions, p => p.PositionType != PositionType.XC && p.StageCode == "SA");
        Assert.Equal(300m, sa.Quantity);
        Assert.DoesNotContain(result.Positions, p => p.StageCode == "SB");
        var xc = Assert.Single(result.Positions, p => p.PositionType == PositionType.XC);
        Assert.Equal(800m, xc.Quantity);
        // v1.6 §0.1：SA=300 数值同旧，来源改为首Stage残差按缺口封顶（min 1100, 1100−800）——
        //   "最近上游先扣 500+300" 的跨Stage差分链随完工视图池退场，不再产 XC_CROSS_STAGE_DEDUCTED。
        Assert.DoesNotContain(result.Issues, i => i.IssueType == "XC_CROSS_STAGE_DEDUCTED");
        Assert.DoesNotContain(result.Issues, i => i.IssueType == "XC_EXCEEDS_STAGE");
        Assert.Equal(1100m, result.Positions.Sum(p => p.Quantity));
    }

    [Fact]
    public async Task XcSameStageCovered_NoCrossDeductionTouchingUpstream()
    {
        // XC@SB 300 完全由SB同Stage推导量(300)吸收 ⇒ 上游SA切片(700)分毫不动，无跨Stage/超额 Issue
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-XCS-OWNSTAGE",
            MaterialId = 7003,
            MaterialCode = "WIP-XCS-3",
            FactoryId = 1,
            ErpRemainingQty = 1000m,
            StagePath = new[]
            {
                new StagePathFact { StageCode = "SA", StageSequence = 1, IsStartStage = true },
                new StagePathFact { StageCode = "SB", StageSequence = 2 }
            },
            StageProgress = new[]
            {
                new StageProgressFact { StageCode = "SA", StageSequence = 1, GoodCompletedQty = 1000m, PlannedQty = 1000m, RemainingQty = 0m, SnapshotId = 1 },
                new StageProgressFact { StageCode = "SB", StageSequence = 2, GoodCompletedQty = 300m, PlannedQty = 1000m, RemainingQty = 0m, SnapshotId = 1 }
            },
            XcFacts = new[]
            {
                new XcFact { XcWarehouseCode = "030699", MaterialCode = "WIP-XCS-3", RelatedStageCode = "SB", Quantity = 300m, SourceDocument = "PIXC-O" }
            }
        };

        var result = (await _calculator.CalculateProductionInstructionPositionsAsync(
            new[] { input }, new FrozenFactParameters(), CancellationToken.None)).First();

        var sa = Assert.Single(result.Positions, p => p.PositionType != PositionType.XC && p.StageCode == "SA");
        Assert.Equal(700m, sa.Quantity);
        Assert.DoesNotContain(result.Issues, i => i.IssueType == "XC_CROSS_STAGE_DEDUCTED");
        Assert.DoesNotContain(result.Issues, i => i.IssueType == "XC_EXCEEDS_STAGE");
        Assert.Equal(1000m, result.Positions.Sum(p => p.Quantity));
    }

    // ═══════════════════════════════════════════════════════════════════════
    // 2026-11-26 D05-C13：NextOperationContext 前沿分量＋下游残差（冻结 Pegging §2/§3、39-0 §四/§五）
    // ═══════════════════════════════════════════════════════════════════════

    private static ProductionInstructionPositionInput BuildC13LikeInput(decimal erpRemaining, decimal stageGood, decimal stageRemaining)
    {
        return new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "16389478",
            MaterialId = 6001,
            MaterialCode = "WIP-WBM-10-AR24P-020",
            FactoryId = 6,
            FactoryCode = "TJ",
            ErpRemainingQty = erpRemaining,
            // v1.6 §0.2-5/§11.2.5：C13 真实 D=466（Run999539 台账收讫量）——装载须显式，缺失不得默认0
            ErpReceivedQty = 466m,
            StagePath = new[]
            {
                new StagePathFact { StageCode = "TJ_MACH", StageSequence = 1, IsStartStage = true }
            },
            StageProgress = new[]
            {
                new StageProgressFact
                {
                    StageCode = "TJ_MACH", StageSequence = 1, PlannedQty = 550m,
                    GoodCompletedQty = stageGood, RemainingQty = stageRemaining, SnapshotId = 539
                }
            },
            OperationProgress = new[]
            {
                new OperationProgressFact
                {
                    OperationName = "NC", StageCode = "TJ_MACH", MESWorkOrderNo = "16389478081367",
                    PlannedQty = 550m, GoodQty = 469m, RemainingQty = 81m
                },
                new OperationProgressFact
                {
                    OperationName = "精修", StageCode = "TJ_MACH", MESWorkOrderNo = "16389478081367",
                    PlannedQty = 550m, GoodQty = 466m, RemainingQty = 84m
                }
            },
            RoutingOperations = new[]
            {
                new RoutingOperationFact { OperationCode = "J101", OperationName = "NC", StageCode = "TJ_MACH", RouteCode = "NC,清洗,精修", PathId = 1 },
                new RoutingOperationFact { OperationCode = "J102", OperationName = "清洗", StageCode = "TJ_MACH", RouteCode = "NC,清洗,精修", PathId = 1 },
                new RoutingOperationFact { OperationCode = "J103", OperationName = "精修", StageCode = "TJ_MACH", RouteCode = "NC,清洗,精修", PathId = 1 }
            },
            RoutingDependencies = new[]
            {
                new RoutingDependencyFact { FromOperationCode = "J101", ToOperationCode = "J102", RouteCode = "NC,清洗,精修" },
                new RoutingDependencyFact { FromOperationCode = "J102", ToOperationCode = "J103", RouteCode = "NC,清洗,精修" }
            },
            WorkOrders = new[]
            {
                new WorkOrderSnapshotFact
                {
                    ProductionInstructionNo = "16389478", MESWorkOrderNo = "16389478081367",
                    MaterialCode = "WIP-WBM-10-AR24P-020", PlannedQty = 550m,
                    WorkOrderStatus = "IN_PROGRESS", DataCutoffTime = DateTime.UtcNow
                }
            }
        };
    }

    [Fact]
    public async Task C13_FrontierResidual_ShouldSplitToWash_NotPackToFrontier()
    {
        // C13 样本（Run999539）：位置 84（首段残差口径）；NC 469/余81；精修 466（未报清洗）
        var input = BuildC13LikeInput(erpRemaining: 84m, stageGood: 0m, stageRemaining: 84m);
        var result = (await _calculator.CalculateProductionInstructionPositionsAsync(
            new[] { input }, new FrozenFactParameters(), CancellationToken.None)).First();

        Assert.True(result.IsSuccess);
        Assert.Equal(84m, result.Positions.Sum(p => p.Quantity));

        // NextContext：81 从 NC、3 从清洗（不再把 84 打包给 NC）
        Assert.Equal(2, result.NextOperationContexts.Count);
        Assert.Contains(result.NextOperationContexts, c => c.StartOperationCode == "NC" && c.SliceQty == 81m);
        Assert.Contains(result.NextOperationContexts, c => c.StartOperationCode == "清洗" && c.SliceQty == 3m);
        Assert.DoesNotContain(result.NextOperationContexts, c => c.StartOperationCode == "NC" && c.SliceQty == 84m);

        // 既存执行上下文：同口径两片（J101:81 + J102:3）
        var ctx = Assert.Single(result.ExistingExecutionContexts);
        Assert.Contains(ctx.Slices, s => s.StartOperationCode == "J101" && s.SliceQty == 81m);
        Assert.Contains(ctx.Slices, s => s.StartOperationCode == "J102" && s.SliceQty == 3m);
        Assert.DoesNotContain(result.Issues, i => i.IssueType == "NEXT_OPERATION_AMBIGUOUS");
    }

    [Fact]
    public async Task FrontierEmpty_DownstreamUnreported_ShouldUseRoutingSuccessor_NotNull()
    {
        // NC 已完工 550/余0（清洗、精修均无行）⇒ 前沿为空；应由 Routing 推出唯一后继 清洗，而非 StartOperation=null
        var input = BuildC13LikeInput(erpRemaining: 550m, stageGood: 0m, stageRemaining: 550m);
        var input2 = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = input.ProductionInstructionNo,
            MaterialId = input.MaterialId,
            MaterialCode = input.MaterialCode,
            FactoryId = input.FactoryId,
            FactoryCode = input.FactoryCode,
            ErpRemainingQty = input.ErpRemainingQty,
            ErpReceivedQty = 0m,   // v1.6 §0.2-5：本例设定"NC 完工但未收讫"——D=0 须显式声明而非缺行
            StagePath = input.StagePath,
            StageProgress = input.StageProgress,
            OperationProgress = new[]
            {
                new OperationProgressFact
                {
                    OperationName = "NC", StageCode = "TJ_MACH", MESWorkOrderNo = "16389478081367",
                    PlannedQty = 550m, GoodQty = 550m, RemainingQty = 0m
                }
            },
            RoutingOperations = input.RoutingOperations,
            RoutingDependencies = input.RoutingDependencies,
            WorkOrders = input.WorkOrders
        };

        var result = (await _calculator.CalculateProductionInstructionPositionsAsync(
            new[] { input2 }, new FrozenFactParameters(), CancellationToken.None)).First();

        Assert.Equal(550m, result.Positions.Sum(p => p.Quantity));

        var next = Assert.Single(result.NextOperationContexts);
        Assert.Equal("清洗", next.StartOperationCode);   // 形态②：路由后继唯一
        Assert.Equal(550m, next.SliceQty);

        // 既存执行上下文同口径（此前已由形态②给出 J102，两腿一致）
        var ctx = Assert.Single(result.ExistingExecutionContexts);
        var slice = Assert.Single(ctx.Slices);
        Assert.Equal("J102", slice.StartOperationCode);
        Assert.Equal(550m, slice.SliceQty);
    }

    [Fact]
    public async Task FrontierResidual_MultipleSuccessors_ShouldStayAmbiguous_NotGuess()
    {
        // 同一前沿 NC 的残差 3：路由后继两条（清洗A/清洗B）⇒ 不猜，StartOperation=null + NEXT_OPERATION_AMBIGUOUS
        var input = BuildC13LikeInput(erpRemaining: 84m, stageGood: 0m, stageRemaining: 84m);
        var input2 = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = input.ProductionInstructionNo,
            MaterialId = input.MaterialId,
            MaterialCode = input.MaterialCode,
            FactoryId = input.FactoryId,
            FactoryCode = input.FactoryCode,
            ErpRemainingQty = input.ErpRemainingQty,
            ErpReceivedQty = 466m,   // 同 C13 主形：D 显式；本例验证"分支不套公式"而非"D 未知"
            StagePath = input.StagePath,
            StageProgress = input.StageProgress,
            OperationProgress = input.OperationProgress,
            RoutingOperations = new[]
            {
                new RoutingOperationFact { OperationCode = "J101", OperationName = "NC", StageCode = "TJ_MACH", RouteCode = "NC,清洗A,清洗B,精修", PathId = 1 },
                new RoutingOperationFact { OperationCode = "J102A", OperationName = "清洗A", StageCode = "TJ_MACH", RouteCode = "NC,清洗A,清洗B,精修", PathId = 1 },
                new RoutingOperationFact { OperationCode = "J102B", OperationName = "清洗B", StageCode = "TJ_MACH", RouteCode = "NC,清洗A,清洗B,精修", PathId = 1 }
            },
            RoutingDependencies = new[]
            {
                new RoutingDependencyFact { FromOperationCode = "J101", ToOperationCode = "J102A", RouteCode = "NC,清洗A,清洗B,精修" },
                new RoutingDependencyFact { FromOperationCode = "J101", ToOperationCode = "J102B", RouteCode = "NC,清洗A,清洗B,精修" }
            },
            WorkOrders = input.WorkOrders
        };

        var result = (await _calculator.CalculateProductionInstructionPositionsAsync(
            new[] { input2 }, new FrozenFactParameters(), CancellationToken.None)).First();

        // v1.6 §0.2：NC→{清洗A,清洗B} 为**非必经分支**——不套串行公式、不按"81/3"拆，
        //   整片 84 Stage级保留 + NEXT_OPERATION_AMBIGUOUS（旧"前沿 81+残差 3"是 rem 差分产物，退场）。
        var next = Assert.Single(result.NextOperationContexts);
        Assert.Null(next.StartOperationCode);
        Assert.Equal(84m, next.SliceQty);
        Assert.Equal("NEXT_OPERATION_AMBIGUOUS", next.IssueCode);
        Assert.Contains(result.Issues, i => i.IssueType == "NEXT_OPERATION_AMBIGUOUS");

        // Existing 同判（v1.3 §11.3.1 与 Next 同轨）：阻断片 = 已证 scopeE 整量，不再 81/3 拆
        var ctx = Assert.Single(result.ExistingExecutionContexts);
        var blocked = Assert.Single(ctx.Slices);
        Assert.Null(blocked.StartOperationCode);
        Assert.Equal(84m, blocked.SliceQty);
        Assert.Equal("NEXT_OPERATION_AMBIGUOUS", blocked.IssueCode);
    }

    // ═══════════════════════════════════════════════════════════════════════
    // 2026-11-26 D05-C13 P1：累计切片 vs 未完工切片（同 Stage 双切片时不得把已完工量误拆到前沿）
    // ═══════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task CumulativeSlice_StageComplete_ShouldNotFrontierSplit()
    {
        // 单阶段、D=0 显式（v1.6 §0.2-5）。
        // 旧形：Stage 行 466 成"累计切片"（无起点）+ 残差片 {NC:81, 精修:3}——三片来自两条通道。
        // v1.6 §0.1：累计段退出——位置单片=残差规模 550；三片改由**同一 PlanB 引擎**给：
        //   e_NC=469、e_精修=466 ⇒ s_NC=81、s_精修=3、尾片=末节点有效完成 466（NO_SUCCESSOR，
        //   "节点已过≠Stage完工"§3.3-5）——NC 被多排的老病灶依旧为无（DoesNotContain 保留）。
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-C13-P1",
            MaterialId = 6002,
            MaterialCode = "WIP-WBM-10-AR24P-020",
            FactoryId = 6,
            FactoryCode = "TJ",
            ErpRemainingQty = 550m,
            ErpReceivedQty = 0m,   // v1.6 §0.2-5：本例语义即"未收讫"，显式声明
            StagePath = new[]
            {
                new StagePathFact { StageCode = "TJ_MACH", StageSequence = 1, IsStartStage = true }
            },
            StageProgress = new[]
            {
                new StageProgressFact
                {
                    StageCode = "TJ_MACH", StageSequence = 1, PlannedQty = 550m,
                    GoodCompletedQty = 466m, RemainingQty = 84m, SnapshotId = null
                }
            },
            OperationProgress = new[]
            {
                new OperationProgressFact { OperationName = "NC", StageCode = "TJ_MACH", MESWorkOrderNo = "W1", PlannedQty = 550m, GoodQty = 469m, RemainingQty = 81m },
                new OperationProgressFact { OperationName = "精修", StageCode = "TJ_MACH", MESWorkOrderNo = "W1", PlannedQty = 550m, GoodQty = 466m, RemainingQty = 84m }
            },
            RoutingOperations = new[]
            {
                new RoutingOperationFact { OperationCode = "J101", OperationName = "NC", StageCode = "TJ_MACH", RouteCode = "NC,精修", PathId = 1 },
                new RoutingOperationFact { OperationCode = "J103", OperationName = "精修", StageCode = "TJ_MACH", RouteCode = "NC,精修", PathId = 1 }
            },
            RoutingDependencies = new[]
            {
                new RoutingDependencyFact { FromOperationCode = "J101", ToOperationCode = "J103", RouteCode = "NC,精修" }
            },
            WorkOrders = new[]
            {
                new WorkOrderSnapshotFact { ProductionInstructionNo = "PI-C13-P1", MESWorkOrderNo = "W1", MaterialCode = "WIP-WBM-10-AR24P-020", PlannedQty = 550m, WorkOrderStatus = "IN_PROGRESS", DataCutoffTime = DateTime.UtcNow }
            }
        };

        var result = (await _calculator.CalculateProductionInstructionPositionsAsync(
            new[] { input }, new FrozenFactParameters(), CancellationToken.None)).First();

        Assert.True(result.IsSuccess);
        Assert.Equal(550m, result.Positions.Sum(p => p.Quantity));

        // 三片：尾片 466（末节点已过，无起点）+ NC 81 + 精修 3（v1.6：全部出自 PlanB 单轨）
        Assert.Equal(3, result.NextOperationContexts.Count);
        Assert.Single(result.NextOperationContexts, c => c.StartOperationCode == null && c.SliceQty == 466m
            && c.IssueCode == "NEXT_OPERATION_NO_SUCCESSOR");
        Assert.Single(result.NextOperationContexts, c => c.StartOperationCode == "NC" && c.SliceQty == 81m);
        Assert.Single(result.NextOperationContexts, c => c.StartOperationCode == "精修" && c.SliceQty == 3m);

        // 关键断言：不得出现「NC 之外再拆出精修 385」这类把累计量误拆到前沿的形态
        Assert.DoesNotContain(result.NextOperationContexts, c => c.StartOperationCode == "精修" && c.SliceQty == 385m);
        Assert.DoesNotContain(result.NextOperationContexts, c => c.StartOperationCode == "NC" && c.SliceQty > 81m);
    }

    [Fact]
    public async Task Form2_TerminalVacuum_ShouldWarnNoSuccessor_NotSilentNull()
    {
        // P3：残差切片、前沿为空（各工序均已完工）、路由亦无「前驱全完工且自身未完工」的后道 ⇒ 末道真空。
        // 修前：静默 StartOperation=null 无 Issue；修后：数量保留、起点 null，但补 WARN（NEXT_OPERATION_NO_SUCCESSOR）。
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-C13-P3",
            MaterialId = 6003,
            MaterialCode = "WIP-WBM-10-AR24P-020",
            FactoryId = 6,
            FactoryCode = "TJ",
            ErpRemainingQty = 550m,
            ErpReceivedQty = 0m,   // v1.6 §0.2-2：D 须显式——缺行=D 未知会整片保留（AMBIGUOUS），本例要测的是"末道真空"不是缺证
            StagePath = new[] { new StagePathFact { StageCode = "TJ_MACH", StageSequence = 1, IsStartStage = true } },
            StageProgress = new[]
            {
                new StageProgressFact { StageCode = "TJ_MACH", StageSequence = 1, PlannedQty = 550m, GoodCompletedQty = 0m, RemainingQty = 550m, SnapshotId = null }
            },
            OperationProgress = new[]
            {
                new OperationProgressFact { OperationName = "NC", StageCode = "TJ_MACH", MESWorkOrderNo = "W1", PlannedQty = 550m, GoodQty = 550m, RemainingQty = 0m },
                new OperationProgressFact { OperationName = "精修", StageCode = "TJ_MACH", MESWorkOrderNo = "W1", PlannedQty = 550m, GoodQty = 550m, RemainingQty = 0m }
            },
            RoutingOperations = new[]
            {
                new RoutingOperationFact { OperationCode = "J101", OperationName = "NC", StageCode = "TJ_MACH", RouteCode = "NC,精修", PathId = 1 },
                new RoutingOperationFact { OperationCode = "J103", OperationName = "精修", StageCode = "TJ_MACH", RouteCode = "NC,精修", PathId = 1 }
            },
            RoutingDependencies = new[]
            {
                new RoutingDependencyFact { FromOperationCode = "J101", ToOperationCode = "J103", RouteCode = "NC,精修" }
            },
            WorkOrders = new[]
            {
                new WorkOrderSnapshotFact { ProductionInstructionNo = "PI-C13-P3", MESWorkOrderNo = "W1", MaterialCode = "WIP-WBM-10-AR24P-020", PlannedQty = 550m, WorkOrderStatus = "IN_PROGRESS", DataCutoffTime = DateTime.UtcNow }
            }
        };

        var result = (await _calculator.CalculateProductionInstructionPositionsAsync(
            new[] { input }, new FrozenFactParameters(), CancellationToken.None)).First();

        // 残差切片 550，末道真空 ⇒ 起点 null + NO_SUCCESSOR WARN（不再静默）
        var ctx = Assert.Single(result.NextOperationContexts);
        Assert.Null(ctx.StartOperationCode);
        Assert.Equal(550m, ctx.SliceQty);
        Assert.Equal("NEXT_OPERATION_NO_SUCCESSOR", ctx.IssueCode);
        Assert.Contains(result.Issues, i => i.IssueType == "NEXT_OPERATION_NO_SUCCESSOR");
    }
}

