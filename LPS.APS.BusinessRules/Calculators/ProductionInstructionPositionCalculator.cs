using LPS.APS.Core.Dto;
using LPS.APS.Core.Enum;
using LPS.APS.Core.Interfaces;
using Microsoft.Extensions.Logging;

namespace LPS.APS.BusinessRules.Calculators;

/// <summary>
/// 生产指示位置计算器（5号位核心能力）
///
/// 职责边界：
///   - 接收2号位装载好的完整事实包（ProductionInstructionPositionInput）
///   - 进行纯计算：Stage差分、XC/Transit互斥、UNLOCATED、总量闭合、Issue生成
///   - 返回Position结果（ProductionInstructionPositionResult）
///   - 不访问数据库，不注入Repository
///   - 不决定PI最终分配给哪个Demand（由2号位负责）
///
/// 设计原则：
///   - DTO进、Result出，纯计算逻辑
///   - 2号位负责数据装载和DataCutoffTime一致性
///   - 5号位只负责复杂位置判断
/// </summary>
public class ProductionInstructionPositionCalculator : IProductionInstructionPositionCalculator
{
    private readonly ILogger<ProductionInstructionPositionCalculator> _logger;

    public ProductionInstructionPositionCalculator(ILogger<ProductionInstructionPositionCalculator> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<ProductionInstructionPositionResult>> CalculateProductionInstructionPositionsAsync(
        IReadOnlyList<ProductionInstructionPositionInput> inputs,
        FrozenFactParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var results = new List<ProductionInstructionPositionResult>();

        foreach (var input in inputs)
        {
            try
            {
                var result = CalculateSinglePiPosition(input);
                results.Add(result);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "PI Position计算失败: PI={PiNo}, Material={MatId}, Factory={FactId}",
                    input.ProductionInstructionNo, input.MaterialId, input.FactoryId);

                results.Add(new ProductionInstructionPositionResult
                {
                    ProductionInstructionNo = input.ProductionInstructionNo,
                    TotalRemainingQty = input.ErpRemainingQty,
                    IsSuccess = false,
                    FailureReason = $"计算异常: {ex.Message}",
                    Positions = Array.Empty<PositionSlice>(),
                    Issues = new[]
                    {
                        new PositionIssue
                        {
                            IssueType = "CALCULATION_EXCEPTION",
                            Level = PositionIssueLevel.ERROR,
                            Description = $"PI Position计算发生异常",
                            ProductionInstructionNo = input.ProductionInstructionNo,
                            ContextData = ex.ToString()
                        }
                    }
                });
            }
        }

        return Task.FromResult<IReadOnlyList<ProductionInstructionPositionResult>>(results);
    }

    /// <summary>
    /// 计算单个PI的Position
    /// </summary>
    private ProductionInstructionPositionResult CalculateSinglePiPosition(ProductionInstructionPositionInput input)
    {
        var issues = new List<PositionIssue>();
        var positions = new List<PositionSlice>();

        // 第一步：计算Stage位置（累计差分）
        var stagePositions = CalculateStagePositions(input, issues);
        positions.AddRange(stagePositions);

        // 第二步：处理XC位置
        var xcPositions = CalculateXcPositions(input, issues);
        positions.AddRange(xcPositions);

        // 第三步：处理厂间在途
        var transitPositions = CalculateTransitPositions(input, issues);
        positions.AddRange(transitPositions);

        // 第四步：处理PI级库存事实（WAITING/Stage库存定位）
        var piInventoryPositions = CalculatePiInventoryPositions(input, issues);
        positions.AddRange(piInventoryPositions);

        // 第四步半：可信首Stage待生产位置兜底（0号位 2026-10-12《业务口径两问统一回复》§4.1）
        // 「新PI尚无MES工单、且可确认没有更后Stage/在途/XC/开工证据时，其未生产剩余量应归入
        //   真实首Stage待生产位置，不得因为没有MES工单就视为Stage剩余量为零」；
        //   真正无法定位（StagePath 也空等）才进 UNLOCATED/Issue。
        // 门禁：有 IN_PROGRESS 工单时不触发（那走 E 侧诉求2 兜底链，A/B 已有执行连续性归属）。
        if (stagePositions.Count == 0 && xcPositions.Count == 0
            && transitPositions.Count == 0 && piInventoryPositions.Count == 0
            && (input.WorkOrders == null || !input.WorkOrders.Any(wo => wo.WorkOrderStatus == "IN_PROGRESS"))
            && (input.OperationProgress == null || input.OperationProgress.All(op => op.GoodQty <= 0))
            && input.ErpRemainingQty > 0)
        {
            // 首Stage取数与 GetEarliestStage 同口径：IsStartStage 优先，其次最小 StageSequence
            var firstStage = input.StagePath?
                .Where(sp => sp.IsStartStage)
                .OrderBy(sp => sp.StageSequence)
                .FirstOrDefault()
                ?? input.StagePath?.OrderBy(sp => sp.StageSequence).FirstOrDefault();

            if (firstStage != null)
            {
                positions.Add(new PositionSlice
                {
                    PositionType = PositionType.FIRST_STAGE_PENDING,
                    StageCode = firstStage.StageCode,
                    Quantity = input.ErpRemainingQty,
                    IsStrongEvidence = false,
                    SourceKey = "FIRST_STAGE_FALLBACK",
                    IsUnlocated = false
                });
            }
        }

        // 第五步：处理强事实
        ApplyStrongFacts(input, positions, issues);

        // 第五步：Position互斥消重
        var deduplicatedPositions = DeduplicatePositions(positions, issues, input.StagePath);

        // 第五步半：首Stage残差项——"Stage 已投产未完工 / 尚未投入"的存量必须成位置
        // （冻结《Pegging供需承接与分层计算业务说明》§9.2「MACH未完成100」：
        //   Stage 未完工量本身就是一个位置；0号位 2026-10-12 §4.1 同源原则——不得把真实存量当零。
        //   第一步的相邻差分只覆盖"完成上道、未完成本道"区间，首Stage 缺"投入量 − 累计完工"这一项。）
        // 2号位 2026-10-31《Stage 部分完工态落 UNLOCATED》：Stage Good=0 但工步已完工 ⇒ 该量本日归 UNLOCATED。
        ApplyFirstStageResidual(input, deduplicatedPositions, issues);

        // 第六步：计算UNLOCATED并总量闭合
        var finalPositions = EnsureTotalClosure(
            input.ErpRemainingQty,
            deduplicatedPositions,
            input.ProductionInstructionNo,
            issues);

        // 第七步：校验总量是否闭合
        decimal totalQty = finalPositions.Sum(p => p.Quantity);
        bool isSuccess = Math.Abs(totalQty - input.ErpRemainingQty) < 0.0001m;

        if (!isSuccess)
        {
            issues.Add(new PositionIssue
            {
                IssueType = "QUANTITY_NOT_CLOSED",
                Level = PositionIssueLevel.ERROR,
                Description = $"Position总量无法闭合: ERP={input.ErpRemainingQty}, 计算总量={totalQty}, 差额={input.ErpRemainingQty - totalQty}",
                ProductionInstructionNo = input.ProductionInstructionNo,
                AffectedQuantity = input.ErpRemainingQty - totalQty
            });
        }

        // 第八步：计算NextOperationContext（执行起点上下文）
        // [2026-10-25] PI 级 XC 源不可用：留痕 + 兜底抑制 + UNLOCATED 不产起点（详见 DTO 字段注释）
        if (input.PiXcSourceUnavailable && finalPositions.Any(p => p.PositionType == PositionType.UNLOCATED))
        {
            issues.Add(new PositionIssue
            {
                IssueType = "PI_XC_SOURCE_UNAVAILABLE",
                Level = PositionIssueLevel.WARN,
                Description = "PI 级 XC 源不可用（装载闸门未过）：XC 份额按位置未知处理，已抑制 ERP 兜底以防过排；不得按 XC=0 出数",
                ProductionInstructionNo = input.ProductionInstructionNo
            });
        }

        var nextOperationContexts = CalculateNextOperationContexts(input, finalPositions, issues);

        // 第九步：标准化既存MES执行上下文（v1.4 §8.5，跨版本连续性）
        var existingExecutionContexts = BuildExistingExecutionContexts(input, finalPositions, issues);

        return new ProductionInstructionPositionResult
        {
            ProductionInstructionNo = input.ProductionInstructionNo,
            TotalRemainingQty = input.ErpRemainingQty,
            Positions = finalPositions,
            NextOperationContexts = nextOperationContexts,
            ExistingExecutionContexts = existingExecutionContexts,
            Issues = issues,
            IsSuccess = isSuccess,
            FailureReason = isSuccess ? null : "Position总量无法与ERP RemainingQty闭合"
        };
    }

    /// <summary>
    /// 计算Stage位置（累计差分）
    /// </summary>
    private List<PositionSlice> CalculateStagePositions(
        ProductionInstructionPositionInput input,
        List<PositionIssue> issues)
    {
        var stagePositions = new List<PositionSlice>();

        if (input.StageProgress == null || input.StageProgress.Count == 0)
        {
            return stagePositions;
        }

        // 按Stage序号排序
        var sortedStages = input.StageProgress
            .OrderBy(s => s.StageSequence)
            .ToList();

        // 检查下游累计大于上游的情况
        for (int i = 0; i < sortedStages.Count - 1; i++)
        {
            var currentStage = sortedStages[i];
            var nextStage = sortedStages[i + 1];

            if (nextStage.GoodCompletedQty > currentStage.GoodCompletedQty)
            {
                issues.Add(new PositionIssue
                {
                    IssueType = "DOWNSTREAM_GT_UPSTREAM",
                    Level = PositionIssueLevel.WARN,
                    Description = $"下游Stage累计量({nextStage.GoodCompletedQty})大于上游Stage累计量({currentStage.GoodCompletedQty})",
                    ProductionInstructionNo = input.ProductionInstructionNo,
                    StageCode = nextStage.StageCode,
                    AffectedQuantity = nextStage.GoodCompletedQty - currentStage.GoodCompletedQty,
                    ContextData = $"上游Stage: {currentStage.StageCode}, 下游Stage: {nextStage.StageCode}"
                });

                // 保守处理：下修下游有效累计量
                var correctedStage = new StageProgressFact
                {
                    StageCode = nextStage.StageCode,
                    GoodCompletedQty = currentStage.GoodCompletedQty,
                    StageSequence = nextStage.StageSequence,
                    SnapshotId = nextStage.SnapshotId,
                    UpdatedAt = nextStage.UpdatedAt
                };
                sortedStages[i + 1] = correctedStage;
            }
        }

        // 计算每个Stage的区间数量（差分）
        for (int i = sortedStages.Count - 1; i >= 0; i--)
        {
            decimal qty;
            if (i == sortedStages.Count - 1)
            {
                // 最后一个Stage：累计量就是该Stage的数量
                qty = sortedStages[i].GoodCompletedQty;
            }
            else
            {
                // 中间Stage：本Stage累计量 - 下游Stage累计量
                qty = sortedStages[i].GoodCompletedQty - sortedStages[i + 1].GoodCompletedQty;
            }

            if (qty > 0.0001m)  // 只记录有数量的Stage
            {
                // 判断PositionType：首工序待开始 vs Stage等待
                var isFirstStage = input.StagePath.Any(sp =>
                    sp.StageCode == sortedStages[i].StageCode && sp.IsStartStage);
                var hasNoCompletion = sortedStages[i].GoodCompletedQty <= 0.0001m;

                var positionType = (isFirstStage && hasNoCompletion)
                    ? PositionType.FIRST_STAGE_PENDING
                    : PositionType.STAGE_WAITING;

                stagePositions.Add(new PositionSlice
                {
                    PositionType = positionType,
                    StageCode = sortedStages[i].StageCode,
                    Quantity = qty,
                    IsStrongEvidence = false,
                    SourceKey = sortedStages[i].SnapshotId?.ToString(),
                    IsUnlocated = false
                });
            }
        }

        return stagePositions;
    }

