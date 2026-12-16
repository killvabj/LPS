using System.Reflection;
using LPS.APS.Core.Dto;
using Xunit;

namespace LPS.APS.Tests.Position5.Contracts;

/// <summary>
/// 函码一致性护栏（R3′，11-18 第四次"函说已补、码没落全"之后新增）。
/// 根因复盘：SQL 选列、DTO 无属性 ⇒ Dapper 按属性名静默丢列 ⇒ 响应体键恒不出现；
/// 我方 DB 级预跑对这种"映射层丢列"完全免疫失效。**预跑只能证 DB 有值，证不了返回体带键。**
/// 本测试把「历次知会函承诺过的返回键」钉在类型层——属性缺失=编译期即绿不了、运行期直接红。
/// 规则：以后每封"已落码"函发出前，新增承诺键必须先落进本表（与 4号位 TS 类型逐字对齐 camelCase 后名）。
///
/// ── 缺键语义表（4号位 §四.4 建议采纳，11-18：类型钉键名，本表钉语义——"键在、语义歪"两头都夹）──
/// | 键 | 宿主 | 缺键/null 语义 | 禁 Interpretation |
/// |---|---|---|---|
/// | mesDispatchStatus | A4/A5 行 | 不在下发队列 | ≠「未下发」≠「无需 MES」（Q-a/Q-d） |
/// | dispatchStatus | gantt 行 | 同 mesDispatchStatus（R3″ 键①；统一归 V1.1 窗） | 同上 |
/// | dispatchStatus | mes/status **P11 工序行** | **非空 string——行源即 TaskDispatch，缺键=该行不存在**（与键①②"队列外 Task 缺键"差一拍；行在则值必在）（R3″ 键③，v1.2 抓漏认账） | 同上；三键同源同值域 |
/// | hasPlanningTasks | pool 行 | 新单行缺键=不适用 | ≠「无排产任务」（那是老单 false） |
/// | ownShareQty | 树节点 | 无直接归属记录（组件链常态） | ≠ 0 ≠ 不占资源 |
/// | shareRootCount | 树节点 | 键缺=旧版后端未提供 | 勿拿 0 当"无人共享" |
/// | supplyBatchPresent | trace summary | 未判定（探测失败/空授权） | ≠ false（源批缺） |
/// | setupHours / setupLossRatePct | resource-load | ③未具备数据条件（Solver 产物缺持久列，Q-b） | ≠ 0%、≠"无换型" |
/// | calendarAvailableHours | resource-load 行 | 分母未判定/无合法日历 | 禁按 8h 或全天假设；有值零=OFF 日 |
/// | targetPercent | delivery-kpi | 待 3号位 合同结论（Q-c） | 禁前端写死 95 |
/// | plannedCompletionSource | delivery-kpi | "readmodel_task_max"=我方计算读模型；值变"formal"=2号位列已落库 | 切换须用户可感知 |
/// | commitmentStatus | pool/树 demands | 全史 NULL=写侧未落值（D05-01） | 显示「未提供」，≠「未承诺」 |
/// | isMatched | manual-eta 行 | 未判定（withMatched 未开/探测失败） | ≠ false（未命中） |
/// | reported | mes/status 行 | false=快照无行=未判定 | ≠「零报工」≠「未开工」 |
/// | mesRequirementCategory | mes/status 行 | 恒 null=分类权威未建（Q-a） | 禁由工单号空值反推 |
/// | nodeKey | bom-structure 节点 | 空串=非 OK 态绑定四键不全（不可定位） | ≠Path；不含 WorksetId（易失号，裁决§4.3）；勿以名称/物料码导航 |
/// | mergedDemandKey | bom-structure 节点 | null=不可可靠关联（厂判定缺失/主档无码/键要素缺） | ≠零供给≠无需求；禁物料码反查父需求/厂（甲禁用）；多父边同键=共享账只计一次 |
/// | demandFactoryBasis | bom-structure 节点 | ORDER_FALLBACK/ANCESTOR_INHERITED=继承推定（页面须标注）；NONE=无键 | ≠边自值（EDGE 才是） |
/// | demandFactoryEdgeRaw | bom-structure 节点 | 仅 UNKNOWN_EDGE_VALUE 态非 null | 是原码回显，**非**判定厂，勿当厂用 |
/// | parentEdgeDemandQty | bom-structure 节点 | null＝未提供（无行/该边 Qty 缺/多值冲突/JSON 非法/未回填） | **禁 0、禁结构倍率/需求净量补位、禁按边分摊**（裁决 §五/§六） |
/// | parentEdgeConsumerLpd | bom-structure 节点 | null＝多合法消费或不可判定 | **不取首条**（裁决 §4.2）；≠父件物料码 |
/// | parentEdgeBasis | bom-structure 节点 | null＝未回填；EDGE_REQUIRED 才有量；EDGE_NOT_PROVIDED/A34_NO_ROW/NO_MATCH/EDGE_MULTI_QTY/INVALID_JSON 分态 | 各态均≠"零需求"≠"无供给"；MULTI_QTY 显"多值未裁" |
/// （新键入表时**必须同时登记语义行**，否则该键不得进"已落码"函。）
/// </summary>
public class FrontendContractGuardTests
{
    private static PropertyInfo? Prop(Type t, string name)
        => t.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);

    [Theory]  // N2（r14264）+ R3′（本批）：A4/A5 行承诺键
    [InlineData("ResourceCode")]
    [InlineData("MesDispatchStatus")]
    [InlineData("MesWorkOrderNo")]
    [InlineData("SetupSource")]
    public void TaskListItemDto_HasPromisedKeys(string key)
    {
        Assert.NotNull(Prop(typeof(TaskListItemDto), key));
    }

    [Fact]
    public void TaskListItemDto_FullPromisedKeySet()
    {
        var t = typeof(TaskListItemDto);
        foreach (var key in new[] { "ResourceId", "ResourceCode", "ResourceName",
                                    "ManualSlotId", "ManualSlotCode",
                                    "ProductionDepartmentId", "ProductionDepartmentName",
                                    "MesWorkOrderNo", "MesDispatchStatus", "SetupSource",
                                    "PlannedStartTime", "PlannedEndTime", "Duration",
                                    "StageName", "StageCategoryName" })
        {
            Assert.NotNull(Prop(t, key));
        }
        // A5 详情行=列表行子类（TaskDetailRow 在 Application 内，DTO 侧以 TaskListItemDto 为契约面）
    }

    [Fact]
    public void ExplanationSummaryDto_ObjectTypeCounts_Present()
    {
        // H4（11-21）：objectType 权威计数维度——防止前端回退到"已加载子集"近似。
        Assert.NotNull(Prop(typeof(ExplanationSummaryDto), "ObjectTypeCounts"));
    }

    [Fact]
    public void OrderPoolItemDto_OrderCanonicalId_Present()
    {
        // J1（11-20）：canonical Id 与 [Order].Id 非同一空间——键面钉死，防被"顺手合并"。
        Assert.NotNull(Prop(typeof(OrderPoolItemDto), "OrderCanonicalId"));
    }

    [Fact]
    public void OrderPoolItemDto_HasPlanningTasks_MustBeNullableBool()
    {
        // R2 裁 (a)：非空 bool 会把 SQL 的 NULL 塌成 false（键恒 false≠键省略）——类型钉死。
        var p = Prop(typeof(OrderPoolItemDto), "HasPlanningTasks");
        Assert.NotNull(p);
        Assert.Equal(typeof(bool?), p!.PropertyType);
    }

    [Fact]
    public void OrderTreeNodeDto_SevenProjectionColumns()
    {
        // R1（11-18 认账补齐）：树节点三组七列与 A4 行逐字同命名。
        var t = typeof(OrderTreeNodeDto);
        foreach (var key in new[] { "ProductionDepartmentId", "ProductionDepartmentName",
                                    "ResourceId", "ResourceCode", "ResourceName",
                                    "ManualSlotId", "ManualSlotCode",
                                    "OwnShareQty", "ShareRootCount" })
        {
            Assert.NotNull(Prop(t, key));
        }
    }

    [Fact]
    public void ResourceLoadRowDto_PromisedKeys()
    {
        // A6（r14239）：知会函承诺的负荷率键面。
        var t = typeof(ResourceLoadRowDto);
        foreach (var key in new[] { "ScheduledHours", "CalendarAvailableHours", "CalendarSource",
                                    "CalendarLoadRatePct", "Fixed16LoadRatePct", "SetupLossRatePct",
                                    "NotApplicableReason", "ProductionDepartmentId", "DepartmentCode", "DepartmentName" })
        {
            Assert.NotNull(Prop(t, key));
        }
        // 顶层位：SetupHoursAvailable 为"全表统一 false=③未具备数据条件"的显式位（存在即可，值归联测）
        Assert.NotNull(Prop(typeof(ResourceLoadResultDto), "SetupHoursAvailable"));
    }

    [Fact]
    public void PeggingTraceSummaryDto_BatchFlag_ThreeState()
    {
        // Q3（r14240/41）：三态布尔必须可空（null=未判定，禁塌 bool）。
        Assert.Equal(typeof(bool?), Prop(typeof(PeggingTraceSummaryDto), "SupplyBatchPresent")!.PropertyType);
    }

    [Fact]
    public void MesStatusBatchRowDto_ThreeLayerKeys()
    {
        // B6（r14259）：三层状态分列的键面承诺。
        var t = typeof(MesStatusBatchRowDto);
        foreach (var key in new[] { "CreatedCount", "PendingCount", "FailedCount", "OtherCount",
                                    "WorkOrderStatus", "WorkOrderStatusMixed", "Reported",
                                    "GoodQty", "RemainingQty", "LastReportTime", "BatchQty",
                                    "MesRequirementCategory" })
        {
            Assert.NotNull(Prop(t, key));
        }
    }

    [Fact]
    public void DeliveryKpiRowDto_CaliberKeys()
    {
        // B2（r14250）：KPI 行六数＋顶层三件口径位。
        var r = typeof(DeliveryKpiRowDto);
        foreach (var key in new[] { "TotalOrders", "OnTimeOrders", "LateOrders", "UndeterminedOrders",
                                    "OnTimeRatePct", "LateRatePct", "MaterialType" })
        {
            Assert.NotNull(Prop(r, key));
        }
        // A7（11-21）：三均值键面（候选公式，0号位 确认前页面不显数字——键在即证明投影到位）。
        foreach (var avgKey in new[] { "AvgCustomerExpectDays", "AvgApsLeadDays", "AvgDelayDays" })
        {
            Assert.NotNull(Prop(typeof(DeliveryKpiResultDto), avgKey));
        }
        var t = typeof(DeliveryKpiResultDto);
        Assert.NotNull(Prop(t, "Caliber"));
        Assert.NotNull(Prop(t, "PlannedCompletionSource"));
        Assert.NotNull(Prop(t, "TargetPercent"));
    }

    [Fact]
    public void PL2_PL3_OR3_KeysPresent()
    {
        // 11-24 三裁（PL2甲/OR3丙）承诺键——发函前置（R3′ 同款）。
        Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.ResourceLoadRowDto), "ExecutingDepartments"));
        Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.ResourceLoadExecDeptDto), "ProductionDepartmentId"));
        Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.ResourceLoadExecDeptDto), "DepartmentCode"));
        Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.ResourceLoadExecDeptDto), "DepartmentName"));
        Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.OrderListItemDto), "ExecDepartmentCodes"));
        // R3（11-29）：facets 增 订单类型 / 仓库类型 两维。
        Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.OrderFacetsDto), "OrderTypes"));
        // 11-29 六项批：树节点单据号原值 + 三段总数键。
        Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.OrderTreeNodeDto), "InstructionNo"));
        // 11-30 结构收口：树头交付结论四键（同名同义）+ Stage 计划行键。
        foreach (var k in new[] { "PlannedCompletionTime", "DelayHours", "RiskLevel", "PrimaryReasonCode" })
        {
            Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.OrderTreeResultDto), k));
        }
        foreach (var k in new[] { "StageCode", "ProductionDepartmentId", "ProductionDepartmentName",
                                  "InstructionNos", "PlannedStart", "PlannedEnd", "ScheduleStatus", "TaskCount",
                                  // R2/R3（11-30 4号位件）：完整工艺链（未排 Stage 出行）＋Demand 键多值＋两处来源键
                                  "StageSource", "DepartmentSource", "DemandKeys" })
        {
            Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.StagePlanRowDto), k));
        }
        foreach (var k in new[] { "NodesTotal", "EdgesTotal", "DemandsTotal" })
        {
            Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.OrderTreeResultDto), k));
        }
        Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.OrderFacetsDto), "WarehouseCategories"));
        // Owner 11-29：仓库类型分类四键 + KPI 分区响应键。
        foreach (var k in new[] { "WarehouseCode", "ErpProperty", "WarehouseRole", "WarehouseCategory" })
        {
            Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.OrderListItemDto), k));
        }
        Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.DeliveryKpiRowDto), "WarehouseCategory"));
        Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.DeliveryKpiResultDto), "PartitionBy"));
        // P02 R1/R4（11-29 4号位件）：行级品名 + 摘要三组键面。
        foreach (var k in new[] { "MaterialName", "SupplyGapCount", "SupplyGapQty", "StageCount", "ScheduledStageCount", "UnscheduledStageCount" })
        {
            Assert.NotNull(LPS.APS.Tests.Position5.Contracts.FrontendContractGuardTests.Prop(typeof(LPS.APS.Core.Dto.OrderListItemDto), k));
        }
        // R1 附带（11-30 4号位件）：对账行可显示物料（不显示内部 Id）——只读富化两键。
        foreach (var k in new[] { "MaterialCode", "MaterialName" })
        {
            Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.DemandReconciliationRowDto), k));
        }
        // R8（11-30 v1.1）：树分组三件套 + 分组回显 + 节点物料大类（页面按 WIP/成品分组不需二次取数）。
        foreach (var k in new[] { "GroupKey", "Total", "Loaded", "HasMore" })
        {
            Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.OrderTreeNodeGroupDto), k));
        }
        Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.OrderTreeResultDto), "NodeGroupBy"));
        Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.OrderTreeResultDto), "NodeGroups"));
        Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.OrderTreeNodeDto), "MaterialType"));
        // 0号位 12-01 层①：BOM 结构树契约键（结构树≠需求树；qtyBasis 注记必须存在）。
        foreach (var k in new[] { "Status", "Bindings", "BatchNo", "ResolvedBomNo", "RepWorksetId", "RequestDetailId",
                                  "QtyBasis", "Nodes", "NodesTotal", "NodesTruncated",
                                  "MultiParentChildCount", "MultiPathChildCount" })
        {
            Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.OrderBomStructureResultDto), k));
        }
        foreach (var k in new[] { "Path", "ParentPath", "ParentMaterialCode", "MaterialCode", "MaterialName",
                                  "Uom", "Level", "Quantity" })
        {
            Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.OrderBomNodeDto), k));
        }
        // P02/P03 联合裁决（12-04）§七职责⑤：后端产定位键/关联键三注记（钉语义，页面原样展示）。
        foreach (var k in new[] { "NodeKeyBasis", "MergedDemandKeyBasis", "SupplyLedgerBasis", "ParentEdgeQtyBasis" })
        {
            Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.OrderBomStructureResultDto), k));
        }
        foreach (var k in new[] { "NodeKey", "DemandFactoryCode", "DemandFactoryId",
                                  "DemandFactoryBasis", "DemandFactoryEdgeRaw", "MergedDemandKey",
                                  // 层②（12-05，职责②）：A34 BindingRefs 父边回填三键
                                  "ParentEdgeDemandQty", "ParentEdgeConsumerLpd", "ParentEdgeBasis" })
        {
            Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.OrderBomNodeDto), k));
        }
        // 甘特/清单/详情（12-02 R1/R2/R3）：工序名+Stage 名/执行批两列/根订单/订单侧三字段。
        foreach (var k in new[] { "OperationName", "StageName", "RootOrderNo", "RootOrderCount" })
        {
            Assert.NotNull(Prop(typeof(LPS.APS.Application.Services.Query.Dto.GanttTaskDto), k));
        }
        foreach (var k in new[] { "OrderId", "StageExecutionBatchKey", "StageExecutionBatchQty", "RootOrderNo", "RootOrderCount" })
        {
            Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.TaskListItemDto), k));
        }
        foreach (var k in new[] { "OrderNo", "OrderQuantity", "OrderMaterialCode", "OrderMaterialName" })
        {
            Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.TaskDetailResultDto), k));
        }
        // P07（12-01）：订单详情「来源仓库」补仓名（与供给追溯同一字典/解析口径）。
        Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.OrderPeggingDto), "SupplyWarehouseName"));
        // P07（11-30 4号位件）：PI Position 互认键 + 跨厂源/目标厂 + 未闭合结果独立读面键。
        foreach (var k in new[] { "RootInstructionNo", "CrossFactorySourceFactoryCode", "CrossFactoryTargetFactoryCode",
                                  // P07-R12/R13（12-01）：需求侧交期两列 + 来源身份键（下钻/归组同源）
                                  "DemandDueDate", "PromisedDate", "SupplySourceKey",
                                  // P07-R21-④/R22（12-01 v1.4）：品名/单位/仓名直达
                                  "MaterialName", "Uom", "SupplyWarehouseName" })
        {
            Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.PeggingTraceDto), k));
        }
        // P07-R13（12-01）：供给清单归组行——一行一个来源的全部承诺键。
        foreach (var k in new[] { "SupplySourceKey", "SupplyType", "SupplyFactoryCode", "SupplyDocumentNo",
                                  "MaterialCount", "MaterialCodes", "AllocationCount", "AllocatedQtySum",
                                  "DemandCount", "SalesOrderCount", "PiOrderCount", "EarliestAvailableTime",
                                  "CommitmentStatuses", "HasCrossFactoryEdge" })
        {
            Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.PeggingSupplyGroupDto), k));
        }
        // P07（12-01）：单 PI 位置总量键（页面「PI 剩余总量」列）。
        foreach (var k in new[] { "ProductionInstructionNo", "TotalQuantity", "PositionCount", "PositionTypes" })
        {
            Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.PiPositionTotalDto), k));
        }
        // P07 v1.3/v1.4（12-01）：归组响应 total／需求级读面／物料候选。
        Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.PeggingSupplyGroupResultDto), "Total"));
        Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.PeggingSupplyGroupResultDto), "Items"));
        foreach (var k in new[] { "SupplyWarehouseCode", "SupplyWarehouseName", "MaterialName", "Uom" })
        {
            Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.PeggingSupplyGroupDto), k));
        }
        foreach (var k in new[] { "DemandQty", "AllocatedQtySum", "GapQty", "AllocationCount", "CoverageComplete",
                                  // P07 v1.6（12-01 R26/27/29）：需求级行补 单位/指示号/两交期
                                  "Uom", "RootInstructionNo", "DemandDueDate", "PromisedDate" })
        {
            Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.PeggingDemandLedgerDto), k));
        }
        Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.PeggingDemandLedgerResultDto), "Total"));
        foreach (var k in new[] { "Code", "Name", "Uom" })
        {
            Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.MaterialLookupItemDto), k));
        }
        foreach (var k in new[] { "RootDemandKey", "SourceFactoryCode", "TargetFactoryCode", "NeedByTime",
                                  "RequiredQty", "LegallyAllocatedQty", "UnresolvedQty", "UnresolvedCategory",
                                  "ActualSHOrderNo", "ActualProductionInstructionNo", "CommitmentStatus" })
        {
            Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.UnresolvedSupplyResultDto), k));
        }
    }

    [Fact]
    public void ElevenBatch_P0230405060711_KeysPresent()
    {
        // 11-23 九函批（十件）承诺返回键——发函前置纪律（R3′ 同款，防映射层丢列）。
        // P03 H2/H3：树检索命中与需求行稳定主键。
        Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.OrderTreeDemandDto), "Id"));
        Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.OrderTreeResultDto), "KeywordHits"));
        Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.OrderTreeResultDto), "KeywordHitCount"));
        foreach (var k in new[] { "taskId", "taskNo", "materialCode", "materialName", "departmentName", "workOrderNo", "instructionNo" })
        {
            Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.OrderTreeHitDto), char.ToUpper(k[0]) + k[1..]));
        }
        // P04 H3：资源行 kind 位＋任务行槽码。
        Assert.NotNull(Prop(typeof(LPS.APS.Application.Services.Query.Dto.GanttResourceDto), "ResourceKind"));
        Assert.NotNull(Prop(typeof(LPS.APS.Application.Services.Query.Dto.GanttTaskDto), "ManualSlotCode"));
        // P06 H3/H4：详情执行事实与源 Run 身份。
        var d = typeof(LPS.APS.Core.Dto.TaskDetailResultDto);
        foreach (var k in new[] { "SourceRunId", "SourceRunType", "RunTriggeredBy",
                                  "MesWorkOrderStatus", "MesReported", "MesPlannedQtyReported",
                                  "MesGoodQty", "MesScrapQty", "MesReworkQty", "MesRemainingQty", "MesLastReportTime" })
        {
            Assert.NotNull(Prop(d, k));
        }
    }

    [Fact]
    public void A5A6_P02_KeysPresent()
    {
        // A5（11-23 承诺）：orderType/materialType 两筛参必须进四方法签名（Query/Summary/DeliveryKpi/Facets 同一类级 WHERE 消费方）。
        // 测试工程不引用 Web ⇒ 钉仓储接口（契约源头；控制器透传同名参数已编译实证）。
        var iface = typeof(LPS.APS.BusinessRules.Repositories.IOrderQueryRepository);
        foreach (var m in new[] { "QueryOrdersAsync", "GetSummaryAsync", "GetDeliveryKpiAsync", "GetFacetsAsync" })
        {
            var mi = iface.GetMethod(m);
            Assert.NotNull(mi);
            var ps = mi!.GetParameters().Select(p => p.Name).ToList();
            Assert.Contains("orderType", ps);
            Assert.Contains("materialType", ps);
        }
        // A6（11-23 承诺）：列表行键 materialType（Dapper 静默丢列=本测试存在的唯一理由）。
        Assert.NotNull(Prop(typeof(OrderListItemDto), "MaterialType"));
    }

    [Fact]
    public void OrderList_1214_SchedulingIssueKeys()
    {
        // 12-14 P02 排产问题概要（乙案）：四键可空可写；映射表 13 码全覆盖、未知码回显原码。
        var d = typeof(LPS.APS.Core.Dto.OrderListItemDto);
        Assert.Equal(typeof(int?), Prop(d, "SchedulingErrorCount")!.PropertyType);
        Assert.NotNull(Prop(d, "SchedulingWarnCount"));
        Assert.NotNull(Prop(d, "SchedulingPrimaryReasonCode"));
        Assert.NotNull(Prop(d, "SchedulingPrimaryReason"));
        // 12-14 晚：含成品警示键（>0 出键，省略=无）。
        Assert.Equal(typeof(decimal?), Prop(d, "SchedulingFinishedGoodUnscheduledQty")!.PropertyType);
        var map = LPS.APS.BusinessRules.Services.ScheduleReasonDisplay.Priority;
        Assert.Equal(13, map.Length);
        Assert.Equal("一开始就没排进生产计划", LPS.APS.BusinessRules.Services.ScheduleReasonDisplay.Map("PHASE2_INITIAL_SCHEDULE_FAILED"));
        Assert.Equal("raw_unknown_code", LPS.APS.BusinessRules.Services.ScheduleReasonDisplay.Map("raw_unknown_code"));
        var pick = LPS.APS.BusinessRules.Services.ScheduleReasonDisplay.PickPrimary(
            new[] { ("RESOURCE_CAPACITY_WAIT", 9), ("PHASE2_INITIAL_SCHEDULE_FAILED", 1) });
        Assert.Equal("PHASE2_INITIAL_SCHEDULE_FAILED", pick);   // 优先级压过频次
    }

    [Fact]
    public void DeliveryKpi_1215_DualBlockPartitionDim()
    {
        // 12-15 Owner 双块令：行带维度标签；结果回显恒 dual；参数退役。
        var row = typeof(LPS.APS.Core.Dto.DeliveryKpiRowDto);
        Assert.Equal(typeof(string), Prop(row, "PartitionDim")!.PropertyType);
        Assert.NotNull(Prop(row, "MaterialType"));
        Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.DeliveryKpiResultDto), "PartitionBy"));
    }

    [Fact]
    public void WipPlanAvailability_1214_SourceTagEverywhere()
    {
        // 12-14 Owner 批准：四处读面的可用时间同源标（键名一致，前端一个判据吃全）。
        foreach (var t in new[]
        {
            typeof(LPS.APS.Core.Dto.PeggingTraceDto),
            typeof(LPS.APS.Core.Dto.PeggingSupplyGroupDto),
            typeof(LPS.APS.Core.Dto.OrderPeggingDto),
            typeof(LPS.APS.Core.Dto.OrderTreeDemandDto),
        })
        {
            var src = Prop(t, "AvailableTimeSource");
            Assert.NotNull(src);
            Assert.Equal(typeof(string), src!.PropertyType);
            Assert.True(src.CanWrite);
        }
        Assert.Equal("PLAN", LPS.APS.BusinessRules.Services.WipPlanAvailabilityResolver.SourcePlan);
    }

    [Fact]
    public void OrderList_1216_StageNamesAndIdentity()
    {
        // 12-16：阶段中文数组三键＋已排口径改路由内交集（可空）。
        var d = typeof(LPS.APS.Core.Dto.OrderListItemDto);
        Assert.Equal(typeof(List<string>), Prop(d, "ScheduledStageNames")!.PropertyType);
        Assert.Equal(typeof(List<string>), Prop(d, "UnscheduledStageNames")!.PropertyType);
        Assert.Equal(typeof(List<string>), Prop(d, "OutRouteStageNames")!.PropertyType);
        Assert.Equal(typeof(int?), Prop(d, "ScheduledStageCount")!.PropertyType);
    }

    [Fact]
    public void OrderList_1216_StockOnHandSplit()
    {
        // 12-16 Owner 裁：库存行划出待定分母、单列在库即用。
        var d = typeof(LPS.APS.Core.Dto.OrderListItemDto);
        Assert.Equal(typeof(int?), Prop(d, "SupplyStockOnHandCount")!.PropertyType);
        Assert.Equal(typeof(int?), Prop(d, "SupplyLateUndeterminedCount")!.PropertyType);
        Assert.Equal(typeof(int?), Prop(d, "SupplyLateCount")!.PropertyType);
    }

    [Fact]
    public void OrderList_1215_OriginalDueDateKey()
    {
        // 12-15 Owner 拆列：原纳期键（可空，null=未提供）。
        var d = typeof(LPS.APS.Core.Dto.OrderListItemDto);
        Assert.Equal(typeof(DateTime?), Prop(d, "OriginalDueDate")!.PropertyType);
        Assert.NotNull(Prop(d, "CustomerDueDate"));
    }

    [Fact]
    public void PeggingSupplies_1211_PageCountsDirectionsNeedBy()
    {
        // 12-11 函三Q1/函六Q1/函二Q1：列表四计数可回填；跨厂方向数组；需求行 NeedBy。
        var g = typeof(LPS.APS.Core.Dto.PeggingSupplyGroupDto);
        Assert.True(Prop(g, "DemandCount")!.CanWrite);
        Assert.Equal(typeof(List<LPS.APS.Core.Dto.PeggingCrossDirectionDto>), Prop(g, "CrossFactoryDirections")!.PropertyType);
        var d = Prop(typeof(LPS.APS.Core.Dto.PeggingCrossDirectionDto), "SourceFactoryCode")!;
        Assert.Equal(typeof(string), d.PropertyType);
        Assert.Equal(typeof(DateTime?), Prop(typeof(LPS.APS.Core.Dto.PeggingDemandLedgerDto), "NeedBy")!.PropertyType);
    }

    [Fact]
    public void TaskListItem_1211_MesCategoryKey()
    {
        // 12-11 P05-R1：分类位键沿用 P11 同名（mesRequirementCategory）；四枚举在契约注释。
        var d = typeof(LPS.APS.Core.Dto.TaskListItemDto);
        Assert.Equal(typeof(string), Prop(d, "MesRequirementCategory")!.PropertyType);
        Assert.NotNull(Prop(d, "SetupSource"));
    }

    [Fact]
    public void P10Versions_1211_ByRunShapeAndActivePlanCutoff()
    {
        // 12-11 P10：by-run 复用 PlanVersionSummaryDto（cutoff/sourceRunId/activatedAt/base 键全在）；
        // active-plan 补 dataCutoffTime；errorMessage 键保留（R3=B 恒缺键语义）。
        var v = typeof(LPS.APS.Application.Services.Query.Dto.PlanVersionSummaryDto);
        Assert.NotNull(Prop(v, "DataCutoffTime"));
        Assert.NotNull(Prop(v, "SourceScheduleRunId"));
        Assert.NotNull(Prop(v, "ErrorMessage"));
        var a = typeof(LPS.APS.Core.Dto.OverviewActivePlanDto);
        Assert.Equal(typeof(DateTime?), Prop(a, "DataCutoffTime")!.PropertyType);
    }

    [Fact]
    public void SupplyFactTracePageDto_1210_TotalAndPaging()
    {
        // 12-10（4号位两件）：页形状键（items/total/skip/take）；total=int（0=真值非可省略键）。
        var p = typeof(LPS.APS.Core.Dto.SupplyFactTracePageDto);
        Assert.Equal(typeof(List<LPS.APS.Core.Dto.SupplyFactTraceDto>), Prop(p, "Items")!.PropertyType);
        Assert.Equal(typeof(int), Prop(p, "Total")!.PropertyType);
        Assert.Equal(typeof(int), Prop(p, "Skip")!.PropertyType);
        Assert.Equal(typeof(int), Prop(p, "Take")!.PropertyType);
    }

    [Fact]
    public void SupplyFactTraceDto_1210_WarehouseNameAndDocCategory()
    {
        // 12-10 采购协同 Q3-①/Q4：仓名可 setter 富化；DocumentType 键既有（本次起 pipeline 腿出五值）。
        var d = typeof(LPS.APS.Core.Dto.SupplyFactTraceDto);
        var wn = Prop(d, "WarehouseName")!;
        Assert.Equal(typeof(string), wn.PropertyType);
        Assert.True(wn.CanWrite);
        Assert.NotNull(Prop(d, "DocumentType"));
        Assert.NotNull(Prop(d, "SourceDocumentLineNo"));
    }

    [Fact]
    public void MesStatusDto_1209_BatchUomBlockAndWoList()
    {
        // 12-09 P11 R1/R4/R5：批行 +uom/blockCode/blockReason；批详情 +workOrders（H 判据=既有键全保留）。
        var row = typeof(LPS.APS.Core.Dto.MesStatusBatchRowDto);
        Assert.Equal(typeof(string), Prop(row, "Uom")!.PropertyType);
        Assert.Equal(typeof(string), Prop(row, "BlockCode")!.PropertyType);
        Assert.Equal(typeof(string), Prop(row, "BlockReason")!.PropertyType);
        // 既有键不回归（H）：
        Assert.NotNull(Prop(row, "CreatedCount")); Assert.NotNull(Prop(row, "WorkOrderCount"));
        Assert.NotNull(Prop(row, "Reported")); Assert.NotNull(Prop(row, "MesRequirementCategory"));
        var det = typeof(LPS.APS.Core.Dto.MesStatusBatchDetailDto);
        Assert.NotNull(Prop(det, "Batch"));
        Assert.Equal(typeof(List<LPS.APS.Core.Dto.MesStatusWorkOrderDto>), Prop(det, "WorkOrders")!.PropertyType);
        var wo = typeof(LPS.APS.Core.Dto.MesStatusWorkOrderDto);
        Assert.Equal(typeof(string), Prop(wo, "WorkOrderStatus")!.PropertyType);
        Assert.Equal(typeof(DateTime?), Prop(wo, "SourceUpdatedAt")!.PropertyType);
    }

    [Fact]
    public void ResourceLoadResultDto_1209_DevicePagination()
    {
        // 12-09 方案甲：设备分页三键（ResourceTotal 可 null=未判定≠0；Offset/Limit 恒出）。
        var d = typeof(LPS.APS.Core.Dto.ResourceLoadResultDto);
        Assert.Equal(typeof(int?), Prop(d, "ResourceTotal")!.PropertyType);
        Assert.Equal(typeof(int), Prop(d, "ResourceOffset")!.PropertyType);
        Assert.Equal(typeof(int), Prop(d, "ResourceLimit")!.PropertyType);
        Assert.NotNull(Prop(d, "ResourcesTruncated"));
    }

    [Fact]
    public void PeggingTraceDto_1209_LateTriple()
    {
        // 12-09 P08-Q1：逐笔晚到三列（键名逐字；LateState 三值域与 count 谓词同一表达式）。
        var d = typeof(LPS.APS.Core.Dto.PeggingTraceDto);
        Assert.Equal(typeof(DateTime?), Prop(d, "NeedByTime")!.PropertyType);
        Assert.Equal(typeof(string), Prop(d, "LateState")!.PropertyType);
        Assert.Equal(typeof(int?), Prop(d, "LateDays")!.PropertyType);
        // 与订单级 supplyLate* 同判据族：needby 源=A34 BindingRefs[].NeedBy（≠demandDueDate 订单交期——两列并存互替禁用）。
        Assert.NotNull(Prop(d, "DemandDueDate"));
    }

    [Fact]
    public void LateAndStructureWarehouse_1207_KeysPresent()
    {
        // 12-07 4号位件 R1/R2：晚到两键（int?，无承接行=省略≠0）＋结构节点仓两键（List<string> 恒出 []）。
        var li = typeof(LPS.APS.Core.Dto.OrderListItemDto);
        Assert.Equal(typeof(int?), Prop(li, "SupplyLateCount")!.PropertyType);
        Assert.Equal(typeof(int?), Prop(li, "SupplyLateUndeterminedCount")!.PropertyType);
        var nd = typeof(LPS.APS.Core.Dto.OrderBomNodeDto);
        Assert.Equal(typeof(List<string>), Prop(nd, "SupplyWarehouseCodes")!.PropertyType);
        Assert.Equal(typeof(List<string>), Prop(nd, "SupplyWarehouseNames")!.PropertyType);
    }

    [Fact]
    public void BomDemandKeyResolver_1207_HandoverPriority()
    {
        // 12-07 R1（4号位件）：合并需求键的厂位＝**承接侧 PSA 需求厂优先**，归属链仅兜底。
        var master = new Dictionary<string, int>(StringComparer.Ordinal) { ["CN"] = 2, ["BJ"] = 3, ["TJ"] = 6 };
        var edge = LPS.APS.BusinessRules.Services.BomDemandKeyResolver.Resolve("BJ", null, "CN", master);
        Assert.Equal(LPS.APS.BusinessRules.Services.BomDemandKeyResolver.BasisEdge, edge.Basis);

        // ① PSA 唯一厂 CN ⇒ 键厂位=CN（HANDOVER_PSA），不再用边值 BJ（磁环实测形态）
        var fin = LPS.APS.BusinessRules.Services.BomDemandKeyResolver.ApplyHandoverPriority(edge, "CN", 1, master);
        Assert.Equal(LPS.APS.BusinessRules.Services.BomDemandKeyResolver.BasisHandoverPsa, fin.Basis);
        Assert.Equal("CN", fin.Code);
        Assert.Equal(2, fin.Id);
        Assert.Equal("ORDER_9_X_2", LPS.APS.BusinessRules.Services.BomDemandKeyResolver.BuildMergedDemandKey(9, "X", fin.Id));

        // ② PSA 多厂 ⇒ null 键，不择一
        var multi = LPS.APS.BusinessRules.Services.BomDemandKeyResolver.ApplyHandoverPriority(edge, null, 2, master);
        Assert.Equal(LPS.APS.BusinessRules.Services.BomDemandKeyResolver.BasisHandoverMulti, multi.Basis);
        Assert.Null(multi.Id);
        Assert.Null(LPS.APS.BusinessRules.Services.BomDemandKeyResolver.BuildMergedDemandKey(9, "X", multi.Id));

        // ③ PSA 无行（count=0 由调用方短路，不进本函数）/码查无 ⇒ 保留归属链
        var unk = LPS.APS.BusinessRules.Services.BomDemandKeyResolver.ApplyHandoverPriority(edge, "XX", 1, master);
        Assert.Equal(LPS.APS.BusinessRules.Services.BomDemandKeyResolver.BasisEdge, unk.Basis);
        Assert.Equal(3, unk.Id);

        // ④ 归属边值为 UNKNOWN_EDGE_VALUE 态时 EdgeRaw 透传不丢
        var u = LPS.APS.BusinessRules.Services.BomDemandKeyResolver.Resolve("ZZ", null, "CN", master);
        var hu = LPS.APS.BusinessRules.Services.BomDemandKeyResolver.ApplyHandoverPriority(u, "TJ", 1, master);
        Assert.Equal("ZZ", hu.EdgeRawCode);
        Assert.Equal("TJ", hu.Code);
    }

    [Fact]
    public void PeggingSupplyGroupDto_1204_ArrayKeys()
    {
        // 12-04 4号位 R1/R2-①：归组行**数组键**（键名逐字；空数组＝无值，缺键＝未提供——
        // List 初始化为空集合，序列化出 []，与"缺键"两种状态前端可分）。
        var g = typeof(LPS.APS.Core.Dto.PeggingSupplyGroupDto);
        foreach (var key in new[] { "DemandFactoryCodes", "SupplyWarehouseCodes", "SupplyWarehouseNames" })
        {
            var p = Prop(g, key);
            Assert.NotNull(p);
            Assert.Equal(typeof(List<string>), p!.PropertyType);
        }
        // 单值仓码/仓名保留兼容，但语义已收紧：仅"唯一仓"时有值（多仓=null，不再 MIN 冒充）。
        Assert.Equal(typeof(string), Prop(g, "SupplyWarehouseCode")!.PropertyType);
    }

    [Fact]
    public void P07AndP05_1203_NullableContract()
    {
        // 12-03：两处**语义改为可空**（4号位 已按此接前端）——
        //   P07 R5-b：列表不带 4 个 COUNT(DISTINCT)，键保留、值 null（真值走 supplySourceKey 下钻）；
        //   P05 R3：withTotal=false 时不做 COUNT，total=null（不得当 0）。
        var g = typeof(LPS.APS.Core.Dto.PeggingSupplyGroupDto);
        foreach (var key in new[] { "MaterialCount", "DemandCount", "SalesOrderCount", "PiOrderCount" })
        {
            var p = Prop(g, key);
            Assert.NotNull(p);
            Assert.Equal(typeof(int?), p!.PropertyType);
        }
        // AllocationCount 是 COUNT(*)，**必须仍是非空 int**（不在 R5-b 省略之列）。
        Assert.Equal(typeof(int), Prop(g, "AllocationCount")!.PropertyType);

        var t = typeof(LPS.APS.Core.Dto.TaskListResultDto);
        Assert.Equal(typeof(int?), Prop(t, "Total")!.PropertyType);

        // 12-03 R1（4号位）：P05 清单行补**所属订单号** `orderNo`（≠ rootOrderNo，前端按此键名已落地）。
        Assert.NotNull(Prop(typeof(LPS.APS.Core.Dto.TaskListItemDto), "OrderNo"));
    }

    [Fact]
    public void OrderTaskDto_P02DetailTenExtraKeys()
    {
        // 12-02（Owner 令"显示吧"）：订单详情生产任务列表补「大工艺/物料/工序名/执行批/人工槽」五组键。
        // Dapper 静默丢列 = 键恒不出现，DB 预跑对映射层免疫失效 ⇒ 类型层钉死。
        var t = typeof(LPS.APS.Core.Dto.OrderTaskDto);
        foreach (var key in new[] { "OperationName", "StageCode", "StageName",
                                    "MaterialCode", "MaterialName",
                                    "ResourceCode", "ResourceName",
                                    "ManualSlotId", "ManualSlotName", "ResourceKind",
                                    "StageExecutionBatchKey", "StageExecutionBatchQty" })
        {
            Assert.NotNull(Prop(t, key));
        }
        // 关键路径/锁定＝非空 bool：false 是"已判定且否"，不是缺键、不是 null（页面不得按空值渲染）。
        var cp = Prop(t, "IsCriticalPath");
        var lk = Prop(t, "IsLocked");
        Assert.Equal(typeof(bool), cp!.PropertyType);
        Assert.Equal(typeof(bool), lk!.PropertyType);
        // 资源配置三态恒有值（DEVICE / MANUAL_SLOT / NONE）——空串=SQL 没给，属实现缺口。
        Assert.Equal(typeof(string), Prop(t, "ResourceKind")!.PropertyType);
    }
}
