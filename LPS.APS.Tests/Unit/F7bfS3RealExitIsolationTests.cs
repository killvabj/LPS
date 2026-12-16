using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using LPS.APS.Shared.Models;
using Xunit;
using Xunit.Abstractions;
using RoutingOperation = LPS.APS.Core.Entities.APS.RoutingOperation;
using OperationResourceEligibility = LPS.APS.Core.Entities.APS.OperationResourceEligibility;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **0号位 f7bf0904 共同版收口函 §3：1号主隔离代码——真实 Phase5 正式出口联验（1号侧）。**
///
/// <para>裁决：「以可重复的人工构造小型 C→P→G＋独立 Q 夹具，经过真实 Phase5 正式结果出口……
/// 可调用实际 P5 生产入口并把其返回的真实 DomainSolveResult 交真实2号校验/事务隔离入口，
/// **不能 mock 成功结果、不能只调用 ValidateHardResultForTest**」。本类驱动**生产同一份**
/// <c>PhaseFiveCompression.Compress</c>（公开 P5 正式入口，内部 GenerateTaskDependencies＋压实＋
/// 真实 ValidateHardResult 实例方法），受控注入真实 P5 输入（不要求 P2 自然硬违例），
/// 取回**真实 DomainSolveResult**，核 1号侧隔离口径：失供父祖进闭包计真实 U、独立合法件保留、
/// 新内部诊断留痕、Q=S+合法Timing+U 互斥。纯内存、不连库、不跑批、无生产 DB 写。</para>
///
/// <para>2号真实持久化消费入口（PeggingOrchestrator 域外码留空/EvidenceJson.UpstreamReasonCode/ReasonCodeGap）
/// 为联验另一半，由2号提供消费入口与联验结果（§3「1/2 直接协作」）；本类只产出真实 DomainSolveResult 供其消费。</para>
/// </summary>
public sealed class F7bfS3RealExitIsolationTests
{
    private static readonly DateTime Day = new(2027, 1, 10, 8, 0, 0);
    private const int DeptId = 900;

    private readonly ITestOutputHelper _output;
    public F7bfS3RealExitIsolationTests(ITestOutputHelper output) => _output = output;

    private static FinalTaskDraft T(string id, string src, int mat, decimal qty, string stage, string op, int res, int startHour, long? lockId = null)
        => new()
        {
            FinalDraftId = id, SourceDraftId = src, MaterialId = mat, FactoryId = 1,
            StageCode = stage, OperationCode = op, RouteCode = "DEFAULT", PathId = 1,
            ResourceId = res, ResourceCode = "R" + res,
            Quantity = qty, PlannedProcessQty = qty, UOM = "PCS",
            PlannedStartTime = Day.AddHours(startHour), PlannedEndTime = Day.AddHours(startHour + 1),
            ExecutionLockId = lockId
        };

