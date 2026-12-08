using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using LPS.APS.Application.Services;
using LPS.APS.Core.Dto;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// A34 三处**G4／11-24 裁决要求但此前未落**的字段：`InputDigest`、`EvidenceJson.BindingRefs`、
/// `StageSegmentsJson.ProductionDepartmentId`；以及摘要本身的确定性。
///
/// <para>为什么必须钉：这三处判错不会编译报错，只会让结果行**无法追溯**——查不出这行是哪次输入算的、
/// 说不清挂的是哪条 BOM 边、看不出这个 Stage 是哪个部门做的。G4 已定为结果层合同，不能靠注释自证。</para>
/// </summary>
public class A34BindingRefsAndDigestTests
{
    private const int Pv = 999692;
    private const int Run = 999539;
    private const string Domain = "FAMILY_CYL";
    private static readonly DateTime T0 = new(2026, 12, 1, 8, 0, 0);

    private static LogicalProductionDemand Demand(string key, decimal netQty = 10m)
        => new()
        {
            LogicalDemandKey = key,
            PlanVersionId = Pv,
            DomainKey = Domain,
            DemandKey = "ORDER_7_M_1",
            OrderId = 7,
            IsRootDemand = false,
            BomNo = "B1",
            RepWorksetId = 11,
            MaterialId = 5001,
            FactoryId = 6,
            NetOutputQty = netQty,
            StartStageCode = "CN_MACH",
            RequiredAvailableTime = T0.AddDays(3)
        };

    private static DemandCompletionFact Fact(string key)
        => new()
        {
            LogicalDemandKey = key,
            MaterialId = 5001,
            CompletionTime = T0,
            AvailableTime = T0,
            CompletionTimeCertain = true,
            StageTimings = new[]
            {
                new StageTimingSegmentFact
                {
                    StageCode = "CN_MACH",
                    StartTime = T0,
                    EndTime = T0.AddHours(2),
                    LeadTimeHours = 2m,
                    MatchLevel = "DEPT_EXACT"
                }
            }
        };

    private static DemandStageChainBinding Binding(string key, string bindingKey, string? parent = null)
        => new()
        {
            LogicalDemandKey = key,
            BindingKey = bindingKey,
            ParentMaterialCode = parent,
            ChainRefId = "EDGE:10:A|20:B",
            Status = StageChainBindingStatus.ParentEdgeScoped,
            StageScopeType = "EDGE",
            ResolvedBOMNO = "B1",
            RepWorksetId = 11
        };

    // ── ① InputDigest 落库 ──────────────────────────────────────────────────
    [Fact]
    public void 传了摘要_每行都带且是64位大写十六进制()
    {
        var digest = SolveRequestDigest.Compute(new DomainSolveRequest
        {
            PlanVersionId = Pv,
            DomainKey = Domain,
            LogicalProductionDemands = new[] { Demand("K1") }
        });

        digest.Should().HaveLength(64, "列是 CHAR(64)");
        digest.Should().MatchRegex("^[0-9A-F]{64}$", "取 ToHexString 的确定性大写格式");

        var r = DemandStageTimingProjector.Project(
            Pv, Run, Domain, new[] { Demand("K1") }, new[] { Fact("K1") },
            inputDigest: digest);

        r.Rows.Single().InputDigest.Should().Be(digest);
    }

    [Fact]
    public void 未传摘要_落null不造假值()
    {
        var r = DemandStageTimingProjector.Project(
            Pv, Run, Domain, new[] { Demand("K1") }, new[] { Fact("K1") });

        r.Rows.Single().InputDigest.Should().BeNull("历史兼容口径就是 NULL，不得用别的东西冒充摘要");
    }

    // ── ② 摘要确定性：同输入同值、换输入变值 ─────────────────────────────────
    [Fact]
    public void 同输入_两次摘要一致_集合顺序不影响()
    {
        DomainSolveRequest Make(IReadOnlyList<LogicalProductionDemand> demands) => new()
        {
            ScheduleRunId = Run,
            PlanVersionId = Pv,
            DomainKey = Domain,
            DataCutoffTime = T0,
            PlanningStart = T0,
            PlanningEnd = T0.AddDays(90),
            LogicalProductionDemands = demands
        };

        var a = SolveRequestDigest.Compute(Make(new[] { Demand("K1"), Demand("K2") }));
        var b = SolveRequestDigest.Compute(Make(new[] { Demand("K2"), Demand("K1") }));   // 顺序颠倒

        a.Should().Be(b, "摘要按业务键定序，输入集合顺序不得改变摘要");
    }

