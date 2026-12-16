using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using LPS.APS.Application.Services;
using LPS.APS.Core.Entities.APS;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **冲刺 v1.9 RES-1 固定例（2号位装载/展开侧）**：人工槽按 (部门, OperationName) 展开 eligibility。
/// 生产函数 = PeggingOrchestrator.ExpandManualSlotEligibility（自 LoadRoutingContextAsync 抽出，行为逐字不变）。
/// 覆盖：正确匹配／错部门／错工序名（名≠码）／同名多路径逐工序展开／越界槽拒绝（J14-08）／设备资格不受影响。
/// 三规划模式语义与消费侧由既有 OperationPlanningModeContractTests/PhaseTwoOperationPlanningModeTests（53 例）钉死。
/// </summary>
public class Res1ManualSlotExpansionTests
{
    private const int Dept = 893;
    private const int SlotId = 42;
    private static int SyntheticId => SolverResourceProjection.ManualSlotResourceOffset + SlotId;

    private static RoutingOperation Op(string code, string name, int dept = Dept, string route = "NC,挤丝,清洗,外观检查,出库", int path = 1, int mat = 928612)
        => new()
        {
            MaterialId = mat,
            ProductionDepartmentId = dept,
            OperationCode = code,
            OperationName = name,
            RouteCode = route,
            PathId = path,
            StageCode = "TJ_MACH",
            OperationPlanningMode = "FINITE_RESOURCE",
            IsActive = true
        };

    private static PeggingOrchestrator.ManualCapacitySlotKeyDto Slot(string name, int dept = Dept, int id = SlotId)
        => new() { ManualSlotId = id, ProductionDepartmentId = dept, OperationName = name };

    private static OperationResourceEligibility DeviceElig(RoutingOperation op, int resourceId = 2459)
        => new()
        {
            MaterialId = op.MaterialId,
            ProductionDepartmentId = op.ProductionDepartmentId,
            RouteCode = op.RouteCode,
            PathId = op.PathId,
            OperationCode = op.OperationCode,
            ResourceId = resourceId,
            Priority = 1,
            CapacityFactor = 1.0m,
            IsPrimary = true,
            IsActive = true
        };

    [Fact]
    public void RES1_正确匹配_部门加工序名_合成键落工序自身真值()
    {
        var op = Op("J101", "NC");
        var (expanded, rejected, _) = PeggingOrchestrator.ExpandManualSlotEligibility(
            Array.Empty<OperationResourceEligibility>(), new[] { op }, new[] { Slot("NC") });

        rejected.Should().Be(0);
        var e = expanded.Should().ContainSingle().Subject;
        e.ResourceId.Should().Be(SyntheticId);
        e.MaterialId.Should().Be(op.MaterialId);
        e.ProductionDepartmentId.Should().Be(Dept);
        e.RouteCode.Should().Be(op.RouteCode);
        e.PathId.Should().Be(1);
        e.OperationCode.Should().Be("J101", "eligible 行落工序自身顺序号，与 1号位对齐口径一致");
        e.Priority.Should().Be(100);
        e.CapacityFactor.Should().Be(1.0m);
        e.IsPrimary.Should().BeFalse();
        e.IsActive.Should().BeTrue();
    }

    [Fact]
    public void RES1_错部门_不展开()
    {
        var op = Op("J101", "NC");
        var (expanded, _, _) = PeggingOrchestrator.ExpandManualSlotEligibility(
            Array.Empty<OperationResourceEligibility>(), new[] { op }, new[] { Slot("NC", dept: 999) });
        expanded.Should().BeEmpty("部门不匹配＝无合法人工槽，不得跨部门借槽");
    }

    [Fact]
    public void RES1_错工序名_不展开_名不是码()
    {
        var op = Op("J101", "NC");
        var (expanded, _, _) = PeggingOrchestrator.ExpandManualSlotEligibility(
            Array.Empty<OperationResourceEligibility>(), new[] { op }, new[] { Slot("J101") });
        expanded.Should().BeEmpty("主关联是业务工序名 OperationName，不是路线内顺序号 OperationCode");

        var (expanded2, _, _) = PeggingOrchestrator.ExpandManualSlotEligibility(
            Array.Empty<OperationResourceEligibility>(), new[] { op }, new[] { Slot("挤丝") });
        expanded2.Should().BeEmpty("工序名不同不匹配");
    }

    [Fact]
    public void RES1_同名多路径_逐工序各展开一条()
    {
        var ops = new[] { Op("J101", "NC", path: 1), Op("J201", "NC", path: 2), Op("J301", "NC", path: 3) };
        var (expanded, _, _) = PeggingOrchestrator.ExpandManualSlotEligibility(
            Array.Empty<OperationResourceEligibility>(), ops, new[] { Slot("NC") });

        expanded.Should().HaveCount(3);
        expanded.Select(e => (e.PathId, e.OperationCode)).Should().BeEquivalentTo(
            new[] { (1, "J101"), (2, "J201"), (3, "J301") });
        expanded.Should().OnlyContain(e => e.ResourceId == SyntheticId);
    }

    [Fact]
    public void RES1_越界槽_拒绝入Solver_J1408()
    {
        var op = Op("J101", "NC");
        var badId = SolverResourceProjection.ManualSlotIdMaxGuard + 1;
        var (expanded, rejected, samples) = PeggingOrchestrator.ExpandManualSlotEligibility(
            Array.Empty<OperationResourceEligibility>(), new[] { op }, new[] { Slot("NC", id: badId) });

        expanded.Should().BeEmpty("越界槽合成键会溢出 int，不得入 Solver");
        rejected.Should().Be(1);
        samples.Should().ContainSingle(s => s.Contains(badId.ToString()));
    }

    [Fact]
    public void RES1_设备资格原样保留_人工槽只追加()
    {
        var op = Op("J101", "NC");
        var device = DeviceElig(op);
        var (expanded, _, _) = PeggingOrchestrator.ExpandManualSlotEligibility(
            new[] { device }, new[] { op }, new[] { Slot("NC") });

        expanded.Should().HaveCount(2);
        expanded[0].Should().BeSameAs(device, "既有设备资格行不改动");
        expanded[1].ResourceId.Should().Be(SyntheticId);
        expanded[1].Priority.Should().BeGreaterThan(device.Priority, "真实设备优先于人工槽兜底");
    }

    [Fact]
    public void RES1_无槽_零展开_原样返回()
    {
        var op = Op("J101", "NC");
        var device = DeviceElig(op);
        var (expanded, rejected, _) = PeggingOrchestrator.ExpandManualSlotEligibility(
            new[] { device }, new[] { op }, Array.Empty<PeggingOrchestrator.ManualCapacitySlotKeyDto>());

        expanded.Should().ContainSingle().Which.Should().BeSameAs(device);
        rejected.Should().Be(0);
    }
}