    /// <summary>
    /// 首Stage残差项：max(PlannedQty − GoodCompletedQty, 0)（StageProgressFact 的派生 RemainingQty 口径），
    /// 以闭合缺口封顶（不得与 XC/在途/库存重复、不得超 ErpRemainingQty）。
    ///
    /// 该量是"未完成"量而非"已完成"量，因此不参与 DeduplicatePositions 的 XC/在途扣减
    ///（扣减只作用于已完成区间），故在消重之后、闭合之前落位。
    ///
    /// 类型：该Stage无任何完工证据 ⇒ FIRST_STAGE_PENDING（待生产）；
    ///       已有工步完工（已开工未完工）⇒ STAGE_WAITING。区分口径与第四步半兜底门禁同源
    ///      （0号位 2026-10-12 §4.1：有任何工序动过就不算"首Stage待生产"）。
    /// </summary>
    private void ApplyFirstStageResidual(
        ProductionInstructionPositionInput input,
        List<PositionSlice> positions,
        List<PositionIssue> issues)
    {
        if (input.StageProgress == null || input.StageProgress.Count == 0)
            return;

        // 首Stage取数与 GetEarliestStage / 第四步半兜底同口径：IsStartStage 优先，其次最小 StageSequence
        var startStageCode = input.StagePath?
            .Where(sp => sp.IsStartStage)
            .OrderBy(sp => sp.StageSequence)
            .Select(sp => sp.StageCode)
            .FirstOrDefault();

        var firstStage = (startStageCode != null
                ? input.StageProgress.FirstOrDefault(s => s.StageCode == startStageCode)
                : null)
            ?? input.StageProgress.OrderBy(s => s.StageSequence).First();

        // Stage 事实缺 PlannedQty（旧数据/未映射）⇒ 残差不可算，维持既有兜底路径
        if (firstStage.PlannedQty <= 0m)
            return;

        var factResidual = Math.Max(firstStage.PlannedQty - firstStage.GoodCompletedQty, 0m);
        if (factResidual <= 0.0001m)
            return;

        var gap = Math.Max(input.ErpRemainingQty - positions.Sum(p => p.Quantity), 0m);
        var residual = Math.Min(factResidual, gap);

        if (residual > 0.0001m)
        {
            var movedInFirstStage = input.OperationProgress != null
                && input.OperationProgress.Any(op =>
                    op.StageCode == firstStage.StageCode && op.GoodQty > 0);
            var hasCompleted = firstStage.GoodCompletedQty > 0.0001m;

            positions.Add(new PositionSlice
            {
                PositionType = (hasCompleted || movedInFirstStage)
                    ? PositionType.STAGE_WAITING
                    : PositionType.FIRST_STAGE_PENDING,
                StageCode = firstStage.StageCode,
                Quantity = residual,
                IsStrongEvidence = false,
                SourceKey = "FIRST_STAGE_RESIDUAL",
                IsUnlocated = false
            });
        }

        // 封顶告警只在"部分量被缺口吸收"时出：Stage 计划量 > PI 剩余量 = 源侧不一致，
        // 不得放大位置总量。gap=0（其它位置已占满剩余）属正常覆盖，不告警。
        if (gap > 0.0001m && factResidual - residual > 0.0001m)
        {
            issues.Add(new PositionIssue
            {
                IssueType = "FIRST_STAGE_RESIDUAL_CAPPED",
                Level = PositionIssueLevel.WARN,
                Description = $"首Stage残差按闭合缺口封顶：Stage事实剩余{factResidual}，可用缺口{gap}，按{residual}记位置" +
                              "（Stage计划量高于PI剩余量=源数据不一致，不得放大位置总量）",
                ProductionInstructionNo = input.ProductionInstructionNo,
                StageCode = firstStage.StageCode,
                AffectedQuantity = factResidual - residual
            });
        }
    }

