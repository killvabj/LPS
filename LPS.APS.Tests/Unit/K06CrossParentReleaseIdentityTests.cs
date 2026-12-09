using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using LPS.APS.Shared.Models;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **v1.53 §3.2「A/B 与 ATS/身份」的反例**（隔离原型）：
/// 搬批后若把身份字段改坏（批键/连续身份/执行锁/物料/工序/数量），
/// 必须判 `IDENTITY_LOST` 并**整体回滚**——账、任务逐值回到基线。
///
/// <para>正例（身份保持）已在 `K06CrossParentReleaseTaskMoveTests` 用 <c>IdentityPreserved</c> 断言；
/// 本文件补的是反例，防止「校验分支存在但从不触发」。</para>
///
/// <para>注入点 <c>TaskMutationForTest</c> 默认 null ⇒ 正常路径零影响。</para>
/// </summary>
public sealed class K06CrossParentReleaseIdentityTests
{
    private static readonly DateTime D0 = new(2026, 12, 30, 8, 0, 0);
    private static readonly DateTime T1 = D0.AddHours(1);
    private const string Stage = "STAGE1";
    private const int Resource = 900;

    [Fact]
    public void 搬批后连续身份被改坏_判IDENTITY_LOST且账与任务逐值回滚()
    {
        var request = Request();
        var constraints = Baseline(out var tasks);
        var beforeTasks = tasks.Select(t => (t.FinalDraftId, t.PlannedStartTime, t.PlannedEndTime)).ToList();
        var beforeEdge = new Dictionary<(string, string), decimal>(constraints.SharedSupplyCommittedByEdge);
        var beforeParentSource = new Dictionary<(string, string, string), decimal>(
            constraints.SharedSupplyCommittedByParentSource);

        K06CrossParentReleasePrototype.TaskMutationForTest = t => new FinalTaskDraft
        {
            FinalDraftId = t.FinalDraftId,
            SourceDraftId = t.SourceDraftId,
            MaterialId = t.MaterialId,
            FactoryId = t.FactoryId,
            StageCode = t.StageCode,
            OperationCode = t.OperationCode,
            OperationSeq = t.OperationSeq,
            TaskType = t.TaskType,
            IsCriticalPath = t.IsCriticalPath,
            ResourceId = t.ResourceId,
            ResourceCode = t.ResourceCode,
            RouteCode = t.RouteCode,
            PathId = t.PathId,
            Quantity = t.Quantity,
            PlannedProcessQty = t.PlannedProcessQty,
            UOM = t.UOM,
            PlannedStartTime = t.PlannedStartTime,
            PlannedEndTime = t.PlannedEndTime,
            SetupTime = t.SetupTime,
            SetupSource = t.SetupSource,
            Duration = t.Duration,
            EffectiveProcessMinutes = t.EffectiveProcessMinutes,
            ExecutionBatchDraftKey = t.ExecutionBatchDraftKey,
            // ← 身份被改坏：连续身份凭空改掉
            ContinuationKey = "TAMPERED",
            StageExecutionBatchDraftKey = t.StageExecutionBatchDraftKey,
            StageExecutionBatchQty = t.StageExecutionBatchQty,
            ExistingMESPlanReleaseId = t.ExistingMESPlanReleaseId,
            ExecutionLockId = t.ExecutionLockId
        };

        try
        {
            var outcome = K06CrossParentReleasePrototype.TryRun(
                request, constraints, tasks, "B",
                commit: true,
                receivingParentKey: "A",
                movePlan: new[]
                {
                    new K06CrossParentReleasePrototype.BatchMovePlan("EB|B|1", T1.AddHours(2))
                });

            Assert.False(outcome.LegalityPassed);
            Assert.False(outcome.Committed);
            Assert.False(outcome.IdentityPreserved);
            Assert.StartsWith("IDENTITY_LOST", outcome.RefusalReason, StringComparison.Ordinal);

            // 任务逐值回滚（连时间也不能停在搬后的位置）
            Assert.Equal(beforeTasks.Count, tasks.Count);
            for (var i = 0; i < beforeTasks.Count; i++)
            {
                Assert.Equal(beforeTasks[i].FinalDraftId, tasks[i].FinalDraftId);
                Assert.Equal(beforeTasks[i].PlannedStartTime, tasks[i].PlannedStartTime);
                Assert.Equal(beforeTasks[i].PlannedEndTime, tasks[i].PlannedEndTime);
            }

            // 四账逐值回滚
            Assert.Equal(
                beforeEdge.OrderBy(kv => kv.Key.Item1 + "|" + kv.Key.Item2).ToList(),
                constraints.SharedSupplyCommittedByEdge.OrderBy(kv => kv.Key.Item1 + "|" + kv.Key.Item2).ToList());
            Assert.Equal(
                beforeParentSource.OrderBy(kv => kv.Key.Item1 + "|" + kv.Key.Item2 + "|" + kv.Key.Item3).ToList(),
                constraints.SharedSupplyCommittedByParentSource
                    .OrderBy(kv => kv.Key.Item1 + "|" + kv.Key.Item2 + "|" + kv.Key.Item3).ToList());
        }
        finally
        {
            K06CrossParentReleasePrototype.TaskMutationForTest = null;
        }
    }

