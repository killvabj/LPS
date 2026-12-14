using LPS.APS.BusinessRules.Calculators;
using LPS.APS.Core.Dto;
using LPS.APS.Core.Enum;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LPS.APS.Tests.Position5.Calculators;

/// <summary>
/// NextOperationContext测试
/// 验证PI执行起点上下文计算逻辑
/// </summary>
[Collection("Position5")]
public class NextOperationContextTests
{
    private readonly ProductionInstructionPositionCalculator _calculator;

    public NextOperationContextTests()
    {
        _calculator = new ProductionInstructionPositionCalculator(NullLogger<ProductionInstructionPositionCalculator>.Instance);
    }

    /// <summary>
    /// 唯一 frontier 判定（39-0 §四.1）
    /// NC 已开工未完成（GoodQty=800>0, RemainingQty=200>0），挤丝未开工（GoodQty=0, RemainingQty=1000>0）
    /// 期望：1个切片，StartOperation = NC（唯一已开工未完成的工序），整量 1000
    /// </summary>
    [Fact]
    public async Task NextOp_MultiSlice_SplitsCorrectly()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-MULTI-001",
            MaterialId = 1001,
            MaterialCode = "MAT-001",
            FactoryId = 5001,
            FactoryCode = "CN",
            ErpRemainingQty = 1000m,
            // v1.6：Stage 行退出位置供给——规模以 Planned 计，Good 仅进度参考；D 显式声明（无收讫=0 是事实非缺证）
            ErpReceivedQty = 0m,
            StageProgress = new[]
            {
                new StageProgressFact
                {
                    StageCode = "CN_MACHINING",
                    PlannedQty = 1000m,
                    GoodCompletedQty = 1000m,
                    StageSequence = 1,
                    SnapshotId = 1
                }
            },
            OperationProgress = new[]
            {
                new OperationProgressFact
                {
                    OperationCode = "NC001",
                    OperationName = "NC",
                    StageCode = "CN_MACHINING",
                    GoodQty = 800m,
                    RemainingQty = 200m,
                    OperationSequence = 1
                },
                new OperationProgressFact
                {
                    OperationCode = "EXTRUDE001",
                    OperationName = "挤丝",
                    StageCode = "CN_MACHINING",
                    GoodQty = 0m,
                    RemainingQty = 1000m,
                    OperationSequence = 2
                }
            },
            // v1.6 §0.2 全量统一：必经链须由 Routing 给出（OperationSequence 不再作链判据）
            RoutingOperations = new[]
            {
                new RoutingOperationFact { OperationCode = "NC001", OperationName = "NC", StageCode = "CN_MACHINING" },
                new RoutingOperationFact { OperationCode = "EXTRUDE001", OperationName = "挤丝", StageCode = "CN_MACHINING" }
            },
            RoutingDependencies = new[]
            {
                new RoutingDependencyFact { FromOperationCode = "NC001", ToOperationCode = "EXTRUDE001" }
            },
            StagePath = new[]
            {
                new StagePathFact { StageCode = "CN_MACHINING", StageSequence = 1, IsStartStage = true }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(
            new[] { input }, new FrozenFactParameters(), CancellationToken.None);

        var result = results.First();

        Assert.True(result.IsSuccess);
        Assert.Equal(1000m, result.Positions.Sum(p => p.Quantity));

        // PlanB（v1.6 全量统一）：M=1000、H=0；NC 已过 800 → b=(800,0)、e_NC=800/e_挤丝=0
        // ⇒ s_NC=200（未完 NC）、s_挤丝=800（已过 NC 待在挤丝）——不再"整量给前沿"（旧 39-0 打包形态）
        Assert.Equal(2, result.NextOperationContexts.Count);
        Assert.Contains(result.NextOperationContexts, c => c.StartOperationCode == "NC" && c.SliceQty == 200m);
        Assert.Contains(result.NextOperationContexts, c => c.StartOperationCode == "挤丝" && c.SliceQty == 800m);
        Assert.All(result.NextOperationContexts, c => Assert.Equal("CN_MACHINING", c.StartStageCode));
    }