    /// <summary>
    /// 计算XC位置
    /// </summary>
    private List<PositionSlice> CalculateXcPositions(
        ProductionInstructionPositionInput input,
        List<PositionIssue> issues)
    {
        var xcPositions = new List<PositionSlice>();

        if (input.XcFacts == null || input.XcFacts.Count == 0)
        {
            return xcPositions;
        }

        foreach (var xc in input.XcFacts)
        {
            if (xc.Quantity <= 0.0001m)
            {
                continue;
            }

            // [2026-10-28 0号位《R03-27-04 新DTO最小联测》件2] 同 PI 源物料与 PI 物料不符：
            // r13926 起 2号位不再预拒、事实照达（XcFact.MaterialCode=源行物料原样）⇒ 取舍归 Position。
            // 保守处置=**不得计为有效 XC 位置**：该行不成位，份额经 EnsureTotalClosure 落 UNLOCATED
            // （复用既有闭合，Σ=ERP Remaining 不破），并出一条 XC_MATERIAL_MISMATCH（WARN）保留
            // 可追溯原因（既有 Issue 均不携带"哪个仓/源物料 vs PI物料/量"，属最小自举新增码）。
            // 判据两侧任一为空 ⇒ 不明不判（订阅方旧构造/非PI级行行为与 r13923 一致）。
            if (!string.IsNullOrWhiteSpace(xc.MaterialCode)
                && !string.IsNullOrWhiteSpace(input.MaterialCode)
                && !string.Equals(xc.MaterialCode, input.MaterialCode, StringComparison.Ordinal))
            {
                issues.Add(new PositionIssue
                {
                    IssueType = "XC_MATERIAL_MISMATCH",
                    Level = PositionIssueLevel.WARN,
                    Description = $"XC 行 PI 号合法但源物料与 PI 物料不符（不计有效XC，份额经闭合落 UNLOCATED）: " +
                                  $"PI={input.ProductionInstructionNo}, 仓={xc.XcWarehouseCode}, " +
                                  $"源物料={xc.MaterialCode}, PI物料={input.MaterialCode}, 数量={xc.Quantity}",
                    ProductionInstructionNo = input.ProductionInstructionNo,
                    AffectedQuantity = xc.Quantity
                });
                continue;
            }

            xcPositions.Add(new PositionSlice
            {
                PositionType = PositionType.XC,
                LocationKey = xc.XcWarehouseCode,
                StageCode = xc.RelatedStageCode,
                Quantity = xc.Quantity,
                AvailableTime = xc.AvailableTime,
                IsStrongEvidence = true,  // XC是强事实
                SourceKey = xc.SourceDocument,
                IsUnlocated = false
            });

            // [2026-10-27 0号位《R03-27-04》] 跨厂 XC：位置照记（物理事实不剔除、不降级），
            // 但登记 XC_CROSS_FACTORY（WARN）留痕——位置成立 ≠ 该厂可开工（XC 本就不进
            // NextOperationContext，见 CalculateNextOperationContexts 的 XC 跳过分支）。
            // 判据=库存实际厂(XcFact.FactoryCode) ≠ PI 所属厂(input.FactoryCode)；
            // 任一侧为空 ⇒ 厂不明，不参与任何判定（XcFact.FactoryCode 注释语义）。
            // 数量口径不变：ΣPosition 仍闭合到 ERP Remaining，跨厂输入不新增任何供给。
            if (!string.IsNullOrWhiteSpace(xc.FactoryCode)
                && !string.IsNullOrWhiteSpace(input.FactoryCode)
                && !string.Equals(xc.FactoryCode, input.FactoryCode, StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(xc.ProductionInstructionNo))
            {
                issues.Add(new PositionIssue
                {
                    IssueType = "XC_CROSS_FACTORY",
                    Level = PositionIssueLevel.WARN,
                    Description = $"XC 库存实际所在厂与 PI 所属厂不同（跨厂持有，位置照记）: " +
                                  $"PI={input.ProductionInstructionNo}, 仓={xc.XcWarehouseCode}, " +
                                  $"PI厂={input.FactoryCode}, 库存厂={xc.FactoryCode}, 数量={xc.Quantity}",
                    ProductionInstructionNo = input.ProductionInstructionNo,
                    AffectedQuantity = xc.Quantity
                });
            }
        }

        return xcPositions;
    }

    /// <summary>
    /// 计算厂间在途位置（仅PI级Transit）
    ///
    /// 职责边界：
    /// - P前缀单据 = 生产指示级Transit，属于PI Position计算范围
    /// - O前缀单据 = 出荷指示级Transit，属于跨厂订单链（INTER_FACTORY_ORDER），不在此处理
    /// - F10-F12的SH逻辑已移除，由跨厂订单链独立处理
    /// </summary>
    private List<PositionSlice> CalculateTransitPositions(
        ProductionInstructionPositionInput input,
        List<PositionIssue> issues)
    {
        var transitPositions = new List<PositionSlice>();

        if (input.TransitFacts == null || input.TransitFacts.Count == 0)
        {
            return transitPositions;
        }

        // 处理每个Transit
        foreach (var transit in input.TransitFacts)
        {
            if (transit.Quantity <= 0.0001m)
            {
                continue;
            }

            // 使用CrossFactoryEdges定位Transit应从哪个Stage扣除
            string? relatedStageCode = null;

            if (input.CrossFactoryEdges != null && input.CrossFactoryEdges.Count > 0)
            {
                // 匹配SourceFactory→TargetFactory
                var matchingEdges = input.CrossFactoryEdges
                    .Where(e => e.FromFactoryCode == transit.SourceFactoryCode
                             && e.ToFactoryCode == transit.TargetFactoryCode)
                    .ToList();

                if (matchingEdges.Count == 1)
                {
                    // 唯一匹配：Transit应从FromStage扣除
                    relatedStageCode = matchingEdges[0].FromStageCode;
                }
                else if (matchingEdges.Count > 1)
                {
                    // 多个匹配：无法唯一定位，登记Issue
                    issues.Add(new PositionIssue
                    {
                        IssueType = "TRANSIT_AMBIGUOUS_STAGE",
                        Level = PositionIssueLevel.WARN,
                        Description = $"Transit {transit.TransitDocumentNo} 无法唯一定位Stage：{matchingEdges.Count}个跨厂边匹配 {transit.SourceFactoryCode}→{transit.TargetFactoryCode}",
                        ProductionInstructionNo = input.ProductionInstructionNo,
                        AffectedQuantity = transit.Quantity,
                        ContextData = $"Transit: {transit.TransitDocumentNo}, Edges: {string.Join(", ", matchingEdges.Select(e => $"{e.FromStageCode}→{e.ToStageCode}"))}"
                    });
                    // 保守降级：无法可靠定位则不关联Stage
                    relatedStageCode = null;
                }
                // matchingEdges.Count == 0: 没有匹配的边，relatedStageCode保持null
            }

            transitPositions.Add(new PositionSlice
            {
                PositionType = PositionType.INTERPLANT_TRANSIT,
                LocationKey = $"{transit.SourceFactoryCode}→{transit.TargetFactoryCode}",
                StageCode = relatedStageCode,  // 关联到FromStage（如果能唯一定位）
                Quantity = transit.Quantity,
                AvailableTime = transit.EstimatedArrivalTime,
                IsStrongEvidence = true,
                SourceKey = transit.TransitDocumentNo,
                IsUnlocated = relatedStageCode == null  // 无法定位Stage时标记为Unlocated
            });
        }

        return transitPositions;
    }

    /// <summary>
    /// 计算PI级库存位置（WAITING/Stage库存定位）
    ///
    /// 职责边界：
    /// - PiInventories不是额外Supply，只是定位RemainingQty内部位置
    /// - LocationCategory由2号位根据MaterialStageDeptContext等映射表确定
    /// - STAGE_INVENTORY: 明确属于某个Stage → 形成该Stage Position
    /// - INTER_STAGE_WAITING: 已离开上一Stage未进入下一Stage → 形成WAITING Position
    /// - UNKNOWN: 无法判断 → 暂不形成Position，由UNLOCATED兜底
    /// </summary>
    private List<PositionSlice> CalculatePiInventoryPositions(
        ProductionInstructionPositionInput input,
        List<PositionIssue> issues)
    {
        var inventoryPositions = new List<PositionSlice>();

        if (input.PiInventories == null || input.PiInventories.Count == 0)
        {
            return inventoryPositions;
        }

        foreach (var inventory in input.PiInventories)
        {
            if (inventory.Quantity <= 0.0001m)
            {
                continue;
            }

            // 缺少LocationCategory时登记Issue并跳过
            if (string.IsNullOrWhiteSpace(inventory.LocationCategory))
            {
                issues.Add(new PositionIssue
                {
                    IssueType = "PI_INVENTORY_MISSING_CATEGORY",
                    Level = PositionIssueLevel.WARN,
                    Description = $"PI库存缺少LocationCategory: WarehouseCode={inventory.WarehouseCode}",
                    ProductionInstructionNo = input.ProductionInstructionNo,
                    AffectedQuantity = inventory.Quantity,
                    ContextData = $"WarehouseCode: {inventory.WarehouseCode}, SourceDocument: {inventory.SourceDocument}"
                });
                continue;
            }

            // STAGE_INVENTORY: 明确映射到Stage
            if (inventory.LocationCategory == "STAGE_INVENTORY")
            {
                if (string.IsNullOrWhiteSpace(inventory.RelatedStageCode))
                {
                    issues.Add(new PositionIssue
                    {
                        IssueType = "STAGE_INVENTORY_MISSING_STAGE",
                        Level = PositionIssueLevel.ERROR,
                        Description = $"STAGE_INVENTORY类型但缺少RelatedStageCode: WarehouseCode={inventory.WarehouseCode}",
                        ProductionInstructionNo = input.ProductionInstructionNo,
                        AffectedQuantity = inventory.Quantity,
                        ContextData = $"WarehouseCode: {inventory.WarehouseCode}"
                    });
                    continue;
                }

                inventoryPositions.Add(new PositionSlice
                {
                    PositionType = PositionType.STAGE_WAITING,
                    StageCode = inventory.RelatedStageCode,
                    Quantity = inventory.Quantity,
                    LocationKey = $"PiInventory:{inventory.WarehouseCode}",
                    IsUnlocated = false
                });
            }
            // INTER_STAGE_WAITING: Stage间等待
            else if (inventory.LocationCategory == "INTER_STAGE_WAITING")
            {
                // WAITING Position可以关联Stage（如果2号位能推断出在哪两个Stage之间）
                // 也可以不关联Stage（只知道在等待但不确定具体位置）
                inventoryPositions.Add(new PositionSlice
                {
                    PositionType = PositionType.STAGE_WAITING,
                    StageCode = inventory.RelatedStageCode,  // 可能为null
                    Quantity = inventory.Quantity,
                    LocationKey = $"Waiting:{inventory.WarehouseCode}",
                    IsUnlocated = false
                });
            }
            // UNKNOWN: 无法可靠判断
            else if (inventory.LocationCategory == "UNKNOWN")
            {
                // 不形成Position，由后续UNLOCATED兜底
                issues.Add(new PositionIssue
                {
                    IssueType = "PI_INVENTORY_UNKNOWN_LOCATION",
                    Level = PositionIssueLevel.WARN,
                    Description = $"PI库存位置类型为UNKNOWN，无法定位: WarehouseCode={inventory.WarehouseCode}",
                    ProductionInstructionNo = input.ProductionInstructionNo,
                    AffectedQuantity = inventory.Quantity,
                    ContextData = $"WarehouseCode: {inventory.WarehouseCode}, 将由UNLOCATED兜底"
                });
            }
            else
            {
                // 未知的LocationCategory值
                issues.Add(new PositionIssue
                {
                    IssueType = "PI_INVENTORY_INVALID_CATEGORY",
                    Level = PositionIssueLevel.ERROR,
                    Description = $"PI库存LocationCategory值无效: {inventory.LocationCategory}",
                    ProductionInstructionNo = input.ProductionInstructionNo,
                    AffectedQuantity = inventory.Quantity,
                    ContextData = $"WarehouseCode: {inventory.WarehouseCode}, LocationCategory: {inventory.LocationCategory}"
                });
            }
        }

        return inventoryPositions;
    }

    /// <summary>
    /// 应用强事实校正
    ///
    /// 强事实（如ReceivedFact）可以直接修正Position的数量
    /// 例如：MES已报工数量可以直接扣减Stage累计进度
    /// </summary>
    /// <summary>
    /// 应用强位置事实（MES Stage内部报工/进度证据）
    ///
    /// ⚠ 2026-11-24：本通道经核实为 **`UNAVAILABLE_BY_DATA`（本项目无合法数据源）**，装载层零引用；
    ///   保留本方法仅作防御性校验（若真被喂数，下方 SH/UNKNOWN 闸门与 RELATED Stage 定位仍按原语义拦截）。
    ///   禁止以 ERP U13 生产入库/成品入库收讫事实喂本通道（属已出 RemainingQty 的最终收讫，会二次扣减）。
    ///   判定依据见 `ProductionInstructionPositionInput.StrongFacts` 注释与 5号位 2026-11-24 回函。
    ///
    /// 语义边界（F05）：
    /// - StrongFacts只能包含"仍属于ERP RemainingQty内部的位置事实"
    /// - MES Stage报工/工序进度 = 属于RemainingQty内部，可以定位Stage Position
    /// - SH Received = 跨厂订单链内部事实，不在此处理
    /// - 最终已入目标M库的Received = 已从ERP RemainingQty中排除，绝不能再进入此方法
    ///
    /// 二次扣减风险：
    /// - 如果StrongFacts错误包含"已入M库、ERP已扣除"的数量，会造成PI总量边界错误
    /// - 2号位必须确保传入的StrongFacts只包含RemainingQty内部的位置证据
    /// </summary>
    private void ApplyStrongFacts(
        ProductionInstructionPositionInput input,
        List<PositionSlice> positions,
        List<PositionIssue> issues)
    {
        // 处理StrongFacts：MES Stage内部强位置证据（仍在RemainingQty边界内）
        if (input.StrongFacts != null && input.StrongFacts.Count > 0)
        {
            foreach (var received in input.StrongFacts)
            {
                if (received.Quantity <= 0.0001m)
                {
                    continue;
                }

                // P0边界校验：使用DocumentType判断，不靠P/O前缀
                if (string.IsNullOrWhiteSpace(received.DocumentType))
                {
                    issues.Add(new PositionIssue
                    {
                        IssueType = "RECEIVED_MISSING_DOCUMENT_TYPE",
                        Level = PositionIssueLevel.ERROR,
                        Description = $"Received事实缺少DocumentType: DocumentNo={received.DocumentNo}",
                        ProductionInstructionNo = input.ProductionInstructionNo,
                        AffectedQuantity = received.Quantity,
                        ContextData = $"DocumentNo: {received.DocumentNo}, WarehouseCode: {received.WarehouseCode}"
                    });
                    continue;
                }

                // SHIPPING_INSTRUCTION禁止进入PI Position
                if (received.DocumentType == "SHIPPING_INSTRUCTION" || received.DocumentType == "SH")
                {
                    issues.Add(new PositionIssue
                    {
                        IssueType = "RECEIVED_SHIPPING_IN_PI_POSITION",
                        Level = PositionIssueLevel.ERROR,
                        Description = $"厂间订单Received不得进入PI Position: DocumentNo={received.DocumentNo}",
                        ProductionInstructionNo = input.ProductionInstructionNo,
                        AffectedQuantity = received.Quantity,
                        ContextData = $"DocumentType: {received.DocumentType}, 应由INTER_FACTORY_ORDER链处理"
                    });
                    continue;
                }

                // PRODUCTION_INSTRUCTION必须匹配当前PI号
                if (received.DocumentType == "PRODUCTION_INSTRUCTION" || received.DocumentType == "PI")
                {
                    if (received.DocumentNo != input.ProductionInstructionNo)
                    {
                        issues.Add(new PositionIssue
                        {
                            IssueType = "RECEIVED_PI_MISMATCH",
                            Level = PositionIssueLevel.ERROR,
                            Description = $"Received的PI号({received.DocumentNo})与当前PI号({input.ProductionInstructionNo})不匹配",
                            ProductionInstructionNo = input.ProductionInstructionNo,
                            AffectedQuantity = received.Quantity,
                            ContextData = $"DocumentNo: {received.DocumentNo}"
                        });
                        continue;
                    }
                }
                else if (received.DocumentType == "UNKNOWN")
                {
                    issues.Add(new PositionIssue
                    {
                        IssueType = "RECEIVED_UNKNOWN_DOCUMENT_TYPE",
                        Level = PositionIssueLevel.WARN,
                        Description = $"Received DocumentType=UNKNOWN，不允许直接扣Stage: DocumentNo={received.DocumentNo}",
                        ProductionInstructionNo = input.ProductionInstructionNo,
                        AffectedQuantity = received.Quantity,
                        ContextData = $"DocumentNo: {received.DocumentNo}, WarehouseCode: {received.WarehouseCode}"
                    });
                    continue;
                }

                // 边界校验通过后，才能进行Stage扣减
                // 找到对应Stage的Position
                var stagePosition = positions
                    .FirstOrDefault(p => p.PositionType == PositionType.STAGE_WAITING && p.StageCode == received.RelatedStageCode);

                if (stagePosition != null)
                {
                    // 从Stage Position中扣除已报工数量
                    decimal adjustedQty = stagePosition.Quantity - received.Quantity;

                    if (adjustedQty >= -0.0001m)
                    {
                        // 扣除后数量>=0，更新Position
                        int index = positions.IndexOf(stagePosition);
                        if (adjustedQty > 0.0001m)
                        {
                            positions[index] = new PositionSlice
                            {
                                PositionType = stagePosition.PositionType,
                                StageCode = stagePosition.StageCode,
                                LocationKey = stagePosition.LocationKey,
                                Quantity = adjustedQty,
                                AvailableTime = stagePosition.AvailableTime,
                                IsStrongEvidence = stagePosition.IsStrongEvidence,
                                SourceKey = stagePosition.SourceKey,
                                IsUnlocated = stagePosition.IsUnlocated
                            };
                        }
                        else
                        {
                            // 扣除后数量=0，移除Position
                            positions.RemoveAt(index);
                        }
                    }
                    else
                    {
                        // 报工数量超过Stage数量，记录Issue
                        issues.Add(new PositionIssue
                        {
                            IssueType = "RECEIVED_EXCEEDS_STAGE",
                            Level = PositionIssueLevel.WARN,
                            Description = $"Stage {received.RelatedStageCode} 已报工数量({received.Quantity})超过Stage Position数量({stagePosition.Quantity})",
                            ProductionInstructionNo = input.ProductionInstructionNo,
                            StageCode = received.RelatedStageCode,
                            AffectedQuantity = -adjustedQty
                        });

                        // 移除被完全消耗的Stage Position
                        positions.Remove(stagePosition);
                    }
                }
                else
                {
                    // 没有对应的Stage Position，记录Issue
                    issues.Add(new PositionIssue
                    {
                        IssueType = "RECEIVED_WITHOUT_STAGE",
                        Level = PositionIssueLevel.INFO,
                        Description = $"Stage {received.RelatedStageCode} 有报工记录({received.Quantity})但无对应Stage Position",
                        ProductionInstructionNo = input.ProductionInstructionNo,
                        StageCode = received.RelatedStageCode,
                        AffectedQuantity = received.Quantity
                    });
                }
            }
        }
    }

    /// <summary>
    /// Position互斥消重
    /// 同一物理份额不能同时算在Stage、XC和Transit（F05）
    ///
    /// 消重规则：
    ///   1. 强事实（XC、Transit）优先级高于弱推导（Stage）
    ///   2. 同Stage的XC会从该Stage Position中扣除
    ///   2b. XC超出本Stage推导量的部分=上游完工流入线边仓的同一批货（04走查 PI-XC-03／
    ///       Pegging §9.3 差分条款），从**上游**Stage切片按StagePath顺序差分扣减（最近上游先扣）；
    ///       XC所在Stage不在StagePath（顺序未知）时不猜，维持原XC_EXCEEDS_STAGE/§9.7出口
    ///       （2026-11-18 实案 PI 17106349：BJ_MACH完工视图1,070 与 BJ_SURF仓816 双存→Σ1,886虚超→整批误降级）
    ///   3. Transit与Stage重叠时必须去重（F05）
    /// </summary>
    private List<PositionSlice> DeduplicatePositions(
        List<PositionSlice> positions,
        List<PositionIssue> issues,
        IReadOnlyList<StagePathFact> stagePath)
    {
        // 阶段A：按Stage分组，扣除XC数量
        var stagePositions = positions
            .Where(p => p.PositionType == PositionType.STAGE_WAITING)
            .ToList();

        var xcPositions = positions
            .Where(p => p.PositionType == PositionType.XC)
            .ToList();

        var transitPositions = positions
            .Where(p => p.PositionType == PositionType.INTERPLANT_TRANSIT)
            .ToList();

        var deduplicatedStages = new List<PositionSlice>();

        // 按Stage分组、池化扣除：一个Stage的XC总量只在该Stage的切片之间扣一次
        //（R03-A② 修正：旧实现对每个切片各扣整份 relatedXc，同Stage双切片并存（如 MES 进度派生 +
        //  PiInventories 派生）时双倍扣减 → Stage 被吞、误报 XC_EXCEEDS_STAGE、剩余量转 UNLOCATED 幻影；
        //  现与阶段B Transit 池化扣减对称）
        foreach (var stageGroup in stagePositions.GroupBy(s => s.StageCode))
        {
            // 该 Stage 关联的 XC 总量（null 键组仍按 xc.StageCode==null 匹配，与原逐行口径一致）
            var relatedXc = xcPositions
                .Where(xc => xc.StageCode == stageGroup.Key)
                .Sum(xc => xc.Quantity);

            var groupTotal = stageGroup.Sum(s => s.Quantity);

            if (relatedXc <= 0.0001m)
            {
                // 无 XC 关联，切片原样保留
                deduplicatedStages.AddRange(stageGroup);
                continue;
            }

            // 组内顺序扣减（稳定序）：扣满 relatedXc 后其余切片不再受影响
            decimal remainingXc = relatedXc;
            foreach (var stage in stageGroup)
            {
                if (remainingXc < 0.0001m)
                {
                    deduplicatedStages.Add(stage);
                    continue;
                }

                if (stage.Quantity <= remainingXc + 0.0001m)
                {
                    // 该切片被 XC 完全吸收，不保留
                    remainingXc -= stage.Quantity;
                }
                else
                {
                    decimal adjustedQty = stage.Quantity - remainingXc;
                    deduplicatedStages.Add(new PositionSlice
                    {
                        PositionType = stage.PositionType,
                        StageCode = stage.StageCode,
                        LocationKey = stage.LocationKey,
                        Quantity = adjustedQty,
                        AvailableTime = stage.AvailableTime,
                        IsStrongEvidence = stage.IsStrongEvidence,
                        SourceKey = stage.SourceKey,
                        IsUnlocated = stage.IsUnlocated
                    });
                    remainingXc = 0m;
                }
            }

            if (remainingXc > 0.0001m && stageGroup.Key == null)
            {
                // 无Stage归属（null键）组维持原语义就地登记；
                // 有Stage归属组的超额统一交「阶段A2」：先试跨Stage差分，未吸收余量才报XC_EXCEEDS_STAGE
                //（旧实现每切片各报一条且超额量虚大的教训保留）
                issues.Add(new PositionIssue
                {
                    IssueType = "XC_EXCEEDS_STAGE",
                    Level = PositionIssueLevel.WARN,
                    Description = $"Stage {stageGroup.Key} 的XC数量({relatedXc})超过Stage推导总量({groupTotal})，超出{remainingXc}",
                    StageCode = stageGroup.Key,
                    AffectedQuantity = remainingXc
                });
            }
        }

        // ── 阶段A2：XC 跨Stage差分（2026-11-18，04走查 PI-XC-03／Pegging §9.3／01基线「XC/在途/Stage位置互斥」）──
        // 物理语义：线边仓 K 的存货就是上游各 Stage 完工后流入的同一批货；
        //   XC@K「超出本Stage推导量」的部分不是独立事实，须从上游Stage切片按StagePath顺序差分扣减
        //   （最靠近的先扣），否则完工视图与仓共存→Σ虚超→整批§9.7误降级（实案 PI 17106349）。
        // 保守边界：
        //   · XC所在Stage不在StagePath ⇒ 顺序未知，不猜：维持XC_EXCEEDS_STAGE+§9.7原出口；
        //   · 只作用于STAGE_WAITING切片（与本方法阶段A同域；FIRST_STAGE_PENDING仍不参与扣减，0号位§4.1）。
        if (xcPositions.Count > 0)
        {
            var stageOrder = stagePath
                .Where(sp => !string.IsNullOrWhiteSpace(sp.StageCode))
                .GroupBy(sp => sp.StageCode!)
                .ToDictionary(g => g.Key, g => g.Min(sp => sp.StageSequence));

            var xcTotalsByStage = xcPositions
                .Where(x => x.StageCode != null)
                .GroupBy(x => x.StageCode!)
                .ToDictionary(g => g.Key, g => g.Sum(x => x.Quantity));

            var sameStageDerived = stagePositions
                .Where(s => s.StageCode != null)
                .GroupBy(s => s.StageCode!)
                .ToDictionary(g => g.Key, g => g.Sum(s => s.Quantity));

            foreach (var kv in xcTotalsByStage
                         .OrderByDescending(e => stageOrder.TryGetValue(e.Key, out var o) ? o : int.MaxValue))
            {
                var xcStage = kv.Key;
                var excess = Math.Max(0m, kv.Value - sameStageDerived.GetValueOrDefault(xcStage, 0m));
                if (excess <= 0.0001m) continue;

                if (!stageOrder.TryGetValue(xcStage, out var xcSeq))
                {
                    issues.Add(new PositionIssue
                    {
                        IssueType = "XC_EXCEEDS_STAGE",
                        Level = PositionIssueLevel.WARN,
                        Description = $"Stage {xcStage} 的XC数量({kv.Value})超过Stage推导总量" +
                                      $"({sameStageDerived.GetValueOrDefault(xcStage, 0m)})，超出{excess}；" +
                                      "所在Stage不在StagePath（顺序未知），未做跨Stage差分",
                        StageCode = xcStage,
                        AffectedQuantity = excess
                    });
                    continue;
                }

                decimal remainingExcess = excess;
                decimal deducted = 0m;
                var touchedStages = new List<string>();
                var removeSet = new HashSet<PositionSlice>(ReferenceEqualityComparer.Instance);
                var adjustMap = new Dictionary<PositionSlice, decimal>(ReferenceEqualityComparer.Instance);

                var candidates = deduplicatedStages
                    .Where(s => s.StageCode != null
                                && stageOrder.TryGetValue(s.StageCode, out var sq)
                                && sq < xcSeq)
                    .OrderByDescending(s => stageOrder[s.StageCode!])
                    .ThenBy(s => s.LocationKey, StringComparer.Ordinal)
                    .ToList();

                foreach (var s in candidates)
                {
                    if (remainingExcess <= 0.0001m) break;
                    if (s.Quantity <= remainingExcess + 0.0001m)
                    {
                        remainingExcess -= s.Quantity;
                        deducted += s.Quantity;
                        removeSet.Add(s);
                    }
                    else
                    {
                        adjustMap[s] = s.Quantity - remainingExcess;
                        deducted += remainingExcess;
                        remainingExcess = 0m;
                    }
                    if (s.StageCode != null && !touchedStages.Contains(s.StageCode))
                        touchedStages.Add(s.StageCode);
                }

                if (deducted > 0.0001m)
                {
                    deduplicatedStages = deduplicatedStages
                        .Where(s => !removeSet.Contains(s))
                        .Select(s => adjustMap.TryGetValue(s, out var nq)
                            ? new PositionSlice
                            {
                                PositionType = s.PositionType,
                                StageCode = s.StageCode,
                                LocationKey = s.LocationKey,
                                Quantity = nq,
                                AvailableTime = s.AvailableTime,
                                IsStrongEvidence = s.IsStrongEvidence,
                                SourceKey = s.SourceKey,
                                IsUnlocated = s.IsUnlocated
                            }
                            : s)
                        .ToList();

                    issues.Add(new PositionIssue
                    {
                        IssueType = "XC_CROSS_STAGE_DEDUCTED",
                        Level = PositionIssueLevel.WARN,
                        Description = $"Stage {xcStage} 的XC超出本Stage推导量{excess}，按PI-XC-03物理份额互斥" +
                                      $"自上游Stage切片差分扣减{deducted}（{string.Join("→", touchedStages)}），" +
                                      "完工视图与线边仓同批双计已消解",
                        StageCode = xcStage,
                        AffectedQuantity = deducted
                    });
                }

                if (remainingExcess > 0.0001m)
                {
                    issues.Add(new PositionIssue
                    {
                        IssueType = "XC_EXCEEDS_STAGE",
                        Level = PositionIssueLevel.WARN,
                        Description = $"Stage {xcStage} 的XC数量({kv.Value})超过Stage推导总量，" +
                                      $"跨Stage差分后仍超额{remainingExcess}（真超额，经闭合口径处理）",
                        StageCode = xcStage,
                        AffectedQuantity = remainingExcess
                    });
                }
            }
        }

        // 阶段B：扣除Transit与Stage的重叠（F05）
        // Transit是强事实，从Stage中扣除与Transit重叠的数量
        var totalTransitQty = transitPositions.Sum(t => t.Quantity);

        if (totalTransitQty > 0.0001m && deduplicatedStages.Count > 0)
        {
            decimal remainingTransitToDeduct = totalTransitQty;
            var finalStages = new List<PositionSlice>();

            // 从最早Stage开始扣除Transit
            foreach (var stage in deduplicatedStages.OrderBy(s => s.StageCode))
            {
                if (remainingTransitToDeduct < 0.0001m)
                {
                    // 没有更多Transit需要扣除，保留剩余Stage
                    finalStages.Add(stage);
                    continue;
                }

                if (stage.Quantity <= remainingTransitToDeduct + 0.0001m)
                {
                    // 该Stage被Transit完全覆盖
                    remainingTransitToDeduct -= stage.Quantity;
                    // 不保留该Stage Position
                }
                else
                {
                    // 该Stage部分被Transit覆盖
                    decimal adjustedQty = stage.Quantity - remainingTransitToDeduct;
                    finalStages.Add(new PositionSlice
                    {
                        PositionType = stage.PositionType,
                        StageCode = stage.StageCode,
                        LocationKey = stage.LocationKey,
                        Quantity = adjustedQty,
                        AvailableTime = stage.AvailableTime,
                        IsStrongEvidence = stage.IsStrongEvidence,
                        SourceKey = stage.SourceKey,
                        IsUnlocated = stage.IsUnlocated
                    });
                    remainingTransitToDeduct = 0m;
                }
            }

            deduplicatedStages = finalStages;

            if (remainingTransitToDeduct > 0.0001m)
            {
                // Transit数量超过Stage，记录Issue
                issues.Add(new PositionIssue
                {
                    IssueType = "TRANSIT_EXCEEDS_STAGE",
                    Level = PositionIssueLevel.WARN,
                    Description = $"Transit数量({totalTransitQty})超过Stage总量，超出{remainingTransitToDeduct}",
                    AffectedQuantity = remainingTransitToDeduct
                });
            }
        }

        // 合并结果：去重后的Stage + 所有XC + 所有Transit + FIRST_STAGE_PENDING 透传
        // （FIRST_STAGE_PENDING 是"尚未开工"的待生产位置，不参与 XC/Transit 扣减——
        //   扣减只作用于 STAGE_WAITING；此前被丢弃导致首Stage缺失，0号位 2026-10-12 §4.1 纠正）
        var result = new List<PositionSlice>();
        result.AddRange(deduplicatedStages);
        result.AddRange(xcPositions);
        result.AddRange(transitPositions);
        result.AddRange(positions.Where(p => p.PositionType == PositionType.FIRST_STAGE_PENDING));

        return result;
    }

    /// <summary>
    /// 确保总量闭合，必要时添加UNLOCATED
    /// </summary>
    private List<PositionSlice> EnsureTotalClosure(
        decimal erpRemainingQty,
        List<PositionSlice> positions,
        string piNo,
        List<PositionIssue> issues)
    {
        decimal totalQty = positions.Sum(p => p.Quantity);
        decimal gap = erpRemainingQty - totalQty;

        if (Math.Abs(gap) < 0.0001m)
        {
            // 已经闭合，无需UNLOCATED
            return positions;
        }

        if (gap > 0.0001m)
        {
            // 缺口：添加UNLOCATED
            issues.Add(new PositionIssue
            {
                IssueType = "UNLOCATED_GAP",
                Level = PositionIssueLevel.WARN,
                Description = $"无法定位数量{gap}，进入UNLOCATED",
                ProductionInstructionNo = piNo,
                AffectedQuantity = gap
            });

            var unlocatedPosition = new PositionSlice
            {
                PositionType = PositionType.UNLOCATED,
                Quantity = gap,
                IsStrongEvidence = false,
                IsUnlocated = true,
                SourceKey = "AUTO_GENERATED"
            };

            return positions.Append(unlocatedPosition).ToList();
        }
        else
        {
            // 超量：强事实互相冲突（冻结 Pegging v1.6 §9.7「V1不猜哪条源事实错」／§18.1「单PI事实冲突=可降级」／
            // §24 典型案例五）：不把较大的位置计算结果写成新 PI 总量、也不静默改小，
            // 而是将该 PI 剩余整体降级为 UNLOCATED 并登记 Issue；Domain 继续
            //（本 PI 仍以 erpRemainingQty 作为 Supply 承接；UNLOCATED 不在位置毛量白名单 ⇒ 不产执行批，
            //   1号位按最早可信 Stage 保守占产能，保守 Task 不得下发 MES——§24）。
            // 2号位 2026-10-31《首Stage残差复验》§六：残余超量 89% 为 XC 报毛量，属本 §9.7 形态。
            issues.Add(new PositionIssue
            {
                IssueType = "QUANTITY_OVERFLOW",
                Level = PositionIssueLevel.ERROR,
                Description = $"Position总量({totalQty})超过ERP RemainingQty({erpRemainingQty})，超出{-gap}；" +
                              "按冻结 §9.7 不猜哪条源事实错，本 PI 剩余整体降级为 UNLOCATED（本 Issue 即登记）",
                ProductionInstructionNo = piNo,
                AffectedQuantity = -gap
            });

            return new List<PositionSlice>
            {
                new PositionSlice
                {
                    PositionType = PositionType.UNLOCATED,
                    Quantity = erpRemainingQty,
                    IsStrongEvidence = false,
                    IsUnlocated = true,
                    SourceKey = "OVERFLOW_DOWNGRADE"
                }
            };
        }
    }

    /// <summary>
    /// 计算NextOperationContext（执行起点上下文）
    ///
    /// 回答：该PI数量份额下一步应从哪个Stage/Operation继续
    ///
    /// 规则：
    /// 1. STAGE_WAITING/FIRST_STAGE_PENDING → 按Operation进度拆分切片
    /// 2. XC → 跳过（XC是Stage内部线边仓）
    /// 3. INTERPLANT_TRANSIT → StartStageCode = 到达目标工厂的Stage
    /// 4. UNLOCATED → 按保守规则返回最早可信Stage
    /// 5. 同一PI可有多个切片，Σ SliceQty = 需要继续生产的PI Position数量
    ///
    /// 同一PI多执行起点切片示例：
    ///   PI001 RemainingQty = 1000
    ///   200件：NextOperation = NC（未完成NC）
    ///   800件：NextOperation = 挤丝（已完成NC，下一步挤丝）
    /// </summary>
    private List<NextOperationContextDto> CalculateNextOperationContexts(
        ProductionInstructionPositionInput input,
        List<PositionSlice> finalPositions,
        List<PositionIssue> issues)
    {
        var contexts = new List<NextOperationContextDto>();

        foreach (var position in finalPositions)
        {
            // 跳过XC（XC是Stage内部的线边仓，不需要独立的执行起点）
            if (position.PositionType == PositionType.XC)
                continue;

            // [2026-10-25] PI 级 XC 源不可用时，UNLOCATED 的份额来源未知（可能是线边库存），
            // 不产「最早可信 Stage」起点，避免被误读为「从首序重做」。
            if (input.PiXcSourceUnavailable && position.PositionType == PositionType.UNLOCATED)
                continue;

            string startStageCode;
            bool isUnlocated = false;

            switch (position.PositionType)
            {
                case PositionType.STAGE_WAITING:
                case PositionType.FIRST_STAGE_PENDING:
                    startStageCode = position.StageCode ?? string.Empty;
                    break;

                case PositionType.INTERPLANT_TRANSIT:
                    var targetEdge = input.CrossFactoryEdges
                        .FirstOrDefault(e => e.FromStageCode == position.StageCode);
                    startStageCode = targetEdge?.ToStageCode ?? position.StageCode ?? string.Empty;
                    break;

                case PositionType.UNLOCATED:
                    isUnlocated = true;
                    startStageCode = GetEarliestStage(input, issues);
                    break;

                default:
                    continue;
            }

            if (string.IsNullOrWhiteSpace(startStageCode))
            {
                issues.Add(new PositionIssue
                {
                    IssueType = "NEXT_OPERATION_NO_STAGE",
                    Level = PositionIssueLevel.WARN,
                    Description = $"无法确定执行起点Stage: PositionType={position.PositionType}",
                    ProductionInstructionNo = input.ProductionInstructionNo,
                    AffectedQuantity = position.Quantity
                });
                continue;
            }

            // 按Operation进度拆分切片
            if (!isUnlocated && input.OperationProgress?.Count > 0)
            {
                var operationSlices = SplitByOperationProgress(
                    input, position, startStageCode, issues);
                contexts.AddRange(operationSlices);
            }
            else
            {
                // 无Operation进度数据或UNLOCATED，整体作为一个切片
                contexts.Add(CreateNextOperationContext(
                    input, position, startStageCode, null, isUnlocated));
            }
        }

        return contexts;
    }

    /// <summary>
    /// 按Operation进度拆分PositionSlice
    ///
    /// 示例：
    ///   Position: 1000件 at Stage "加工"
    ///   NC (seq=1): GoodQty = 800
    ///   挤丝 (seq=2): GoodQty = 0
    ///   → 200件 StartOperation = NC（未完成NC）
    ///   → 800件 StartOperation = 挤丝（已完成NC）
    /// </summary>
    private List<NextOperationContextDto> SplitByOperationProgress(
        ProductionInstructionPositionInput input,
        PositionSlice position,
        string stageCode,
        List<PositionIssue> issues)
    {
        var contexts = new List<NextOperationContextDto>();

        // ── 2026-11-26 D05-C13 P1 修正：区分「累计切片 vs 未完工切片」──
        // 累计切片（SourceKey==null，StageProgress 累计差分量）＝本 Stage 已完工、未收讫/待下游的量；
        //   其"下一工序"不是本 Stage 拓扑前沿（它已通过本 Stage 全部工序），若走前沿差分会被误排回已过工序。
        //   整段按 Stage 级给出 StartOperationCode=null（Stage 已完成，仅剩收讫/下游衔接；39-0 §四.3、06/07「必要时才填」）。
        // 未完工切片（SourceKey=FIRST_STAGE_RESIDUAL / FIRST_STAGE_FALLBACK）才走下面的前沿＋下游残差差分。
        // 判别可靠：2号位 §9.6 装配的两处 `StageProgressFact.SnapshotId` 均恒为 null ⇒ 累计切片 SourceKey 恒 null。
        if (string.IsNullOrEmpty(position.SourceKey))
        {
            contexts.Add(CreateNextOperationContext(input, position, stageCode, null, false));
            return contexts;
        }

        // 39-0 裁决 §四/§八：退出 OrderBy(OperationSequence)，改用三档降级判定
        var operations = input.OperationProgress
            .Where(op => op.StageCode == stageCode)
            .ToList();

        if (operations.Count == 0)
        {
            // 该Stage无Operation进度数据，整体作为一个切片
            contexts.Add(CreateNextOperationContext(
                input, position, stageCode, null, false));
            return contexts;
        }

        // ── 2026-12-04 A1-a：行级 ResolvedPathId 消费过滤（2号位 r14695 装载填值；本方法只在内存
        //    收窄"跑前沿用的那一份路由视图"，**不缩 input**——C 桶 01:1282「保留全部候选」不受影响）──
        //   单值 ⇒ 节点/边按 PathId 收窄后再跑 前沿/形态②/直接后继，消除「同文本多 Path 同名工序」AMBIGUOUS；
        //   全 null（组装行 / 旧 Run 无 TechProcessNum）⇒ 路由原样，代码路径与现状逐字一致；
        //   多值（同 Stage 多工单解析出不同 Path）⇒ 记 Issue 后**原样跑、不抹平**（2号位 12-04《A1-a 接受》§二.3）；
        //   有值但该 Path 在本 Stage 无行 ⇒ Fail Closed：记 Issue、Stage 级起点 null，
        //   **不退回「含全部 Path 再按名字猜」旧路径**（2号位 12-04《A1-a 接受》§二末行）。
        IReadOnlyList<RoutingOperationFact> routingOps = input.RoutingOperations;
        IReadOnlyList<RoutingDependencyFact> routingDeps = input.RoutingDependencies;
        var resolvedPaths = operations
            .Select(op => op.ResolvedPathId)
            .Where(p => p.HasValue)
            .Select(p => p!.Value)
            .Distinct()
            .ToList();
        if (resolvedPaths.Count > 1)
        {
            issues.Add(new PositionIssue
            {
                IssueType = "RESOLVED_PATHID_MULTI",
                Level = PositionIssueLevel.WARN,
                Description = $"Stage {stageCode}: 本 Stage 报工行解析出 {resolvedPaths.Count} 个不同 PathId（{string.Join("/", resolvedPaths)}）——多工单各自解析合法（2号位 §二.3），切片级不抹平，按现状路径运行",
                ProductionInstructionNo = input.ProductionInstructionNo,
                StageCode = stageCode,
                AffectedQuantity = position.Quantity
            });
        }
        else if (resolvedPaths.Count == 1)
        {
            var onlyPathId = resolvedPaths[0];
            routingOps = input.RoutingOperations.Where(o => o.PathId == onlyPathId).ToList();
            routingDeps = input.RoutingDependencies.Where(d => d.PathId == onlyPathId).ToList();
            if (!routingOps.Any(o => o.StageCode == stageCode))
            {
                // 「路径在（物料级存在性已由 2号位 用完整路由判过）、部门过滤后无行」等无匹配形态 ⇒ Fail Closed
                issues.Add(new PositionIssue
                {
                    IssueType = "RESOLVED_PATHID_NO_MATCH",
                    Level = PositionIssueLevel.WARN,
                    Description = $"Stage {stageCode}: ResolvedPathId={onlyPathId} 在部门过滤后的输入路由中没有该 Stage 的行；按无匹配 Fail Closed，起点=Stage 级 null，不猜码",
                    ProductionInstructionNo = input.ProductionInstructionNo,
                    StageCode = stageCode,
                    AffectedQuantity = position.Quantity
                });
                contexts.Add(CreateNextOperationContext(
                    input, position, stageCode, null, false, position.Quantity,
                    "RESOLVED_PATHID_NO_MATCH",
                    $"Stage {stageCode}: PathId={onlyPathId} 无匹配路由行，起点按 Stage 级保留"));
                return contexts;
            }
        }

        // 优先：DAG 拓扑前沿（Routing 数据可用时，39-0 §二/§五；2026-12-04 A1-a：用收窄后的路由）
        if (routingDeps.Count > 0)
        {
            var frontier = FindTopologicalFrontierList(
                routingOps, routingDeps, operations, stageCode);

            if (frontier.Count == 1)
            {
                // ── 2026-11-26 D05-C13 修正（冻结 Pegging §2「对该剩余数量给出下一工序」）──
                // 前沿分量 = 该工序自身剩余（不是整段 Position 量）；
                // 未被前沿剩余覆盖的残差 = 已过前沿、下一道未报工的下游份额 ⇒ 按路由后继（唯一才给，不猜）
                // 单独成片；无唯一后继 ⇒ StartOperationCode=NULL + NEXT_OPERATION_AMBIGUOUS（39-0 §四.2/§五）。
                var f = frontier[0];
                var progressOp = operations.FirstOrDefault(op =>
                    string.Equals(op.OperationName, f.OpName, StringComparison.Ordinal));
                var frontierQty = Math.Min(progressOp?.RemainingQty ?? position.Quantity, position.Quantity);
                if (frontierQty < 0m) frontierQty = 0m;

                if (frontierQty > 0.0001m)
                {
                    contexts.Add(CreateNextOperationContext(
                        input, position, stageCode, f.OpName, false, frontierQty));
                }

                var residual = position.Quantity - frontierQty;
                if (residual > 0.0001m)
                {
                    var (nextCode, nextName, succAmbiguous) =
                        ResolveImmediateSuccessorFromRouting(routingOps, routingDeps, stageCode, f.OpCode, operations);
                    if (!succAmbiguous && nextName != null)
                    {
                        contexts.Add(CreateNextOperationContext(
                            input, position, stageCode, nextName, false, residual));
                    }
                    else if (succAmbiguous)
                    {
                        // 多后继（并行分叉）→ AMBIGUOUS（39-0 §五：不得重新线性化）
                        issues.Add(new PositionIssue
                        {
                            IssueType = "NEXT_OPERATION_AMBIGUOUS",
                            Level = PositionIssueLevel.WARN,
                            Description = $"Stage {stageCode}: 前沿 {f.OpName} 的下游残差{residual}后继多分支，无法唯一定位",
                            ProductionInstructionNo = input.ProductionInstructionNo,
                            StageCode = stageCode,
                            AffectedQuantity = residual
                        });
                        contexts.Add(CreateNextOperationContext(
                            input, position, stageCode, null, false, residual,
                            "NEXT_OPERATION_AMBIGUOUS",
                            $"Stage {stageCode}: 前沿 {f.OpName} 下游残差后继多分支"));
                    }
                    else
                    {
                        // 无直接后继（前沿是末工序，残差属"过末道未收讫"，本 Stage 已无下一工序可指）
                        // 2026-11-26 P2：与「多后继」区分，独立记 NEXT_OPERATION_NO_SUCCESSOR
                        issues.Add(new PositionIssue
                        {
                            IssueType = "NEXT_OPERATION_NO_SUCCESSOR",
                            Level = PositionIssueLevel.WARN,
                            Description = $"Stage {stageCode}: 前沿 {f.OpName} 的下游残差{residual}无直接路由后继（末工序），Stage 内无下一工序",
                            ProductionInstructionNo = input.ProductionInstructionNo,
                            StageCode = stageCode,
                            AffectedQuantity = residual
                        });
                        contexts.Add(CreateNextOperationContext(
                            input, position, stageCode, null, false, residual,
                            "NEXT_OPERATION_NO_SUCCESSOR",
                            $"Stage {stageCode}: 前沿 {f.OpName} 下游残差无后继"));
                    }
                }
                return contexts;
            }

            if (frontier.Count > 1)
            {
                // DAG 多前沿（并行分支）→ AMBIGUOUS（39-0 §五：不得重新线性化）
                issues.Add(new PositionIssue
                {
                    IssueType = "NEXT_OPERATION_AMBIGUOUS",
                    Level = PositionIssueLevel.WARN,
                    Description = $"Stage {stageCode}: DAG拓扑前沿{frontier.Count}个并行分支, 无法唯一定位",
                    ProductionInstructionNo = input.ProductionInstructionNo,
                    StageCode = stageCode,
                    AffectedQuantity = position.Quantity
                });
                contexts.Add(CreateNextOperationContext(
                    input, position, stageCode, null, false, position.Quantity,
                    "NEXT_OPERATION_AMBIGUOUS",
                    $"Stage {stageCode}: DAG {frontier.Count}个并行分支"));
                return contexts;
            }

            // 前沿为空 ⇒ 形态②：后道工序在 MES 无行时从 Routing 推「前驱全完工、自身未完工/无行」的工序
            // （与既存执行上下文同口径；2026-11-26 修正：此前形态② 只装在既存执行上下文，NextContext 直接给 null）
            var (form2Code, form2Name, form2Ambiguous) = ResolveNextOperationFromRouting(routingOps, routingDeps, stageCode, operations);
            if (form2Ambiguous)
            {
                issues.Add(new PositionIssue
                {
                    IssueType = "NEXT_OPERATION_AMBIGUOUS",
                    Level = PositionIssueLevel.WARN,
                    Description = $"Stage {stageCode}: 路由后继多个并行分支，无法唯一定位执行起点",
                    ProductionInstructionNo = input.ProductionInstructionNo,
                    StageCode = stageCode,
                    AffectedQuantity = position.Quantity
                });
                contexts.Add(CreateNextOperationContext(
                    input, position, stageCode, null, false, position.Quantity,
                    "NEXT_OPERATION_AMBIGUOUS",
                    $"Stage {stageCode}: 路由后继多分支"));
            }
            else if (form2Name == null)
            {
                // 前沿为空且路由无「前驱全完工、自身未完工/无行」的后道 ⇒ 末道真空（本 Stage 已无下一工序）
                // 2026-11-26 P3：数量保留、起点 null，但不再静默——补 WARN（NEXT_OPERATION_NO_SUCCESSOR）
                issues.Add(new PositionIssue
                {
                    IssueType = "NEXT_OPERATION_NO_SUCCESSOR",
                    Level = PositionIssueLevel.WARN,
                    Description = $"Stage {stageCode}: 前沿为空且路由无后继工序（末道真空），位置量{position.Quantity}按 Stage 级保留、起点为 null",
                    ProductionInstructionNo = input.ProductionInstructionNo,
                    StageCode = stageCode,
                    AffectedQuantity = position.Quantity
                });
                contexts.Add(CreateNextOperationContext(
                    input, position, stageCode, null, false, position.Quantity,
                    "NEXT_OPERATION_NO_SUCCESSOR",
                    $"Stage {stageCode}: 末道真空，无后继工序"));
            }
            else
            {
                contexts.Add(CreateNextOperationContext(
                    input, position, stageCode, form2Name, false, position.Quantity));
            }
            return contexts;
        }

        // 备用：中间态三档降级（无 Routing 数据或 DAG 无结果时）
        var remainingOps = operations.Where(op => op.RemainingQty > 0).ToList();

        if (remainingOps.Count == 0)
        {
            // 全部完成，整体作为一个切片（无 StartOperationCode）
            contexts.Add(CreateNextOperationContext(
                input, position, stageCode, null, false));
            return contexts;
        }

        if (remainingOps.Count == 1)
        {
            // 唯一一道有剩余的工序 → 唯一 frontier
            contexts.Add(CreateNextOperationContext(
                input, position, stageCode, remainingOps[0].OperationName, false, position.Quantity));
            return contexts;
        }

        // 多道工序有剩余 → 检查已开工未完成的 frontier 候选（GoodQty > 0）
        var frontierCandidates = remainingOps.Where(op => op.GoodQty > 0).ToList();

        if (frontierCandidates.Count == 1)
        {
            // 唯一一个已开工未完成 → 当前执行前沿
            contexts.Add(CreateNextOperationContext(
                input, position, stageCode, frontierCandidates[0].OperationName, false, position.Quantity));
            return contexts;
        }

        // 无法唯一确定 frontier → NEXT_OPERATION_AMBIGUOUS，降级到 Stage 级
        // 39-0 §四.2 / §五：不得重新线性化
        issues.Add(new PositionIssue
        {
            IssueType = "NEXT_OPERATION_AMBIGUOUS",
            Level = PositionIssueLevel.WARN,
            Description = $"Stage {stageCode} 有 {remainingOps.Count} 道未完成工序, {frontierCandidates.Count} 道已开工, 无法唯一定位执行前沿",
            ProductionInstructionNo = input.ProductionInstructionNo,
            StageCode = stageCode,
            AffectedQuantity = position.Quantity
        });

        contexts.Add(CreateNextOperationContext(
            input, position, stageCode, null, false, position.Quantity,
            "NEXT_OPERATION_AMBIGUOUS",
            $"Stage {stageCode}: {remainingOps.Count}道未完成, {frontierCandidates.Count}道已开工"));

        return contexts;
    }

    /// <summary>
    /// 创建NextOperationContextDto
    /// </summary>
    private NextOperationContextDto CreateNextOperationContext(
        ProductionInstructionPositionInput input,
        PositionSlice position,
        string startStageCode,
        string? startOperationCode,
        bool isUnlocated,
        decimal? sliceQty = null,
        string? issueCode = null,
        string? issueMessage = null)
    {
        return new NextOperationContextDto
        {
            ProductionInstructionNo = input.ProductionInstructionNo,
            MaterialId = input.MaterialId,
            MaterialCode = input.MaterialCode,
            FactoryId = input.FactoryId,
            FactoryCode = input.FactoryCode,
            PositionType = position.PositionType.ToString(),
            SliceQty = sliceQty ?? position.Quantity,
            StartStageCode = startStageCode,
            StartOperationCode = startOperationCode,
            RoutingKey = null,
            IsUnlocated = isUnlocated,
            DataCutoffTime = DateTime.UtcNow,
            SourcePositionId = null,
            IssueCode = issueCode ?? (isUnlocated ? "UNLOCATED_CONSERVATIVE" : null),
            IssueMessage = issueMessage ?? (isUnlocated ? "UNLOCATED位置，按保守规则返回最早Stage" : null)
        };
    }

    /// <summary>
    /// 获取最早可信Stage（UNLOCATED保守规则）
    ///
    /// 规则：
    /// - 从StagePath中找到第一个"无法证明一定完成"的Stage
    /// - 如果完全没有可靠位置证据，回退到StagePath的第一个Stage
    /// </summary>
    private string GetEarliestStage(ProductionInstructionPositionInput input, List<PositionIssue> issues)
    {
        // 优先使用StagePath中的起始Stage
        var startStage = input.StagePath
            .Where(sp => sp.IsStartStage)
            .FirstOrDefault();

        if (startStage != null)
            return startStage.StageCode;

        // 如果没有标记IsStartStage，使用StageSequence最小的
        var earliestStage = input.StagePath
            .OrderBy(sp => sp.StageSequence)
            .FirstOrDefault();

        if (earliestStage != null)
            return earliestStage.StageCode;

        // 如果StagePath为空，返回空字符串（由2号位处理）
        issues.Add(new PositionIssue
        {
            IssueType = "NO_STAGE_PATH",
            Level = PositionIssueLevel.ERROR,
            Description = "UNLOCATED但无StagePath信息，无法确定保守执行起点",
            ProductionInstructionNo = input.ProductionInstructionNo
        });

        return string.Empty;
    }

    // ========================================================================
    // DAG 拓扑前沿判定（39-0 §二/§五，S9）
    // ========================================================================

    /// <summary>
    /// 基于 Routing DAG 拓扑前沿判定 StartOperationCode（39-0 §二/§五）
    ///
    /// 拓扑前沿 = 已开工未完成（GoodQty > 0 且 RemainingQty > 0）且前驱全部完成的操作节点
    /// - 唯一前沿 → 可确定 StartOperationCode
    /// - 多个前沿 → 并行分支 → AMBIGUOUS（不得重新线性化，39-0 §五）
    /// - 零前沿 → 无 Routing 数据或无匹配
    ///
    /// 匹配规则：OperationProgressFact.OperationName ↔ RoutingOperationFact.OperationName（V1 主字段）
    /// </summary>
    private static (string? startOperationCode, int frontierCount, bool isAmbiguous) FindTopologicalFrontier(
        IReadOnlyList<RoutingOperationFact> routingOps,
        IReadOnlyList<RoutingDependencyFact> routingDeps,
        IReadOnlyList<OperationProgressFact> operationProgress,
        string stageCode)
    {
        var frontier = FindTopologicalFrontierList(routingOps, routingDeps, operationProgress, stageCode);

        if (frontier.Count == 1)
            return (frontier[0].OpName, 1, false);
        if (frontier.Count > 1)
            return (null, frontier.Count, true); // AMBIGUOUS（多前沿，调用方自行决定是否多 Slice）
        return (null, 0, false); // 前沿未找到或无已开工未完成
    }

    /// <summary>
    /// 返回当前 Stage 的拓扑前沿列表（已开工未完成且前驱全部完成的操作节点）。
    /// 多前沿 = 并行分支（39-0 §五：不得重新线性化），由调用方决定「各开一个 Slice」还是「AMBIGUOUS 降级」。
    /// 返回元素为 (OpCode=APS Routing.OperationCode, OpName=OperationName)。
    /// </summary>
    private static List<(string OpCode, string OpName)> FindTopologicalFrontierList(
        IReadOnlyList<RoutingOperationFact> routingOps,
        IReadOnlyList<RoutingDependencyFact> routingDeps,
        IReadOnlyList<OperationProgressFact> operationProgress,
        string stageCode)
    {
        // 1. 过滤到当前 Stage 的路由节点
        var stageOps = routingOps.Where(op => op.StageCode == stageCode).ToList();
        if (stageOps.Count == 0)
            return new List<(string OpCode, string OpName)>();

        // 2. 构建前驱映射（仅 Stage 内边）
        var opCodes = new HashSet<string>(stageOps.Select(op => op.OperationCode), StringComparer.Ordinal);
        var predecessors = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var op in stageOps)
            predecessors[op.OperationCode] = new List<string>();

        foreach (var dep in routingDeps)
        {
            if (opCodes.Contains(dep.FromOperationCode) && opCodes.Contains(dep.ToOperationCode))
                predecessors[dep.ToOperationCode].Add(dep.FromOperationCode);
        }

        // 3. 匹配 OperationProgress → RoutingOperation（按 OperationName，V1 主字段）
        var stageProgress = operationProgress.Where(p => p.StageCode == stageCode).ToList();
        var completedCodes = new HashSet<string>(StringComparer.Ordinal);
        var remainingCandidates = new List<(string OpCode, string OpName)>();

        foreach (var progress in stageProgress)
        {
            var matchedOp = stageOps.FirstOrDefault(r =>
                string.Equals(r.OperationName, progress.OperationName, StringComparison.Ordinal));

            if (matchedOp == null)
                continue; // 无法映射到 Routing 节点，跳过

            if (progress.RemainingQty <= 0)
                completedCodes.Add(matchedOp.OperationCode);
            else if (progress.GoodQty > 0)
                remainingCandidates.Add((matchedOp.OperationCode, matchedOp.OperationName));
            // GoodQty = 0 且 RemainingQty > 0 → 未开工，不是 frontier 候选
        }

        if (remainingCandidates.Count == 0)
            return new List<(string OpCode, string OpName)>(); // 无已开工未完成的工序

        // 4. 拓扑前沿：候选节点的前驱全部完成
        var frontier = new List<(string OpCode, string OpName)>();
        foreach (var candidate in remainingCandidates)
        {
            var preds = predecessors[candidate.OpCode];
            if (preds.All(p => completedCodes.Contains(p)))
                frontier.Add(candidate);
        }

        return frontier;
    }

