using FluentAssertions;
using LPS.APS.Application.Services;
using LPS.APS.Core.Dto;
using LPS.APS.Core.Enum;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// MapPositionSnapshots 纯函数测试（2号位 PI Position 快照落库前映射 + 数量闭环校验）。
/// 契约：Σ Position.Quantity = ERP RemainingQty；异常只登记 IssueCode/issue、不修正数量；
/// PositionType 落枚举名字符串；CurrentStageCode 落 StageCode。
/// </summary>
public class MapPositionSnapshotsTests
{
    private static PositionSlice Slice(PositionType type, decimal qty, string? stageCode = null, bool unlocated = false)
        => new()
        {
            PositionType = type,
            Quantity = qty,
            StageCode = stageCode,
            IsUnlocated = unlocated
        };

    // ── 2026-12-11（0号位 回复 #2）：STAGE_WAITING 的下一段必须有可信完成事实 ──────────
    private static List<ProductionInstructionPositionInput> TightenInputs(IReadOnlyList<StageProgressFact> progress) => new()
    {
        new()
        {
            ProductionInstructionNo = "PI-W",
            MaterialId = 1001,
            ErpRemainingQty = 100m,
            StageProgress = progress,
            StagePath = new List<StagePathFact>
            {
                new() { StageCode = "BJ_MACH", StageSequence = 10, IsStartStage = true },
                new() { StageCode = "BJ_SURF", StageSequence = 20 }
            }
        }
    };

    private static Dictionary<string, ProductionInstructionPositionResult> WaitingResult(decimal qty, string stage = "BJ_MACH")
        => new()
        {
            ["PI-W"] = new()
            {
                ProductionInstructionNo = "PI-W",
                TotalRemainingQty = 100m,
                IsSuccess = true,
                Positions = new[]
                {
                    new PositionSlice { PositionType = PositionType.STAGE_WAITING, StageCode = stage, Quantity = qty, SourceKey = null }
                }
            }
        };

    [Fact(DisplayName = "STAGE_WAITING 无可信工序起点 ⇒ NextStage 留 NULL")]
    public void 无可信完成事实_不推进且留痕()
    {
        var (rows, issues) = PeggingOrchestrator.MapPositionSnapshots(
            7, 42, TightenInputs(Array.Empty<StageProgressFact>()),
            WaitingResult(100m), new Dictionary<string, string> { ["PI-W"] = "MAT-W" });

        var row = rows.Single();
        row.PositionType.Should().Be("STAGE_WAITING");
        row.NextStageCode.Should().BeNull("码名不证明本段已完成，事实不足时不得推进");
        issues.Should().BeEmpty("v1.6 后不再以“完成未证”记 Issue，只留 NULL");
    }

    [Fact(DisplayName = "STAGE_WAITING 即使 StageProgress 有完成量也**不推进**——v1.6 已令其退出计算")]
    public void 动态完成量_不再作判据()
    {
        var (rows, issues) = PeggingOrchestrator.MapPositionSnapshots(
            7, 42,
            TightenInputs(new List<StageProgressFact>
            {
                new() { StageCode = "BJ_MACH", StageSequence = 10, PlannedQty = 100m, GoodCompletedQty = 60m }
            }),
            WaitingResult(100m), new Dictionary<string, string> { ["PI-W"] = "MAT-W" });

        var row = rows.Single();
        row.NextStageCode.Should().BeNull(
            "StageProgress.GoodCompletedQty 是动态最深工序量，v1.3 §11.2 明令不得作完成判据");
        row.SourceKey.Should().BeNull("原始血缘原样保留，不补造");
        issues.Should().BeEmpty("v1.6 后不再以“完成未证”记 Issue，只留 NULL");
    }