    /// <summary>
    /// 测试无OperationProgress时只输出StartStageCode
    /// </summary>
    [Fact]
    public async Task NextOp_NoOperationProgress_OutputStartStageOnly()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-NOOP-001",
            MaterialId = 1001,
            MaterialCode = "MAT-001",
            FactoryId = 5001,
            FactoryCode = "CN",
            ErpRemainingQty = 100m,
            ErpReceivedQty = 0m,   // v1.6：规模=Planned（100 件在本 Stage 是计划规模事实，非动态完成证据）
            StageProgress = new[]
            {
                new StageProgressFact
                {
                    StageCode = "CN_MACHINING",
                    PlannedQty = 100m,
                    GoodCompletedQty = 100m,  // 仅进度参考，不再直接供位置
                    StageSequence = 1,
                    SnapshotId = 1
                }
            },
            StagePath = new[]
            {
                new StagePathFact { StageCode = "CN_MACHINING", StageSequence = 1, IsStartStage = true }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(
            new[] { input }, new FrozenFactParameters(), CancellationToken.None);

        var result = results.First();

        Assert.True(result.IsSuccess);
        Assert.Equal(1, result.NextOperationContexts.Count);
        Assert.Equal("CN_MACHINING", result.NextOperationContexts[0].StartStageCode);
        Assert.Null(result.NextOperationContexts[0].StartOperationCode);
        Assert.Equal(100m, result.NextOperationContexts[0].SliceQty);
    }

    /// <summary>
    /// 测试UNLOCATED时IsUnlocated=true
    /// （2026-10-12 按 0号位 §4.1 调整输入形态：零事实+有StagePath 现走可信首Stage兜底、不再产 UNLOCATED；
    ///   本用例改用"部分事实+缺口"形态合法产生 UNLOCATED，测试意图不变）
    /// </summary>
    [Fact]
    public async Task NextOp_Unlocated_SetsIsUnlocatedTrue()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-UNLOC-001",
            MaterialId = 1001,
            MaterialCode = "MAT-001",
            FactoryId = 5001,
            FactoryCode = "CN",
            ErpRemainingQty = 100m,
            // v1.6 §0.1：累计量不再供位置——"部分事实+缺口"改由**计划规模**表达：
            //   CN_MACHINING planned 60 ⇒ Stage 位置 60（规模来自计划量），R=100 缺口 40 → UNLOCATED
            ErpReceivedQty = 0m,
            StageProgress = new[]
            {
                new StageProgressFact
                {
                    StageCode = "CN_MACHINING",
                    PlannedQty = 60m,
                    GoodCompletedQty = 60m,
                    StageSequence = 1,
                    SnapshotId = 1
                }
            },
            StagePath = new[]
            {
                new StagePathFact { StageCode = "CN_MACHINING", StageSequence = 1, IsStartStage = true }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(
            new[] { input }, new FrozenFactParameters(), CancellationToken.None);

        var result = results.First();

        Assert.True(result.IsSuccess);

        // 应有UNLOCATED的NextOperationContext
        var unlocatedContext = result.NextOperationContexts.FirstOrDefault(c => c.IsUnlocated);
        Assert.True(unlocatedContext != null,
            "positions=[" + string.Join(" ; ", result.Positions.Select(pp => pp.PositionType + "@" + pp.Quantity + "|" + (pp.SourceKey ?? "-"))) +
            "] ctx=[" + string.Join(" ; ", result.NextOperationContexts.Select(cc => cc.PositionType + "@" + cc.SliceQty + "|" + (cc.IssueCode ?? "-"))) + "]");
        Assert.Equal("CN_MACHINING", unlocatedContext!.StartStageCode);
    }

    /// <summary>
    /// 测试XC位置被跳过（不产生NextOperationContext）
    /// </summary>
    [Fact]
    public async Task NextOp_XcPosition_Skipped()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-XC-001",
            MaterialId = 1001,
            MaterialCode = "MAT-001",
            FactoryId = 5001,
            FactoryCode = "CN",
            ErpRemainingQty = 100m,
            ErpReceivedQty = 0m,   // v1.6：规模改 planned；D 显式
            StageProgress = new[]
            {
                new StageProgressFact
                {
                    StageCode = "CN_MACHINING",
                    PlannedQty = 100m,
                    GoodCompletedQty = 100m,
                    StageSequence = 1,
                    SnapshotId = 1
                }
            },
            XcFacts = new[]
            {
                new XcFact
                {
                    XcWarehouseCode = "XC-WH-01",
                    RelatedStageCode = "CN_MACHINING",
                    Quantity = 30m,
                    SourceDocument = "XC-DOC-001"
                }
            },
            StagePath = new[]
            {
                new StagePathFact { StageCode = "CN_MACHINING", StageSequence = 1, IsStartStage = true }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(
            new[] { input }, new FrozenFactParameters(), CancellationToken.None);

        var result = results.First();

        Assert.True(result.IsSuccess);

        // XC位置不应产生NextOperationContext
        var xcContext = result.NextOperationContexts.FirstOrDefault(c => c.PositionType == "XC");
        Assert.Null(xcContext);

        // 函5-01：范围位类型由 OP 开工证据决定——本例无 OP 行 ⇒ FIRST_STAGE_PENDING（不再读 StageGood 判 SW）；
        //   断言放宽为"存在本 Stage 起点片且非 XC"，类型语义交 U17/W 族分别钉死。
        var stageContext = result.NextOperationContexts.FirstOrDefault(c =>
            c.StartStageCode == "CN_MACHINING" && c.PositionType != "XC");
        Assert.NotNull(stageContext);
    }