    /// <summary>
    /// 形态② 起点推导：后道工序在 MES 快照**无行**（该 Stage 的 MES 行全部完工 / 无行 ⇒ remainingOps.Count==0）时，
    /// 从 Routing DAG 推「前驱全部完工、自身未完工/无行」的工序。
    ///
    /// 背景：此时 DAG 拓扑前沿（只认"已开工"候选）为空、MES 侧也拿不到后道工序名，
    ///       但 Routing 数据在手，可由 DAG 拓扑推出"下一个该做的工序"。
    ///
    /// 规则（与 2号位 约定）：
    /// - 唯一候选 → 返回 (码, 名)；
    /// - 多候选（并行分支）→ `Ambiguous=true`，调用方**不得静默取首条**；
    /// - 零候选（所有工序已完工 = 末工序真空）/ 无路由节点 → (null, null, false)。
    ///
    /// ⚠️ 仅应在有 Routing（`routingDeps.Count > 0`）时调用；无 Routing 保持原样（不推）。
    /// 2026-12-04 A1-a：形参改为路由列表（调用方传入按 ResolvedPathId 收窄后的视图，本方法本身不感知 PathId）。
    /// </summary>
    private static (string? OpCode, string? OpName, bool Ambiguous) ResolveNextOperationFromRouting(
        IReadOnlyList<RoutingOperationFact> routingOps,
        IReadOnlyList<RoutingDependencyFact> routingDeps,
        string? stageCode,
        IReadOnlyList<OperationProgressFact> stageRows)
    {
        if (string.IsNullOrEmpty(stageCode))
            return (null, null, false);

        var stageOps = routingOps.Where(op => op.StageCode == stageCode).ToList();
        if (stageOps.Count == 0)
            return (null, null, false);

        var opCodes = new HashSet<string>(stageOps.Select(op => op.OperationCode), StringComparer.Ordinal);
        var predecessors = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var op in stageOps)
            predecessors[op.OperationCode] = new List<string>();
        foreach (var dep in routingDeps)
            if (opCodes.Contains(dep.FromOperationCode) && opCodes.Contains(dep.ToOperationCode))
                predecessors[dep.ToOperationCode].Add(dep.FromOperationCode);