    // ── 夹具（与 TaskMove 用例同形，只取本用例需要的最小输入）──

    private static DomainSolveRequest Request() => new()
    {
        PlanVersionId = 1,
        DomainKey = "DOMAIN",
        PlanningStart = D0,
        PlanningEnd = D0.AddDays(30),
        ExecutionConstraints = new List<ExecutionConstraint>(),
        LogicalProductionDemands = new List<LogicalProductionDemand>
        {
            Demand("C", 901, 1, 60m, 1),
            Demand("A", 902, 2, 40m, 2),
            Demand("B", 903, 3, 40m, 3)
        },
        AllocationLineage = new List<AllocationLineage>
        {
            new()
            {
                AllocationSequence = 1, DemandKey = "C", MaterialId = 901,
                SupplyType = "INVENTORY", SupplyKey = "T1", Quantity = 60m, AvailableTime = T1
            }
        }
    };

    private static LogicalProductionDemand Demand(string key, int materialId, long allocSeq, decimal qty, int seq)
        => new()
        {
            LogicalDemandKey = key,
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            AllocationSequence = allocSeq,
            DemandKey = key,
            ProductionInstructionNo = "PI_" + key,
            MaterialId = materialId,
            FactoryId = 1,
            StartStageCode = Stage,
            NetOutputQty = qty,
            PlannedProcessQty = qty,
            DemandSequence = seq,
            RequiredAvailableTime = D0.AddDays(30),
            QuantityAuthority = QuantityAuthorityValues.None
        };

    private static ConstraintContext Baseline(out List<FinalTaskDraft> tasks)
    {
        var constraints = new ConstraintContext();
        foreach (var parent in new[] { "A", "B" })
        {
            constraints.CrossMaterialEdges[(parent, "C")] = new List<ConstraintContext.CrossMaterialEdge>
            {
                new() { ParentKey = parent, ChildKey = "C", RequiredQty = 40m, LagMinutes = 0m }
            };
            constraints.CrossMaterialParentToChildren[parent] = new List<string> { "C" };
        }

        constraints.SharedSupplyCommittedByEdge[("B", "C")] = 40m;
        constraints.SharedSupplyConsumedQty["C"] = 40m;
        constraints.SharedSupplyConsumedBySource[("C", "LINEAGE:1")] = 40m;
        constraints.SharedSupplyCommittedByParentSource[("B", "C", "LINEAGE:1")] = 40m;
        constraints.ResourceCalendars[Resource] = new List<TimeWindow> { new(D0, D0.AddDays(30)) };

        tasks = new List<FinalTaskDraft>
        {
            new()
            {
                FinalDraftId = "TB", SourceDraftId = "B", MaterialId = 903, FactoryId = 1,
                StageCode = Stage, OperationCode = "OP10", ResourceId = Resource,
                RouteCode = "R", PathId = 1, Quantity = 40m, PlannedProcessQty = 40m,
                UOM = "PS", PlannedStartTime = T1, PlannedEndTime = T1.AddHours(1),
                SetupTime = 0m, IsCriticalPath = true, Duration = 60m,
                EffectiveProcessMinutes = 60m, ExecutionBatchDraftKey = "EB|B|1"
            }
        };

        return constraints;
    }
}