    /// <summary>
    /// **§3 真实出口·K06 父祖闭包**：C 自产 472（库存 472），P 需 1416 真实不足被局部撤销；
    /// G 依赖 P（消费 P5），P 撤后 G 失供且无合法替代 ⇒ **进同一闭包**撤 G 计真实 U5；
    /// 独立 Q 与子件 C 合法保留。经真实 Compress 出口取真实 DomainSolveResult，
    /// 断言 Success/合法 Task/真实 U/新内部诊断留痕/Q=S+U 互斥（禁只断言 Task 被删）。
    /// </summary>
    [Fact]
    public void S3真实出口_K06撤P_G失供进闭包计U_独立Q合法保留_DomainSolveResult()
    {
        var request = Build();
        var constraints = new PhaseOneConstraintBuilder().BuildConstraints(request);

        // 受控注入真实 P5 输入的四账：P 消费 C 944（库存472＋自产472），但本边必要 1416 ⇒ 真实不足；
        //   G 消费 P5（P 产出足量）⇒ K06 先跑时 (G,P) 足量、(P,C) 不足。
        constraints.SharedSupplyCommittedByEdge[("P", "C")] = 944m;
        constraints.SharedSupplyCommittedByParentSource[("P", "C", "LINEAGE:10")] = 472m;
        constraints.SharedSupplyCommittedByParentSource[("P", "C", "TASK:#UP")] = 472m;
        constraints.SharedSupplyConsumedBySource[("C", "LINEAGE:10")] = 472m;
        constraints.SharedSupplyConsumedBySource[("C", "TASK:#UP")] = 472m;
        constraints.SharedSupplyConsumedQty["C"] = 944m;
        constraints.SharedSupplyCommittedByEdge[("G", "P")] = 5m;
        constraints.SharedSupplyCommittedByParentSource[("G", "P", "TASK:#DOWN")] = 5m;
        constraints.SharedSupplyConsumedBySource[("P", "TASK:#DOWN")] = 5m;
        constraints.SharedSupplyConsumedQty["P"] = 5m;

        var up = T("UP", "C", 100, 472m, "CN_MACH", "J101", 201, 1);
        var down = T("DOWN", "P", 200, 1416m, "CN_ASSY", "M102", 202, 5);
        var grand = T("GRAND", "G", 400, 5m, "CN_ASSY", "M301", 203, 9);
        var ind = T("IND", "Q", 300, 10m, "CN_ASSY", "M201", 204, 1);

        var initial = new InitialScheduleResult();
        initial.ScheduledTasks.AddRange(new List<FinalTaskDraft> { up, down, grand, ind });
        // 非合批：AllocationTaskShare（merge 血缘字典）留空 ⇒ BuildTerminalContributions 按 Task.SourceDraftId
        //   推导末端构成，GenerateAllocationShares 据此生成真实 ATS（与生产同一份，不手工抄份额）。

        // ★ 真实 P5 正式出口（非 ValidateHardResultForTest）：内部 GenerateTaskDependencies＋压实＋真实 ValidateHardResult。
        var result = new PhaseFiveCompression().Compress(
            request, initial, new RepairResult(), new DiagnosticsResult(), constraints, CancellationToken.None);

        foreach (var u in result.UnscheduledTasks.OrderBy(u => u.DraftId, StringComparer.Ordinal))
            _output.WriteLine($"[U] {u.DraftId} qty={u.UnscheduledQty:G29} reason={u.Reason}");
        _output.WriteLine($"[P5] Success={result.Success} Tasks={result.FinalTasks.Count} err={result.ErrorMessage}");

        // 真实 DomainSolveResult：合法可发布（独立 Q＋子件 C 保留），失供 P/G 局部撤销计真实 U。
        Assert.True(result.Success, $"真实出口局部隔离后应可发布合法结果，实际 err={result.ErrorMessage}");
        Assert.DoesNotContain(result.FinalTasks, t => t.SourceDraftId == "P");
        Assert.DoesNotContain(result.FinalTasks, t => t.SourceDraftId == "G");
        Assert.Contains(result.FinalTasks, t => t.SourceDraftId == "Q");
        Assert.Contains(result.FinalTasks, t => t.SourceDraftId == "C");

        // G 失供进闭包计真实 U5（净5、存活份额0）；P 计真实 U（净1416）。
        var gU = result.UnscheduledTasks.Where(u => u.DraftId == "G").Sum(u => u.UnscheduledQty);
        Assert.True(gU == 5m, $"G 失供应计真实 U5，实际 {gU}");
        var pU = result.UnscheduledTasks.Where(u => u.DraftId == "P").Sum(u => u.UnscheduledQty);
        Assert.True(pU == 1416m, $"P 真实不足应计 U1416，实际 {pU}");

        // 新内部诊断留痕（具体原因非空、可追溯；不靠空码/Gap 冒充）。
        Assert.Contains(result.UnscheduledTasks,
            u => u.DraftId == "G" && u.Reason == "PHASE5_SHARED_SUPPLY_LOCAL_UNCLOSED");
        Assert.Contains(result.UnscheduledTasks,
            u => u.DraftId == "P" && u.Reason == "PHASE5_SHARED_SUPPLY_LOCAL_UNCLOSED");

        // 独立 Q 合法保留：Q=S（已排净量10）＋合法 Timing＋U=0 互斥（Q 不在未排集合）。
        var qTask = Assert.Single(result.FinalTasks, t => t.SourceDraftId == "Q");
        Assert.Equal(10m, qTask.Quantity);
        Assert.True(qTask.PlannedEndTime > qTask.PlannedStartTime, "Q 合法 Timing：完工晚于开工");
        Assert.DoesNotContain(result.UnscheduledTasks, u => u.DraftId == "Q");
        var qShare = result.AllocationShares.Where(s => s.AllocationSequence == 12).Sum(s => s.ComponentQty);
        Assert.True(qShare == 10m, $"Q 已排净量 S=10，实际 {qShare}");

        // 必要边依赖不悬空（存活 Task 间的依赖两端都在）。
        var alive = new HashSet<string>(result.FinalTasks.Select(t => t.FinalDraftId), StringComparer.Ordinal);
        Assert.All(result.PhysicalPeggingDrafts ?? Array.Empty<FinalTaskPeggingDraft>(), d =>
        {
            Assert.Contains(d.UpstreamFinalDraftId, alive);
            Assert.Contains(d.DownstreamFinalDraftId, alive);
        });
    }