        // 已完工集：MES 行 RemainingQty<=0 的工序（按 OperationName 匹配路由节点）
        var completed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in stageRows)
        {
            var matched = stageOps.FirstOrDefault(r =>
                string.Equals(r.OperationName, row.OperationName, StringComparison.Ordinal));
            if (matched == null)
                continue;
            if (row.RemainingQty <= 0)
                completed.Add(matched.OperationCode);
        }

        // 候选 = 非已完工 且 前驱全部已完工（含 MES 无行、尚未开工的工序）
        var candidates = stageOps
            .Where(op => !completed.Contains(op.OperationCode))
            .Where(op => predecessors[op.OperationCode].All(p => completed.Contains(p)))
            .ToList();

        if (candidates.Count == 1)
            return (candidates[0].OperationCode, candidates[0].OperationName, false);
        if (candidates.Count > 1)
            return (null, null, true);
        return (null, null, false); // 零候选：末工序真空
    }

    /// <summary>
    /// 解析指定工序的**直接路由后继**（同 Stage 内，唯一才返回；不猜）。
    ///
    /// 用途（2026-11-26 D05-C13 修正）：前沿工序之后的残差份额（已过前沿、尚未到达的下游份额）
    /// 应归「下一道未完工工序」；仅当直接后继唯一且未完工时给出，多后继/无后继 ⇒ (null, null, ambiguous/真空)。
    /// 与 <see cref="ResolveNextOperationFromRouting"/>（按完成集推首个可开工节点）不同：
    /// 本方法只认 **fromOpCode 的直接出边**，避免跨工序跳跃改变归属。
    /// </summary>
    private static (string? OpCode, string? OpName, bool Ambiguous) ResolveImmediateSuccessorFromRouting(
        IReadOnlyList<RoutingOperationFact> routingOps,
        IReadOnlyList<RoutingDependencyFact> routingDeps,
        string stageCode,
        string fromOpCode,
        IReadOnlyList<OperationProgressFact> stageRows)
    {
        var stageOps = routingOps.Where(op => op.StageCode == stageCode).ToList();
        if (stageOps.Count == 0 || string.IsNullOrEmpty(fromOpCode))
            return (null, null, false);

        var opCodes = new HashSet<string>(stageOps.Select(op => op.OperationCode), StringComparer.Ordinal);

        // 已完工集（MES 行 RemainingQty<=0，按 OperationName 匹配）
        var completed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in stageRows)
        {
            var matched = stageOps.FirstOrDefault(r =>
                string.Equals(r.OperationName, row.OperationName, StringComparison.Ordinal));
            if (matched != null && row.RemainingQty <= 0)
                completed.Add(matched.OperationCode);
        }

        var successors = routingDeps
            .Where(d => string.Equals(d.FromOperationCode, fromOpCode, StringComparison.Ordinal)
                        && opCodes.Contains(d.ToOperationCode)
                        && !string.Equals(d.ToOperationCode, fromOpCode, StringComparison.Ordinal)
                        && !completed.Contains(d.ToOperationCode))
            .Select(d => d.ToOperationCode)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (successors.Count == 1)
        {
            var op = stageOps.First(o => string.Equals(o.OperationCode, successors[0], StringComparison.Ordinal));
            return (op.OperationCode, op.OperationName, false);
        }
        if (successors.Count > 1)
            return (null, null, true); // 多后继：不猜
        return (null, null, false);     // 无后继（末工序/边缺失）
    }

    // ========================================================================
    // 第九步：标准化既存MES执行上下文（v1.4 §8.5 跨版本连续性）
    // ========================================================================

    /// <summary>
    /// 构建标准化既存MES执行上下文（ExistingExecutionContext）
    ///
    /// 对每个IN_PROGRESS MES工单，结合：
    /// - 工单快照（MESWorkOrderNo / WorkOrderStatus / DataCutoffTime）
    /// - 工序进度（OperationProgress → StartOperationCode / DerivedRemainingQty / LastReportResourceCode）
    /// - Stage进度（StageProgress → StartStageCode 备用）
    /// - PI Position（确定执行起点 Stage）
    ///
    /// 输出2号位可消费的上下文，用于 Continuation 分桶（非此方法内执行）。
    /// </summary>
    private List<ExistingExecutionContextDto> BuildExistingExecutionContexts(
        ProductionInstructionPositionInput input,
        List<PositionSlice> finalPositions,
        List<PositionIssue> issues)
    {
        var contexts = new List<ExistingExecutionContextDto>();

        // 只为 IN_PROGRESS 工单构建上下文
        var inProgressWorkOrders = input.WorkOrders
            .Where(wo => wo.WorkOrderStatus == "IN_PROGRESS")
            .ToList();

        if (inProgressWorkOrders.Count == 0)
            return contexts;

        // 确定当前 PI 有效执行起点 Stage（从 PI Position 最前 Stage 派生）
        var startStageCode = DetermineEffectiveStartStage(input, finalPositions);

        // 诊断日志（定位 startStageCode 选择）
        var distinctProgressStages = input.OperationProgress.Select(op => op.StageCode).Distinct().ToList();
        _logger.LogDebug(
            "[EECTX-STAGE] PI={Pi}, startStage={Stage}, woCnt={WOCnt}, progressStages=[{Stages}], stagePathCnt={SPCnt}, positionsCnt={PCnt}",
            input.ProductionInstructionNo,
            startStageCode ?? "(null)",
            inProgressWorkOrders.Count,
            string.Join(",", distinctProgressStages),
            input.StagePath.Count,
            finalPositions.Count);

        // 2号位 v2.1 §四：Stage 级 RemainingQty 按工单 PlannedQty 比例拆分的分母
        var totalPlannedQty = inProgressWorkOrders.Sum(w => w.PlannedQty);

        // 诉求2 §四②：ERP 兜底总量 = max(ErpRemainingQty − Σ已定位 Position 量, 0)，不得与已定位重复计
        decimal locatedQty = finalPositions
            .Where(p => p.PositionType != PositionType.UNLOCATED)
            .Sum(p => p.Quantity);
        // [2026-10-25] PI 级 XC 源不可用 ⇒ 抑制 ERP 兜底：未知 XC 份额不得经「剩余 − 已定位」流入 A/B 连续性片
        // （否则已在线边的份额会被当成 IN_PROGRESS 工单还要做 ⇒ 过排）。
        decimal erpFallbackTotal = input.PiXcSourceUnavailable
            ? 0m
            : Math.Max(input.ErpRemainingQty - locatedQty, 0m);
        System.Diagnostics.Debug.Assert(
            erpFallbackTotal >= 0m && erpFallbackTotal <= input.ErpRemainingQty,
            $"[EECTX] PI={input.ProductionInstructionNo}: ERP兜底总量{erpFallbackTotal}越界(ErpRemainingQty={input.ErpRemainingQty})");

        foreach (var wo in inProgressWorkOrders)
        {
            // 39-0 裁决 §四/§八：退出 OrderBy(OperationSequence)，改用三档降级判定
            var operations = input.OperationProgress
                .Where(op => op.MESWorkOrderNo == wo.MESWorkOrderNo
                          && op.StageCode == startStageCode)
                .ToList();

            // 诊断日志（定位红线 DerivedQty>0=1 根因）
            _logger.LogDebug(
                "[EECTX] PI={Pi}, WO={WO}, startStage={Stage}, opsCnt={Cnt}, remainingCnt={RCnt}, inputOpsTotal={Total}",
                input.ProductionInstructionNo,
                wo.MESWorkOrderNo,
                startStageCode ?? "(null)",
                operations.Count,
                operations.Count(op => op.RemainingQty > 0),
                input.OperationProgress.Count);

            // 多 Slice：一个 MES 工单可同时处于多道工序的不同进度（接口 v1.35 §18.3）
            // 先产 Slice 列表，再回填工单级单值字段作兼容投影（N=1 时镜像唯一 Slice）。
            var slices = new List<ExistingExecutionSliceDto>();
            bool hasIssue = string.IsNullOrEmpty(startStageCode);
            string? issueDesc = hasIssue ? "无法确定有效执行起点Stage" : null;

            if (operations.Count > 0)
            {
                // 优先：DAG 拓扑前沿（Routing 数据可用时，39-0 §二/§五）
                if (input.RoutingDependencies.Count > 0)
                {
                    var frontier = FindTopologicalFrontierList(
                        input.RoutingOperations, input.RoutingDependencies, operations, startStageCode);

                    if (frontier.Count > 0)
                    {
                        foreach (var f in frontier)
                        {
                            var progressOp = operations.FirstOrDefault(op =>
                                string.Equals(op.OperationName, f.OpName, StringComparison.Ordinal));
                            if (progressOp == null)
                                continue;
                            slices.Add(new ExistingExecutionSliceDto
                            {
                                StartStageCode = startStageCode,
                                StartOperationCode = f.OpCode,
                                StartOperationName = f.OpName,
                                SliceQty = progressOp.RemainingQty,
                                LastReportResourceCode = progressOp.LastReportResourceCode
                            });
                        }

                        // ── 2026-11-26 D05-C13 修正：下游残差片 ──
                        // 单前沿时，WA 分配的份额可能大于前沿工序自身剩余（差额＝已过前沿、下一道未完成的份额）。
                        // 该差额按「直接路由后继（唯一才给）」补一片连续份额，避免被 2号位 当 FREE 并沿用前沿起点而重排前沿工序。
                        if (frontier.Count == 1)
                        {
                            var stageFactR = input.StageProgress
                                .Where(sp => sp.StageCode == startStageCode)
                                .FirstOrDefault();
                            var stageSliceQtyR = AllocateStageRemaining(
                                stageFactR, wo, totalPlannedQty, inProgressWorkOrders.Count, erpFallbackTotal);
                            var allocated = slices.Sum(s => s.SliceQty);
                            var residualR = stageSliceQtyR - allocated;
                            if (residualR > 0.0001m)
                            {
                                var (cR, nR, ambR) =
                                    ResolveImmediateSuccessorFromRouting(input.RoutingOperations, input.RoutingDependencies, startStageCode, frontier[0].OpCode, operations);
                                slices.Add(new ExistingExecutionSliceDto
                                {
                                    StartStageCode = startStageCode,
                                    StartOperationCode = ambR ? null : cR,
                                    StartOperationName = ambR ? null : nR,
                                    SliceQty = residualR,
                                    LastReportResourceCode = null,
                                    // 2026-11-26 P2：多后继=AMBIGUOUS；无直接后继（末工序）=NO_SUCCESSOR，两语义分列
                                    IssueCode = ambR ? "NEXT_OPERATION_AMBIGUOUS" : (nR == null ? "NEXT_OPERATION_NO_SUCCESSOR" : null)
                                });
                                if (ambR || nR == null)
                                {
                                    hasIssue = true;
                                    issueDesc = ambR
                                        ? $"Stage {startStageCode}: 前沿 {frontier[0].OpName} 下游残差{residualR}后继多分支，无法唯一定位"
                                        : $"Stage {startStageCode}: 前沿 {frontier[0].OpName} 下游残差{residualR}无直接路由后继（末工序）";
                                }
                            }
                        }
                    }
                    else
                    {
                        // DAG 无结果（无匹配/前驱条件不满足）→ 降级到中间态
                        slices = BuildIntermediateSlices(operations, startStageCode, input, wo, totalPlannedQty, inProgressWorkOrders.Count, erpFallbackTotal, ref hasIssue, ref issueDesc);
                    }
                }
                else
                {
                    // 无 Routing 数据 → 中间态
                    slices = BuildIntermediateSlices(operations, startStageCode, input, wo, totalPlannedQty, inProgressWorkOrders.Count, erpFallbackTotal, ref hasIssue, ref issueDesc);
                }
            }
            else
            {
                // 无该工单工序进度数据 → 有 Routing 时从 DAG 推起点（形态②），否则 Stage 级兜底
                var stageFact = input.StageProgress
                    .Where(sp => sp.StageCode == startStageCode)
                    .FirstOrDefault();

                string? nextOpCode = null, nextOpName = null;
                if (input.RoutingDependencies.Count > 0)
                {
                    // 2026-12-04 A1-a 注：既存执行上下文（Continuation 片消费链）本轮**不按 ResolvedPathId 过滤**，
                    //   逐字保持现状（Owner 最小改动 + 1号位/2号位消费未会签）；A1-a 只落 NextContext。
                    var (c, n, _) = ResolveNextOperationFromRouting(input.RoutingOperations, input.RoutingDependencies, startStageCode, Array.Empty<OperationProgressFact>());
                    nextOpCode = c;
                    nextOpName = n;
                }

                var stageSliceQty = AllocateStageRemaining(stageFact, wo, totalPlannedQty, inProgressWorkOrders.Count, erpFallbackTotal);
                stageSliceQty = Math.Min(stageSliceQty, wo.PlannedQty);
                stageSliceQty = Math.Max(stageSliceQty, 0);
                slices.Add(new ExistingExecutionSliceDto
                {
                    StartStageCode = startStageCode,
                    StartOperationCode = nextOpCode,
                    StartOperationName = nextOpName,
                    SliceQty = stageSliceQty,
                    LastReportResourceCode = null,
                    IssueCode = stageFact == null ? "UNLOCATED_STAGE" : (hasIssue ? "STAGE_ONLY" : null)
                });
            }

            // 数量上限：各 Slice 不超工单计划数量（Stage 兜底分支已 cap，此处对 DAG/中间态再 cap）
            for (int i = 0; i < slices.Count; i++)
            {
                var s = slices[i];
                var capped = Math.Min(Math.Max(s.SliceQty, 0), wo.PlannedQty);
                if (capped != s.SliceQty)
                    slices[i] = new ExistingExecutionSliceDto
                    {
                        StartStageCode = s.StartStageCode,
                        StartOperationCode = s.StartOperationCode,
                        StartOperationName = s.StartOperationName,
                        SliceQty = capped,
                        LastReportResourceCode = s.LastReportResourceCode,
                        IssueCode = s.IssueCode
                    };
            }

            // 兼容投影：工单级单值字段 = 唯一 Slice 镜像（N=1）；N>1 时为 null + 总量
            var derivedRemainingQty = slices.Sum(s => s.SliceQty);
            var startOperationCode = slices.Count == 1 ? slices[0].StartOperationCode : null;
            var startOperationName = slices.Count == 1 ? slices[0].StartOperationName : null;
            var lastReportResourceCode = slices.Count == 1 ? slices[0].LastReportResourceCode
                : slices.LastOrDefault()?.LastReportResourceCode;

            // 工单级 Routing 定位维度（该工单所有 OperationProgress 行共享 RouteCode / 部门）
            var woProgressRow = input.OperationProgress
                .FirstOrDefault(op => op.MESWorkOrderNo == wo.MESWorkOrderNo);
            var productionDepartmentId = woProgressRow?.ProductionDepartmentId;
            var routeCode = woProgressRow?.RouteCode ?? string.Empty;

            // PathId 按工单 RouteCode 文本在本 PI 的 Routing 集内消歧（2026-10-22，2号位 A/B 路径身份请求）：
            // · RoutingOperationFact 携真实 (RouteCode, PathId)，两侧文本同形态（工序名逗号串，见 OperationProgressFact 头注）；
            //   本输入子集已由 2号位 按 物料+部门 过滤 ⇒ 文本等值匹配天然含部门维度。
            // · **唯一命中才交付**；0 条/多条 ⇒ 留 null + Issue，1号位 维持 Fail Closed —— 绝不猜（Q-3）。
            // · 09-30「PathId 可省」前提失效于 1号位 硬闸（缺 PathId 即不产 Task），改为按 slice 交付真值。
            int? pathId = null;
            if (!string.IsNullOrEmpty(routeCode))
            {
                var pathIds = (input.RoutingOperations ?? Enumerable.Empty<RoutingOperationFact>())
                    .Where(r => r.RouteCode == routeCode)
                    .Select(r => r.PathId)
                    .Distinct()
                    .ToList();
                if (pathIds.Count == 1)
                {
                    pathId = pathIds[0];
                }
                else
                {
                    issues.Add(new PositionIssue
                    {
                        IssueType = pathIds.Count == 0 ? "AB_PATH_ID_NOT_RESOLVED" : "AB_PATH_ID_AMBIGUOUS",
                        Level = pathIds.Count == 0 ? PositionIssueLevel.WARN : PositionIssueLevel.ERROR,
                        Description = pathIds.Count == 0
                            ? $"A/B工单 {wo.MESWorkOrderNo} 的 RouteCode 在本PI路由集内无匹配路径，PathId 留 null（1号位 Fail Closed 为预期）"
                            : $"A/B工单 {wo.MESWorkOrderNo} 的 RouteCode 文本命中 {pathIds.Count} 个 PathId，不择一，PathId 留 null",
                        ProductionInstructionNo = input.ProductionInstructionNo,
                        ContextData = $"MESWorkOrderNo: {wo.MESWorkOrderNo}, PathIds: {string.Join(",", pathIds)}"
                    });
                }
            }

            contexts.Add(new ExistingExecutionContextDto
            {
                ProductionInstructionNo = input.ProductionInstructionNo,
                MaterialCode = wo.MaterialCode,
                MESWorkOrderNo = wo.MESWorkOrderNo,
                WorkOrderStatus = wo.WorkOrderStatus,
                StartStageCode = startStageCode,
                StartOperationCode = startOperationCode,
                StartOperationName = startOperationName,
                ProductionDepartmentId = productionDepartmentId,
                RouteCode = routeCode,
                PathId = pathId,
                DerivedRemainingQty = derivedRemainingQty,
                LastReportResourceCode = lastReportResourceCode,
                DataCutoffTime = wo.DataCutoffTime,
                Slices = slices,
                HasIssue = hasIssue,
                IssueDescription = issueDesc
            });
        }

        return contexts;
    }

    /// <summary>
    /// 中间态多 Slice 构建（无 Routing 数据或 DAG 无结果时，39-0 三档降级的多 Slice 版）。
    ///
    /// 规则（沿 39-0 §四/§五，退出 OrderBy(OperationSequence)）：
    /// - 无剩余工序 → Stage 级兜底，产 1 个 Slice（StartOperationCode=null，Stage 比例拆分）
    /// - 唯一剩工序 → 1 个 Slice（StartOperationCode=该工序名，后续由 2号位 反查号，见 v1.7）
    /// - 多剩工序但唯一已开工 → 1 个 Slice（该已开工候选）
    /// - 多剩且多已开工 → 每道已开工未完成各产一个 Slice（并行各带各的剩余），不再静默 AMBIGUOUS 丢量
    ///   （这正是多 Slice 的真实来源；若仍无法唯一定位则降级为单个 null Slice + Issue）
    /// </summary>
    private List<ExistingExecutionSliceDto> BuildIntermediateSlices(
        IReadOnlyList<OperationProgressFact> operations,
        string? startStageCode,
        ProductionInstructionPositionInput input,
        WorkOrderSnapshotFact wo,
        decimal totalPlannedQty,
        int workOrderCount,
        decimal erpFallbackTotal,
        ref bool hasIssue,
        ref string? issueDesc)
    {
        var slices = new List<ExistingExecutionSliceDto>();
        var remainingOps = operations.Where(op => op.RemainingQty > 0).ToList();

        // 诉求1 恢复的范围界定：只有存在 APS Routing 时，工序名才有反查意义（"有 Routing、前沿为空"形态）。
        // 无 Routing（RoutingDependencies==0）= 无 APS 路由可反查的 StageLeadTimeParam 降级域 ⇒ 不吐名、保持原样。
        bool emitOperationName = input.RoutingDependencies.Count > 0;

        if (remainingOps.Count == 0)
        {
            // 工序层全部完成 / 后道无行，但 Stage 层可能仍有剩余 → Stage 级兜底
            var stageFact = input.StageProgress
                .Where(sp => sp.StageCode == startStageCode)
                .FirstOrDefault();

            // 形态②：有 Routing 时从 DAG 推后道起点（后道在 MES 快照无行，5号位 无 MES 事实可给）
            string? nextOpCode = null, nextOpName = null, fallbackIssue = null;
            if (input.RoutingDependencies.Count > 0)
            {
                var (c, n, ambiguous) = ResolveNextOperationFromRouting(input.RoutingOperations, input.RoutingDependencies, startStageCode, operations);
                if (ambiguous)
                {
                    hasIssue = true;
                    issueDesc = $"NEXT_OPERATION_AMBIGUOUS: Stage {startStageCode} 路由后继多个并行分支，无法唯一定位";
                    fallbackIssue = "NEXT_OPERATION_AMBIGUOUS";
                }
                else
                {
                    nextOpCode = c;
                    nextOpName = n;
                }
            }

            slices.Add(new ExistingExecutionSliceDto
            {
                StartStageCode = startStageCode ?? string.Empty,
                StartOperationCode = nextOpCode,
                StartOperationName = nextOpName,
                SliceQty = AllocateStageRemaining(stageFact, wo, totalPlannedQty, workOrderCount, erpFallbackTotal),
                LastReportResourceCode = operations.LastOrDefault()?.LastReportResourceCode,
                IssueCode = fallbackIssue ?? (stageFact == null ? "UNLOCATED_STAGE" : null)
            });
            return slices;
        }

        if (remainingOps.Count == 1)
        {
            var frontier = remainingOps[0];
            slices.Add(new ExistingExecutionSliceDto
            {
                StartStageCode = startStageCode ?? string.Empty,
                StartOperationCode = null, // 中间态手上只有 OperationName，无 APS 码；由 2号位 按 RouteCode+名 反查（v1.7）
                StartOperationName = emitOperationName ? frontier.OperationName : null, // 诉求1：仅"有 Routing、前沿为空"时吐名供反查
                SliceQty = frontier.RemainingQty,
                LastReportResourceCode = frontier.LastReportResourceCode
            });
            return slices;
        }

        // 多剩工序：已开工未完成候选
        var frontierCandidates = remainingOps.Where(op => op.GoodQty > 0).ToList();

        if (frontierCandidates.Count == 1)
        {
            var frontier = frontierCandidates[0];
            slices.Add(new ExistingExecutionSliceDto
            {
                StartStageCode = startStageCode ?? string.Empty,
                StartOperationCode = null, // 同上，中间态无 APS 码
                StartOperationName = emitOperationName ? frontier.OperationName : null, // 同上，仅"有 Routing"吐名
                SliceQty = frontier.RemainingQty,
                LastReportResourceCode = frontier.LastReportResourceCode
            });
            return slices;
        }

        if (frontierCandidates.Count > 1)
        {
            // 并行已开工未完成 → 各产一个 Slice（多 Slice 真实来源）
            foreach (var f in frontierCandidates)
            {
                slices.Add(new ExistingExecutionSliceDto
                {
                    StartStageCode = startStageCode ?? string.Empty,
                    StartOperationCode = null, // 中间态无 APS 码
                    StartOperationName = emitOperationName ? f.OperationName : null, // 各 Slice 各带各的名（仅"有 Routing"）
                    SliceQty = f.RemainingQty,
                    LastReportResourceCode = f.LastReportResourceCode
                });
            }
            return slices;
        }

        // 无法唯一定位 → NEXT_OPERATION_AMBIGUOUS，降级单个 null Slice
        hasIssue = true;
        issueDesc = $"NEXT_OPERATION_AMBIGUOUS: {remainingOps.Count}道工序有剩余, {frontierCandidates.Count}道已开工, 无法唯一定位执行前沿";
        slices.Add(new ExistingExecutionSliceDto
        {
            StartStageCode = startStageCode ?? string.Empty,
            StartOperationCode = null,
            StartOperationName = null, // 无法唯一定位 → 不传名（避免误导反查）
            SliceQty = remainingOps.Sum(op => op.RemainingQty),
            LastReportResourceCode = frontierCandidates.LastOrDefault()?.LastReportResourceCode
                ?? operations.LastOrDefault()?.LastReportResourceCode,
            IssueCode = "NEXT_OPERATION_AMBIGUOUS"
        });
        return slices;
    }

    /// <summary>
    /// Stage 级 RemainingQty 按工单 PlannedQty 比例拆分（2号位 v2.1 §四 + 诉求2 兜底拆分口径）
    ///
    /// StageProgress.RemainingQty 是 PI 级、工单 1:N；逐工单独立输出时必须拆分，
    /// 否则同 PI 内多工单各取全量会导致 ΣE 超 Stage 剩余。
    ///
    /// 两种「0」不合并（诉求2 §四①）：
    /// - stageFact == null（无该 PI-Stage 行）= 信息缺口 → 走 ERP 兜底（erpFallbackTotal，已扣已定位量）
    /// - stageFact != null && RemainingQty <= 0 = 该 Stage 确实做完 → 判 0 正确，不动
    ///
    /// 分摊规则（诉求2 §四③/④）：
    /// - 兜底总量已在调用侧扣减过已定位 Position 量，故此处直接按工单 PlannedQty 比例分摊
    /// - 向下取整、不放大，保证 ΣE ≤ ErpRemainingQty
    /// - totalPlannedQty > 0 → qty × wo.PlannedQty / totalPlannedQty（先乘后除避免精度损失）
    /// - totalPlannedQty = 0（异常）→ 均分
    ///
    /// 两处调用（「全部完成」分支 + 「无工序数据」分支）共用同一口径，保证混现时 ΣE 闭合。
    /// </summary>
    private static decimal AllocateStageRemaining(
        StageProgressFact? stageFact,
        WorkOrderSnapshotFact wo,
        decimal totalPlannedQty,
        int workOrderCount,
        decimal erpFallbackTotal)
    {
        // 诉求2 §四①：有行且真的做完 → 判 0
        if (stageFact != null && stageFact.RemainingQty <= 0)
            return 0;

        // 诉求2 §四①：无行 = 信息缺口 → ERP 兜底（erpFallbackTotal 已在调用侧扣减已定位量，≤ ErpRemainingQty）
        // 诉求2 §四③：随行有 RemainingQty>0 的工单按 PlannedQty 比例分摊
        decimal qty = stageFact?.RemainingQty ?? erpFallbackTotal;
        bool isErpFallback = stageFact == null;

        if (qty <= 0)
            return 0;

        decimal allocated;
        if (totalPlannedQty > 0)
            allocated = qty * wo.PlannedQty / totalPlannedQty;
        else
            allocated = workOrderCount > 0 ? qty / workOrderCount : 0;

        // 诉求2 §四④：向下取整、不放大（仅兜底分支；有真实 Stage 行时保留原始精度防 ΣE 缩水）
        return isErpFallback ? Math.Floor(allocated) : allocated;
    }

    /// <summary>
    /// 确定当前PI有效执行起点Stage（优先从PI Position最前Stage派生）
    /// </summary>
    private string DetermineEffectiveStartStage(
        ProductionInstructionPositionInput input,
        List<PositionSlice> finalPositions)
    {
        // 优先取 STAGE_WAITING 或 FIRST_STAGE_PENDING 的 StageCode
        var stagePosition = finalPositions
            .Where(p => p.PositionType == PositionType.STAGE_WAITING
                     || p.PositionType == PositionType.FIRST_STAGE_PENDING)
            .OrderBy(p => input.StagePath
                .FirstOrDefault(sp => sp.StageCode == p.StageCode)?.StageSequence ?? int.MaxValue)
            .FirstOrDefault();

        // 诊断日志：定位 C/D 组 startStage 错推根因
        var posSummary = string.Join("; ", finalPositions.Select(p => $"{p.PositionType}@{p.StageCode ?? "null"}"));
        var pathSummary = string.Join("; ", input.StagePath.OrderBy(sp => sp.StageSequence).Select(sp => $"{sp.StageCode}(seq={sp.StageSequence},start={sp.IsStartStage})"));
        _logger.LogDebug(
            "[EECTX-STARTSTAGE] PI={Pi}, stagePos={StagePos}, finalPositions=[{Positions}], stagePath=[{Path}]",
            input.ProductionInstructionNo,
            stagePosition != null ? $"{stagePosition.PositionType}@{stagePosition.StageCode}" : "null",
            posSummary,
            pathSummary);

        if (stagePosition?.StageCode != null)
            return stagePosition.StageCode;

        // 备用：从 StagePath 取第一个
        var fallback = input.StagePath
            .OrderBy(sp => sp.StageSequence)
            .FirstOrDefault()?.StageCode ?? string.Empty;

        _logger.LogDebug("[EECTX-STARTSTAGE] PI={Pi}, fallback={Fallback}", input.ProductionInstructionNo, fallback);

        return fallback;
    }
}