    [Fact]
    public void 闭合正常_映射全量行且无异常码()
    {
        var inputs = new List<ProductionInstructionPositionInput>
        {
            new() { ProductionInstructionNo = "PI-1", MaterialId = 1001, ErpRemainingQty = 100m },
            new() { ProductionInstructionNo = "PI-2", MaterialId = 2002, ErpRemainingQty = 60m }
        };

        var results = new Dictionary<string, ProductionInstructionPositionResult>
        {
            ["PI-1"] = new()
            {
                ProductionInstructionNo = "PI-1",
                TotalRemainingQty = 100m,
                IsSuccess = true,
                Positions = new[]
                {
                    Slice(PositionType.STAGE_WAITING, 70m, "S10"),
                    Slice(PositionType.XC, 30m)
                }
            },
            ["PI-2"] = new()
            {
                ProductionInstructionNo = "PI-2",
                TotalRemainingQty = 60m,
                IsSuccess = true,
                Positions = new[]
                {
                    Slice(PositionType.UNLOCATED, 60m, unlocated: true)
                }
            }
        };

        var materialCodeByPi = new Dictionary<string, string>
        {
            ["PI-1"] = "MAT-1",
            ["PI-2"] = "MAT-2"
        };

        var (rows, issues) = PeggingOrchestrator.MapPositionSnapshots(
            7, 42, inputs, results, materialCodeByPi);

        rows.Should().HaveCount(3);
        issues.Should().BeEmpty();
        rows.Should().OnlyContain(r => r.ScheduleRunId == 7 && r.PlanVersionId == 42 && r.IssueCode == null);

        var stageRow = rows.Single(r => r.ProductionInstructionNo == "PI-1" && r.PositionType == "STAGE_WAITING");
        stageRow.Quantity.Should().Be(70m);
        stageRow.CurrentStageCode.Should().Be("S10");
        stageRow.MaterialCode.Should().Be("MAT-1");
        stageRow.MaterialId.Should().Be(1001);

        rows.Should().ContainSingle(r => r.PositionType == "XC" && r.Quantity == 30m);
        rows.Should().ContainSingle(r => r.PositionType == "UNLOCATED" && r.Quantity == 60m);
    }

    [Fact]
    public void 数量不闭合_整PI打QUANTITY_GAP且不修正数量()
    {
        var inputs = new List<ProductionInstructionPositionInput>
        {
            new() { ProductionInstructionNo = "PI-1", MaterialId = 1001, ErpRemainingQty = 100m }
        };

        var results = new Dictionary<string, ProductionInstructionPositionResult>
        {
            ["PI-1"] = new()
            {
                ProductionInstructionNo = "PI-1",
                IsSuccess = true,
                Positions = new[]
                {
                    Slice(PositionType.STAGE_WAITING, 40m, "S10"),
                    Slice(PositionType.UNLOCATED, 40m, unlocated: true) // 合计 80 != 100
                }
            }
        };

        var (rows, issues) = PeggingOrchestrator.MapPositionSnapshots(
            7, 42, inputs, results, new Dictionary<string, string> { ["PI-1"] = "MAT-1" });

        rows.Should().HaveCount(2);
        rows.Should().OnlyContain(r => r.IssueCode == "QUANTITY_GAP");
        rows.Sum(r => r.Quantity).Should().Be(80m); // 不修正事实
        issues.Should().ContainSingle(i => i.Contains("PI-1") && i.Contains("数量不闭合"));
    }

    [Fact]
    public void 计算失败_打POSITION_FAILED()
    {
        var inputs = new List<ProductionInstructionPositionInput>
        {
            new() { ProductionInstructionNo = "PI-1", MaterialId = 1001, ErpRemainingQty = 100m }
        };

        var results = new Dictionary<string, ProductionInstructionPositionResult>
        {
            ["PI-1"] = new()
            {
                ProductionInstructionNo = "PI-1",
                IsSuccess = false,
                FailureReason = "无 Stage 事实",
                Positions = new[]
                {
                    Slice(PositionType.UNLOCATED, 100m, unlocated: true)
                }
            }
        };

        var (rows, issues) = PeggingOrchestrator.MapPositionSnapshots(
            7, 42, inputs, results, new Dictionary<string, string> { ["PI-1"] = "MAT-1" });

        rows.Should().HaveCount(1);
        rows[0].IssueCode.Should().Be("POSITION_FAILED");
        issues.Should().ContainSingle(i => i.Contains("计算失败"));
    }

    [Fact]
    public void 位置缺失_不落行仅登记()
    {
        var inputs = new List<ProductionInstructionPositionInput>
        {
            new() { ProductionInstructionNo = "PI-1", MaterialId = 1001, ErpRemainingQty = 100m }
        };

        var (rows, issues) = PeggingOrchestrator.MapPositionSnapshots(
            7, 42, inputs,
            new Dictionary<string, ProductionInstructionPositionResult>(),
            new Dictionary<string, string> { ["PI-1"] = "MAT-1" });

        rows.Should().BeEmpty();
        issues.Should().ContainSingle(i => i.Contains("PI-1") && i.Contains("位置缺失"));
    }

    // ── F-08 第二层：权威 ERP 入参自洽（PM回复1009 / T2-04.4）─────────────────────────