    /// <summary>
    /// 测试NextOperationContext不生成Operation Supply
    /// </summary>
    [Fact]
    public async Task NextOp_DoesNotCreateOperationSupply()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-NOOP-SUPPLY-001",
            MaterialId = 1001,
            MaterialCode = "MAT-001",
            FactoryId = 5001,
            FactoryCode = "CN",
            ErpRemainingQty = 1000m,
            StageProgress = new[]
            {
                new StageProgressFact
                {
                    StageCode = "CN_MACHINING",
                    GoodCompletedQty = 800m,
                    StageSequence = 1,
                    SnapshotId = 1
                }
            },
            OperationProgress = new[]
            {
                new OperationProgressFact
                {
                    OperationCode = "NC001",
                    OperationName = "NC",
                    StageCode = "CN_MACHINING",
                    GoodQty = 800m,
                    RemainingQty = 200m,
                    OperationSequence = 1
                },
                new OperationProgressFact
                {
                    OperationCode = "EXTRUDE001",
                    OperationName = "挤丝",
                    StageCode = "CN_MACHINING",
                    GoodQty = 0m,
                    RemainingQty = 1000m,
                    OperationSequence = 2
                }
            },
            StagePath = new[]
            {
                new StagePathFact { StageCode = "CN_MACHINING", StageSequence = 1, IsStartStage = true }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(
            new[] { input }, new FrozenFactParameters(), CancellationToken.None);

        var result = results.First();

        // NextOperationContext不是Supply类型
        foreach (var context in result.NextOperationContexts)
        {
            Assert.NotEqual("SUPPLY", context.PositionType);
            Assert.NotEqual("OPERATION_SUPPLY", context.PositionType);
        }

        // Position不是Operation级
        foreach (var position in result.Positions)
        {
            Assert.NotEqual(PositionType.XC, position.PositionType);
            Assert.NotEqual(PositionType.INTERPLANT_TRANSIT, position.PositionType);
        }
    }