    [Fact]
    public void 需求量变化_摘要必须变()
    {
        DomainSolveRequest Make(decimal qty) => new()
        {
            PlanVersionId = Pv,
            DomainKey = Domain,
            LogicalProductionDemands = new[] { Demand("K1", qty) }
        };

        SolveRequestDigest.Compute(Make(10m)).Should()
            .NotBe(SolveRequestDigest.Compute(Make(11m)), "量变了就换了输入，摘要不得相同");
    }

    // ── ③ BindingRefs 真实边 ────────────────────────────────────────────────
    // 2026-12-04（PM 联合裁决 §55.5）：`Qty` 只承载**真实父边必要需求量**；
    //   取不到就是 null，**不得**回退需求净量（旧实现单边时给 NetOutputQty，已按裁决撤掉）。
    [Fact]
    public void 单边无真实父边量_不给数量_标未提供()
    {
        var bindings = new Dictionary<string, IReadOnlyList<DemandStageChainBinding>>(StringComparer.Ordinal)
        {
            ["K1"] = new[] { Binding("K1", "EDGE|B1|PA|11", "PA") }
        };

        var r = DemandStageTimingProjector.Project(
            Pv, Run, Domain, new[] { Demand("K1", 10m) }, new[] { Fact("K1") },
            bindingsByDemandKey: bindings);

        var ev = r.Rows.Single().EvidenceJson!;
        ev.Should().Contain("BindingRefs", "G4 07 v5.1.18 §A34 逐字字段名");
        ev.Should().Contain("EDGE|B1|PA|11");
        ev.Should().Contain("\"ParentMaterialCode\":\"PA\"", "真实边身份要能不经解析就读到父件");
        ev.Should().NotContain("\"Qty\":10", "需求净量不是父边必要量，不得冒充");
        ev.Should().Contain("\"Qty\":null");
    }

    [Fact]
    public void 有真实父边量与边级父LPD_逐边写入()
    {
        var bindings = new Dictionary<string, IReadOnlyList<DemandStageChainBinding>>(StringComparer.Ordinal)
        {
            ["K1"] = new[]
            {
                Binding("K1", "EDGE|B1|PA|11", "PA"),
                Binding("K1", "EDGE|B1|PB|11", "PB")
            }
        };

        var consumerLpds = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            [DemandStageTimingProjector.BindingMetaKey("K1", "EDGE|B1|PA|11")] = new[] { "PV_1_100" },
            [DemandStageTimingProjector.BindingMetaKey("K1", "EDGE|B1|PB|11")] = new[] { "PV_1_200" }
        };
        var edgeQty = new Dictionary<string, decimal?>(StringComparer.Ordinal)
        {
            [DemandStageTimingProjector.BindingMetaKey("K1", "EDGE|B1|PA|11")] = 60m,
            [DemandStageTimingProjector.BindingMetaKey("K1", "EDGE|B1|PB|11")] = 40m
        };

        var r = DemandStageTimingProjector.Project(
            Pv, Run, Domain, new[] { Demand("K1", 100m) }, new[] { Fact("K1") },
            bindingsByDemandKey: bindings,
            consumerLpdsByBinding: consumerLpds,
            edgeQtyByBinding: edgeQty);

