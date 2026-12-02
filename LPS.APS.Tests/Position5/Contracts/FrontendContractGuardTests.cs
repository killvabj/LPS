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
}