    /// <summary>
    /// 多 frontier → NEXT_OPERATION_AMBIGUOUS（39-0 §四.2 / §五）
    /// NC(GoodQty=500>0, RemainingQty=500>0) + 挤丝(GoodQty=200>0, RemainingQty=800>0) 均已开工未完成
    /// 研磨(GoodQty=0, RemainingQty=1000>0) 未开工
    /// 2个 frontier 候选 → 无法唯一定位，降级到 Stage 级 + NEXT_OPERATION_AMBIGUOUS
    /// </summary>
    [Fact]
    public async Task NextOp_ThreeOperations_SplitsCorrectly()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-3OP-001",
            MaterialId = 1001,
            MaterialCode = "MAT-001",
            FactoryId = 5001,
            FactoryCode = "CN",
            ErpRemainingQty = 1000m,
            ErpReceivedQty = 0m,   // v1.6 §0.2：链由 Routing 给出、规模=Planned；"多前沿"在串行必经链下不再 AMBIGUOUS
            StageProgress = new[]
            {
                new StageProgressFact
                {
                    StageCode = "CN_MACHINING",
                    PlannedQty = 1000m,
                    GoodCompletedQty = 1000m,
                    StageSequence = 1,
                    SnapshotId = 1
                }
            },
            RoutingOperations = new[]
            {
                new RoutingOperationFact { OperationCode = "NC001", OperationName = "NC", StageCode = "CN_MACHINING" },
                new RoutingOperationFact { OperationCode = "EXTRUDE001", OperationName = "挤丝", StageCode = "CN_MACHINING" },
                new RoutingOperationFact { OperationCode = "GRIND001", OperationName = "研磨", StageCode = "CN_MACHINING" }
            },
            RoutingDependencies = new[]
            {
                new RoutingDependencyFact { FromOperationCode = "NC001", ToOperationCode = "EXTRUDE001" },
                new RoutingDependencyFact { FromOperationCode = "EXTRUDE001", ToOperationCode = "GRIND001" }
            },
            OperationProgress = new[]
            {
                new OperationProgressFact
                {
                    OperationCode = "NC001",
                    OperationName = "NC",
                    StageCode = "CN_MACHINING",
                    GoodQty = 500m,
                    RemainingQty = 500m,
                    OperationSequence = 1
                },
                new OperationProgressFact
                {
                    OperationCode = "EXTRUDE001",
                    OperationName = "挤丝",
                    StageCode = "CN_MACHINING",
                    GoodQty = 200m,
                    RemainingQty = 800m,
                    OperationSequence = 2
                },
                new OperationProgressFact
                {
                    OperationCode = "GRIND001",
                    OperationName = "研磨",
                    StageCode = "CN_MACHINING",
                    GoodQty = 0m,
                    RemainingQty = 1000m,
                    OperationSequence = 3
                }
            },
            StagePath = new[]
            {
                new StagePathFact { StageCode = "CN_MACHINING", StageSequence = 1, IsStartStage = true }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(
            new[] { input }, new FrozenFactParameters(), CancellationToken.None);

        var result = results.First();

        Assert.True(result.IsSuccess);
        Assert.Equal(1000m, result.Positions.Sum(p => p.Quantity));

        // v1.6 PlanB 串行必经链：b=(500,200,0) → e=(500,200,0) → s_NC=500、s_挤丝=300、s_研磨=200——
        // 旧"双已开工=AMBIGUOUS"判定被统一公式吸收（§0.2 例B 同型），不再降级 Stage 级
        Assert.Equal(3, result.NextOperationContexts.Count);
        Assert.Contains(result.NextOperationContexts, c => c.StartOperationCode == "NC" && c.SliceQty == 500m);
        Assert.Contains(result.NextOperationContexts, c => c.StartOperationCode == "挤丝" && c.SliceQty == 300m);
        Assert.Contains(result.NextOperationContexts, c => c.StartOperationCode == "研磨" && c.SliceQty == 200m);
        Assert.All(result.NextOperationContexts, c =>
        {
            Assert.Equal("CN_MACHINING", c.StartStageCode);
            Assert.Null(c.IssueCode);
        });
    }

    // ========================================================================
    // S11: DAG 拓扑前沿测试（39-0 §二/§五，Routing 数据可用时）
    // ========================================================================

    /// <summary>
    /// DAG 串行链：A→B→C，A 完成，B 已开工未完成，C 未开工
    /// 前沿 = B（唯一已开工未完成且前驱全部完成）
    /// </summary>
    [Fact]
    public async Task NextOp_DagSerialChain_FindsFrontier()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-DAG-SERIAL-001",
            MaterialId = 1001,
            MaterialCode = "MAT-001",
            FactoryId = 5001,
            FactoryCode = "CN",
            ErpRemainingQty = 1000m,
            ErpReceivedQty = 0m,   // v1.6 §0.2：D 显式声明；规模=Planned（Stage 行动态量退出位置供给）
            StageProgress = new[]
            {
                new StageProgressFact
                {
                    StageCode = "CN_MACHINING",
                    PlannedQty = 1000m,
                    GoodCompletedQty = 1000m,
                    StageSequence = 1,
                    SnapshotId = 1
                }
            },
            OperationProgress = new[]
            {
                new OperationProgressFact
                {
                    OperationCode = "OP-A", OperationName = "NC",
                    StageCode = "CN_MACHINING", GoodQty = 1000m, RemainingQty = 0m
                },
                new OperationProgressFact
                {
                    OperationCode = "OP-B", OperationName = "挤丝",
                    StageCode = "CN_MACHINING", GoodQty = 200m, RemainingQty = 800m
                },
                new OperationProgressFact
                {
                    OperationCode = "OP-C", OperationName = "研磨",
                    StageCode = "CN_MACHINING", GoodQty = 0m, RemainingQty = 1000m
                }
            },
            RoutingOperations = new[]
            {
                new RoutingOperationFact { OperationCode = "OP-A", OperationName = "NC", StageCode = "CN_MACHINING" },
                new RoutingOperationFact { OperationCode = "OP-B", OperationName = "挤丝", StageCode = "CN_MACHINING" },
                new RoutingOperationFact { OperationCode = "OP-C", OperationName = "研磨", StageCode = "CN_MACHINING" }
            },
            RoutingDependencies = new[]
            {
                new RoutingDependencyFact { FromOperationCode = "OP-A", ToOperationCode = "OP-B" },
                new RoutingDependencyFact { FromOperationCode = "OP-B", ToOperationCode = "OP-C" }
            },
            StagePath = new[]
            {
                new StagePathFact { StageCode = "CN_MACHINING", StageSequence = 1, IsStartStage = true }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(
            new[] { input }, new FrozenFactParameters(), CancellationToken.None);

        var result = results.First();

        Assert.True(result.IsSuccess);

        // DAG 唯一前沿 = 挤丝（NC 完成，挤丝已开工，研磨未开工）
        // 2026-11-26 D05-C13 语义：前沿分量=挤丝自身剩余 800；已过挤丝、未到研磨的 200 归唯一后继「研磨」
        // （旧断言"1000 全给挤丝"编码的正是打包缺陷，已按冻结 Pegging §2/§3 更新）
        Assert.Equal(2, result.NextOperationContexts.Count);
        Assert.Contains(result.NextOperationContexts, c => c.StartOperationCode == "挤丝" && c.SliceQty == 800m && c.IssueCode == null);
        Assert.Contains(result.NextOperationContexts, c => c.StartOperationCode == "研磨" && c.SliceQty == 200m && c.IssueCode == null);
        Assert.DoesNotContain(result.NextOperationContexts, c => c.StartOperationCode == "挤丝" && c.SliceQty == 1000m);
    }