        var ev = r.Rows.Single().EvidenceJson!;
        ev.Should().Contain("\"Qty\":60", "A→X 真实父边必要量");
        ev.Should().Contain("\"Qty\":40", "B→X 真实父边必要量");
        ev.Should().Contain("\"ConsumerLogicalDemandKey\":\"PV_1_100\"", "边级父 LPD 逐边透传");
        ev.Should().Contain("\"ConsumerLogicalDemandKey\":\"PV_1_200\"");
        ev.Should().Contain("\"QtyScope\":\"EDGE_REQUIRED\"");
        ev.Should().NotContain("\"Qty\":100", "合并节点总量 100 不是任何一条父边的量");
    }

    [Fact(DisplayName = "父需求被切片：保留多条关联，Qty 只挂第一条（不重复累计）")]
    public void 切片父需求_多关联保留_Qty只一条()
    {
        var bindings = new Dictionary<string, IReadOnlyList<DemandStageChainBinding>>(StringComparer.Ordinal)
        {
            ["K1"] = new[] { Binding("K1", "EDGE|B1|PA|11", "PA") }
        };
        var lpds = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            [DemandStageTimingProjector.BindingMetaKey("K1", "EDGE|B1|PA|11")] = new[] { "P_1/WO:9001#S1", "P_1/WO:9001#S2" }
        };
        var qty = new Dictionary<string, decimal?>(StringComparer.Ordinal)
        {
            [DemandStageTimingProjector.BindingMetaKey("K1", "EDGE|B1|PA|11")] = 60m
        };

        var r = DemandStageTimingProjector.Project(
            Pv, Run, Domain, new[] { Demand("K1", 60m) }, new[] { Fact("K1") },
            bindingsByDemandKey: bindings,
            consumerLpdsByBinding: lpds,
            edgeQtyByBinding: qty);

        var ev = r.Rows.Single().EvidenceJson!;
        ev.Should().Contain("P_1/WO:9001#S1", "多合法关联必须保留");
        ev.Should().Contain("P_1/WO:9001#S2");
        ev.Should().Contain("\"Qty\":60");
        ev.Should().Contain("EDGE_SLICED_NO_QTY", "第二条关联不再携带 Qty");
        ev.Should().NotContain("\"Qty\":120", "不得把源级量按切片重复累计");
    }

    [Fact]
    public void 多边_无父边量时_全部null且标未提供()
    {
        var bindings = new Dictionary<string, IReadOnlyList<DemandStageChainBinding>>(StringComparer.Ordinal)
        {
            ["K1"] = new[]
            {
                Binding("K1", "EDGE|B1|PA|11", "PA"),
                Binding("K1", "EDGE|B1|PB|11", "PB")
            }
        };

        var r = DemandStageTimingProjector.Project(
            Pv, Run, Domain, new[] { Demand("K1", 10m) }, new[] { Fact("K1") },
            bindingsByDemandKey: bindings);

        var ev = r.Rows.Single().EvidenceJson!;
        ev.Should().Contain("\"EdgeCount\":2");
        ev.Should().NotContain("\"Qty\":10", "多边时给总量会被读成逐边量，等于造假拆分");
        ev.Should().Contain("\"Qty\":null");
        ev.Should().Contain("\"QtyScope\":\"EDGE_PARTIAL_OR_NOT_PROVIDED\"");
    }

    [Fact]
    public void 无绑定_证据不带假边()
    {
        var r = DemandStageTimingProjector.Project(
            Pv, Run, Domain, new[] { Demand("K1") }, new[] { Fact("K1") });

        var ev = r.Rows.Single().EvidenceJson!;
        ev.Should().Contain("\"EdgeCount\":0");
        ev.Should().Contain("\"QtyScope\":\"NONE\"");
    }

    // ── ④ 段带部门 ─────────────────────────────────────────────────────────
    [Fact]
    public void 段带ProductionDepartmentId_来自链步()
    {
        var chain = new Dictionary<string, IReadOnlyList<StageSequenceStep>?>(StringComparer.Ordinal)
        {
            ["K1"] = new[]
            {
                new StageSequenceStep { StageCode = "CN_MACH", StageSeq = 2, ProductionDepartmentId = 4097 }
            }
        };

        var r = DemandStageTimingProjector.Project(
            Pv, Run, Domain, new[] { Demand("K1") }, new[] { Fact("K1") },
            chainByDemandKey: chain);

        r.Rows.Single().StageSegmentsJson.Should().Contain("\"ProductionDepartmentId\":4097");
    }

    [Fact]
    public void 链上无该Stage_部门留null不猜()
    {
        var r = DemandStageTimingProjector.Project(
            Pv, Run, Domain, new[] { Demand("K1") }, new[] { Fact("K1") },
            chainByDemandKey: new Dictionary<string, IReadOnlyList<StageSequenceStep>?>(StringComparer.Ordinal));

        r.Rows.Single().StageSegmentsJson.Should().Contain("\"ProductionDepartmentId\":null");
    }
}