    private static PiRemainingFact Fact(string pi, decimal qty, decimal? received) => new()
    {
        ProductionInstructionNo = pi,
        MaterialId = 1001,
        MaterialCode = "MAT-1",
        PiQuantity = qty,
        PiReceivedQty = received,
        PiRemainingQty = Math.Max(qty - (received ?? 0m), 0m),
        // 与 LoadPiRemainingFactsAsync 同口径：两个标记由源数据算出，不是调用方随手填的
        HasMissingReceivedQty = received is null,
        HasOverReceivedQty = received is { } r && r > qty
    };

    private static (List<ProductionInstructionPositionSnapshot> Rows, List<string> Issues) MapWithFacts(
        decimal erpIn, PiRemainingFact? fact)
        => PeggingOrchestrator.MapPositionSnapshots(
            7, 42,
            new List<ProductionInstructionPositionInput>
            {
                new() { ProductionInstructionNo = "PI-1", MaterialId = 1001, ErpRemainingQty = erpIn }
            },
            new Dictionary<string, ProductionInstructionPositionResult>
            {
                ["PI-1"] = new()
                {
                    ProductionInstructionNo = "PI-1",
                    IsSuccess = true,
                    Positions = new[] { Slice(PositionType.UNLOCATED, erpIn, unlocated: true) }
                }
            },
            new Dictionary<string, string> { ["PI-1"] = "MAT-1" },
            fact is null
                ? new Dictionary<string, PiRemainingFact>()
                : new Dictionary<string, PiRemainingFact> { ["PI-1"] = fact });

    [Fact]
    public void 第二层_入参与权威ERP一致_不打源侧异常码()
    {
        // ΣPosition 与入参闭合，且入参 = max(Quantity−Received,0) ⇒ 两层都干净
        var (rows, issues) = MapWithFacts(60m, Fact("PI-1", 100m, 40m));

        rows.Should().OnlyContain(r => r.IssueCode == null);
        issues.Should().BeEmpty();
    }

    [Fact]
    public void 第二层_入参与权威ERP不一致_即使Position闭合也要打ERP_SOURCE_MISMATCH()
    {
        // 关键点：ΣPosition(=70) 与入参(=70) 闭合 ⇒ 旧实现判「无异常」；但入参本身是错的
        // （权威应为 max(100−40,0)=60）⇒ 必须登记，这正是 F-08 说的「只证明内部闭合」。
        var (rows, issues) = MapWithFacts(70m, Fact("PI-1", 100m, 40m));

        rows.Should().OnlyContain(r => r.IssueCode == "ERP_SOURCE_MISMATCH");
        issues.Should().ContainSingle(i => i.Contains("ERP 入参不自洽"));
        rows.Sum(r => r.Quantity).Should().Be(70m); // 不修正事实
    }

    [Fact]
    public void 第二层_Received倒挂_打ERP_QUANTITY_INVALID()
    {
        // Quantity=100 Received=130 ⇒ 权威剩余被压成 0，入参 0 与权威一致，但 Received 倒挂要留证
        var (rows, issues) = MapWithFacts(0m, Fact("PI-1", 100m, 130m));

        rows.Should().OnlyContain(r => r.IssueCode == "ERP_QUANTITY_INVALID");
        issues.Should().ContainSingle(i => i.Contains("Received 倒挂"));
    }

    [Fact]
    public void 第二层_入参PI查不到权威事实_打ERP_FACT_MISSING()
    {
        var (rows, issues) = MapWithFacts(100m, null);

        rows.Should().OnlyContain(r => r.IssueCode == "ERP_FACT_MISSING");
        issues.Should().ContainSingle(i => i.Contains("ERP 权威事实缺失"));
    }

    [Fact]
    public void 第二层_不传权威事实_退回旧行为()
    {
        // piFactByPi = null ⇒ 只做 Position 侧闭合，既有调用方零行为变化
        var (rows, issues) = PeggingOrchestrator.MapPositionSnapshots(
            7, 42,
            new List<ProductionInstructionPositionInput>
            {
                new() { ProductionInstructionNo = "PI-1", MaterialId = 1001, ErpRemainingQty = 100m }
            },
            new Dictionary<string, ProductionInstructionPositionResult>
            {
                ["PI-1"] = new()
                {
                    ProductionInstructionNo = "PI-1",
                    IsSuccess = true,
                    Positions = new[] { Slice(PositionType.UNLOCATED, 100m, unlocated: true) }
                }
            },
            new Dictionary<string, string> { ["PI-1"] = "MAT-1" });

        rows.Should().OnlyContain(r => r.IssueCode == null);
        issues.Should().BeEmpty();
    }
}