    /// <summary>
    /// DAG 并行分支：A→B, A→C, B→D, C→D，A 完成，B 和 C 均已开工未完成
    /// AMBIGUOUS（2 个合法前沿，不得重新线性化）
    /// </summary>
    [Fact]
    public async Task NextOp_DagParallelBranch_Ambiguous()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-DAG-PARALLEL-001",
            MaterialId = 1001,
            MaterialCode = "MAT-001",
            FactoryId = 5001,
            FactoryCode = "CN",
            ErpRemainingQty = 1000m,
            ErpReceivedQty = 0m,   // v1.6 §0.2：D 显式声明；规模=Planned（Stage 行动态量退出位置供给）
            StageProgress = new[]
            {
                new StageProgressFact
                {
                    StageCode = "CN_MACHINING",
                    PlannedQty = 1000m,
                    GoodCompletedQty = 1000m,
                    StageSequence = 1,
                    SnapshotId = 1
                }
            },
            OperationProgress = new[]
            {
                new OperationProgressFact
                {
                    OperationCode = "OP-A", OperationName = "NC",
                    StageCode = "CN_MACHINING", GoodQty = 1000m, RemainingQty = 0m
                },
                new OperationProgressFact
                {
                    OperationCode = "OP-B", OperationName = "挤丝",
                    StageCode = "CN_MACHINING", GoodQty = 200m, RemainingQty = 800m
                },
                new OperationProgressFact
                {
                    OperationCode = "OP-C", OperationName = "研磨",
                    StageCode = "CN_MACHINING", GoodQty = 300m, RemainingQty = 700m
                },
                new OperationProgressFact
                {
                    OperationCode = "OP-D", OperationName = "检测",
                    StageCode = "CN_MACHINING", GoodQty = 0m, RemainingQty = 1000m
                }
            },
            RoutingOperations = new[]
            {
                new RoutingOperationFact { OperationCode = "OP-A", OperationName = "NC", StageCode = "CN_MACHINING" },
                new RoutingOperationFact { OperationCode = "OP-B", OperationName = "挤丝", StageCode = "CN_MACHINING" },
                new RoutingOperationFact { OperationCode = "OP-C", OperationName = "研磨", StageCode = "CN_MACHINING" },
                new RoutingOperationFact { OperationCode = "OP-D", OperationName = "检测", StageCode = "CN_MACHINING" }
            },
            RoutingDependencies = new[]
            {
                new RoutingDependencyFact { FromOperationCode = "OP-A", ToOperationCode = "OP-B" },
                new RoutingDependencyFact { FromOperationCode = "OP-A", ToOperationCode = "OP-C" },
                new RoutingDependencyFact { FromOperationCode = "OP-B", ToOperationCode = "OP-D" },
                new RoutingDependencyFact { FromOperationCode = "OP-C", ToOperationCode = "OP-D" }
            },
            StagePath = new[]
            {
                new StagePathFact { StageCode = "CN_MACHINING", StageSequence = 1, IsStartStage = true }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(
            new[] { input }, new FrozenFactParameters(), CancellationToken.None);

        var result = results.First();

        Assert.True(result.IsSuccess);

        // 并行分支：挤丝 + 研磨 均已开工，A 完成 → AMBIGUOUS
        Assert.Equal(1, result.NextOperationContexts.Count);
        var slice = result.NextOperationContexts.First();
        Assert.Null(slice.StartOperationCode);
        Assert.Equal("NEXT_OPERATION_AMBIGUOUS", slice.IssueCode);
        Assert.Equal(1000m, slice.SliceQty);
    }