    /// <summary>
    /// **§3 真实出口·失败态不发布（H2 安全核心）**：违例父件 P 被**锁定**（ExecutionLockId=777）且真实缺料，
    /// 局部撤销锁定守卫命中 ⇒ 无法安全隔离 ⇒ 真实 Compress 出口**保持 FAILED、不发布不合法结果**
    /// （裁决「仍不能证明安全则不发布不合法结果」「锁定不可撤」）。判负原文非空可追溯。
    /// </summary>
    [Fact]
    public void S3真实出口_违例父件锁定_无法安全隔离_保持FAILED不发布()
    {
        var request = Build();
        var constraints = new PhaseOneConstraintBuilder().BuildConstraints(request);
        constraints.SharedSupplyCommittedByEdge[("P", "C")] = 944m;
        constraints.SharedSupplyCommittedByParentSource[("P", "C", "LINEAGE:10")] = 472m;
        constraints.SharedSupplyCommittedByParentSource[("P", "C", "TASK:#UP")] = 472m;
        constraints.SharedSupplyConsumedBySource[("C", "LINEAGE:10")] = 472m;
        constraints.SharedSupplyConsumedBySource[("C", "TASK:#UP")] = 472m;
        constraints.SharedSupplyConsumedQty["C"] = 944m;
        constraints.SharedSupplyCommittedByEdge[("G", "P")] = 5m;
        constraints.SharedSupplyCommittedByParentSource[("G", "P", "TASK:#DOWN")] = 5m;
        constraints.SharedSupplyConsumedBySource[("P", "TASK:#DOWN")] = 5m;
        constraints.SharedSupplyConsumedQty["P"] = 5m;

        var up = T("UP", "C", 100, 472m, "CN_MACH", "J101", 201, 1);
        var down = T("DOWN", "P", 200, 1416m, "CN_ASSY", "M102", 202, 5, lockId: 777L);   // P 锁定
        var grand = T("GRAND", "G", 400, 5m, "CN_ASSY", "M301", 203, 9);
        var ind = T("IND", "Q", 300, 10m, "CN_ASSY", "M201", 204, 1);
        var initial = new InitialScheduleResult();
        initial.ScheduledTasks.AddRange(new List<FinalTaskDraft> { up, down, grand, ind });

        var result = new PhaseFiveCompression().Compress(
            request, initial, new RepairResult(), new DiagnosticsResult(), constraints, CancellationToken.None);

        _output.WriteLine($"[P5] Success={result.Success} err={result.ErrorMessage}");
        // 锁定违例父件无法安全隔离 ⇒ 真实出口保持 FAILED，不发布不合法结果。
        Assert.False(result.Success, "锁定违例父件无法安全隔离，真实出口应保持 FAILED 不发布");
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage), "FAILED 须带可追溯判负原文");
    }

    /// <summary>
    /// **§3 真实出口·DEPORD 同源闭包（第二诊断 PHASE5_DEPORD_LOCAL_ISOLATED）**：
    /// C 自产 100（完工 hour2），P 消费 C80 足量但排在 hour0（早于 C 齐套）⇒ DEPORD；
    /// P 资源日历只到 hour1 ⇒ RepairCrossMaterialInversions 后移**无合法槽拒修**（生产口径：找不到槽就不修、保留硬校验），
    /// 违例落到 CheckTaskDependencies → DEPORD 局部隔离撤 P；G 依赖 P，P 撤后 G 失供 ⇒ **进同一闭包**撤 G 计 U5。
    /// 独立 Q 与子件 C 合法保留。断言 Success/真实 U/两诊断留痕（P=DEPORD、G=供给闭包）/Q 存活（禁只断言 Task 删）。
    /// </summary>
    [Fact]
    public void S3真实出口_DEPORD拒修_撤P_G失供进闭包_第二诊断留痕_独立Q保留()
    {
        var request = Build(cNet: 100m, pNet: 80m, gNet: 5m, cInv: 0m, narrowParentCal: true);
        var constraints = new PhaseOneConstraintBuilder().BuildConstraints(request);
        // 四账足量：P 消费 C80（C 自产100）、G 消费 P5（P 产80）⇒ K06 不触发；违例纯为时序 DEPORD。
        constraints.SharedSupplyCommittedByEdge[("P", "C")] = 80m;
        constraints.SharedSupplyCommittedByParentSource[("P", "C", "TASK:#UP")] = 80m;
        constraints.SharedSupplyConsumedBySource[("C", "TASK:#UP")] = 80m;
        constraints.SharedSupplyConsumedQty["C"] = 80m;
        constraints.SharedSupplyCommittedByEdge[("G", "P")] = 5m;
        constraints.SharedSupplyCommittedByParentSource[("G", "P", "TASK:#DOWN")] = 5m;
        constraints.SharedSupplyConsumedBySource[("P", "TASK:#DOWN")] = 5m;
        constraints.SharedSupplyConsumedQty["P"] = 5m;

        var up = T("UP", "C", 100, 100m, "CN_MACH", "J101", 201, 1);    // C 完工 hour2
        var down = T("DOWN", "P", 200, 80m, "CN_ASSY", "M102", 202, 0); // P hour0-1，早于 C 齐套；日历只到 hour1
        var grand = T("GRAND", "G", 400, 5m, "CN_ASSY", "M301", 203, 9);
        var ind = T("IND", "Q", 300, 10m, "CN_ASSY", "M201", 204, 1);
        var initial = new InitialScheduleResult();
        initial.ScheduledTasks.AddRange(new List<FinalTaskDraft> { up, down, grand, ind });

        var result = new PhaseFiveCompression().Compress(
            request, initial, new RepairResult(), new DiagnosticsResult(), constraints, CancellationToken.None);

        foreach (var u in result.UnscheduledTasks.OrderBy(u => u.DraftId, StringComparer.Ordinal))
            _output.WriteLine($"[U] {u.DraftId} qty={u.UnscheduledQty:G29} reason={u.Reason}");
        _output.WriteLine($"[P5] Success={result.Success} Tasks={result.FinalTasks.Count} err={result.ErrorMessage}");

        Assert.True(result.Success, $"DEPORD 局部隔离后应可发布合法结果，实际 err={result.ErrorMessage}");
        Assert.DoesNotContain(result.FinalTasks, t => t.SourceDraftId == "P");
        Assert.DoesNotContain(result.FinalTasks, t => t.SourceDraftId == "G");
        Assert.Contains(result.FinalTasks, t => t.SourceDraftId == "Q");
        Assert.Contains(result.FinalTasks, t => t.SourceDraftId == "C");
        // 第二诊断：P 由 DEPORD 触发局部隔离；G 由供给闭包传播（失供）。
        Assert.Contains(result.UnscheduledTasks, u => u.DraftId == "P" && u.Reason == "PHASE5_DEPORD_LOCAL_ISOLATED");
        Assert.Contains(result.UnscheduledTasks, u => u.DraftId == "G" && u.Reason == "PHASE5_SHARED_SUPPLY_LOCAL_UNCLOSED");
        var gU = result.UnscheduledTasks.Where(u => u.DraftId == "G").Sum(u => u.UnscheduledQty);
        Assert.True(gU == 5m, $"G 失供应计真实 U5，实际 {gU}");
        Assert.DoesNotContain(result.UnscheduledTasks, u => u.DraftId == "Q");
    }

    /// <summary>
    /// **§3 真实出口·部分已排后 U 增量（不丢不重）**：P 净 100、合法部分落定 S60（预存 U40，经
    /// UnscheduledDemandKeys＋ComputeUnscheduledQty=净−已落 自然产出），C 仅供 50 ⇒ 本边按落定份额折算必要 60 &gt; 50 真实不足，
    /// K06 局部撤销 P 的 S60 ⇒ 最终缺口 100、扣已报 40 ⇒ **增量 60**，总 U=100（不是停 40、也不是 140）。
    /// G 依赖 P 失供进闭包 U5；独立 Q 与子件 C 保留。经真实 Compress 出口核增量口径（禁只断言 Task 删）。
    /// </summary>
    [Fact]
    public void S3真实出口_部分已排S60预存U40_撤销后增量60_总U100不丢不重()
    {
        var request = Build(cNet: 50m, pNet: 100m, gNet: 5m, cInv: 50m);
        var constraints = new PhaseOneConstraintBuilder().BuildConstraints(request);
        // P 消费 C50（C 全部库存），本边必要 100、按落定 60 折算 60 > 50 ⇒ 真实不足。
        constraints.SharedSupplyCommittedByEdge[("P", "C")] = 50m;
        constraints.SharedSupplyCommittedByParentSource[("P", "C", "LINEAGE:10")] = 50m;
        constraints.SharedSupplyConsumedBySource[("C", "LINEAGE:10")] = 50m;
        constraints.SharedSupplyConsumedQty["C"] = 50m;
        constraints.SharedSupplyCommittedByEdge[("G", "P")] = 5m;
        constraints.SharedSupplyCommittedByParentSource[("G", "P", "TASK:#DOWN")] = 5m;
        constraints.SharedSupplyConsumedBySource[("P", "TASK:#DOWN")] = 5m;
        constraints.SharedSupplyConsumedQty["P"] = 5m;

        var up = T("UP", "C", 100, 50m, "CN_MACH", "J101", 201, 1);
        var down = T("DOWN", "P", 200, 60m, "CN_ASSY", "M102", 202, 5);   // P 部分落定 S60
        var grand = T("GRAND", "G", 400, 5m, "CN_ASSY", "M301", 203, 9);
        var ind = T("IND", "Q", 300, 10m, "CN_ASSY", "M201", 204, 1);
        var initial = new InitialScheduleResult();
        initial.ScheduledTasks.AddRange(new List<FinalTaskDraft> { up, down, grand, ind });
        initial.UnscheduledDemandKeys.Add("P");   // 部分落定 remainder ⇒ 预存 U = 净100 − 已落60 = 40

        var result = new PhaseFiveCompression().Compress(
            request, initial, new RepairResult(), new DiagnosticsResult(), constraints, CancellationToken.None);

        foreach (var u in result.UnscheduledTasks.Where(u => u.DraftId == "P").OrderBy(u => u.Reason, StringComparer.Ordinal))
            _output.WriteLine($"[U] P qty={u.UnscheduledQty:G29} reason={u.Reason}");
        _output.WriteLine($"[P5] Success={result.Success} err={result.ErrorMessage}");

        Assert.True(result.Success, $"部分撤销后应可发布合法结果，实际 err={result.ErrorMessage}");
        Assert.DoesNotContain(result.FinalTasks, t => t.SourceDraftId == "P");
        Assert.Contains(result.FinalTasks, t => t.SourceDraftId == "Q");
        Assert.Contains(result.FinalTasks, t => t.SourceDraftId == "C");
        // 总 U=100（预存40＋增量60），不丢（≠40）不重（≠140）。
        var pU = result.UnscheduledTasks.Where(u => u.DraftId == "P").Sum(u => u.UnscheduledQty);
        Assert.True(pU == 100m, $"部分已排撤销后总 U 应=100（预存40+增量60），实际 {pU}");
        // 增量行留痕（本次撤销新增 60，新内部诊断）。
        Assert.Contains(result.UnscheduledTasks,
            u => u.DraftId == "P" && u.Reason == "PHASE5_SHARED_SUPPLY_LOCAL_UNCLOSED" && u.UnscheduledQty == 60m);
        var gU = result.UnscheduledTasks.Where(u => u.DraftId == "G").Sum(u => u.UnscheduledQty);
        Assert.True(gU == 5m, $"G 失供应计真实 U5，实际 {gU}");
    }

    // ── 夹具：小型 C→P→G＋独立 Q（多物料、真实路由/资源/日历，供真实 Compress 压实）──
    //   cNet/pNet/gNet：C/P/G 净量；cInv：C 库存（0⇒C 全靠自产 Task）；
    //   narrowParentCal：P 资源(202)日历只到 Day+1h ⇒ DEPORD 后移无合法槽 ⇒ RepairCrossMaterialInversions 拒修，
    //   违例落到 CheckTaskDependencies → DEPORD 局部隔离（真实出口触发第二诊断）。
    private static DomainSolveRequest Build(decimal cNet = 472m, decimal pNet = 1416m, decimal gNet = 5m, decimal cInv = 472m, bool narrowParentCal = false)
    {
        var demands = new List<LogicalProductionDemand>
        {
            Demand("C", "O_C", 10, 100, cNet, "CN_MACH", "J101", 10),
            Demand("P", "O_P", 11, 200, pNet, "CN_ASSY", "M102", 11),
            Demand("G", "O_G", 13, 400, gNet, "CN_ASSY", "M301", 13),
            Demand("Q", "O_Q", 12, 300, 10m, "CN_ASSY", "M201", 12)
        };
        var mats = new[] { (100, 201, "CN_MACH", "J101"), (200, 202, "CN_ASSY", "M102"), (400, 203, "CN_ASSY", "M301"), (300, 204, "CN_ASSY", "M201") };
        var routing = new List<RoutingOperation>();
        var elig = new List<OperationResourceEligibility>();
        var ctxs = new List<MaterialStageDepartmentContextDto>();
        var resources = new List<ResourceDefinition>();
        var calendar = new List<ResourceCalendarSlot>();
        foreach (var (mat, res, stage, op) in mats)
        {
            routing.Add(new RoutingOperation
            {
                MaterialId = mat, ProductionDepartmentId = DeptId, RouteCode = "DEFAULT", PathId = 1,
                OperationCode = op, StageCode = stage, StandardDuration = 3600m, SetupTime = 0m
            });
            elig.Add(new OperationResourceEligibility
            {
                MaterialId = mat, ProductionDepartmentId = DeptId, RouteCode = "DEFAULT",
                OperationCode = op, ResourceId = res, Priority = 1, CapacityFactor = 1m
            });
            ctxs.Add(new MaterialStageDepartmentContextDto { MaterialId = mat, StageCode = stage, ProductionDepartmentId = DeptId });
            resources.Add(new ResourceDefinition { ResourceId = res, ResourceCode = "R" + res, FactoryCode = "F1", Capacity = 1m });
            var calEnd = narrowParentCal && res == 202 ? Day.AddHours(1) : Day.AddDays(10);
            calendar.Add(new ResourceCalendarSlot { ResourceId = res, Start = Day, End = calEnd, IsAvailable = true });
        }
        var lineage = new List<AllocationLineage>
        {
            new() { AllocationSequence = 12, DemandKey = "O_Q", SupplyType = "INVENTORY", Quantity = 10m, AvailableTime = null }
        };
        if (cInv > 0m)
            lineage.Add(new() { AllocationSequence = 10, DemandKey = "O_C", SupplyType = "INVENTORY", Quantity = cInv, AvailableTime = null });

        return new DomainSolveRequest
        {
            PlanVersionId = 1,
            DomainKey = "DOM-S3",
            PlanningStart = Day,
            PlanningEnd = Day.AddDays(10),
            LogicalProductionDemands = demands,
            RoutingOperations = routing,
            OperationResourceEligibility = elig,
            MaterialStageDepartmentContexts = ctxs,
            Resources = resources,
            CalendarSlots = calendar,
            ExecutionConstraints = new List<ExecutionConstraint>(),
            MaterialConstraints = new List<MaterialAvailabilitySlice>(),
            MaterialRequirementLinks = new List<MaterialRequirementLink>
            {
                new() { ConsumerLogicalDemandKey = "P", ProducerLogicalDemandKey = "C", RequiredQty = pNet, LagMinutes = 0m },
                new() { ConsumerLogicalDemandKey = "G", ProducerLogicalDemandKey = "P", RequiredQty = gNet, LagMinutes = 0m }
            },
            AllocationLineage = lineage,
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters { SchedulingDirection = "FORWARD", AllowMerge = false, AllowSplit = false },
                BatchPolicies = TestBatchPolicy.Permissive(new[] { 100, 200, 300, 400 }, DeptId),
                SetupTransitionRules = new List<SetupTransitionRuleSnapshot>()
            }
        };
    }

    private static LogicalProductionDemand Demand(string key, string demandKey, long seq, int mat, decimal qty, string stage, string op, int demandSeq)
        => new()
        {
            LogicalDemandKey = key, PlanVersionId = 1, DomainKey = "DOM-S3",
            AllocationSequence = seq, DemandKey = demandKey, OrderId = seq,
            MaterialId = mat, FactoryId = 1, StartStageCode = stage, StartOperationCode = op,
            NetOutputQty = qty, PlannedProcessQty = qty, RequiredAvailableTime = Day.AddDays(5), DemandSequence = demandSeq
        };
}