    /// <summary>
    /// DAG 并行结构但仅一侧开工：A→B, A→C，A 完成，B 已开工未完成，C 未开工
    /// 前沿 = B（只有 B 是已开工且前驱完成的）
    /// </summary>
    [Fact]
    public async Task NextOp_DagParallelOneStarted_FindsFrontier()
    {
        var input = new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-DAG-PARALLEL-ONE-001",
            MaterialId = 1001,
            MaterialCode = "MAT-001",
            FactoryId = 5001,
            FactoryCode = "CN",
            ErpRemainingQty = 1000m,
            ErpReceivedQty = 0m,   // v1.6 §0.2：D 显式声明；规模=Planned（Stage 行动态量退出位置供给）
            StageProgress = new[]
            {
                new StageProgressFact
                {
                    StageCode = "CN_MACHINING",
                    PlannedQty = 1000m,
                    GoodCompletedQty = 1000m,
                    StageSequence = 1,
                    SnapshotId = 1
                }
            },
            OperationProgress = new[]
            {
                new OperationProgressFact
                {
                    OperationCode = "OP-A", OperationName = "NC",
                    StageCode = "CN_MACHINING", GoodQty = 1000m, RemainingQty = 0m
                },
                new OperationProgressFact
                {
                    OperationCode = "OP-B", OperationName = "挤丝",
                    StageCode = "CN_MACHINING", GoodQty = 200m, RemainingQty = 800m
                },
                new OperationProgressFact
                {
                    OperationCode = "OP-C", OperationName = "研磨",
                    StageCode = "CN_MACHINING", GoodQty = 0m, RemainingQty = 1000m
                }
            },
            RoutingOperations = new[]
            {
                new RoutingOperationFact { OperationCode = "OP-A", OperationName = "NC", StageCode = "CN_MACHINING" },
                new RoutingOperationFact { OperationCode = "OP-B", OperationName = "挤丝", StageCode = "CN_MACHINING" },
                new RoutingOperationFact { OperationCode = "OP-C", OperationName = "研磨", StageCode = "CN_MACHINING" }
            },
            RoutingDependencies = new[]
            {
                new RoutingDependencyFact { FromOperationCode = "OP-A", ToOperationCode = "OP-B" },
                new RoutingDependencyFact { FromOperationCode = "OP-A", ToOperationCode = "OP-C" }
            },
            StagePath = new[]
            {
                new StagePathFact { StageCode = "CN_MACHINING", StageSequence = 1, IsStartStage = true }
            }
        };

        var results = await _calculator.CalculateProductionInstructionPositionsAsync(
            new[] { input }, new FrozenFactParameters(), CancellationToken.None);

        var result = results.First();

        Assert.True(result.IsSuccess);

        // v1.6 §0.2：A→B、A→C 为**并行分支（非必经串行链）**——不套串行公式、不猜分摊 ⇒ 受控保留：
        //   整片 Stage 级 null 起点 + NEXT_OPERATION_AMBIGUOUS（旧"唯一前沿 800 + NO_SUCCESSOR 200"退场）
        var slice = Assert.Single(result.NextOperationContexts);
        Assert.Null(slice.StartOperationCode);
        Assert.Equal(1000m, slice.SliceQty);
        Assert.Equal("NEXT_OPERATION_AMBIGUOUS", slice.IssueCode);
        Assert.Contains(result.Issues, i => i.IssueType == "NEXT_OPERATION_AMBIGUOUS");
        Assert.DoesNotContain(result.Issues, i => i.IssueType == "NEXT_OPERATION_NO_SUCCESSOR");
    }

    // ========================================================================
    // A1-a（2026-12-04）：NextContext 消费行级 ResolvedPathId（2号位 12-04《A1-a 接受》§二/§三）
    // 场景复刻 16807674：同 RouteCode 文本下多 Path 同名工序（Path1 J101/J102 ∥ Path2 J201/J202），
    // NC 完工、挤丝 MES 无行 ⇒ 无键时形态②候选跨 Path 并列（J102+J201）→ AMBIGUOUS；
    // 带键（ResolvedPathId=1）→ 内存收窄 Path1 → 唯一起点 挤丝。
    // ========================================================================

    private static ProductionInstructionPositionInput BuildA1aInput(int? pathIdFirst, int? pathIdSecond = null)
    {
        var opNc = new OperationProgressFact
        {
            OperationCode = "NC001", OperationName = "NC", StageCode = "CN_MACHINING",
            MESWorkOrderNo = "WO-A1A-1", GoodQty = 1000m, RemainingQty = 0m,
            ResolvedPathId = pathIdFirst
        };
        var rows = new List<OperationProgressFact> { opNc };
        if (pathIdSecond is not null)
        {
            // 同一 Stage 第二个工单，解析出不同 Path —— 合法形态（§二.3），消费侧记 Issue 不抹平
            rows.Add(new OperationProgressFact
            {
                OperationCode = "NC002", OperationName = "NC", StageCode = "CN_MACHINING",
                MESWorkOrderNo = "WO-A1A-2", GoodQty = 1000m, RemainingQty = 0m,
                ResolvedPathId = pathIdSecond
            });
        }

        return new ProductionInstructionPositionInput
        {
            ProductionInstructionNo = "PI-A1A-001",
            MaterialId = 1001,
            MaterialCode = "MAT-001",
            FactoryId = 5001,
            FactoryCode = "CN",
            ErpRemainingQty = 1000m,
            ErpReceivedQty = 0m,   // v1.6 §0.2-5：D 须显式——无行≠0，这里声明事实"未收讫"
            StageProgress = new[]
            {
                new StageProgressFact
                {
                    StageCode = "CN_MACHINING", PlannedQty = 1000m, GoodCompletedQty = 1000m,
                    StageSequence = 1, SnapshotId = 1
                }
            },
            OperationProgress = rows,
            RoutingOperations = new[]
            {
                new RoutingOperationFact { OperationCode = "OP-J101", OperationName = "NC",     StageCode = "CN_MACHINING", PathId = 1 },
                new RoutingOperationFact { OperationCode = "OP-J102", OperationName = "挤丝", StageCode = "CN_MACHINING", PathId = 1 },
                new RoutingOperationFact { OperationCode = "OP-J201", OperationName = "NC",     StageCode = "CN_MACHINING", PathId = 2 },
                new RoutingOperationFact { OperationCode = "OP-J202", OperationName = "挤丝", StageCode = "CN_MACHINING", PathId = 2 }
            },
            RoutingDependencies = new[]
            {
                new RoutingDependencyFact { FromOperationCode = "OP-J101", ToOperationCode = "OP-J102", PathId = 1 },
                new RoutingDependencyFact { FromOperationCode = "OP-J201", ToOperationCode = "OP-J202", PathId = 2 }
            },
            // v1.6函§2.2.1：当前执行成员=IN_PROGRESS 集合——有报工行的现行工单必须带快照（真实装载形态）；
            //   WO-A1A-2（多值用例）无快照=非当前，仅作历史证据不入当前桶。
            WorkOrders = new[]
            {
                new WorkOrderSnapshotFact { ProductionInstructionNo = "PI-A1A-001", MESWorkOrderNo = "WO-A1A-1",
                    MaterialCode = "MAT-001", PlannedQty = 1000m, WorkOrderStatus = "IN_PROGRESS",
                    DataCutoffTime = new DateTime(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc) }
            },
            StagePath = new[]
            {
                new StagePathFact { StageCode = "CN_MACHINING", StageSequence = 1, IsStartStage = true }
            }
        };
    }

    /// <summary>
    /// 无键（ResolvedPathId=null）基线：同文本多 Path → 形态②候选跨 Path 并列 → AMBIGUOUS、起点 null。
    /// （同时钉死「无值 ⇒ 代码路径逐字保持现状」的回归对照。）
    /// </summary>
    [Fact]
    public async Task A1a_NullPathId_MultiPathSameText_StaysAmbiguous()
    {
        var results = await _calculator.CalculateProductionInstructionPositionsAsync(
            new[] { BuildA1aInput(null) }, new FrozenFactParameters(), CancellationToken.None);
        var result = results.First();

        Assert.True(result.IsSuccess);
        var ctx = Assert.Single(result.NextOperationContexts);
        Assert.Null(ctx.StartOperationCode);
        Assert.Equal(1000m, ctx.SliceQty);
        Assert.Equal("NEXT_OPERATION_AMBIGUOUS", ctx.IssueCode);
        Assert.DoesNotContain(result.Issues, i => i.IssueType.StartsWith("RESOLVED_PATHID", StringComparison.Ordinal));
    }

    /// <summary>
    /// 有键（ResolvedPathId=1）：内存收窄 Path1 → 形态②唯一候选 J102「挤丝」→ 起点确定性给出、无 AMBIGUOUS。
    /// </summary>
    [Fact]
    public async Task A1a_ResolvedPathId1_NarrowsToFront1Path_UniqueStart()
    {
        var results = await _calculator.CalculateProductionInstructionPositionsAsync(
            new[] { BuildA1aInput(1) }, new FrozenFactParameters(), CancellationToken.None);
        var result = results.First();

        Assert.True(result.IsSuccess);
        var ctx = Assert.Single(result.NextOperationContexts);
        Assert.Equal("挤丝", ctx.StartOperationCode);   // 16807674 形态：单一起点 清洗/挤丝 类同
        Assert.Equal(1000m, ctx.SliceQty);
        Assert.Null(ctx.IssueCode);
        Assert.DoesNotContain(result.Issues, i => i.IssueType == "NEXT_OPERATION_AMBIGUOUS");
        Assert.DoesNotContain(result.Issues, i => i.IssueType.StartsWith("RESOLVED_PATHID", StringComparison.Ordinal));
    }

    /// <summary>
    /// 多值（同 Stage 两工单解析出 Path1/Path2）：RESOLVED_PATHID_MULTI 记 Issue（§二.3 不抹平）保留；
    /// v1.9函§2.3 终局——已证不同路径的"历史行 vs 当前行"互斥实物未积极证明 ⇒ 不合并、不推H归属、
    /// 不按净解释力照算（r15022 该分支被撤）：整桶 HIST_ATTRIBUTION_UNPROVEN 受控，量以 AMBIGUOUS 保留。
    /// </summary>
    [Fact]
    public async Task A1a_MultiPathValues_IssueWithoutFlattening()
    {
        var results = await _calculator.CalculateProductionInstructionPositionsAsync(
            new[] { BuildA1aInput(1, 2) }, new FrozenFactParameters(), CancellationToken.None);
        var result = results.First();

        // v1.9函§2.3 再收紧：cur=Path1、hist=Path2 属**已证不同路径**——互斥实物未积极证明，
        //   不再"扣历史解释力后照常算"，而是整桶受控（HIST_ATTRIBUTION_UNPROVEN）：不推H归属、
        //   差额不认FREE——量1000以 AMBIGUOUS 留痕保留。
        Assert.Contains(result.Issues, i => i.IssueType == "RESOLVED_PATHID_MULTI");
        Assert.Contains(result.Issues, i => i.IssueType == "NEXT_OPERATION_AMBIGUOUS"
            && i.Description.Contains("非当前工单"));                     // A1A-2 历史证据留痕
        var ctx = Assert.Single(result.NextOperationContexts);
        Assert.True(string.IsNullOrEmpty(ctx.StartOperationCode));
        Assert.Equal(1000m, ctx.SliceQty);
        Assert.Equal("NEXT_OPERATION_AMBIGUOUS", ctx.IssueCode);
    }

    /// <summary>
    /// 有值但过滤后该 Stage 无路由行（「路径在、部门不在」形态）：Fail Closed——记 RESOLVED_PATHID_NO_MATCH、
    /// 位置量保留、起点 Stage 级 null，**不退回全 Path 按名猜**。
    /// </summary>
    [Fact]
    public async Task A1a_PathIdWithoutStageRows_FailClosedNotNameGuess()
    {
        var results = await _calculator.CalculateProductionInstructionPositionsAsync(
            new[] { BuildA1aInput(9) }, new FrozenFactParameters(), CancellationToken.None);
        var result = results.First();

        Assert.Contains(result.Issues, i => i.IssueType == "RESOLVED_PATHID_NO_MATCH");
        var ctx = Assert.Single(result.NextOperationContexts);
        Assert.Null(ctx.StartOperationCode);
        Assert.Equal(1000m, ctx.SliceQty);
        Assert.Equal("RESOLVED_PATHID_NO_MATCH", ctx.IssueCode);
    }
}
